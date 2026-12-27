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
using BetterGenshinImpact.GameTask.Common.Situation;
using BetterGenshinImpact.GameTask.Model.Area;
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

    /// <summary>看过一圈（或完整转一圈）没有可追目标，提前结束（新接近逻辑）</summary>
    Cleared,

    Cancelled,

    Error,

    /// <summary>调用方的 <see cref="ScanPickTask.StopCheck"/> 叫停（例如拾取中又看到敌人），或者 4b 接手时叫打。只有新接近逻辑会检查</summary>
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
    /// 覆盖全局的新接近逻辑开关（配置组按任务指定时用），为 null 时读取 AutoFightConfig.PickupApproachV2Enabled（默认开启）
    /// </summary>
    public bool? ApproachV2Enabled { get; init; }

    /// <summary>
    /// 先看的世界方位（度，小地图视野朝向的坐标，先看前面的），通常是战斗最后几秒看到敌人的方向，即"怪大概死在哪"。
    /// 只有新接近逻辑使用：画面里没有目标时先转向这些方向，都看过了再按固定角度转圈；旧扫描控制不用。为 null 或空时照旧
    /// </summary>
    public IReadOnlyList<double>? HintWorldBearings { get; init; }

    /// <summary>
    /// 人物定位（小地图，地图名来自寻路路径点）。有它时新接近逻辑会建掉落物地图：开头站定看一圈、全记下来，再一件一件去捡；
    /// 为 null 时（不是从寻路进的战斗）照旧边转边找，不用地图
    /// </summary>
    public PickupLocator? Locator { get; init; }

    /// <summary>战斗中、走路线时记下的掉落物地图，拾取接着用；为 null 时从空地图开始（仍需 <see cref="Locator"/>）</summary>
    public DropMap? DropMap { get; init; }

    /// <summary>
    /// 路上顺手捡（寻路途中看到近处有掉落物）：只捡地图里记下的近处那一两件，不看一圈、不转圈、不加时，捡完马上交回寻路。
    /// 要有 <see cref="Locator"/> 和 <see cref="DropMap"/>
    /// </summary>
    public bool OnTheWay { get; init; }

    /// <summary>
    /// 每次检测后问一次调用方要不要停：返回原因就停下（结束原因为 <see cref="ScanPickExitReason.Interrupted"/>），返回 null 接着捡。
    /// 战后拾取用它在又看到敌人时停下、回去再打（见 AutoFight 的 PickupEnemyWatch）。只有新接近逻辑会检查，为 null 时照旧
    /// </summary>
    public Func<ScanPickObservation, string?>? StopCheck { get; init; }

    /// <summary>最近一次扫描中途停下的原因（又看到敌人、4b 叫打），没有中途停下时为 null</summary>
    public string? StopReason { get; private set; }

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
        StopReason = null;
        // 每次扫描借一份模型，结束或取消时归还，允许同一任务实例再次扫描。刚打完仗或正在走路线时已经加载好，马上就有
        using var vision = WorldVision.Open(config, includeOre);
        var sec = seconds ?? config.AutoFightConfig.PickDropsAfterFightSeconds;
        var filter = new ScanPickTargetFilter(includeOre,
            FilterEnabled ?? config.AutoFightConfig.PickupTargetFilterEnabled);
        Logger.LogInformation("[PICKUP_POLICY] 扫描类别：{Categories}，候选过滤：{Filter}", includeOre ? "drops,ore" : "drops",
            filter.Enabled ? "开启" : "关闭");
        using var diag = ScanPickDiagnostics.TryStart(ForceDiagnostics, includeOre, filter.Enabled, sec);
        if (OnTheWay)
        {
            diag?.Action("on_the_way");
        }

        Stopwatch timeoutStopwatch = Stopwatch.StartNew();
        TimeSpan finishTime = TimeSpan.FromSeconds(sec);
        var approachV2 = ApproachV2Enabled ?? config.AutoFightConfig.PickupApproachV2Enabled;
        Logger.LogInformation("[PICKUP_POLICY] 实际接近控制：{Mode}", approachV2 ? "目标跟踪与绕行" : "旧扫描控制");
        // 用合并模型时，新接近逻辑在整张画面没有目标时切块再看一遍（远处的光柱整图看太小）
        var zoomAvailable = vision.IsConfigured && approachV2;
        if (vision.IsConfigured)
        {
            Logger.LogInformation("[PICKUP_POLICY] 识别模型：{Path}{Zoom}", vision.ModelPath,
                zoomAvailable ? "，整张画面没有目标时切块再看一遍" : "");
        }

        var frames = 0;
        ScanPickFrame? lastFrame = null;
        TimeSpan? lastFrameAt = null;
        var exitReason = ScanPickExitReason.Error;

        ScanPickObservation Observe(string phase, bool zoomWhenEmpty = false)
        {
            // 新接近逻辑每次都要 F 提示和视野朝向；旧逻辑只在诊断时计算
            var obs = DetectPickableItems(vision, filter, diag, phase, approachV2, zoomAvailable && zoomWhenEmpty);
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
                        DropMap != null ? $"之前{map.Describe()}" : "之前没有记录（没开接敌监视），从空地图开始边捡边记");
                }

                try
                {
                    exitReason = await RunApproachV2(ct, finishTime, timeoutStopwatch, Observe, ResetView, filter, diag, map,
                        ra => DetectSurveyView(vision, filter.Enabled, diag, zoomAvailable, ra));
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
    /// 新接近逻辑（P2 事实判断 + P3 接近控制）：每步动作都有明确时长，松键并等画面响应后再观察。
    /// 有掉落物地图时先站定看一圈、全记下来，再一件一件去捡
    /// </summary>
    private async Task<ScanPickExitReason> RunApproachV2(CancellationToken ct, TimeSpan budget, Stopwatch clock,
        Func<string, bool, ScanPickObservation> observe, Func<Task> resetView, ScanPickTargetFilter filter, ScanPickDiagnostics? diag,
        DropMap? map, Func<ImageRegion, ScanPickObservation> detectSurveyView)
    {
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(budget, HintWorldBearings, map) { OnTheWay = OnTheWay };
        var lastMotion = ScanPickMotion.None;
        double? previousYaw = null;
        // 追踪目标对应地图里的哪一件（按目标编号）
        var targetSpots = new Dictionary<int, DropSpot>();
        // 看一圈以后直接从记下的里面挑，不先追画面里碰巧看到的：已经定好的下一步，没有时为 null（照常先观察）
        var planned = map != null && !OnTheWay ? new ScanPickAction(ScanPickActionKind.Survey, "站定看一圈") : null;
        _holdingForward = false;
        _settled = false;
        _foundByZoom = false;

        // 调用方叫停（例如又看到敌人）：松开按键，不再捡
        async Task<ScanPickExitReason> Interrupt(string reason)
        {
            StopReason = reason;
            Logger.LogInformation("[PICKUP] 停止拾取：{Reason}", reason);
            diag?.Action("interrupted", new { reason });
            LogOutcomes(tracker);

            // 拾取开头把镜头压成了俯视（ResetCamera），交回战斗前回正，不然下一轮在俯视镜头下打、远处的怪看不到
            InputHub.Foreground.Mouse.MiddleButtonClick();
            await runtime.Delay(300, ct);
            return ScanPickExitReason.Interrupted;
        }

        // 4b 要接手就照做（用户 2026-12-21："4b不应该说去捡，而是说往x方向转y度让前走，bgi会自动捡"）：
        // 它只管转向和走，例如爬上了柱子就松手、绕开，走到东西旁边自动拾取会按 F。交还以后重新挑目标接着捡。
        // 不停表：接手的时间也算在拾取时长里，4b 一直接手也不会没完没了
        async Task<(bool Led, ScanPickExitReason? Stop)> FollowSituation()
        {
            if (SituationWatcher.Active is not { } situation || situation.TakeOrder() is not { } order)
            {
                return (false, null);
            }

            // 接手时会先松开所有键，这里跟着记上
            ReleaseForward();
            var fightCalled = false;
            var outcome = await situation.TakeOverAsync(order, () =>
            {
                fightCalled = true;
                return Task.CompletedTask;
            }, ct);
            diag?.Action("led_by_4b", new { first = order.Answer, outcome });

            // 叫打：调用方回得去战斗时停下，和自己又看到敌人一样；回不去就接着捡
            if (fightCalled && StopCheck != null)
            {
                return (true, await Interrupt($"4b 叫打（{order.Answer}）"));
            }

            // 人和镜头都动过：手上的目标放下，镜头回到拾取的高度，从头看起
            tracker.LetGo();
            lastMotion = ScanPickMotion.None;
            previousYaw = null;
            _settled = false;
            _foundByZoom = false;
            await resetView();
            controller.OnViewReset();
            await runtime.Delay(300, ct);
            return (true, null);
        }

        try
        {
            // 回正动画可能还没结束（实机首帧与第二帧视角差 114°），多等一会再看；看一圈自己会等朝向停稳，不用在这里等
            if (planned == null)
            {
                await runtime.Delay(300, ct);
            }

            while (!ct.IsCancellationRequested)
            {
                // 每一步开头先看 4b 要不要接手，和走路循环一样
                var (led, stopped) = await FollowSituation();
                if (stopped is { } reason)
                {
                    return reason;
                }

                // 定好的转身是按原来站的地方算的，作废；开头的"站定看一圈"还要看
                if (led && planned is { Kind: not ScanPickActionKind.Survey })
                {
                    planned = null;
                }

                ScanPickAction action;
                if (planned != null)
                {
                    action = planned;
                    planned = null;
                    diag?.Decision(action, null, [], controller.Extended);
                }
                else
                {
                    // 手上没有目标、镜头没抬高时，整张画面没找到就切块再看一遍，之后才转镜头或结束；
                    // 手上的目标是切块看到的，走近之前整张画面一直看不到它，要接着切块看，不然马上又跟丢
                    var obs = observe("v2", controller.Pitch == 0 && (tracker.Current == null || _foundByZoom));
                    SelectItemAbove(diag);
                    if (OnTheWay)
                    {
                        obs = KeepNear(obs, controller.Pitch);
                    }

                    // 稳定帧：刚闭环转到位并核对过停稳，或者和上一次观察的视野朝向差不多。转动中小地图朝向跟不上，那一帧的方位不可信
                    var steady = _settled || (obs.CameraDeg is { } yawNow && previousYaw is { } yawBefore
                                                                       && Math.Abs(DropMap.Wrap180(yawNow - yawBefore)) <= SteadyYawDegrees);
                    _settled = false;
                    previousYaw = obs.CameraDeg;
                    var spots = map != null ? RecordFrame(map, obs, tracker, targetSpots, controller.Pitch, steady, diag) : null;
                    var facts = tracker.Update(obs, lastMotion);
                    LinkTargets(tracker, facts, spots, targetSpots);

                    if (StopCheck?.Invoke(obs) is { } stop)
                    {
                        return await Interrupt(stop);
                    }

                    action = controller.Decide(tracker, obs, clock.Elapsed);
                    diag?.Decision(action, tracker.Current, facts, controller.Extended);
                    foreach (var fact in facts.Where(f => f.State is not (PickupTargetState.Visible or PickupTargetState.Occluded)))
                    {
                        Logger.LogDebug("[PICKUP] 目标 #{Id}：{State}（{Evidence}）", fact.TargetId, fact.State, fact.Evidence);
                    }
                }

                if (action.Kind == ScanPickActionKind.Finish)
                {
                    LogOutcomes(tracker);
                    return action.Reason;
                }

                if (action.Kind == ScanPickActionKind.Survey)
                {
                    ReleaseForward();
                    var camera = new PickupSurveyCamera(runtime.CaptureToRectArea, ReadYaw, units => CameraTurn.MoveNow(units), runtime.Delay);
                    var survey = await new PickupSurvey(camera, detectSurveyView, ra => Locator?.Locate(ra), StopCheck).RunAsync(ct);
                    if (survey.Stop is { } alert)
                    {
                        return await Interrupt(alert);
                    }

                    RecordSurvey(map!, survey, diag);
                    controller.OnSurveyed(survey.Views.LastOrDefault()?.Position, tracker.Finished.Count);
                    filter.Reset();
                    lastMotion = ScanPickMotion.None;
                    if (survey.Views.LastOrDefault() is { } last)
                    {
                        // 马上定下一步：朝记下的第一件转过去，一件都没有就结束。手上没有目标，这一眼的画面不用再交给追踪器
                        previousYaw = last.CameraDeg;
                        planned = controller.Decide(tracker, last with { Frame = new ScanPickFrame([], []) }, clock.Elapsed);
                    }

                    continue;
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

    /// <summary>顺手捡只追近处的：远处的光柱不算目标，不然会丢下路线一直追过去</summary>
    /// <param name="obs">这一次观察</param>
    /// <param name="pitch">镜头抬高了多少</param>
    private static ScanPickObservation KeepNear(ScanPickObservation obs, int pitch) => obs with
    {
        Frame = obs.Frame with
        {
            Targets = obs.Frame.Targets
                .Where(c => DropMap.Sight(c.Detection.Rect, obs.Width, obs.Height, pitch).Distance <= ScanPickController.OnTheWayDistance)
                .ToList(),
        },
    };

    /// <summary>
    /// 记进地图的掉落物：类别是掉落物，并且不在画面顶上很远处（框底在 100 以上的光追踪器不追，也不记）
    /// </summary>
    /// <param name="obs">一次观察</param>
    private static List<Rect> DropBoxes(ScanPickObservation obs) => obs.Frame.Targets
        .Where(c => c.Detection.Name == "drops" && c.Detection.Rect.Bottom * 1080.0 / obs.Height >= 100)
        .Select(c => c.Detection.Rect)
        .ToList();

    /// <summary>
    /// 把这一帧记进掉落物地图：自动拾取按过 F 就划掉正在追的（没有在追的就划掉身边最近的）；稳定帧里的光柱一件一条记下来。
    /// 手上没有目标、镜头没抬高时才记"正对着却没看到"
    /// </summary>
    /// <returns>画面里的框各是地图里的哪一件；不是稳定帧、没有位置时为 null</returns>
    private static Dictionary<Rect, DropSpot>? RecordFrame(DropMap map, ScanPickObservation obs, ScanPickTracker tracker,
        Dictionary<int, DropSpot> targetSpots, int pitch, bool steady, ScanPickDiagnostics? diag)
    {
        if (obs.Position is not { } here || obs.CameraDeg is not { } yaw)
        {
            return null;
        }

        var time = DropMap.Clock;
        map.OnInteractions(here, obs.PickInteractions, time, tracker.Current is { } chased ? targetSpots.GetValueOrDefault(chased.Id) : null);
        Dictionary<Rect, DropSpot>? found = null;
        if (steady)
        {
            var boxes = DropBoxes(obs);
            var sights = boxes.Select(box => DropMap.Sight(box, obs.Width, obs.Height, pitch)).ToList();
            var spots = map.Observe(here, yaw, sights, time, rough: false, looking: tracker.Current == null && pitch == 0);
            found = [];
            for (var i = 0; i < boxes.Count; i++)
            {
                found[boxes[i]] = spots[i];
            }
        }

        diag?.Action("map", map.Snapshot(here, yaw, steady));
        return found;
    }

    /// <summary>
    /// 把追踪器的结论记到地图里对应的那一件：捡到的划掉，走不过去、拾取被跳过的以后不再去
    /// </summary>
    private static void LinkTargets(ScanPickTracker tracker, IReadOnlyList<ScanPickFact> facts, Dictionary<Rect, DropSpot>? spots,
        Dictionary<int, DropSpot> targetSpots)
    {
        if (tracker.Current is { State: PickupTargetState.Visible } current && spots != null && spots.TryGetValue(current.Box, out var chased))
        {
            targetSpots[current.Id] = chased;
        }

        foreach (var fact in facts)
        {
            if (!targetSpots.TryGetValue(fact.TargetId, out var spot) || spot.State != DropSpotState.Open)
            {
                continue;
            }

            if (fact.State == PickupTargetState.Acquired)
            {
                DropMap.MarkPicked(spot, DropMap.Clock);
            }
            else if (fact.State is PickupTargetState.Unreachable or PickupTargetState.Skipped)
            {
                spot.State = DropSpotState.Abandoned;
            }
        }
    }

    /// <summary>把看一圈的结果记进地图：每一眼看到的都记，正对着却没看到的也记一次</summary>
    private static void RecordSurvey(DropMap map, PickupSurveyResult survey, ScanPickDiagnostics? diag)
    {
        diag?.Action("survey", new
        {
            ok = survey.Ok, survey.Reliable, ms = survey.TotalMs, settleMs = survey.SettleMs,
            turned = survey.Turned is { } turned ? Math.Round(turned, 1) : (double?)null,
            views = survey.Views.Select(v => new { yaw = Math.Round(v.CameraDeg ?? 0, 1), drops = DropBoxes(v).Count }),
        });
        if (!survey.Ok)
        {
            Logger.LogInformation("[PICKUP] 看一圈：读不出视野朝向或人物位置，改用转圈搜索（用时 {Ms} 毫秒）", survey.TotalMs);
            return;
        }

        var time = DropMap.Clock;
        foreach (var view in survey.Views)
        {
            var sights = DropBoxes(view).Select(box => DropMap.Sight(box, view.Width, view.Height, 0)).ToList();
            map.Observe(view.Position!.Value, view.CameraDeg!.Value, sights, time, rough: !survey.Reliable, looking: true);
        }

        var last = survey.Views[^1];
        diag?.Action("map", map.Snapshot(last.Position!.Value, last.CameraDeg!.Value, true));
        Logger.LogInformation("[PICKUP] 看一圈：用时 {Ms} 毫秒，转了 {Turned:F0}°；{Summary}", survey.TotalMs, survey.Turned, map.Describe());
    }

    /// <summary>和上一次观察的视野朝向差在这以内（度）算稳定帧</summary>
    private const double SteadyYawDegrees = 3;

    /// <summary>闭环转向：差这么多度以内算到位</summary>
    private const double TurnToleranceDegrees = 6;

    /// <summary>闭环转向最多转几次（每次转完都等朝向停下再量，再补转）</summary>
    private const int MaxTurnMoves = 4;

    /// <summary>上一步闭环转到位并核对过停稳，下一次观察是稳定帧</summary>
    private bool _settled;

    /// <summary>最近看到的目标是切块才看到的（整张画面看不到），走近到整张画面也看得到为止</summary>
    private bool _foundByZoom;

    /// <summary>切块看到的框在遮罩窗口上的分组名</summary>
    private const string ZoomDrawingName = "PickupZoom";

    /// <summary>整张画面识别的框在遮罩窗口上的名字</summary>
    private const string VisionDrawingName = "WorldVision";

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
    /// 闭环转到 <paramref name="targetYaw"/>：用和战斗共用的 <see cref="CameraTurn"/>（差多少转多少、每次都等朝向停下再量，
    /// 转完按实际转角修正每度单位）。最后一次读数是停下来以后的，下一次观察记为稳定帧
    /// </summary>
    /// <param name="targetYaw">目标视野朝向（度）</param>
    /// <returns>读不出朝向为 false（调用方退回开环）；其余为 true，没转到位也照常观察</returns>
    private async Task<bool> TurnToAsync(double targetYaw, CancellationToken ct)
    {
        var result = await CameraTurn.TurnToAsync(runtime, targetYaw, ReadYaw, CameraTurn.MoveNow, ct, TurnToleranceDegrees, MaxTurnMoves);
        if (!result.YawKnown)
        {
            return false;
        }

        if (result.Settled)
        {
            _settled = true;
        }

        Logger.LogDebug("[PICKUP] 闭环转向 {Start:F0}°→{Target:F0}°：停在 {End:F0}°，转 {Moves} 次，每度 {Units:F1} 单位",
            result.StartYaw, targetYaw, result.EndYaw, result.Moves, CameraTurn.UnitsPerDegree);
        return true;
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
            ScanPickExitReason.Cleared => "没有剩下的可追目标，提前结束",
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
    private ScanPickObservation DetectPickableItems(WorldVision vision, ScanPickTargetFilter filter,
        ScanPickDiagnostics? diag, string phase, bool withSignals, bool zoomWhenEmpty)
    {
        var sw = Stopwatch.StartNew();
        using var ra = runtime.CaptureToRectArea();
        var captureMs = sw.Elapsed.TotalMilliseconds;
        var detections = vision.Detect(ra.CacheImage);
        // 怪物和玩家的框拾取不用，不画，免得盖住要捡的
        ra.DrawingBoard.Set(VisionDrawingName, detections.Where(box => !WorldVision.IsBody(box)).Select(box => ra.ToMaskWindowDrawingRect(box.Rect)).ToList());
        List<BgiYoloDetection> zoomed = [];
        if (filter.HasTarget(detections, ra.SrcMat.Width, ra.SrcMat.Height))
        {
            _foundByZoom = false;
        }
        else if (zoomWhenEmpty)
        {
            // 只要掉落物：切块多认出来的血条不能拿去叫停拾取（StopCheck）
            zoomed = PickupZoom.Detect(vision, ra.CacheImage).Where(box => AcceptsCategory(box.Name, includeOre)).ToList();
            detections.AddRange(zoomed);
            _foundByZoom |= filter.HasTarget(zoomed, ra.SrcMat.Width, ra.SrcMat.Height);
        }

        // 切块看到的也画在遮罩窗口上；没有时清掉上一帧的
        ra.DrawingBoard.Set(ZoomDrawingName, zoomed.Select(box => ra.ToMaskWindowDrawingRect(box.Rect)).ToList());
        var detectMs = sw.Elapsed.TotalMilliseconds - captureMs;
        var frame = filter.Update(detections, ra.SrcMat.Width, ra.SrcMat.Height);
        _prompt = null;
        double? cameraDeg = null;
        MapPoint? position = null;
        var signalsMs = 0.0;
        if (withSignals || diag != null)
        {
            var signalsStart = sw.Elapsed.TotalMilliseconds;
            _prompt = DetectPickPrompt(ra);
            cameraDeg = ComputeCameraOrientation(ra);
            // 掉落物地图要人物位置：和寻路同一套小地图局部匹配（只有新接近逻辑、有地图名时）
            position = withSignals ? Locator?.Locate(ra) : null;
            signalsMs = sw.Elapsed.TotalMilliseconds - signalsStart;
        }

        var interactions = AutoPickTrigger.InteractionCount;
        diag?.Frame(phase, frame, ra, captureMs, detectMs, signalsMs, _prompt, cameraDeg, interactions, zoomed.Count);
        // 烹饪、观察、拆除这类提示和掉落物无关，当作没有提示，接着走过去捡
        var pickable = _prompt is PickPromptKind.Item or PickPromptKind.ItemAbove;
        return new ScanPickObservation(frame, ra.SrcMat.Width, ra.SrcMat.Height, pickable, cameraDeg, interactions, position);
    }

    /// <summary>最近一次观察时 F 提示指的是什么；没看或没认出来为 null</summary>
    private PickPromptKind? _prompt;

    /// <summary>自动拾取刚按过键（毫秒）就先不滚：列表马上会变</summary>
    private const int ScrollAfterPickMs = 500;

    /// <summary>
    /// F 停在烹饪、激活机关这类动作上、上面几行有能捡的东西时，把选中行往上滚一格，自动拾取才会去按。
    /// 列表有两行以上时滚轮只换选中行，不会缩放镜头
    /// </summary>
    private void SelectItemAbove(ScanPickDiagnostics? diag)
    {
        if (_prompt != PickPromptKind.ItemAbove || AutoPickTrigger.MillisecondsSinceLastInteraction < ScrollAfterPickMs)
        {
            return;
        }

        InputHub.Foreground.Mouse.VerticalScroll(1);
        diag?.Action("scroll_to_item");
    }

    /// <summary>看 F 提示指的是什么，识别出错时为 null</summary>
    private PickPromptKind? DetectPickPrompt(ImageRegion ra)
    {
        try
        {
            return PickPromptReader.Read(ra, AutoPickAssets.Get(ra, config.AutoPickConfig.PickKey).PickRo);
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "光柱扫描识别 F 提示失败");
            return null;
        }
    }

    /// <summary>
    /// 认看一圈时的一张截图（后台线程）。整张看完总是再切块看一遍：这一眼要记全，近处有一件时远处的也别漏。
    /// 不在遮罩窗口上画框（镜头已经转走了），不读 F 提示；朝向和位置由 <see cref="PickupSurvey"/> 统一填
    /// </summary>
    private ScanPickObservation DetectSurveyView(WorldVision vision, bool filterEnabled, ScanPickDiagnostics? diag, bool zoomAvailable,
        ImageRegion ra)
    {
        var sw = Stopwatch.StartNew();
        var detections = vision.Detect(ra.CacheImage);
        var before = detections.Count;
        if (zoomAvailable)
        {
            // 切块只补掉落物：多认出来的血条不能拿去叫停拾取（StopCheck）
            var zoomed = PickupZoom.Detect(vision, ra.CacheImage).Where(box => AcceptsCategory(box.Name, includeOre));
            detections = PickupZoom.Merge(detections.Concat(zoomed));
        }

        // 每个方向单独过滤，和上一眼的位置不可比
        var frame = new ScanPickTargetFilter(includeOre, filterEnabled).Update(detections, ra.SrcMat.Width, ra.SrcMat.Height);
        var interactions = AutoPickTrigger.InteractionCount;
        diag?.Frame("survey", frame, ra, 0, sw.Elapsed.TotalMilliseconds, 0, null, null, interactions, detections.Count - before, keepImage: true);
        return new ScanPickObservation(frame, ra.SrcMat.Width, ra.SrcMat.Height, false, null, interactions);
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
