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
/// <param name="PickPrompt">画面上的 F 提示里有能捡的东西（烹饪、观察、拆除这类动作不算，见 AutoPick 的 PickPromptReader）</param>
/// <param name="CameraDeg">小地图视野朝向（度），识别失败为 null</param>
/// <param name="PickInteractions">自动拾取累计按交互键次数</param>
/// <param name="Position">人物在地图上的位置（游戏坐标），没有地图名或定位失败时为 null</param>
public sealed record ScanPickObservation(ScanPickFrame Frame, int Width, int Height, bool PickPrompt, double? CameraDeg, long PickInteractions,
    MapPoint? Position = null);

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

    /// <summary>
    /// 目标是走近或转镜头后在画面正中、人物身后消失的：被人物身体挡住了，不是丢了。
    /// 这时继续往前跑，让自动拾取在路过时捡起来（2026-11-29 第三轮锄地实测：70 次跟丢里 39 次是这种情况）
    /// </summary>
    public bool BehindCharacter { get; set; }
}

/// <summary>
/// 一条事实判断
/// </summary>
public sealed record ScanPickFact(int TargetId, PickupTargetState State, string Evidence);

/// <summary>
/// 战后拾取的事实判断（P2）：给目标编号并跨帧跟踪，区分短暂遮挡、被人物挡住、脚边消失、已拾取、走不过去和拾取被跳过。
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

    /// <summary>
    /// 人物在画面上挡住的范围（1080p）：中心左右各这么多像素、框底在 <see cref="BehindCharacterMinBottom"/> 以下。
    /// 回正并压低视角后，人物大约占 x 900～1050、y 420～730；光柱底部一进到人物头顶附近就检测不到了
    /// （实测消失时框底 300～430，走近的目标更低）
    /// </summary>
    private const double BehindCharacterHalfWidth = 200;

    /// <summary>人物遮挡范围的上沿（框底，1080p）</summary>
    private const double BehindCharacterMinBottom = 290;

    /// <summary>
    /// 新目标的框底至少要到这里（1080p）：再往上基本是天边、山头上的光（第四轮第 2 次扫描那道在 104～129）。
    /// 不能定得太高：同一轮第 16 次扫描，框底 138～142 的两件真掉落物跑 2 秒就捡到了。远处的是不是真东西，交给"跑了不变近就放弃"判断
    /// </summary>
    private const double MinChaseBottom = 100;

    /// <summary>框底在这以上（1080p）的远处目标，连续这么多步没有变近就直接放弃（不跳、不横移）：多半不是掉落物或者够不着</summary>
    public const double FarGiveUpBottom = 350;

    private const int FarGiveUpSteps = 4;

    /// <summary>当前目标的框底在这以上（1080p）算"远处目标"，遇到明显更近的掉落物就先去捡近的</summary>
    private const double FarTargetBottom = 450;

    /// <summary>"明显更近"：框底至少比当前目标低这么多，并且至少到 <see cref="NearTargetBottom"/></summary>
    private const double NearerMargin = 200;

    private const double NearTargetBottom = 550;

    /// <summary>
    /// 镜头每抬高 1 个鼠标单位，画面里物品大约往上移多少像素（1080p）。实测纯抬镜头 150 单位，贴底边的物品只移 9～17 像素；
    /// 远处的更多些，按 0.5 估。关联时按这个预测位置，不再放宽门限
    /// </summary>
    public const double PitchPixelsPerUnit = 0.5;

    /// <summary>连续这么多步没有接近即视为卡住，先绕行；绕行次数用完仍卡住才判为走不过去</summary>
    public const int StuckSteps = 3;

    /// <summary>卡住后最多绕行几次：只跳一次，不再左右横移（看起来是"瞎拐弯"，2026-11-29 用户）</summary>
    public const int MaxDetours = 1;
    private const int MaxPromptFramesWithoutPick = 4;
    private const double IgnoreBearingDegrees = 6;

    // 关联门限（1080p）：已扣除转镜头带来的位移，剩下的是走动和检测抖动
    private const double MaxShiftX = 350;
    private const double MaxShiftY = 300;
    private const double MaxShiftXWalking = 450;
    private const double MaxShiftYWalking = 350;
    // 高度比下限：光柱刚形成、被特效或人物挡住一截时框高会跳（实测转镜头后 196→137），0.7 会把同一个目标当成别的
    private const double MinHeightRatio = 0.5;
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

    /// <summary>
    /// 放下手上的目标重新挑：人被别人带着挪过（4b 接手），原来的框和现在的画面对不上了。
    /// 不算结论，不进 <see cref="Finished"/>，掉落物地图里那一件还是没捡，之后照样会去
    /// </summary>
    public void LetGo() => Current = null;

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
                UpdateLost(Current, obs, picked, lastMotion, sx, sy, facts);
            }
        }

        // 刚放弃的目标（跳过、走不过去）这一帧不再选回；其朝向此后也被忽略。
        // 画面顶上很远的光柱（框底在 MinChaseBottom 以上）不当新目标：多半不是这场的掉落物，追过去会把身边的东西丢下
        // （2026-11-29 第四轮实测第 2 次扫描：追远处山头上的一道光柱 13 秒，脚边五六件没捡）
        var selectable = candidates
            .Where(c => c != match && !IsIgnored(c.Detection.Rect, obs, sx) && c.Detection.Rect.Bottom / sy >= MinChaseBottom)
            .ToList();

        // 先捡看得见的、近的（人也是先把脚边的捡完），远的、看不见的之后转圈时再找：
        // - 正在追远处的目标，画面里出现了明显更近的掉落物；
        // - 目标被判为"被人物挡住"、要闷头往前走的时候，画面里另有任何看得见的掉落物。被挡住只是推测，常常只是检测漏了一帧：
        //   第四轮第 16 次扫描闷头走了 2.4 秒进了屋，第 20 次（一大团史莱姆）两次闷头走，右边一直看得见的一堆都没管。
        //   被挡住的目标本身就在脚边（框底 ≥ 550）时只换给同样近的，不为远处的放弃它。F 提示已经出来、正等自动拾取时不换
        if (Current is { State: PickupTargetState.Visible or PickupTargetState.Occluded, PromptSeen: false } cur
            && (cur.BehindCharacter || cur.Box.Bottom / sy < FarTargetBottom))
        {
            var curBottom = cur.Box.Bottom / sy;
            var minBottom = cur.BehindCharacter
                ? curBottom >= NearTargetBottom ? NearTargetBottom : MinChaseBottom
                : Math.Max(curBottom + NearerMargin, NearTargetBottom);
            if (selectable.Where(c => c.Detection.Rect.Bottom / sy >= minBottom).MaxBy(c => c.Detection.Rect.Bottom) is { } nearer)
            {
                facts.Add(new ScanPickFact(cur.Id, cur.State, "deferred-for-nearer"));
                Current = null;
                selectable.Remove(nearer);
                selectable.Insert(0, nearer);
            }
        }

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
        if (lastMotion.Detour || lastMotion.PitchDy != 0)
        {
            // 绕行后位置会变；抬高或放回镜头后画面整体上下移动，框底都不能和之前比：重新记基准，这一步不算有没有进展
            t.BestBottom = box.Bottom / sy;
        }
        else if (lastMotion.WalkMs > 0)
        {
            // 进展按追踪以来最近的位置算：被台阶或锅挡住时框底会一点点挪动、来回抖动（实机 508–554、393–407），不能每次都算进展
            var bottom = box.Bottom / sy;
            // 远处的物品走近时在画面上挪得慢（实测框底 140 附近每步只多 10～20 像素），按 10 像素算进展
            var closer = bottom >= t.BestBottom + (bottom < FarGiveUpBottom ? 10 : 20);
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
        t.BehindCharacter = false;
        t.Bearing = BearingOf(box, obs, sx) ?? t.Bearing;
        t.PromptSeen = obs.PickPrompt && !ForeignPrompt && IsInPickRange(box, sy);
        // 同一处可能叠着几件物品：按过交互键说明还在拾取，重新计数
        t.PromptFramesWithoutPick = !t.PromptSeen || picked ? 0 : t.PromptFramesWithoutPick + 1;

        if (t.PromptFramesWithoutPick > MaxPromptFramesWithoutPick)
        {
            Finish(t, PickupTargetState.Skipped, "prompt-without-pick", facts, ignoreBearing: true);
        }
        else if (t.StepsWithoutProgress >= FarGiveUpSteps && box.Bottom / sy < FarGiveUpBottom)
        {
            // 远处目标跑了好几步还不变近：山头上的光、对岸的东西，跳和横移也没用，直接放弃并忽略这个方向
            Finish(t, PickupTargetState.Unreachable, "far-no-progress", facts, ignoreBearing: true);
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

        // 目标正被人物挡着往前走时，出来的 F 提示多半就是它的
        if (Current == null || (!IsInPickRange(Current.Box, sy) && !Current.BehindCharacter))
        {
            _promptWithoutNearTarget++;
            ForeignPrompt |= _promptWithoutNearTarget >= 2;
        }
    }

    private void UpdateLost(PickupTarget t, ScanPickObservation obs, bool picked, ScanPickMotion lastMotion, double sx, double sy,
        List<ScanPickFact> facts)
    {
        var nearField = t.PromptSeen || t.State == PickupTargetState.NearField || t.Box.Bottom / sy >= 900;
        // 已经判为被人物挡住的，一直按这条处理到结论（期间出了 F 提示也是），不转去脚边的逻辑
        var behind = t.BehindCharacter || (!nearField && IsBehindCharacter(t, lastMotion, sx, sy));

        // 自动拾取常在目标消失的前一次观察就按了交互键（实机 2026-11-01），所以看最近两次观察。
        // 只有在拾取距离附近消失、或者被人物挡着往前跑了够久（约一半的跑动预算）才算拾取；
        // 刚消失时按到的交互键多半属于路过的另一件物品
        var ranLongEnough = behind && t.LostFrames + 1 >= BehindCharacterFrames(t.Box.Bottom / sy) / 2;
        if (t.ObservationsSincePick <= 1 && (nearField || ranLongEnough || IsInPickRange(t.Box, sy)))
        {
            Finish(t, PickupTargetState.Acquired, picked ? "autopick" : "autopick-just-before", facts);
            return;
        }

        t.LostFrames++;

        // 被人物挡住：继续往前走，直到 F 提示出来（停下等自动拾取）或者目标重新露出来；
        // 一直没有提示、也没再露出来（多半走偏了），走够一段就当作到了脚边，交给原地抬高镜头的找回
        if (behind)
        {
            if (!t.BehindCharacter)
            {
                t.BehindCharacter = true;
                t.State = PickupTargetState.Occluded;
                facts.Add(new ScanPickFact(t.Id, PickupTargetState.Occluded, "behind-character"));
            }

            if (obs.PickPrompt && !ForeignPrompt)
            {
                // 提示出来了但自动拾取一直不按：不是白名单里的东西，跳过
                t.PromptSeen = true;
                t.PromptFramesWithoutPick = picked ? 0 : t.PromptFramesWithoutPick + 1;
                if (t.PromptFramesWithoutPick > MaxPromptFramesWithoutPick)
                {
                    Finish(t, PickupTargetState.Skipped, "prompt-without-pick", facts, ignoreBearing: true);
                }

                return;
            }

            t.PromptSeen = false;
            if (t.LostFrames > BehindCharacterFrames(t.Box.Bottom / sy))
            {
                t.BehindCharacter = false;
                t.State = PickupTargetState.NearField;
                t.LostFrames = 0;
                facts.Add(new ScanPickFact(t.Id, PickupTargetState.NearField, "passed-behind-character"));
            }

            return;
        }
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

    /// <summary>
    /// 目标是不是因为我们刚走近或转镜头，钻到了人物身后：按上一步动作预测它的横向位置，落在人物挡住的范围里。
    /// 原地没动时消失不算（那是特效或召唤物挡住，照旧短暂等待）
    /// </summary>
    private static bool IsBehindCharacter(PickupTarget t, ScanPickMotion lastMotion, double sx, double sy)
    {
        if (lastMotion.WalkMs <= 0 && lastMotion.TurnDx == 0)
        {
            return false;
        }

        var predictedX = (CenterX(t.Box) - lastMotion.TurnDx / t.UnitsPerPixel * sx) / sx;
        return Math.Abs(predictedX - 960) <= BehindCharacterHalfWidth && t.Box.Bottom / sy >= BehindCharacterMinBottom;
    }

    /// <summary>
    /// 被人物挡住后，没有 F 提示、目标也没再露出来时最多继续走几次观察（每次约 0.15 秒），是走偏了的兜底：远的要多走一会儿。
    /// 实测框底 390 左右的目标跑 1～1.5 秒后自动拾取才按键，这里给到约 1.5 秒。
    /// 原来给到约 2.4 秒，第四轮第 16 次扫描闷头走进了屋，回头被墙挡住，屋外的掉落物再也看不到
    /// </summary>
    /// <param name="bottom1080">消失前的框底（1080p）</param>
    private static int BehindCharacterFrames(double bottom1080) => bottom1080 switch
    {
        < 400 => 10,
        < 550 => 7,
        _ => 5,
    };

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

        // 抬高镜头（往下看）后画面往上移、放回时往下移：按俯仰量预测纵向位置，门限不放宽。
        // 原来按每单位 2.6 像素放宽、并且抬镜头时不查"变远"，结果把远处另一根光柱认成了同一个目标（2026-11-29 第四轮实测）
        var pitchShift = lastMotion.PitchDy * PitchPixelsPerUnit * sy;
        var predictedCenterY = CenterY(t.Box) - pitchShift;
        var predictedBottom = t.Box.Bottom - pitchShift;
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

            // 被人物挡着往前跑的期间：目标再出现时多半已经到了人物脚下（框底更低、框更高），
            // 只要还在人物这一列、没有变远就认作同一个，不按平时的位移和高度门限
            if (t.BehindCharacter)
            {
                var offCentre = Math.Abs(CenterX(r) / sx - 960);
                if (offCentre <= BehindCharacterHalfWidth + 50 && (r.Bottom - predictedBottom) / sy >= -20
                                                               && offCentre / maxShiftX < bestDistance)
                {
                    best = c;
                    bestDistance = offCentre / maxShiftX;
                }

                continue;
            }

            var dy = Math.Abs(CenterY(r) - predictedCenterY) / sy;
            var heightRatio = (double)r.Height / t.Box.Height;
            if (dx > maxShiftX || dy > maxShiftY || heightRatio < MinHeightRatio || heightRatio > maxHeightRatio)
            {
                continue;
            }

            // 朝目标走动后它不会明显变远：目标被拾取后，旁边更远的另一根光柱不能顶替它（实机 2026-11-01 23:19 第 2 轮）。
            // 抬了镜头时按预测位置比
            if (walking && (r.Bottom - predictedBottom) / sy < -MaxRecedeWhileWalking)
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
