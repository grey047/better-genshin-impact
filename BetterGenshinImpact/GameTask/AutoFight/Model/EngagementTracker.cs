using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 接敌判断：只看画面，不动键鼠。每一帧回答"怪在哪个方向""有没有进展""是不是在高处打不到"，
/// 并记下最近看到敌人的世界方位，供战后拾取先看"怪死在哪"。
/// </summary>
/// <remarks>
/// 规则来自 2026-11-27 两批人工录制的实测，见 Docs/design/auto-fight-engagement.md 第 4、5 节：
/// <list type="bullet">
/// <item>方向优先级：首领战且有伤害数字时用伤害数字聚集的位置；否则 普通血条 → 环上指示标 → 怪物模型看到的怪（开了才有，只用来转向）；</item>
/// <item>进展：普通怪看伤害数字，首领看首领血条 4 秒中位数是否继续下降；</item>
/// <item>在高处：没有普通血条，环上的指示标都在顶部（顶部表示上方，不是正前方）。</item>
/// </list>
/// 指示标的含义（用户 11-24 确认、11-29 再次纠正）：没有遮挡时面前的怪一定看得到血条；箭头指的是看不到的怪，
/// 左右就是左右，下方是身后，上方是高处。
/// 一场战斗用一个实例，按时间顺序调用 <see cref="Update"/>。
/// </remarks>
public sealed class EngagementTracker
{
    /// <summary>参数</summary>
    public EngagementTrackerOptions Options { get; }

    /// <summary>首领血条宽度采样（时间, 宽度），只保留中位数时间窗内的</summary>
    private readonly Queue<(double Time, int Width)> _bossSamples = new();

    /// <summary>最近看到的敌人世界方位（时间, 世界方位）</summary>
    private readonly Queue<(double Time, double WorldBearing)> _enemyBearings = new();

    /// <summary>首次看到敌人的时间</summary>
    private double? _firstSignalTime;

    /// <summary>最近一次伤害数字的时间</summary>
    private double? _lastHitTime;

    /// <summary>最近一次首领血条进展的时间</summary>
    private double? _lastBossProgressTime;

    /// <summary>首领血条中位数到目前为止的最低值</summary>
    private int? _bossBestMedian;

    /// <summary>最近一次看到首领血条的时间</summary>
    private double? _lastBossSeenTime;

    /// <summary>最近一次"有敌人迹象或有伤害数字"的时间，判断怪是不是已经打完了</summary>
    private double? _lastActiveTime;

    /// <summary>当前目标（最近看到的、可以冲过去的普通血条），被挡住时保留为记忆</summary>
    private EngagementTarget? _target;

    /// <summary>目标开始连续够不着的时间；够得着或目标丢失后清空</summary>
    private double? _outOfReachSince;

    /// <summary>上一帧读出的镜头朝向和时间，用来判断镜头是否在快速转动</summary>
    private (double Time, double Yaw)? _lastYaw;

    /// <summary>最后一次看到怪的世界方位，怪看不见以后先朝这里找</summary>
    private EngagementSighting? _lastSighting;

    public EngagementTracker(EngagementTrackerOptions? options = null)
    {
        Options = options ?? new EngagementTrackerOptions();
    }

    /// <summary>
    /// 处理一帧观测，返回本帧的判断结果
    /// </summary>
    /// <param name="obs">本帧观测</param>
    public EngagementState Update(EngagementObservation obs)
    {
        var t = obs.Time;

        // 1. 过滤：普通血条去掉顶部首领血条和低置信度；指示标只认环上的高置信度框
        var bars = obs.HealthBars
            .Where(b => b.Confidence >= Options.HealthBarMinConfidence && CenterY(b.Rect) >= Options.HealthBarMinCenterY)
            .ToList();
        var indicatorBearings = obs.Indicators
            .Where(b => b.Confidence >= Options.IndicatorMinConfidence)
            .Select(b => IndicatorBearing(b.Rect))
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();
        var bossVisible = obs.BossBarWidth.HasValue;

        // 怪物模型的怪：置信度够、没有压在角色身上（v7 会把怪血条下面的角色也框成怪）。分不出远近，不算敌人迹象，只在没有别的方向时用来转向
        var players = (obs.Players ?? [])
            .Where(p => p.Confidence >= Options.EnemyBodyMinConfidence)
            .ToList();
        var bodies = (obs.Enemies ?? [])
            .Where(e => e.Confidence >= Options.EnemyBodyMinConfidence && players.All(p => IoU(e.Rect, p.Rect) < Options.EnemyBodyPlayerIoU))
            .ToList();
        var enemySignal = bars.Count > 0 || indicatorBearings.Count > 0 || bossVisible;
        if (enemySignal)
        {
            _firstSignalTime ??= t;
        }

        // 2. 进展：伤害数字；首领血条中位数继续下降
        if (obs.DamageNumbers.Count > 0)
        {
            _lastHitTime = t;
        }

        int? bossMedian = null;
        if (obs.BossBarWidth is { } width)
        {
            _lastBossSeenTime = t;
            _bossSamples.Enqueue((t, width));
            while (_bossSamples.Count > 0 && _bossSamples.Peek().Time < t - Options.BossMedianWindow)
            {
                _bossSamples.Dequeue();
            }

            bossMedian = Median(_bossSamples.Select(s => s.Width));
            if (_bossBestMedian is null)
            {
                // 第一次看到首领血条：作为起点，不算进展
                _bossBestMedian = bossMedian;
            }
            else if (bossMedian <= _bossBestMedian - Options.BossMinDrop)
            {
                _bossBestMedian = bossMedian;
                _lastBossProgressTime = t;
            }
        }

        var bossFight = _lastBossSeenTime is { } seen && t - seen <= Options.BossFightHold;

        // 3. 方向：首领战中有伤害数字时优先用伤害数字聚集位置（首领头上没有普通血条，
        //    而它召唤的小怪会带来指示标，2026-11-28 回放里优先用指示标时常指向小怪）；
        //    其余情况按 普通血条 → 环上指示标 → 怪物模型看到的怪（只在什么都没有时用，见 EngagementDirectionSource.EnemyBody）
        var source = EngagementDirectionSource.None;
        double? bearing = null;
        if (bossFight && obs.DamageNumbers.Count > 0)
        {
            source = EngagementDirectionSource.DamageCluster;
            var area = obs.DamageNumbers.Sum(r => (double)r.Width * r.Height);
            var cx = obs.DamageNumbers.Sum(r => CenterX(r) * r.Width * r.Height) / Math.Max(1, area);
            bearing = ScreenBearing(cx);
        }
        else if (bars.Count > 0)
        {
            var target = bars.MinBy(b => Math.Abs(CenterX(b.Rect) - Options.AimX) + Math.Abs(CenterY(b.Rect) - Options.AimY));
            var front = ScreenBearing(CenterX(target.Rect));
            if (CenterY(target.Rect) >= Options.BehindLineY && Math.Abs(CenterX(target.Rect) - Options.AimX) <= Options.BehindHalfWidth)
            {
                // 怪站在镜头和角色之间：相对角色朝向是在背后，左右与画面相反
                source = EngagementDirectionSource.HealthBarBehind;
                bearing = Wrap180(180 - front);
            }
            else
            {
                source = EngagementDirectionSource.HealthBar;
                bearing = front;
            }
        }
        else if (indicatorBearings.Count > 0)
        {
            // 箭头指的是看不到的怪：左、右、下方的箭头要往那边转，取转身角度最小的一个（用当帧的，不取平均）；
            // 都在顶部时是怪在高处，方位只作记录
            source = EngagementDirectionSource.Indicator;
            var turnable = indicatorBearings.Where(b => Math.Abs(b) > Options.IndicatorAboveDegrees).ToList();
            bearing = turnable.Count > 0 ? turnable.MinBy(Math.Abs) : indicatorBearings.MinBy(Math.Abs);
        }
        else if (bodies.Count > 0)
        {
            // 只有怪物模型看到怪：取离准星最近的一只
            var body = bodies.MinBy(b => Math.Abs(CenterX(b.Rect) - Options.AimX) + Math.Abs(CenterY(b.Rect) - Options.AimY));
            source = EngagementDirectionSource.EnemyBody;
            bearing = ScreenBearing(CenterX(body.Rect));
        }

        double? world = bearing is { } b2 && obs.CameraYaw is { } yaw ? Wrap360(yaw + b2) : null;

        // 镜头在快速转动（持续索敌转圈、转身）：画面拖影、小地图朝向滞后，这一帧的世界方位不记，也不更新冲刺目标
        var rotating = false;
        if (obs.CameraYaw is { } yawNow2)
        {
            rotating = _lastYaw is { } last && t - last.Time <= Options.RotatingMaxFrameGap
                                            && Math.Abs(Wrap180(yawNow2 - last.Yaw)) > Options.RotatingYawDelta;
            _lastYaw = (t, yawNow2);
        }

        if (!rotating && world is { } w && source is EngagementDirectionSource.HealthBar or EngagementDirectionSource.HealthBarBehind)
        {
            _enemyBearings.Enqueue((t, w));
        }

        while (_enemyBearings.Count > 0 && _enemyBearings.Peek().Time < t - Options.EnemyBearingHistory)
        {
            _enemyBearings.Dequeue();
        }

        // 4. 在高处：本帧只有指示标，而且都在环顶部（顶部表示上方）
        var elevated = source == EngagementDirectionSource.Indicator && Math.Abs(bearing!.Value) <= Options.IndicatorAboveDegrees;

        // 4.5 最后一次看到怪的方位：除了顶部的箭头（怪在高处，走过去也打不到），哪种来源都记；镜头在快速转动时方位不可信，不记
        if (!rotating && !elevated && world is { } seenWorld)
        {
            _lastSighting = new EngagementSighting(t, seenWorld, source);
        }

        // 5. 汇总进展：首领战看首领血条，否则看伤害数字
        var lastProgress = bossFight ? _lastBossProgressTime : _lastHitTime;
        double? withoutProgress = lastProgress is { } lp ? t - lp : _firstSignalTime is { } first ? t - first : null;

        // 6. 冲刺目标：选画面里最近的普通血条并记住世界方位；被挡住时在容忍时长内沿用记忆，"够不着"的计时不断。
        //    镜头在快速转动时不选（2026-11-29 第 9 场转圈时扫到的血条算出的方位和怪实际方位差了 120° 以上）
        var candidate = rotating ? null : SelectTarget(bars, obs.CameraYaw, t);
        if (candidate != null)
        {
            _target = candidate;
            _outOfReachSince = candidate.InReach ? null : _outOfReachSince ?? t;
        }
        else if (_target != null && t - _target.SeenTime > Options.TargetOcclusionTolerance)
        {
            _outOfReachSince = null;
        }

        // 7. 安静时长：有敌人迹象或有伤害数字就算"还有动静"
        if (enemySignal || obs.DamageNumbers.Count > 0)
        {
            _lastActiveTime = t;
        }

        // 8. 玩家框：取最高的一个，作为镜头远近和俯仰的标尺（镜头沉到低处、贴近角色时玩家框变高）
        Rect? player = players.Count > 0 ? players.MaxBy(p => p.Rect.Height).Rect : null;

        return new EngagementState(t, source, bearing, world, enemySignal, bossFight,
            lastProgress.HasValue, lastProgress, withoutProgress, elevated,
            bossMedian ?? (bossFight ? _bossBestMedian : null),
            _lastActiveTime is { } active ? t - active : null,
            _target,
            _outOfReachSince is { } since ? t - since : null,
            rotating,
            _lastSighting,
            player,
            obs.Players != null);
    }

    /// <summary>
    /// 角度的圆周平均和一致程度（合向量长度，0～1，越接近 1 越集中）
    /// </summary>
    /// <param name="degrees">角度（度）</param>
    public static (double Mean, double Consistency) CircularMean(IEnumerable<double> degrees)
    {
        double x = 0, y = 0;
        var n = 0;
        foreach (var d in degrees)
        {
            var r = d * Math.PI / 180;
            x += Math.Cos(r);
            y += Math.Sin(r);
            n++;
        }

        if (n == 0)
        {
            return (0, 0);
        }

        return (Wrap360(Math.Atan2(y, x) * 180 / Math.PI), Math.Sqrt(x * x + y * y) / n);
    }

    /// <summary>
    /// 从本帧的普通血条里选冲刺目标：只看前方 <see cref="EngagementTrackerOptions.TargetMaxBearing"/> 以内、不在角色背后的；
    /// 小怪和大怪按各自的"够得着长度"折算后，取最近（折算后最长）的一个。没有时返回 null。
    /// </summary>
    /// <param name="bars">已过滤的普通血条</param>
    /// <param name="yaw">镜头朝向，没有时世界方位为 null</param>
    /// <param name="t">本帧时间</param>
    private EngagementTarget? SelectTarget(IReadOnlyList<EngagementBox> bars, double? yaw, double t)
    {
        EngagementTarget? best = null;
        var bestScore = 0.0;
        foreach (var bar in bars)
        {
            var r = bar.Rect;
            if (r.Height <= 0)
            {
                continue;
            }

            // 怪站在镜头和角色之间时，往前冲是远离它，不当作冲刺目标
            if (CenterY(r) >= Options.BehindLineY && Math.Abs(CenterX(r) - Options.AimX) <= Options.BehindHalfWidth)
            {
                continue;
            }

            var bearing = ScreenBearing(CenterX(r));
            if (Math.Abs(bearing) > Options.TargetMaxBearing)
            {
                continue;
            }

            var elite = IsElite(r);
            var score = (double)r.Width / ReachLength(elite);
            if (best == null || score > bestScore)
            {
                bestScore = score;
                best = new EngagementTarget(t, bearing, yaw is { } y ? Wrap360(y + bearing) : null,
                    r.Width, r.Height, elite, r.Width >= ReachLength(elite));
            }
        }

        return best;
    }

    /// <summary>血条"长 ÷ 高"达到阈值算大怪（精英）</summary>
    /// <param name="bar">血条外接框（1080P）</param>
    public bool IsElite(Rect bar) => bar.Height > 0 && (double)bar.Width / bar.Height >= Options.EliteLengthRatio;

    /// <summary>对应类别"够得着"的血条长度</summary>
    /// <param name="elite">是否为大怪</param>
    public int ReachLength(bool elite) => elite ? Options.EliteReachLength : Options.NormalReachLength;

    /// <summary>冲刺接近时对应类别"可以停下"的血条长度</summary>
    /// <param name="elite">是否为大怪</param>
    public int StopLength(bool elite) => elite ? Options.EliteStopLength : Options.NormalStopLength;

    /// <summary>
    /// 最近一段时间内看到的敌人世界方位，按 20° 聚成几簇，返回每簇最后一次的方位，供战后拾取先看这些方向
    /// </summary>
    /// <param name="now">当前时间（秒）</param>
    /// <param name="window">回看时长（秒）</param>
    public IReadOnlyList<double> RecentEnemyWorldBearings(double now, double window)
    {
        var clusters = new List<double>();
        foreach (var (_, bearing) in _enemyBearings.Where(e => e.Time >= now - window).Reverse())
        {
            if (clusters.All(c => Math.Abs(Wrap180(c - bearing)) > 20))
            {
                clusters.Add(bearing);
            }
        }

        return clusters;
    }

    /// <summary>
    /// 最后一次看到敌人之前 <paramref name="window"/> 秒内的世界方位（聚簇方式同 <see cref="RecentEnemyWorldBearings"/>），
    /// 即"怪大概死在哪"。战斗结束检测要花时间，最后一次看到敌人往往在结束前几秒，所以按最后一次看到的时间往回算。没看到过敌人时为空
    /// </summary>
    /// <param name="window">回看时长（秒）</param>
    public IReadOnlyList<double> FinalEnemyWorldBearings(double window) =>
        _enemyBearings.Count == 0 ? [] : RecentEnemyWorldBearings(_enemyBearings.Last().Time, window);

    /// <summary>
    /// 从红色血条连通域里找顶部首领血条，返回红色部分宽度；没有时返回 null。
    /// 首领血条按左端位置认，不按宽度认：血少时宽度会很小。特效盖住左端时这一帧读不出，返回 null。
    /// </summary>
    /// <param name="bloodBars">整图范围内的红色血条连通域（1080P）</param>
    public int? FindBossBarWidth(IEnumerable<Rect> bloodBars)
    {
        var widths = bloodBars
            .Where(r => Math.Abs(r.X - Options.BossBarLeft) <= Options.BossBarTolerance
                        && Math.Abs(r.Y - Options.BossBarTop) <= Options.BossBarTolerance
                        && r.Height is >= 5 and <= 12)
            .Select(r => r.Width)
            .ToList();
        return widths.Count > 0 ? widths.Max() : null;
    }

    /// <summary>
    /// 指示标框 → 相对镜头的方位角；不在环上时返回 null
    /// </summary>
    /// <param name="rect">指示标外接框（1080P）</param>
    public double? IndicatorBearing(Rect rect) => IndicatorBearing(rect, Options);

    /// <summary>
    /// 指示标框 → 相对镜头的方位角（0 为环顶部，顺时针为正）；不在环上时返回 null。敌人表也用这一份
    /// </summary>
    /// <param name="rect">指示标外接框（1080P）</param>
    /// <param name="options">环的几何参数</param>
    public static double? IndicatorBearing(Rect rect, EngagementTrackerOptions options)
    {
        var nx = (CenterX(rect) - options.RingCenterX) / options.RingRadiusX;
        var ny = (CenterY(rect) - options.RingCenterY) / options.RingRadiusY;
        var r = Math.Sqrt(nx * nx + ny * ny);
        if (Math.Abs(r - 1) > options.RingTolerance)
        {
            return null;
        }

        return Math.Atan2(nx, -ny) * 180 / Math.PI;
    }

    /// <summary>画面水平位置 → 相对镜头的近似方位角（度）</summary>
    /// <param name="x">画面 X（1080P）</param>
    public double ScreenBearing(double x) => ScreenBearing(x, Options);

    /// <summary>画面水平位置 → 相对镜头的近似方位角（度），敌人表也用这一份</summary>
    /// <param name="x">画面 X（1080P）</param>
    /// <param name="options">瞄准点和焦距</param>
    public static double ScreenBearing(double x, EngagementTrackerOptions options) =>
        Math.Atan((x - options.AimX) / options.FocalPixels) * 180 / Math.PI;

    /// <summary>角度归一到 (-180, 180]</summary>
    public static double Wrap180(double degrees)
    {
        var d = ((degrees + 180) % 360 + 360) % 360 - 180;
        return d == -180 ? 180 : d;
    }

    /// <summary>角度归一到 [0, 360)</summary>
    public static double Wrap360(double degrees) => (degrees % 360 + 360) % 360;

    /// <summary>两个外接框的交并比</summary>
    internal static double IoU(Rect a, Rect b)
    {
        var w = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));
        var h = Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        var inter = (double)w * h;
        var union = (double)a.Width * a.Height + (double)b.Width * b.Height - inter;
        return union > 0 ? inter / union : 0;
    }

    /// <summary>外接框中心 X</summary>
    private static double CenterX(Rect r) => r.X + r.Width / 2.0;

    /// <summary>外接框中心 Y</summary>
    private static double CenterY(Rect r) => r.Y + r.Height / 2.0;

    /// <summary>整数中位数（偶数个时取较小的中间值）</summary>
    private static int Median(IEnumerable<int> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[(sorted.Count - 1) / 2];
    }
}
