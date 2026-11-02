using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 追踪目标的状态（事实判断）
/// </summary>
public enum PickupTargetState
{
    /// <summary>本次检测看到了</summary>
    Visible,

    /// <summary>中途短暂消失（被挡住或漏检），等待恢复</summary>
    Occluded,

    /// <summary>在脚边或 F 提示范围内消失：可能已拾取，也可能走过头</summary>
    NearField,

    /// <summary>已拾取：消失前后自动拾取按过交互键</summary>
    Acquired,

    /// <summary>连续多次找不回来</summary>
    Gone,

    /// <summary>连续多步没有接近</summary>
    Unreachable,

    /// <summary>F 提示一直在，自动拾取却没有按（不在白名单或不是物品）</summary>
    Skipped,
}

/// <summary>
/// 上一步执行的动作，用于预测目标在画面中的位置
/// </summary>
/// <param name="TurnDx">水平转镜头的鼠标位移</param>
/// <param name="WalkMs">按住 W 的毫秒数</param>
/// <param name="PitchDy">俯仰的鼠标位移（正数向下看）</param>
/// <param name="Detour">卡住后的绕行动作（跳跃或横移）</param>
public readonly record struct ScanPickMotion(int TurnDx, int WalkMs, int PitchDy, bool Detour = false)
{
    public static readonly ScanPickMotion None = new(0, 0, 0);
}

/// <summary>
/// 一次观察：过滤后的检测结果加上画面信号
/// </summary>
/// <param name="PickPrompt">画面上有 F 拾取提示</param>
/// <param name="CameraDeg">小地图视野朝向（度），识别失败为 null</param>
/// <param name="PickInteractions">自动拾取累计按交互键次数</param>
public sealed record ScanPickObservation(ScanPickFrame Frame, int Width, int Height, bool PickPrompt, double? CameraDeg, long PickInteractions);

/// <summary>
/// 正在追踪的目标
/// </summary>
public sealed class PickupTarget
{
    public int Id { get; init; }
    public string Category { get; init; } = "";
    public Rect Box { get; set; }
    public PickupTargetState State { get; set; }
    public int SeenFrames { get; set; }
    public int LostFrames { get; set; }

    /// <summary>最后一次看到时，目标在拾取距离内且画面有 F 提示</summary>
    public bool PromptSeen { get; set; }

    /// <summary>连续带 F 提示却没有拾取动作的次数</summary>
    public int PromptFramesWithoutPick { get; set; }

    public int StepsWithoutProgress { get; set; }

    /// <summary>追踪以来最近的位置（框底，1080p），进展按它计算，不被检测抖动重置</summary>
    public double BestBottom { get; set; }

    /// <summary>已经尝试过的绕行次数（跳跃、左移、右移）</summary>
    public int DetourAttempts { get; set; }

    /// <summary>世界朝向（度），需要小地图视角</summary>
    public double? Bearing { get; set; }

    /// <summary>追踪期间自动拾取按过交互键的次数</summary>
    public int Interactions { get; set; }

    /// <summary>距最近一次交互键过去了几次观察（没有交互时为 int.MaxValue）</summary>
    public int ObservationsSincePick { get; set; } = int.MaxValue;

    /// <summary>
    /// 让这个目标在画面上横移 1 像素（1080p）需要的鼠标位移。镜头绕角色旋转，越近的物体移动越少，
    /// 所以按远近给初值，每次单纯转镜头后用实测位移修正
    /// </summary>
    public double UnitsPerPixel { get; set; }
}

/// <summary>
/// 一条事实判断
/// </summary>
public sealed record ScanPickFact(int TargetId, PickupTargetState State, string Evidence);

/// <summary>
/// 战后拾取的事实判断（P2）：给目标编号并跨帧跟踪，区分短暂遮挡、脚边消失、已拾取、走不过去和拾取被跳过。
/// 只在当前目标有结论（已拾取、消失、走不过去、被跳过）后才换下一个目标。
/// 纯逻辑，不访问游戏；输入是每次观察和上一步动作。
/// </summary>
public sealed class ScanPickTracker
{
    /// <summary>实机标定（2026-11-01）：MoveMouseBy(400, 0) 约转 26°</summary>
    public const double MouseUnitsPerDegree = 400 / 26.0;

    /// <summary>1080p 下每像素对应的水平角度（约 80° 水平视野的估计），只用于目标的世界朝向</summary>
    public const double DegreesPerPixel1080 = 0.042;

    /// <summary>
    /// 按目标框底边（1080p）给出的初始"鼠标单位/像素"。实机 2026-11-01：框底约 600 的近处目标转 293 单位只移动 176 像素（约 1.6），
    /// 远处目标接近纯旋转（约 0.65）
    /// </summary>
    public static double PriorUnitsPerPixel(double bottom1080) => bottom1080 switch
    {
        < 350 => 0.7,
        < 500 => 1.0,
        _ => 1.5,
    };

    private const int MaxOccludedFrames = 2;
    private const int MaxNearFieldFrames = 3;

    /// <summary>连续这么多步没有接近即视为卡住，先绕行；绕行次数用完仍卡住才判为走不过去</summary>
    public const int StuckSteps = 3;

    public const int MaxDetours = 3;
    private const int MaxPromptFramesWithoutPick = 4;
    private const double IgnoreBearingDegrees = 6;

    // 关联门限（1080p）：已扣除转镜头带来的位移，剩下的是走动和检测抖动
    private const double MaxShiftX = 350;
    private const double MaxShiftY = 300;
    private const double MaxShiftXWalking = 450;
    private const double MaxShiftYWalking = 350;
    private const double MinHeightRatio = 0.7;
    private const double MaxHeightRatio = 1.4;
    private const double MaxHeightRatioWalking = 1.8;
    private const double MaxRecedeWhileWalking = 60;

    private readonly List<double> _ignoredBearings = [];
    private readonly List<PickupTarget> _finished = [];
    private int _nextId = 1;
    private long? _lastInteractions;

    public PickupTarget? Current { get; private set; }

    /// <summary>
    /// 画面上的 F 提示属于别的东西（锅、NPC、宝箱等）：附近没有目标时就已连续出现，且没有拾取动作。
    /// 提示消失或自动拾取按键后清除；期间不再因 F 提示停步（实机 2026-11-01 23:27 被锅的"烹饪"提示卡住）
    /// </summary>
    public bool ForeignPrompt { get; private set; }

    private int _promptWithoutNearTarget;

    /// <summary>已有结论的目标，按结论先后排列</summary>
    public IReadOnlyList<PickupTarget> Finished => _finished;

    public IReadOnlyList<ScanPickFact> Update(ScanPickObservation obs, ScanPickMotion lastMotion)
    {
        var facts = new List<ScanPickFact>();
        var sx = obs.Width / 1920.0;
        var sy = obs.Height / 1080.0;
        var picked = _lastInteractions is { } last && obs.PickInteractions > last;
        _lastInteractions = obs.PickInteractions;
        UpdateForeignPrompt(obs, picked, sy);

        var candidates = obs.Frame.Targets.Where(c => !IsIgnored(c.Detection.Rect, obs, sx)).ToList();
        PickupCandidate? match = null;
        if (Current != null)
        {
            if (picked)
            {
                Current.Interactions++;
                Current.ObservationsSincePick = 0;
            }
            else if (Current.ObservationsSincePick != int.MaxValue)
            {
                Current.ObservationsSincePick++;
            }

            if (lastMotion.Detour)
            {
                // 绕行后重新计算进展：跳过或绕开障碍后位置会变，先给新的机会
                Current.DetourAttempts++;
                Current.StepsWithoutProgress = 0;
            }

            match = Associate(Current, candidates, lastMotion, sx, sy);
            if (match != null)
            {
                UpdateSeen(Current, match.Detection.Rect, obs, lastMotion, picked, sx, sy, facts);
            }
            else
            {
                UpdateLost(Current, picked, sy, facts);
            }
        }

        // 刚放弃的目标（跳过、走不过去）这一帧不再选回；其朝向此后也被忽略
        var selectable = candidates.Where(c => c != match && !IsIgnored(c.Detection.Rect, obs, sx)).ToList();
        if (Current == null && selectable.Count > 0)
        {
            var next = selectable[0];
            Current = new PickupTarget
            {
                Id = _nextId++,
                Category = next.Detection.Name,
                Box = next.Detection.Rect,
                State = PickupTargetState.Visible,
                SeenFrames = 1,
                PromptSeen = obs.PickPrompt && !ForeignPrompt && IsInPickRange(next.Detection.Rect, sy),
                Bearing = BearingOf(next.Detection.Rect, obs, sx),
                UnitsPerPixel = PriorUnitsPerPixel(next.Detection.Rect.Bottom / sy),
                BestBottom = next.Detection.Rect.Bottom / sy,
            };
            facts.Add(new ScanPickFact(Current.Id, PickupTargetState.Visible, "new"));
        }

        return facts;
    }

    /// <summary>
    /// 目标框底边进入这个范围后，F 提示才可能属于它（1080p）。
    /// 回正后镜头俯视，实机中框底约 590 的物品已在角色 1–2 米内并出现 F 提示
    /// </summary>
    public static bool IsInPickRange(Rect box, double sy) => box.Bottom / sy >= 520;

    private void UpdateSeen(PickupTarget t, Rect box, ScanPickObservation obs, ScanPickMotion lastMotion, bool picked,
        double sx, double sy, List<ScanPickFact> facts)
    {
        if (lastMotion.Detour)
        {
            t.BestBottom = box.Bottom / sy;
        }
        else if (lastMotion.WalkMs > 0)
        {
            // 进展按追踪以来最近的位置算：被台阶或锅挡住时框底会一点点挪动、来回抖动（实机 508–554、393–407），不能每次都算进展
            var bottom = box.Bottom / sy;
            var closer = bottom >= t.BestBottom + 20;
            var centred = Math.Abs(CenterX(box) - obs.Width / 2.0) / sx <= Math.Abs(CenterX(t.Box) - obs.Width / 2.0) / sx - 40;
            t.StepsWithoutProgress = closer || centred ? 0 : t.StepsWithoutProgress + 1;
            t.BestBottom = Math.Max(t.BestBottom, bottom);
        }
        else if (lastMotion.TurnDx != 0 && lastMotion.PitchDy == 0)
        {
            // 单纯转镜头：用实测横移修正这个目标的转向比例（右转时目标左移）
            var shift = (CenterX(box) - CenterX(t.Box)) / sx;
            if (Math.Abs(shift) >= 30 && Math.Sign(shift) == -Math.Sign(lastMotion.TurnDx))
            {
                var measured = Math.Clamp(-lastMotion.TurnDx / shift, 0.4, 3.0);
                t.UnitsPerPixel = (t.UnitsPerPixel + measured) / 2;
            }
        }

        t.Box = box;
        t.State = PickupTargetState.Visible;
        t.SeenFrames++;
        t.LostFrames = 0;
        t.Bearing = BearingOf(box, obs, sx) ?? t.Bearing;
        t.PromptSeen = obs.PickPrompt && !ForeignPrompt && IsInPickRange(box, sy);
        // 同一处可能叠着几件物品：按过交互键说明还在拾取，重新计数
        t.PromptFramesWithoutPick = !t.PromptSeen || picked ? 0 : t.PromptFramesWithoutPick + 1;

        if (t.PromptFramesWithoutPick > MaxPromptFramesWithoutPick)
        {
            Finish(t, PickupTargetState.Skipped, "prompt-without-pick", facts, ignoreBearing: true);
        }
        else if (t.StepsWithoutProgress >= StuckSteps && t.DetourAttempts >= MaxDetours)
        {
            Finish(t, PickupTargetState.Unreachable, "no-progress-after-detours", facts, ignoreBearing: true);
        }
    }

    private void UpdateForeignPrompt(ScanPickObservation obs, bool picked, double sy)
    {
        if (!obs.PickPrompt || picked)
        {
            _promptWithoutNearTarget = 0;
            ForeignPrompt = false;
            return;
        }

        if (Current == null || !IsInPickRange(Current.Box, sy))
        {
            _promptWithoutNearTarget++;
            ForeignPrompt |= _promptWithoutNearTarget >= 2;
        }
    }

    private void UpdateLost(PickupTarget t, bool picked, double sy, List<ScanPickFact> facts)
    {
        var nearField = t.PromptSeen || t.State == PickupTargetState.NearField || t.Box.Bottom / sy >= 900;
        // 自动拾取常在目标消失的前一次观察就按了交互键（实机 2026-11-01），所以看最近两次观察。
        // 只有在拾取距离附近消失才算拾取；远处被挡时按到的交互键可能属于路过的另一件物品
        if (t.ObservationsSincePick <= 1 && (nearField || IsInPickRange(t.Box, sy)))
        {
            Finish(t, PickupTargetState.Acquired, picked ? "autopick" : "autopick-just-before", facts);
            return;
        }

        t.LostFrames++;
        if (nearField)
        {
            if (t.State != PickupTargetState.NearField)
            {
                t.State = PickupTargetState.NearField;
                facts.Add(new ScanPickFact(t.Id, PickupTargetState.NearField, t.PromptSeen ? "lost-with-prompt" : "lost-at-feet"));
            }

            if (t.LostFrames > MaxNearFieldFrames)
            {
                // 追踪期间按过交互键，就算这一刻没看到按键，也更可能是已拾取
                Finish(t, t.Interactions > 0 ? PickupTargetState.Acquired : PickupTargetState.Gone,
                    t.Interactions > 0 ? "autopick-earlier" : "near-field-lost", facts);
            }

            return;
        }

        if (t.State != PickupTargetState.Occluded)
        {
            t.State = PickupTargetState.Occluded;
            facts.Add(new ScanPickFact(t.Id, PickupTargetState.Occluded, "lost"));
        }

        if (t.LostFrames > MaxOccludedFrames)
        {
            Finish(t, PickupTargetState.Gone, "lost", facts);
        }
    }

    private void Finish(PickupTarget t, PickupTargetState state, string evidence, List<ScanPickFact> facts, bool ignoreBearing = false)
    {
        t.State = state;
        if (ignoreBearing && t.Bearing is { } bearing)
        {
            _ignoredBearings.Add(bearing);
        }

        facts.Add(new ScanPickFact(t.Id, state, evidence));
        _finished.Add(t);
        Current = null;
    }

    private static PickupCandidate? Associate(PickupTarget t, List<PickupCandidate> candidates, ScanPickMotion lastMotion, double sx, double sy)
    {
        // 镜头右转时画面内容左移：预测位置扣除转角对应的像素。
        // 走动时偏离中心的物体会继续向外、向下移动（透视），门限放宽
        var predictedX = CenterX(t.Box) - lastMotion.TurnDx / t.UnitsPerPixel * sx;
        var walking = lastMotion.WalkMs > 0;
        var maxShiftX = walking ? MaxShiftXWalking : MaxShiftX;
        var maxShiftY = walking ? MaxShiftYWalking : MaxShiftY;
        var maxHeightRatio = walking ? MaxHeightRatioWalking : MaxHeightRatio;
        PickupCandidate? best = null;
        var bestDistance = double.MaxValue;
        foreach (var c in candidates)
        {
            var r = c.Detection.Rect;
            if (c.Detection.Name != t.Category || t.Box.Height <= 0)
            {
                continue;
            }

            var dx = Math.Abs(CenterX(r) - predictedX) / sx;
            var dy = Math.Abs(CenterY(r) - CenterY(t.Box)) / sy;
            var heightRatio = (double)r.Height / t.Box.Height;
            if (dx > maxShiftX || dy > maxShiftY || heightRatio < MinHeightRatio || heightRatio > maxHeightRatio)
            {
                continue;
            }

            // 朝目标走动后它不会明显变远：目标被拾取后，旁边更远的另一根光柱不能顶替它（实机 2026-11-01 23:19 第 2 轮）
            if (walking && (r.Bottom - t.Box.Bottom) / sy < -MaxRecedeWhileWalking)
            {
                continue;
            }

            var distance = dx / maxShiftX + dy / maxShiftY;
            if (distance < bestDistance)
            {
                best = c;
                bestDistance = distance;
            }
        }

        return best;
    }

    private bool IsIgnored(Rect box, ScanPickObservation obs, double sx)
    {
        if (_ignoredBearings.Count == 0 || BearingOf(box, obs, sx) is not { } bearing)
        {
            return false;
        }

        return _ignoredBearings.Any(b => Math.Abs(AngleDiff(b, bearing)) <= IgnoreBearingDegrees);
    }

    private static double? BearingOf(Rect box, ScanPickObservation obs, double sx)
    {
        if (obs.CameraDeg is not { } camera)
        {
            return null;
        }

        var bearing = camera + (CenterX(box) - obs.Width / 2.0) / sx * DegreesPerPixel1080;
        return (bearing % 360 + 360) % 360;
    }

    private static double AngleDiff(double a, double b) => ((b - a) % 360 + 540) % 360 - 180;

    private static double CenterX(Rect r) => r.X + r.Width / 2.0;

    private static double CenterY(Rect r) => r.Y + r.Height / 2.0;
}
