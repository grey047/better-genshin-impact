using System;

namespace BetterGenshinImpact.GameTask.Common.Job;

public enum ScanPickActionKind
{
    /// <summary>只转镜头</summary>
    Turn,

    /// <summary>（可先小幅转镜头）按住 W 一段时间后松开</summary>
    Walk,

    /// <summary>远处目标：（可先小幅转镜头）保持按住 W，下一次观察期间继续跑；其他动作执行前先松开</summary>
    Run,

    /// <summary>原地等待，不按任何移动键</summary>
    Wait,

    /// <summary>按 S 后退一小步，并压低视角</summary>
    StepBack,

    /// <summary>卡住后绕行：按住 W 跳一下（矮障碍直接跳过，高的会触发攀爬，跳完按落下键脱离）</summary>
    Jump,

    /// <summary>卡住后绕行：横移一段时间（SideDir 为 -1 向左、1 向右）</summary>
    Sidestep,

    /// <summary>全局搜索：固定角度转镜头</summary>
    Search,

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
    public ScanPickExitReason Reason { get; init; }

    public ScanPickMotion Motion => new(TurnDx, Kind == ScanPickActionKind.Sidestep ? SideMs : WalkMs, PitchDy,
        Kind is ScanPickActionKind.Jump or ScanPickActionKind.Sidestep);
}

/// <summary>
/// 战后拾取的接近控制（P3），根据 ScanPickTracker 的事实决定下一步：
/// - 远处目标边跑边用鼠标对准（按住 W 跨越观察）；近处才走一小步、松键后再看（不再用 A/D 侧移）；
///   转向量按目标的"鼠标单位/像素"估计（镜头绕角色转，近处物体移动少）；近处目标偏开中心约 150 像素，避免被角色身体挡住；
/// - 目标在拾取距离内且有 F 提示时停步，等自动拾取；
/// - 往前走却不变近（被障碍挡住）时依次绕行：按住 W 跳一下、向左横移、向右横移；
/// - 短暂丢失先原地等，再朝最后看到的一侧小转；脚边消失则后退并压低视角；最后才全局转圈；
/// - 完整转一圈没有任何目标就提前结束；时间到时若仍在有效接近，最多延长一半时长（不超过 8 秒）。
/// 纯逻辑，参数为 1080p 下的初始值，需结合诊断记录在实机上校准。
/// </summary>
public sealed class ScanPickController(TimeSpan budget)
{
    // 实际转向量 = 目标的"鼠标单位/像素"估计 × 该系数，略小于 1，宁可少转一点再看
    private const double TurnGain = 0.9;
    private const int MaxTurn = 700;
    private const int CenterTolerance = 70;
    private const int TurnOnlyThreshold = 400;

    // 框底低于该值时边跑边对准；Run 记作约一次观察周期的前进，供追踪器判断进展和放宽关联门限
    private const double RunUntilBottom = 500;
    private const int RunStepMs = 400;

    // 近处目标不对准正中：正中会被角色身体挡住（实机中走近后反复丢失），改为偏开约 150 像素从旁边经过
    private const double NearBottom = 450;
    private const int NearAimOffset = 150;
    private const int NearAcceptMin = 70;
    private const int NearAcceptMax = 230;
    private const int SearchTurn = 400;
    private const int LocalSearchTurn = 150;
    private const int MaxPitch = 360;
    private static readonly TimeSpan MaxExtension = TimeSpan.FromSeconds(8);

    private double _sweptWithoutTargets;
    private int _pitch;

    public TimeSpan Budget { get; } = budget;

    public bool Extended { get; private set; }

    public ScanPickAction Decide(ScanPickTracker tracker, ScanPickObservation obs, TimeSpan elapsed)
    {
        var current = tracker.Current;
        if (obs.Frame.Targets.Count > 0 || current != null)
        {
            _sweptWithoutTargets = 0;
        }

        if (elapsed >= Budget)
        {
            var extension = TimeSpan.FromTicks(Math.Min(Budget.Ticks / 2, MaxExtension.Ticks));
            if (current is { State: PickupTargetState.Visible or PickupTargetState.NearField, StepsWithoutProgress: 0 }
                && elapsed < Budget + extension)
            {
                Extended = true;
            }
            else
            {
                return new ScanPickAction(ScanPickActionKind.Finish, "到达时长")
                {
                    Reason = current != null || obs.Frame.Targets.Count > 0
                        ? ScanPickExitReason.TimeoutWithTargets
                        : ScanPickExitReason.Timeout,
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

                if (bottom >= 980)
                {
                    return new ScanPickAction(ScanPickActionKind.StepBack, "目标贴着画面底边，后退一点") { BackMs = 120 };
                }

                // 往前走却不变近：被障碍挡住（实机被锅卡住）。先跳，再左移、右移；都不行由追踪器判为走不过去
                if (current.StepsWithoutProgress >= ScanPickTracker.StuckSteps && current.DetourAttempts < ScanPickTracker.MaxDetours)
                {
                    return current.DetourAttempts switch
                    {
                        0 => new ScanPickAction(ScanPickActionKind.Jump, "卡住了，按住 W 跳一下") { WalkMs = 500 },
                        1 => new ScanPickAction(ScanPickActionKind.Sidestep, "跳不过去，向左横移再试") { SideDir = -1, SideMs = 500 },
                        _ => new ScanPickAction(ScanPickActionKind.Sidestep, "向右横移再试") { SideDir = 1, SideMs = 1000 },
                    };
                }

                var error = AimError(ex, bottom);
                if (Math.Abs(error) > TurnOnlyThreshold)
                {
                    return new ScanPickAction(ScanPickActionKind.Turn, "目标偏离较大，先转镜头")
                    {
                        TurnDx = TurnFor(error, current.UnitsPerPixel),
                    };
                }

                var turn = error == 0 ? 0 : TurnFor(error, current.UnitsPerPixel);

                // 远处不会越过目标：边跑边用鼠标微调方向，不停下来等识别（停走交替时只有约一半时间在移动）
                if (bottom < RunUntilBottom)
                {
                    return new ScanPickAction(ScanPickActionKind.Run, "远处目标，边跑边对准") { TurnDx = turn, WalkMs = RunStepMs };
                }

                // 近处才停走交替，防止越过目标；回正后镜头俯视，框底 500 以上的物品只有一两步远
                return new ScanPickAction(ScanPickActionKind.Walk, error == 0 ? "近处目标，前进一小步" : "近处目标，边转边前进一小步")
                {
                    TurnDx = turn,
                    WalkMs = bottom < 600 ? 300 : 200,
                };
            }
            case PickupTargetState.Occluded:
            {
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

                if (_pitch < MaxPitch)
                {
                    _pitch += 120;
                    return new ScanPickAction(ScanPickActionKind.StepBack, "脚边消失，后退并压低视角") { BackMs = 150, PitchDy = 120 };
                }

                return new ScanPickAction(ScanPickActionKind.Wait, "脚边消失，等待拾取结果") { WaitMs = 150 };
            }
        }

        // 没有可追目标：压低过视角就先回正，否则按固定角度转圈
        if (_pitch > 0)
        {
            _pitch = 0;
            return new ScanPickAction(ScanPickActionKind.ResetView, "恢复视角后搜索");
        }

        if (_sweptWithoutTargets >= 360)
        {
            return new ScanPickAction(ScanPickActionKind.Finish, "完整转一圈没有目标") { Reason = ScanPickExitReason.Cleared };
        }

        _sweptWithoutTargets += SearchTurn / ScanPickTracker.MouseUnitsPerDegree;
        return new ScanPickAction(ScanPickActionKind.Search, "搜索") { TurnDx = SearchTurn };
    }

    /// <summary>
    /// 中键回正后视角回到默认俯仰
    /// </summary>
    public void OnViewReset() => _pitch = 0;

    /// <summary>
    /// 需要转掉的横向误差（1080p 像素）：远处目标对准正中；近处目标只要求落在中心两侧 70–230 像素，超出则拉回到 150
    /// </summary>
    public static double AimError(double ex, double bottom)
    {
        if (bottom < NearBottom)
        {
            return Math.Abs(ex) > CenterTolerance ? ex : 0;
        }

        var side = ex >= 0 ? 1 : -1;
        return Math.Abs(ex) is >= NearAcceptMin and <= NearAcceptMax ? 0 : ex - side * NearAimOffset;
    }

    private static int TurnFor(double error, double unitsPerPixel) =>
        (int)Math.Clamp(Math.Round(error * unitsPerPixel * TurnGain), -MaxTurn, MaxTurn);
}
