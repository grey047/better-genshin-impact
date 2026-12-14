using System;
using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.Common.Job;

public enum ScanPickActionKind
{
    /// <summary>只转镜头（开环，按目标在画面上的偏移估计转多少）</summary>
    Turn,

    /// <summary>
    /// 闭环转到 <see cref="ScanPickAction.TargetYaw"/>：转一步、读一次小地图视野朝向，没到位就补转，到位并停稳后才再观察。
    /// 大角度转身开环常常转不到位（2026-11-29 实测：想转 152° 实际 124°，168° 实际 106°）
    /// </summary>
    TurnTo,

    /// <summary>（可先小幅转镜头）按住 W 一段时间后松开</summary>
    Walk,

    /// <summary>远处目标：（可先小幅转镜头）保持按住 W，下一次观察期间继续跑；其他动作执行前先松开</summary>
    Run,

    /// <summary>原地等待，不按任何移动键</summary>
    Wait,

    /// <summary>按 S 后退一小步，并压低视角</summary>
    StepBack,

    /// <summary>
    /// 原地调整镜头高度（PitchDy 为正时鼠标往下拉、镜头升到人物上方往下看，为负时放回）；不移动。
    /// 用户的做法（2026-11-29 录像：第一次按 F 前鼠标往下拉了约 2400 计数，画面变成俯视）
    /// </summary>
    Raise,

    /// <summary>卡住后绕行：按住 W 跳一下（矮障碍直接跳过，高的会触发攀爬，跳完按落下键脱离）</summary>
    Jump,

    /// <summary>卡住后绕行：横移一段时间（SideDir 为 -1 向左、1 向右）</summary>
    Sidestep,

    /// <summary>全局搜索：固定角度转镜头；有 <see cref="ScanPickAction.TargetYaw"/> 时闭环转到位</summary>
    Search,

    /// <summary>站定快速看一圈，把看到的都记进掉落物地图（<see cref="PickupSurvey"/>）；看完调用 <see cref="ScanPickController.OnSurveyed"/></summary>
    Survey,

    /// <summary>中键回正并下移视角</summary>
    ResetView,

    Finish,
}

/// <summary>
/// 一步动作。所有按键都有明确时长，执行完松开后才再次观察
/// </summary>
public sealed record ScanPickAction(ScanPickActionKind Kind, string Why)
{
    public int TurnDx { get; init; }
    public int WalkMs { get; init; }
    public int BackMs { get; init; }
    public int WaitMs { get; init; }
    public int PitchDy { get; init; }
    public int SideMs { get; init; }
    public int SideDir { get; init; }

    /// <summary>闭环转向的目标视野朝向（度）；为 null 时按 TurnDx 开环转。TurnDx 此时只是估计量，供追踪器预测画面位移</summary>
    public double? TargetYaw { get; init; }

    public ScanPickExitReason Reason { get; init; }

    public ScanPickMotion Motion => new(TurnDx, Kind == ScanPickActionKind.Sidestep ? SideMs : WalkMs, PitchDy,
        Kind is ScanPickActionKind.Jump or ScanPickActionKind.Sidestep);
}

/// <summary>
/// 战后拾取的接近控制（P3），根据 ScanPickTracker 的事实决定下一步。做法照用户（2026-11-29）：
/// - 对准画面正中，按住 W 边跑边用鼠标微调（跨越观察）；只有贴到脚边的目标才走一小步、松键后再看。不用 A/D 侧移、不为了看清而偏开路线；
///   转向量按目标的"鼠标单位/像素"估计（镜头绕角色转，近处物体移动少）；
/// - 目标快走到人物身后时把镜头一点点抬高（往下看），让它露在人物头顶上方；
/// - 还是被人物挡住时不停、不转，接着往前走，直到 F 提示出来（自动拾取会按），或者目标重新露出来再对准；
///   原来近处目标故意偏开中心约 150 像素，看起来是"快到的时候拐一下"，偏开后照样常被挡住跟丢（2026-11-29 第三轮锄地实测）；
/// - 目标在拾取距离内且有 F 提示时停步，等自动拾取；
/// - 往前走却不变近（被障碍挡住）时按住 W 跳一下，还不行就放弃这件（不再左右横移）；
/// - 短暂丢失先原地等，再朝最后看到的一侧小转；脚边消失时后退一小步并抬高镜头，贴在画面底边（在人物身后脚下）时后退一点；
/// - 远处目标跑几步还不变近就放弃，不跳不横移；被人物挡着闷头走时，画面里另有近处的掉落物就先去捡那个；
/// - 有掉落物地图时（寻路进的战斗）：开头先站定看一圈、全记下来，再一件一件去捡（最近、转身最少的先）；记下的都去过了、
///   期间捡过东西或者走开过，再看一圈有没有漏的，看完没有新的就结束，头一圈什么都没有就直接结束；
/// - 没有地图，或者看一圈时读不出朝向、位置：先看调用方给的"怪最后出现的方向"（还没追过任何目标时才用），再每步 50° 转圈，
///   完整转一圈没有任何目标就结束；大角度转身、转圈都闭环转到位（读小地图视野朝向核对），画面稳了才认；
/// - 时间到了只是不再开始新的搜索：手上还有目标、画面里还看得到掉落物就接着捡，
///   最多再给 <see cref="MaxOvertime"/>（原来时间一到就走，人已经走到物品边上了也会掉头离开）；
/// - 路上顺手捡（<see cref="OnTheWay"/>）：只捡记下的、近处的那一两件，不看一圈、不转圈、不加时。
/// 纯逻辑，参数为 1080p 下的初始值，需结合诊断记录在实机上校准。
/// </summary>
/// <param name="budget">扫描时长</param>
/// <param name="hintBearings">没有目标时先看的世界方位（度，小地图视野朝向的坐标，先看前面的），为 null 时直接转圈</param>
/// <param name="map">掉落物地图（战斗中记下的、拾取中边捡边记的），没有地图名时为 null，照旧不用地图</param>
public sealed class ScanPickController(TimeSpan budget, IReadOnlyList<double>? hintBearings = null, DropMap? map = null)
{
    /// <summary>离上一次看一圈的地方走开这么多米，视角才算换过，值得再看一圈</summary>
    private const double ResurveyDistance = 3;

    /// <summary>路上顺手捡时只管这么近的（米）：触发时在 10 米以内，加一点远近估计的误差</summary>
    public const double OnTheWayDistance = 12;

    /// <summary>镜头已经大致朝着提示方向（差值不超过此角度，度）时不用再转，这个方向就在画面里</summary>
    private const double HintFacingDegrees = 25;

    /// <summary>还没看过的提示方向（先看前面的）</summary>
    private readonly List<double> _hints = new(hintBearings ?? []);

    // 实际转向量 = 目标的"鼠标单位/像素"估计 × 该系数，略小于 1，宁可少转一点再看
    private const double TurnGain = 0.9;
    private const int MaxTurn = 700;
    private const int CenterTolerance = 70;
    private const int TurnOnlyThreshold = 400;

    // 框底低于该值时边跑边对准；Run 记作约一次观察周期的前进，供追踪器判断进展和放宽关联门限。
    // 更低（贴到脚边）的目标才停走交替，防止一步跨过去
    private const double RunUntilBottom = 600;
    private const int RunStepMs = 400;
    private const int SearchTurn = 400;

    /// <summary>读得出视野朝向时，转圈每步转多少度（闭环转到位）。画面左右约 80°，相邻两步重叠约 30°</summary>
    private const double SearchStepDegrees = 50;
    private const int LocalSearchTurn = 150;

    /// <summary>回正以后最多再把镜头抬高多少（鼠标纵向位移，往下为正）；回正本身已经往下 500</summary>
    private const int MaxPitch = 600;

    /// <summary>接近途中目标快到人物身后时每步抬高多少</summary>
    private const int ApproachRaiseStep = 60;

    /// <summary>目标在正中左右这么多像素以内、框底到这个值以下就开始抬高镜头（1080p）：再往下就钻进人物头顶</summary>
    private const double RaiseHalfWidth = 220;

    private const double RaiseFromBottom = 330;

    /// <summary>脚边消失、贴着画面底边时每次原地抬高多少</summary>
    private const int LookRaiseStep = 150;

    /// <summary>
    /// 转身对准框底在这以下（1080p）的近处目标时，同时抬高镜头：转过来它正好在人物身后，会被挡住
    /// （2026-11-29 第四轮 16:16 那次：左边框底 502 的一件转过来就看不见了，闷头走了 1.8 秒没捡到）
    /// </summary>
    private const double TurnRaiseFromBottom = 400;

    private const int TurnRaiseStep = 120;

    /// <summary>时间到了以后，手上还有目标或画面里还有掉落物时最多再捡多久</summary>
    public static readonly TimeSpan MaxOvertime = TimeSpan.FromSeconds(30);

    private double _sweptWithoutTargets;
    private int _pitch;

    /// <summary>看一圈的结果：null 还没看过，false 看不成（读不出朝向或位置，改用转圈），true 看过</summary>
    private bool? _surveyed;

    /// <summary>上一次看一圈时人在哪、已经追过几个目标：之后走开过或者追过东西，才值得再看</summary>
    private MapPoint _surveyedFrom;

    private int _finishedAtSurvey;

    /// <summary>路上顺手捡：只捡记下的、近处的，捡完就走</summary>
    public bool OnTheWay { get; init; }

    public TimeSpan Budget { get; } = budget;

    public bool Extended { get; private set; }

    /// <summary>回正以后又把镜头抬高了多少（鼠标纵向单位，往下为正）</summary>
    public int Pitch => _pitch;

    public ScanPickAction Decide(ScanPickTracker tracker, ScanPickObservation obs, TimeSpan elapsed)
    {
        var current = tracker.Current;
        if (obs.Frame.Targets.Count > 0 || current != null)
        {
            _sweptWithoutTargets = 0;
        }

        // 时间到：知道地上还有东西（手上有目标、画面里有掉落物、地图里还有没捡的）就接着捡，只是不再开始新的搜索；超过加时上限才强制结束
        if (elapsed >= Budget)
        {
            var knownItems = current != null || obs.Frame.Targets.Count > 0 || NextSpot(obs) != null;
            if (knownItems && !OnTheWay && elapsed < Budget + MaxOvertime)
            {
                Extended = true;
            }
            else
            {
                return new ScanPickAction(ScanPickActionKind.Finish, knownItems ? "加时也用完了" : "到达时长")
                {
                    Reason = knownItems ? ScanPickExitReason.TimeoutWithTargets : ScanPickExitReason.Timeout,
                };
            }
        }

        var sx = obs.Width / 1920.0;
        var sy = obs.Height / 1080.0;
        switch (current?.State)
        {
            case PickupTargetState.Visible:
            {
                var box = current.Box;
                var ex = (box.X + box.Width / 2.0 - obs.Width / 2.0) / sx;
                var bottom = box.Bottom / sy;
                if (current.PromptSeen)
                {
                    return new ScanPickAction(ScanPickActionKind.Wait, "拾取距离内有 F 提示，停步等自动拾取") { WaitMs = 250 };
                }

                // 贴着画面底边：物品在人物身后脚下（回正后镜头在人物身后上方，画面底边就是人物背后的地面），后退一点。
                // 只抬镜头没用：第四轮第 16 次扫描抬了 4 次，物品只往上挪了十几像素，两件都判丢了
                if (bottom >= 980)
                {
                    return new ScanPickAction(ScanPickActionKind.StepBack, "目标在身后脚下，后退一点") { BackMs = 150 };
                }

                // 往前走却不变近：被障碍挡住（实机被锅卡住）。跳一下（矮障碍、台阶），还不行由追踪器判为走不过去、放弃这件。
                // 原来跳完还要左移、右移，看起来就是"瞎拐弯"，用户不要侧走（2026-11-29 第四轮 16:16 那次）。
                // 远处的目标不跳：跑几步还不变近由追踪器直接放弃（山头上的光、对岸的东西）
                if (current.StepsWithoutProgress >= ScanPickTracker.StuckSteps && current.DetourAttempts < ScanPickTracker.MaxDetours
                    && bottom >= ScanPickTracker.FarGiveUpBottom)
                {
                    return new ScanPickAction(ScanPickActionKind.Jump, "卡住了，按住 W 跳一下") { WalkMs = 500 };
                }

                var error = AimError(ex);
                if (Math.Abs(error) > TurnOnlyThreshold)
                {
                    // 近处目标转过来以后正好落在人物身后：转身的同时把镜头抬高一点，让它露在人物头顶上方
                    var turnRaise = bottom >= TurnRaiseFromBottom && _pitch < MaxPitch ? Math.Min(TurnRaiseStep, MaxPitch - _pitch) : 0;
                    _pitch += turnRaise;
                    return new ScanPickAction(ScanPickActionKind.Turn, "目标偏离较大，先转镜头")
                    {
                        TurnDx = TurnFor(error, current.UnitsPerPixel),
                        PitchDy = turnRaise,
                    };
                }

                var turn = error == 0 ? 0 : TurnFor(error, current.UnitsPerPixel);

                // 目标在正前方、快走到人物头顶的位置：边走边把镜头抬高一点，让它继续露在人物上方
                var raise = Math.Abs(ex) <= RaiseHalfWidth && bottom >= RaiseFromBottom && _pitch < MaxPitch
                    ? Math.Min(ApproachRaiseStep, MaxPitch - _pitch)
                    : 0;
                _pitch += raise;

                // 边跑边用鼠标微调方向，不停下来等识别（停走交替时只有约一半时间在移动）。
                // 对准正中跑过去，目标钻到人物身后时由追踪器判为"被人物挡住"，继续跑
                if (bottom < RunUntilBottom)
                {
                    return new ScanPickAction(ScanPickActionKind.Run, error == 0 ? "对准了，按住 W 跑过去" : "边跑边对准")
                    {
                        TurnDx = turn,
                        WalkMs = RunStepMs,
                        PitchDy = raise,
                    };
                }

                // 贴到脚边才停走交替，防止一步跨过去
                return new ScanPickAction(ScanPickActionKind.Walk, error == 0 ? "脚边目标，前进一小步" : "脚边目标，边转边前进一小步")
                {
                    TurnDx = turn,
                    WalkMs = 200,
                    PitchDy = raise,
                };
            }
            case PickupTargetState.Occluded:
            {
                // 跑近或转过去以后钻到人物身后：不停、不转，接着往前走，直到 F 提示出来（停下等自动拾取）或者目标重新露出来
                if (current.BehindCharacter)
                {
                    if (current.PromptSeen)
                    {
                        return new ScanPickAction(ScanPickActionKind.Wait, "被人物挡着，F 提示出来了，停下等自动拾取") { WaitMs = 250 };
                    }

                    // 边走边继续抬高镜头，物品可能重新露出来，露出来就重新对准
                    var lift = Math.Min(ApproachRaiseStep, MaxPitch - _pitch);
                    _pitch += lift;
                    return new ScanPickAction(ScanPickActionKind.Run, "目标被人物挡住，继续往前走") { WalkMs = RunStepMs, PitchDy = lift };
                }

                if (current.LostFrames <= 1)
                {
                    var lastEx = (current.Box.X + current.Box.Width / 2.0 - obs.Width / 2.0) / sx;
                    if (current.Box.Bottom / sy >= 500 && Math.Abs(lastEx) < 250)
                    {
                        return new ScanPickAction(ScanPickActionKind.Walk, "近处目标可能被角色挡住，再走一小步") { WalkMs = 150 };
                    }

                    return new ScanPickAction(ScanPickActionKind.Wait, "短暂丢失，原地等") { WaitMs = 150 };
                }

                var side = current.Box.X + current.Box.Width / 2.0 < obs.Width / 2.0 ? -1 : 1;
                return new ScanPickAction(ScanPickActionKind.Turn, "朝最后看到的一侧小转") { TurnDx = side * LocalSearchTurn };
            }
            case PickupTargetState.NearField:
            {
                if (current.PromptSeen && current.LostFrames <= 1)
                {
                    return new ScanPickAction(ScanPickActionKind.Wait, "F 提示下消失，先等自动拾取结果") { WaitMs = 200 };
                }

                // 走过了或在脚边看不见：后退一小步同时抬高镜头往下看（只抬镜头时脚下的东西露不出来），不侧走
                if (_pitch < MaxPitch)
                {
                    var step = Math.Min(LookRaiseStep, MaxPitch - _pitch);
                    _pitch += step;
                    return new ScanPickAction(ScanPickActionKind.StepBack, "脚边看不见，后退一小步并抬高镜头") { BackMs = 150, PitchDy = step };
                }

                return new ScanPickAction(ScanPickActionKind.Wait, "脚边消失，等待拾取结果") { WaitMs = 150 };
            }
        }

        // 没有可追目标：抬高过镜头就先放回原来的高度（远处的光柱要平一点的视角才看得见），再找
        if (_pitch > 0)
        {
            var back = -_pitch;
            _pitch = 0;
            return new ScanPickAction(ScanPickActionKind.Raise, "镜头放回原来的高度再找") { PitchDy = back };
        }

        // 地图里记下、还没捡的：转过去看（闭环转到位）。捡了一件以后另一件在画面外，不会忘掉
        if (NextSpot(obs) is { } spot && obs.Position is { } here && obs.CameraDeg is { } yaw)
        {
            // 先当作没看到记下来，看到了地图会清掉；没看到的话第二次就换个角度
            spot.Visits++;
            var aim = DropMap.AimYaw(spot, here, yaw);
            spot.FailedView = new DropView(here, aim);
            return TurnTo(aim, yaw, $"朝记下的掉落物 #{spot.Id} 看（约 {spot.Position.DistanceTo(here):F0} m，第 {spot.Visits} 次）");
        }

        if (OnTheWay)
        {
            return new ScanPickAction(ScanPickActionKind.Finish, "近处记下的都去过了") { Reason = ScanPickExitReason.Cleared };
        }

        // 记下的都去过了：捡过东西或者走开过就再看一圈，有没有漏的、原来被挡住的；什么都没变过就不用再看，结束
        if (map != null && _surveyed != false && obs.Position is { } stand && obs.CameraDeg != null)
        {
            var changed = _surveyed == null || tracker.Finished.Count > _finishedAtSurvey || stand.DistanceTo(_surveyedFrom) > ResurveyDistance;
            return changed
                ? new ScanPickAction(ScanPickActionKind.Survey, _surveyed == null ? "站定看一圈" : "记下的都去过了，再看一圈有没有漏的")
                : new ScanPickAction(ScanPickActionKind.Finish, "看过一圈，记下的都去过了") { Reason = ScanPickExitReason.Cleared };
        }

        // 再朝"怪最后出现的方向"看：人打完会一下转到怪死的方向再跑过去，不从当前朝向开始原地转圈（2026-11-29 人工录像对比）。
        // 只在还没追过任何目标时用：追过以后附近多半还有别的掉落物，先就近转圈找，
        // 不然刚跟丢一个就整个转走一百多度，把身边的东西丢在后面（2026-11-29 第三轮锄地实测第 1 次扫描）。
        // 画面里已经包含的方向（这一帧没有目标）算看过了；读不出视野朝向时不消耗提示，照旧转圈
        if (tracker.Finished.Count > 0)
        {
            _hints.Clear();
        }

        if (_hints.Count > 0 && obs.CameraDeg is { } camera)
        {
            _hints.RemoveAll(h => Math.Abs(Wrap180(h - camera)) <= HintFacingDegrees);
            if (_hints.Count > 0)
            {
                var hint = _hints[0];
                _hints.RemoveAt(0);
                return TurnTo(hint, camera, $"朝怪最后出现的方向 {hint:F0}° 看");
            }
        }

        if (_sweptWithoutTargets >= 360)
        {
            // 地图里剩下的到这里都已经看够次数了（NextSpot 为 null）
            return new ScanPickAction(ScanPickActionKind.Finish, "完整转一圈没有目标") { Reason = ScanPickExitReason.Cleared };
        }

        // 读得出视野朝向时每步闭环转 50°（原来开环每步 26°，有的被吞了、转不到位，也不知道）
        if (obs.CameraDeg is { } facing)
        {
            _sweptWithoutTargets += SearchStepDegrees;
            var target = (facing + SearchStepDegrees) % 360;
            return new ScanPickAction(ScanPickActionKind.Search, "搜索")
            {
                TargetYaw = target,
                TurnDx = (int)Math.Round(SearchStepDegrees * ScanPickTracker.MouseUnitsPerDegree),
            };
        }

        _sweptWithoutTargets += SearchTurn / ScanPickTracker.MouseUnitsPerDegree;
        return new ScanPickAction(ScanPickActionKind.Search, "搜索") { TurnDx = SearchTurn };
    }

    /// <summary>
    /// 看完一圈：记下在哪看的。看不成时以后改用转圈搜索
    /// </summary>
    /// <param name="position">看的时候人在哪，看不成时为 null</param>
    /// <param name="finishedTargets">到这时已经追完了几个目标</param>
    public void OnSurveyed(MapPoint? position, int finishedTargets)
    {
        _surveyed = position != null;
        _surveyedFrom = position ?? _surveyedFrom;
        _finishedAtSurvey = finishedTargets;
    }

    /// <summary>地图里下一件要去的；没有地图、没有位置或视野朝向时为 null</summary>
    private DropSpot? NextSpot(ScanPickObservation obs) =>
        map != null && obs.Position is { } here && obs.CameraDeg is { } yaw
            ? map.PickNext(here, yaw, OnTheWay ? OnTheWayDistance : DropMap.MaxPlanDistance)
            : null;

    /// <summary>闭环转到 <paramref name="target"/> 的动作；TurnDx 是按标定换算的估计量，只给追踪器预测画面位移</summary>
    private static ScanPickAction TurnTo(double target, double camera, string why) => new(ScanPickActionKind.TurnTo, why)
    {
        TargetYaw = target,
        TurnDx = (int)Math.Round(Wrap180(target - camera) * ScanPickTracker.MouseUnitsPerDegree),
    };

    /// <summary>
    /// 中键回正后视角回到默认俯仰
    /// </summary>
    public void OnViewReset() => _pitch = 0;


    /// <summary>
    /// 需要转掉的横向误差（1080p 像素）：远近都对准正中，偏离中心 70 像素以内不转
    /// </summary>
    /// <param name="ex">目标中心相对画面中心的横向偏移（1080p 像素，右为正）</param>
    public static double AimError(double ex) => Math.Abs(ex) > CenterTolerance ? ex : 0;

    private static int TurnFor(double error, double unitsPerPixel) =>
        (int)Math.Clamp(Math.Round(error * unitsPerPixel * TurnGain), -MaxTurn, MaxTurn);

    /// <summary>角度归一到 (-180, 180]</summary>
    /// <param name="degrees">角度（度）</param>
    private static double Wrap180(double degrees)
    {
        var d = ((degrees + 180) % 360 + 360) % 360 - 180;
        return d == -180 ? 180 : d;
    }
}
