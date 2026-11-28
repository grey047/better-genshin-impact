using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPick;
using BetterGenshinImpact.GameTask.AutoPick.Assets;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 光柱扫描的结束原因
/// </summary>
public enum ScanPickExitReason
{
    /// <summary>到达时长，最后一次检测画面内没有可追目标</summary>
    Timeout,

    /// <summary>到达时长，最后一次检测画面内仍有可追目标</summary>
    TimeoutWithTargets,

    /// <summary>完整转一圈没有可追目标，提前结束（新接近逻辑）</summary>
    Cleared,

    Cancelled,

    Error,
}

/// <summary>
/// 一次光柱扫描的结果
/// </summary>
/// <param name="Targets">最后一次检测中的可追目标数，不代表结束瞬间画面里仍有掉落物</param>
/// <param name="Confirmed">其中连续两次检测关联上的个数（排序启发式，不是物品身份或拾取确认）</param>
/// <param name="LastObservationAgeMs">最后一次检测距结束的毫秒数，之后还有移动、等待和拾取交互</param>
/// <param name="EventsPath">诊断事件文件，未开启诊断时为 null</param>
public sealed record ScanPickResult(ScanPickExitReason Reason, double Seconds, int Frames, int Targets, int Confirmed,
    double? LastObservationAgeMs, string? EventsPath);

/// <summary>
/// 扫描拾取任务
/// 请在安全地区使用
/// </summary>
public class ScanPickTask(GameRuntime runtime, AllConfig config, bool includeOre = true)
{
    public static bool AcceptsCategory(string category, bool includeOre) =>
        category == "drops" || (includeOre && category == "ore");

    /// <summary>
    /// 不依赖 pickup-debug.enabled 文件，强制为本次扫描记录诊断（实验入口用）
    /// </summary>
    public bool ForceDiagnostics { get; init; }

    /// <summary>
    /// 覆盖全局的候选过滤开关（实验入口用），为 null 时读取 AutoFightConfig.PickupTargetFilterEnabled
    /// </summary>
    public bool? FilterEnabled { get; init; }

    /// <summary>
    /// 覆盖全局的新接近逻辑开关（实验入口用），为 null 时读取 AutoFightConfig.PickupApproachV2Enabled
    /// </summary>
    public bool? ApproachV2Enabled { get; init; }

    /// <summary>
    /// 最近一次扫描的结果，每次扫描开始时清空
    /// </summary>
    public ScanPickResult? LastResult { get; private set; }

    private readonly double _dpi = runtime.SystemInfo.DpiScale;
    private readonly RECT _realCaptureRect = runtime.SystemInfo.CaptureAreaRect;


    /// <summary>
    /// 战后等调用方使用：异常只记日志，不打断后续流程
    /// </summary>
    public async Task Start(CancellationToken ct, int? seconds = null)
    {
        try
        {
            await RunAsync(ct, seconds);
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "拾取周边物品异常");
            Logger.LogError("拾取周边物品异常: {Msg}", e.Message);
        }
    }

    /// <summary>
    /// 扫描一次，取消和异常照常抛出（实验入口用，调用方必须处理）
    /// </summary>
    public async Task<ScanPickResult?> RunAsync(CancellationToken ct, int? seconds = null)
    {
        try
        {
            await DoOnce(ct, seconds);
            return LastResult;
        }
        finally
        {
            runtime.MaskWindowDrawingBoard.ClearAll();
        }
    }

    public async Task DoOnce(CancellationToken ct, int? seconds = null)
    {
        LastResult = null;
        // 每次扫描独立持有模型，结束或取消时释放，允许同一任务实例再次扫描。
        using var predictor = App.ServiceProvider.GetRequiredService<BgiOnnxFactory>().CreateYoloPredictor(BgiOnnxModel.BgiWorld);
        var sec = seconds ?? config.AutoFightConfig.PickDropsAfterFightSeconds;
        var filter = new ScanPickTargetFilter(includeOre,
            FilterEnabled ?? config.AutoFightConfig.PickupTargetFilterEnabled);
        Logger.LogInformation("[PICKUP_POLICY] 扫描类别：{Categories}，候选过滤：{Filter}", includeOre ? "drops,ore" : "drops",
            filter.Enabled ? "开启" : "关闭");
        using var diag = ScanPickDiagnostics.TryStart(ForceDiagnostics, includeOre, filter.Enabled, sec);
        Stopwatch timeoutStopwatch = Stopwatch.StartNew();
        TimeSpan finishTime = TimeSpan.FromSeconds(sec);
        var approachV2 = ApproachV2Enabled ?? config.AutoFightConfig.PickupApproachV2Enabled;
        Logger.LogInformation("[PICKUP_POLICY] 实际接近控制：{Mode}", approachV2 ? "目标跟踪与绕行" : "旧扫描控制");
        var frames = 0;
        ScanPickFrame? lastFrame = null;
        TimeSpan? lastFrameAt = null;
        var exitReason = ScanPickExitReason.Error;

        ScanPickObservation Observe(string phase)
        {
            // 新接近逻辑每次都要 F 提示和视野朝向；旧逻辑只在诊断时计算
            var obs = DetectPickableItems(predictor, filter, diag, phase, approachV2);
            lastFrame = obs.Frame;
            lastFrameAt = timeoutStopwatch.Elapsed;
            frames++;
            return obs;
        }

        ScanPickFrame Detect(string phase) => Observe(phase).Frame;

        async Task ResetView()
        {
            await ResetCamera(ct);
            filter.Reset();
            diag?.Action("reset_camera");
        }

        try
        {
            InputHub.Foreground.SimulateAction(GIActions.Drop);
            await ResetView();

            if (approachV2)
            {
                Logger.LogInformation("[PICKUP_POLICY] 接近方式：新逻辑（对准后短步前进、F 提示停步、局部找回）");
                exitReason = await RunApproachV2(ct, finishTime, timeoutStopwatch, Observe, ResetView, filter, diag);
                InputHub.ReleaseAll();
                InputHub.Foreground.SimulateAction(GIActions.Drop);
                return;
            }

            while (!ct.IsCancellationRequested && timeoutStopwatch.Elapsed < finishTime)
            {
                var frame = Detect("scan");
                if (frame.Targets.Count == 0)
                {
                    InputHub.ReleaseAll();
                    diag?.Action("release_all");
                    await ResetView();
                    for (var i = 0; i < 10 && timeoutStopwatch.Elapsed < finishTime; i++)
                    {
                        InputHub.Foreground.Mouse.MoveMouseBy(400, 0);
                        // 扫圈转动后上一次检测的位置不再可比
                        filter.Reset();
                        diag?.Action("spin", new { dx = 400 });
                        if (i > 5) //前期不考虑移动扫描
                        {
                            diag?.Action("walk_forward", new { ms = 100 });
                            await WalkByDirection(ct, GIActions.MoveForward, 100);
                        }

                        InputHub.Foreground.SimulateAction(GIActions.Drop);
                        await runtime.Delay(300, ct);
                        frame = Detect("spin");
                        if (frame.Targets.Count > 0) break;
                    }
                }

                // 一整圈都没有发现物品时，不要提前结束扫描，继续按配置时长扫描
                if (frame.Targets.Count == 0)
                {
                    continue;
                }

                // 扫圈中命中物品时相机已转到物品方向，保持当前视角直接移动；
                // 检测坐标只在当前视角下有效，回正相机会让物品移出视野、坐标失效

                // 目标顺序见 ScanPickTargetFilter：已确认目标优先，其次按旧公式 dist=(x-960)**2+14*(y-888.88)**2（假定 1080p）
                var toPickItem = frame.Targets[0].Detection.Rect;
                Logger.LogDebug("Fetching: {0}", toPickItem);
                Logger.LogDebug("Using coord: {0} {1}", toPickItem.X, toPickItem.Bottom);
                var (horizontal, vertical) = MoveTowardsItem(toPickItem);
                diag?.Action("move", new { h = horizontal, v = vertical });

                await runtime.Delay(200, ct);
                InputHub.Foreground.SimulateAction(GIActions.Drop);
            }

            exitReason = ct.IsCancellationRequested ? ScanPickExitReason.Cancelled
                : lastFrame is { Targets.Count: > 0 } ? ScanPickExitReason.TimeoutWithTargets
                : ScanPickExitReason.Timeout;
            InputHub.ReleaseAll();
            InputHub.Foreground.SimulateAction(GIActions.Drop);
        }
        catch
        {
            exitReason = ct.IsCancellationRequested ? ScanPickExitReason.Cancelled : ScanPickExitReason.Error;
            throw;
        }
        finally
        {
            // 异常或取消时也不能留下按住的方向键
            InputHub.ReleaseAll();
            var elapsed = timeoutStopwatch.Elapsed;
            LastResult = new ScanPickResult(exitReason, elapsed.TotalSeconds, frames,
                lastFrame?.Targets.Count ?? 0, lastFrame?.Targets.Count(t => t.Confirmed) ?? 0,
                (elapsed - lastFrameAt)?.TotalMilliseconds, diag?.EventsPath);
            LogExit(LastResult);
            if (diag != null)
            {
                // 按键已松开，此时等待截图写完不影响移动
                await diag.FinishAsync(LastResult, TimeSpan.FromSeconds(3));
            }
        }
    }

    /// <summary>
    /// 新接近逻辑（P2 事实判断 + P3 接近控制）：每步动作都有明确时长，松键并等画面响应后再观察
    /// </summary>
    private async Task<ScanPickExitReason> RunApproachV2(CancellationToken ct, TimeSpan budget, Stopwatch clock,
        Func<string, ScanPickObservation> observe, Func<Task> resetView, ScanPickTargetFilter filter, ScanPickDiagnostics? diag)
    {
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(budget);
        var lastMotion = ScanPickMotion.None;
        _holdingForward = false;
        try
        {
            // 回正动画可能还没结束（实机首帧与第二帧视角差 114°），多等一会再看
            await runtime.Delay(300, ct);
            while (!ct.IsCancellationRequested)
            {
                var obs = observe("v2");
                var facts = tracker.Update(obs, lastMotion);
                var action = controller.Decide(tracker, obs, clock.Elapsed);
                diag?.Decision(action, tracker.Current, facts, controller.Extended);
                foreach (var fact in facts.Where(f => f.State is not (PickupTargetState.Visible or PickupTargetState.Occluded)))
                {
                    Logger.LogDebug("[PICKUP] 目标 #{Id}：{State}（{Evidence}）", fact.TargetId, fact.State, fact.Evidence);
                }

                if (action.Kind == ScanPickActionKind.Finish)
                {
                    LogOutcomes(tracker);
                    return action.Reason;
                }

                await Execute(action, ct, resetView, controller);
                // 转镜头或走动后画面里的位置不再与上一帧可比，连续确认交给追踪器
                if (action.TurnDx != 0 || action.Kind is ScanPickActionKind.Search or ScanPickActionKind.StepBack or ScanPickActionKind.Run
                        or ScanPickActionKind.Jump or ScanPickActionKind.Sidestep)
                {
                    filter.Reset();
                }

                lastMotion = action.Kind == ScanPickActionKind.ResetView ? ScanPickMotion.None : action.Motion;
            }

            LogOutcomes(tracker);
            return ScanPickExitReason.Cancelled;
        }
        finally
        {
            ReleaseForward();
        }
    }

    /// <summary>
    /// Run 动作跨观察按住的前进键；其他动作执行前、扫描结束时都会松开
    /// </summary>
    private bool _holdingForward;

    private void ReleaseForward()
    {
        if (_holdingForward)
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            _holdingForward = false;
        }
    }

    private async Task Execute(ScanPickAction action, CancellationToken ct, Func<Task> resetView, ScanPickController controller)
    {
        if (action.Kind != ScanPickActionKind.Run)
        {
            ReleaseForward();
        }

        switch (action.Kind)
        {
            case ScanPickActionKind.Run:
                if (action.TurnDx != 0)
                {
                    InputHub.Foreground.Mouse.MoveMouseBy(action.TurnDx, 0);
                }

                if (!_holdingForward)
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                    _holdingForward = true;
                }

                // 游戏响应键鼠有 30–60 毫秒延迟，等转向生效后再截图
                await runtime.Delay(100, ct);
                break;
            case ScanPickActionKind.Turn:
            case ScanPickActionKind.Search:
                InputHub.Foreground.Mouse.MoveMouseBy(action.TurnDx, 0);
                await runtime.Delay(150, ct);
                break;
            case ScanPickActionKind.Walk:
                if (action.TurnDx != 0)
                {
                    InputHub.Foreground.Mouse.MoveMouseBy(action.TurnDx, 0);
                    await runtime.Delay(60, ct);
                }

                try
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                    await runtime.Delay(action.WalkMs, ct);
                }
                finally
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                }

                // 游戏响应键鼠有 30–60 毫秒延迟，角色松键后也要减速
                await runtime.Delay(100, ct);
                break;
            case ScanPickActionKind.StepBack:
                try
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveBackward, KeyType.KeyDown);
                    await runtime.Delay(action.BackMs, ct);
                }
                finally
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveBackward, KeyType.KeyUp);
                }

                if (action.PitchDy != 0)
                {
                    InputHub.Foreground.Mouse.MoveMouseBy(0, (int)(action.PitchDy * _dpi));
                }

                await runtime.Delay(150, ct);
                break;
            case ScanPickActionKind.Jump:
                try
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                    await runtime.Delay(80, ct);
                    InputHub.Foreground.SimulateAction(GIActions.Jump);
                    await runtime.Delay(action.WalkMs, ct);
                }
                finally
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                }

                // 撞上高墙会触发攀爬：按落下键脱离，再等角色落地
                await runtime.Delay(100, ct);
                InputHub.Foreground.SimulateAction(GIActions.Drop);
                await runtime.Delay(300, ct);
                break;
            case ScanPickActionKind.Sidestep:
                var side = action.SideDir < 0 ? GIActions.MoveLeft : GIActions.MoveRight;
                try
                {
                    InputHub.Foreground.SimulateAction(side, KeyType.KeyDown);
                    await runtime.Delay(action.SideMs, ct);
                }
                finally
                {
                    InputHub.Foreground.SimulateAction(side, KeyType.KeyUp);
                }

                await runtime.Delay(100, ct);
                break;
            case ScanPickActionKind.Wait:
                await runtime.Delay(action.WaitMs, ct);
                break;
            case ScanPickActionKind.ResetView:
                await resetView();
                controller.OnViewReset();
                await runtime.Delay(300, ct);
                break;
        }
    }

    private static void LogOutcomes(ScanPickTracker tracker)
    {
        var outcomes = tracker.Finished.GroupBy(t => t.State).Select(g => $"{g.Key} {g.Count()}");
        var current = tracker.Current is { } t ? $"；未结束的目标 #{t.Id}（{t.State}）" : "";
        Logger.LogInformation("[PICKUP] 目标结论：{Outcomes}{Current}", string.Join("，", outcomes.DefaultIfEmpty("无")), current);
    }

    private static void LogExit(ScanPickResult result)
    {
        var text = result.Reason switch
        {
            ScanPickExitReason.Timeout => "到达时长，最后一次检测没有可追目标",
            ScanPickExitReason.Cleared => "完整转一圈没有可追目标，提前结束",
            ScanPickExitReason.TimeoutWithTargets =>
                $"到达时长，最后一次检测（{result.LastObservationAgeMs:F0} 毫秒前）仍有 {result.Targets} 个可追目标（连续确认 {result.Confirmed} 个）",
            ScanPickExitReason.Cancelled => "任务取消",
            _ => "异常中止",
        };
        Logger.LogInformation("[PICKUP] 结束扫描：{Reason}；用时 {Elapsed:F1} 秒，检测 {Frames} 次", text, result.Seconds, result.Frames);
    }

    /// <summary>
    /// Moves the character towards the specified item by controlling movement keys
    /// </summary>
    /// <param name="toPickItem">The item to move towards</param>
    /// <returns>本次按住的横向、纵向按键（"-" 表示都松开）</returns>
    private (string Horizontal, string Vertical) MoveTowardsItem(Rect toPickItem)
    {
        // 需要避免两个对向的键同时按下
        // 左右转向不再受物品底边 y 坐标限制：无论远近都按物品中心相对屏幕中心（960）的横向偏移转向，
        // 避免远处斜向掉落物只能直行靠近、无法拾取的问题
        string horizontal, vertical;
        var itemCenterX = toPickItem.X + toPickItem.Width / 2.0;
        if (itemCenterX < 880)
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveRight, KeyType.KeyUp);
            InputHub.Foreground.SimulateAction(GIActions.MoveLeft, KeyType.KeyDown);
            horizontal = "A";
        }
        else if (itemCenterX > 1040)
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveLeft, KeyType.KeyUp);
            InputHub.Foreground.SimulateAction(GIActions.MoveRight, KeyType.KeyDown);
            horizontal = "D";
        }
        else
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveLeft, KeyType.KeyUp);
            InputHub.Foreground.SimulateAction(GIActions.MoveRight, KeyType.KeyUp);
            horizontal = "-";
        }

        if (toPickItem.Bottom < 770)
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveBackward, KeyType.KeyUp);
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
            vertical = "W";
        }
        else if (toPickItem.Bottom > 900)
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            InputHub.Foreground.SimulateAction(GIActions.MoveBackward, KeyType.KeyDown);
            vertical = "S";
        }
        else
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            InputHub.Foreground.SimulateAction(GIActions.MoveBackward, KeyType.KeyUp);
            vertical = "-";
        }

        return (horizontal, vertical);
    }

    /// <summary>
    /// Detects pickable items in the current view
    /// </summary>
    /// <param name="withSignals">同时识别 F 提示和小地图视野朝向（新接近逻辑需要；开启诊断时也会计算）</param>
    /// <returns>全部检测框的过滤结论、按追踪优先级排序的可追目标，以及画面信号</returns>
    private ScanPickObservation DetectPickableItems(BgiYoloPredictor predictor, ScanPickTargetFilter filter,
        ScanPickDiagnostics? diag, string phase, bool withSignals)
    {
        var sw = Stopwatch.StartNew();
        using var ra = runtime.CaptureToRectArea();
        var captureMs = sw.Elapsed.TotalMilliseconds;
        var detections = predictor.DetectBoxes(ra);
        var detectMs = sw.Elapsed.TotalMilliseconds - captureMs;
        var frame = filter.Update(detections, ra.SrcMat.Width, ra.SrcMat.Height);
        bool? prompt = null;
        double? cameraDeg = null;
        var signalsMs = 0.0;
        if (withSignals || diag != null)
        {
            var signalsStart = sw.Elapsed.TotalMilliseconds;
            prompt = DetectPickPrompt(ra);
            cameraDeg = ComputeCameraOrientation(ra);
            signalsMs = sw.Elapsed.TotalMilliseconds - signalsStart;
        }

        var interactions = AutoPickTrigger.InteractionCount;
        diag?.Frame(phase, frame, ra, captureMs, detectMs, signalsMs, prompt, cameraDeg, interactions);
        return new ScanPickObservation(frame, ra.SrcMat.Width, ra.SrcMat.Height, prompt == true, cameraDeg, interactions);
    }

    private bool? DetectPickPrompt(ImageRegion ra)
    {
        try
        {
            var assets = AutoPickAssets.Get(ra, config.AutoPickConfig.PickKey);
            using var found = ra.Find(assets.PickRo);
            return !found.IsEmpty();
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "光柱扫描识别 F 提示失败");
            return null;
        }
    }

    /// <summary>
    /// 小地图视野朝向（度），用于目标的世界朝向和转角标定
    /// </summary>
    private static double? ComputeCameraOrientation(ImageRegion ra)
    {
        try
        {
            return Math.Round(CameraOrientation.Compute(ra.SrcMat), 1);
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "光柱扫描识别视野朝向失败");
            return null;
        }
    }

    private async Task WalkByDirection(CancellationToken ct, GIActions act, int ms = 1000)
    {
        InputHub.Foreground.SimulateAction(act, KeyType.KeyDown);
        await runtime.Delay(ms, ct);
        InputHub.Foreground.SimulateAction(act, KeyType.KeyUp);
    }

    // 回正 并下移视角
    private async Task ResetCamera(CancellationToken ct)
    {
        InputHub.Foreground.Mouse.MiddleButtonClick();
        await runtime.Delay(500, ct);
        InputHub.Foreground.Mouse.MoveMouseBy(0, (int)(500 * _dpi));
        await runtime.Delay(100, ct);
    }
}
