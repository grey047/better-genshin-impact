using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using System;
using System.Collections.Generic;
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

    /// <summary>调用方的 <see cref="ScanPickTask.StopCheck"/> 叫停（例如拾取中又看到敌人），只有新接近逻辑会检查</summary>
    Interrupted,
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
    /// 先看的世界方位（度，小地图视野朝向的坐标，先看前面的），通常是战斗最后几秒看到敌人的方向，即"怪大概死在哪"。
    /// 只有新接近逻辑使用：画面里没有目标时先转向这些方向，都看过了再按固定角度转圈；旧扫描控制不用。为 null 或空时照旧
    /// </summary>
    public IReadOnlyList<double>? HintWorldBearings { get; init; }

    /// <summary>
    /// 人物定位（小地图，地图名来自寻路路径点）。有它时新接近逻辑会建掉落物地图：看到的光柱记成连线，捡了一件不忘另一件，
    /// 手上没有目标时先转向地图里没捡的；为 null 时（不是从寻路进的战斗）照旧不用地图
    /// </summary>
    public PickupLocator? Locator { get; init; }

    /// <summary>战斗中接敌监视记下的掉落物地图，拾取接着用；为 null 时从空地图开始（仍需 <see cref="Locator"/>）</summary>
    public DropMap? DropMap { get; init; }

    /// <summary>
    /// 每次检测后问一次调用方要不要停：返回原因就停下（结束原因为 <see cref="ScanPickExitReason.Interrupted"/>），返回 null 接着捡。
    /// 战后拾取用它在又看到敌人时停下、回去再打（见 AutoFight 的 PickupEnemyWatch）。只有新接近逻辑会检查，为 null 时照旧
    /// </summary>
    public Func<ScanPickObservation, string?>? StopCheck { get; init; }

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

            // 每次扫描新建的模型第一次推理约 0.2 秒（实测 224 毫秒，之后 20 毫秒）：和回正镜头的等待并行做掉，第一帧不再慢一拍。
            // 用和扫描相同的检测后端，但不经过 DetectBoxes，不在遮罩窗口上画框
            var warmup = Task.Run(() =>
            {
                using var ra = runtime.CaptureToRectArea();
                predictor.Detect(ra.CacheImage);
            }, ct);
            await ResetView();
            try
            {
                await warmup;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Logger.LogDebug(e, "光柱扫描预热模型失败，不影响扫描");
            }

            if (approachV2)
            {
                Logger.LogInformation("[PICKUP_POLICY] 接近方式：新逻辑（对准正中按住 W 跑过去、被人物挡住继续跑、F 提示停步、局部找回）");
                if (HintWorldBearings is { Count: > 0 } hints)
                {
                    Logger.LogInformation("[PICKUP_POLICY] 没有目标时先看怪最后出现的方向：{Hints}",
                        string.Join("、", hints.Select(h => $"{h:F0}°")));
                }

                // 掉落物地图：战斗中记下的接着用；没有地图名（不是从寻路进的战斗）时不用
                var map = Locator != null ? DropMap ?? new DropMap() : null;
                if (map != null)
                {
                    Logger.LogInformation("[PICKUP_POLICY] 掉落物地图（{Map}）：{Summary}", Locator!.MapName,
                        DropMap != null ? $"战斗中{map.Describe()}" : "战斗中没有记录（没开接敌监视），从空地图开始边捡边记");
                }

                try
                {
                    exitReason = await RunApproachV2(ct, finishTime, timeoutStopwatch, Observe, ResetView, filter, diag, map);
                }
                finally
                {
                    if (map != null)
                    {
                        Logger.LogInformation("[PICKUP] 掉落物地图：{Summary}", map.Describe());
                    }
                }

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
        Func<string, ScanPickObservation> observe, Func<Task> resetView, ScanPickTargetFilter filter, ScanPickDiagnostics? diag,
        DropMap? map)
    {
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(budget, HintWorldBearings, map);
        var lastMotion = ScanPickMotion.None;
        double? previousYaw = null;
        _holdingForward = false;
        _settled = false;
        try
        {
            // 回正动画可能还没结束（实机首帧与第二帧视角差 114°），多等一会再看
            await runtime.Delay(300, ct);
            while (!ct.IsCancellationRequested)
            {
                var obs = observe("v2");
                var facts = tracker.Update(obs, lastMotion);

                // 调用方叫停（例如又看到敌人）：松开按键，不再捡
                if (StopCheck?.Invoke(obs) is { } stop)
                {
                    Logger.LogInformation("[PICKUP] 停止拾取：{Reason}", stop);
                    diag?.Action("interrupted", new { reason = stop });
                    LogOutcomes(tracker);

                    // 拾取开头把镜头压成了俯视（ResetCamera），交回战斗前回正，不然下一轮在俯视镜头下打、远处的怪看不到
                    InputHub.Foreground.Mouse.MiddleButtonClick();
                    await runtime.Delay(300, ct);
                    return ScanPickExitReason.Interrupted;
                }

                // 稳定帧：刚闭环转到位并核对过停稳，或者和上一次观察的视野朝向差不多。转动中小地图朝向跟不上，那一帧的线不可信
                var steady = _settled || (obs.CameraDeg is { } yawNow && previousYaw is { } yawBefore
                                                                   && Math.Abs(DropMap.Wrap180(yawNow - yawBefore)) <= SteadyYawDegrees);
                _settled = false;
                previousYaw = obs.CameraDeg;
                if (map != null)
                {
                    UpdateMap(map, obs, tracker, facts, controller.Pitch, steady, diag);
                }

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
                if (action.TurnDx != 0 || action.PitchDy != 0 || action.Kind is ScanPickActionKind.Search or ScanPickActionKind.TurnTo or ScanPickActionKind.StepBack
                        or ScanPickActionKind.Run or ScanPickActionKind.Jump or ScanPickActionKind.Sidestep)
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
    /// 把这一帧记进掉落物地图：自动拾取按过 F 就划掉人物附近那一组；追踪器放弃的目标（走不过去、拾取被跳过）那一组不再去；
    /// 稳定帧里的光柱记成连线。手上没有目标、镜头没抬高时才记"正对着却没看到"
    /// </summary>
    private static void UpdateMap(DropMap map, ScanPickObservation obs, ScanPickTracker tracker, IReadOnlyList<ScanPickFact> facts,
        int pitch, bool steady, ScanPickDiagnostics? diag)
    {
        if (obs.Position is not { } here || obs.CameraDeg is not { } yaw)
        {
            return;
        }

        var time = DropMap.Clock;
        map.OnInteractions(here, obs.PickInteractions, time);
        foreach (var fact in facts.Where(f => f.State is PickupTargetState.Unreachable or PickupTargetState.Skipped))
        {
            if (tracker.Finished.LastOrDefault(t => t.Id == fact.TargetId) is { Category: "drops" } given)
            {
                map.Abandon(here, yaw, DropMap.Sight(given.Box, obs.Width, obs.Height, pitch));
            }
        }

        if (steady)
        {
            // 只记掉落物；画面顶上很远的光（框底在 100 以上）追踪器不追，这里也不记
            var sy = obs.Height / 1080.0;
            var sights = obs.Frame.Targets
                .Where(c => c.Detection.Name == "drops" && c.Detection.Rect.Bottom / sy >= 100)
                .Select(c => DropMap.Sight(c.Detection.Rect, obs.Width, obs.Height, pitch))
                .ToList();
            map.Observe(here, yaw, sights, time, DropMap.PickupDistanceWeight, looking: tracker.Current == null && pitch == 0);
        }

        diag?.Action("map", map.Snapshot(here, yaw, steady));
    }

    /// <summary>和上一次观察的视野朝向差在这以内（度）算稳定帧</summary>
    private const double SteadyYawDegrees = 3;

    /// <summary>闭环转向：差这么多度以内算到位</summary>
    private const double TurnToleranceDegrees = 6;

    /// <summary>等朝向停下：相邻两次读数差在这以内（度）算停了</summary>
    private const double TurnSettleDegrees = 1.5;

    /// <summary>闭环转向最多转几次（每次转完都等朝向停下再量，再补转）</summary>
    private const int MaxTurnMoves = 4;

    /// <summary>转完一次先等多久再开始读朝向（毫秒）：游戏响应 30～60 毫秒，截图和小地图朝向还要再慢一点</summary>
    private const int TurnFirstReadDelayMs = 80;

    /// <summary>等朝向停下时每次读数的间隔（毫秒，另加一次截图约 35 毫秒）</summary>
    private const int TurnPollDelayMs = 40;

    /// <summary>转完以后读数一直没变，等这么久（毫秒）也当作停了：输入可能被吞了，按没转处理、下一次补转</summary>
    private const int TurnNoChangeMs = 300;

    /// <summary>等朝向停下最多等多久（毫秒）</summary>
    private const int TurnMaxWaitMs = 600;

    /// <summary>闭环转向单次最多转多少（鼠标单位，约 150°）</summary>
    private const int MaxTurnStepUnits = 3000;

    /// <summary>
    /// 每度要多少鼠标单位：初值按 2026-11-29 实测（-619 单位转 30.5°、487 单位转 23.5°，约 20），每次闭环转完按实际转角修正，
    /// 进程内的扫描共用。原来按 11-01 的标定 15.4，大角度总是转不够；第一版闭环每步只等 70 毫秒就读，画面没跟上就接着加，来回振荡
    /// </summary>
    private static double _unitsPerDegree = 20;

    /// <summary>上一步闭环转到位并核对过停稳，下一次观察是稳定帧</summary>
    private bool _settled;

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

                // 目标快走到人物头顶时边走边抬高镜头（鼠标往下）
                if (action.PitchDy != 0)
                {
                    InputHub.Foreground.Mouse.MoveMouseBy(0, (int)(action.PitchDy * _dpi));
                }

                if (!_holdingForward)
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                    _holdingForward = true;
                }

                // 游戏响应键鼠有 30–60 毫秒延迟，等转向生效后再截图
                await runtime.Delay(100, ct);
                break;
            case ScanPickActionKind.TurnTo:
            case ScanPickActionKind.Search when action.TargetYaw != null:
                // 闭环转到位；读不出视野朝向时退回按估计量开环转一次
                if (!await TurnToAsync(action.TargetYaw!.Value, ct))
                {
                    InputHub.Foreground.Mouse.MoveMouseBy(action.TurnDx, 0);
                    await runtime.Delay(150, ct);
                }

                break;
            case ScanPickActionKind.Turn:
            case ScanPickActionKind.Search:
                // 转向近处目标时可能同时抬高镜头（PitchDy，鼠标往下）
                InputHub.Foreground.Mouse.MoveMouseBy(action.TurnDx, (int)(action.PitchDy * _dpi));
                await runtime.Delay(150, ct);
                break;
            case ScanPickActionKind.Walk:
                if (action.TurnDx != 0 || action.PitchDy != 0)
                {
                    InputHub.Foreground.Mouse.MoveMouseBy(action.TurnDx, (int)(action.PitchDy * _dpi));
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
            case ScanPickActionKind.Raise:
                // 原地抬高（或放回）镜头，不移动；等画面跟上再看
                InputHub.Foreground.Mouse.MoveMouseBy(0, (int)(action.PitchDy * _dpi));
                await runtime.Delay(150, ct);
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

    /// <summary>
    /// 闭环转到 <paramref name="targetYaw"/>：读小地图视野朝向，差多少转多少；每转一次都等朝向停下来再量，没到位再补转。
    /// 每次转完按实际转角修正"每度多少单位"。最后一次读数是停下来以后的，下一次观察记为稳定帧
    /// </summary>
    /// <param name="targetYaw">目标视野朝向（度）</param>
    /// <returns>读不出朝向为 false（调用方退回开环）；其余为 true，没转到位也照常观察</returns>
    private async Task<bool> TurnToAsync(double targetYaw, CancellationToken ct)
    {
        if (ReadYaw() is not { } yaw)
        {
            return false;
        }

        var start = yaw;
        var moves = 0;
        while (Math.Abs(DropMap.Wrap180(targetYaw - yaw)) > TurnToleranceDegrees && moves < MaxTurnMoves)
        {
            // 视野朝向变大对应鼠标往右（和 TurnDx 同号）
            var error = DropMap.Wrap180(targetYaw - yaw);
            var units = (int)Math.Clamp(Math.Round(error * _unitsPerDegree), -MaxTurnStepUnits, MaxTurnStepUnits);
            InputHub.Foreground.Mouse.MoveMouseBy(units, 0);
            moves++;
            if (await WaitYawSettledAsync(yaw, ct) is not { } after)
            {
                // 转过了但读不出朝向：照常观察
                return true;
            }

            // 转得够多、方向对时修正比例（和旧值各占一半，限制在 10～40）
            var turned = DropMap.Wrap180(after - yaw);
            if (Math.Abs(turned) >= 10 && Math.Sign(turned) == Math.Sign(units))
            {
                _unitsPerDegree = Math.Clamp((_unitsPerDegree + units / turned) / 2, 10, 40);
            }

            yaw = after;
            _settled = true;
        }

        Logger.LogDebug("[PICKUP] 闭环转向 {Start:F0}°→{Target:F0}°：停在 {End:F0}°，转 {Moves} 次，每度 {Units:F1} 单位",
            start, targetYaw, yaw, moves, _unitsPerDegree);
        return true;
    }

    /// <summary>
    /// 转动以后等视野朝向停下来：先等游戏和截图跟上，再连续读，相邻两次差不多并且已经转动过（或者等了够久一直没变）就算停了
    /// </summary>
    /// <param name="before">转动前的朝向（度）</param>
    /// <returns>停下来以后的朝向；一直读不出时为 null</returns>
    private async Task<double?> WaitYawSettledAsync(double before, CancellationToken ct)
    {
        await runtime.Delay(TurnFirstReadDelayMs, ct);
        var clock = Stopwatch.StartNew();
        double? previous = null;
        while (true)
        {
            var now = ReadYaw();
            if (now is { } y)
            {
                var still = previous is { } p && Math.Abs(DropMap.Wrap180(y - p)) <= TurnSettleDegrees;
                var changed = Math.Abs(DropMap.Wrap180(y - before)) > TurnSettleDegrees;
                if (still && (changed || clock.ElapsedMilliseconds >= TurnNoChangeMs))
                {
                    return y;
                }

                previous = y;
            }

            if (clock.ElapsedMilliseconds >= TurnMaxWaitMs)
            {
                return now ?? previous;
            }

            await runtime.Delay(TurnPollDelayMs, ct);
        }
    }

    /// <summary>截一帧读小地图视野朝向（度），读不出为 null</summary>
    private double? ReadYaw()
    {
        using var ra = runtime.CaptureToRectArea();
        return ComputeCameraOrientation(ra);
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
            ScanPickExitReason.Interrupted => "调用方叫停",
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
        MapPoint? position = null;
        var signalsMs = 0.0;
        if (withSignals || diag != null)
        {
            var signalsStart = sw.Elapsed.TotalMilliseconds;
            prompt = DetectPickPrompt(ra);
            cameraDeg = ComputeCameraOrientation(ra);
            // 掉落物地图要人物位置：和寻路同一套小地图局部匹配（只有新接近逻辑、有地图名时）
            position = withSignals ? Locator?.Locate(ra) : null;
            signalsMs = sw.Elapsed.TotalMilliseconds - signalsStart;
        }

        var interactions = AutoPickTrigger.InteractionCount;
        diag?.Frame(phase, frame, ra, captureMs, detectMs, signalsMs, prompt, cameraDeg, interactions);
        return new ScanPickObservation(frame, ra.SrcMat.Width, ra.SrcMat.Height, prompt == true, cameraDeg, interactions, position);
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
