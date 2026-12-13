using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 敌人表：每只怪一条记录，把血条、怪物模型的身体框、环上的箭头、伤害数字关联到同一只怪上（v5 设计 5.1）。
/// 只看画面，不动键鼠；一场战斗一个实例，在接敌监视循环里按时间顺序调用 <see cref="Update"/>。
/// </summary>
/// <remarks>
/// 关联规则：
/// <list type="number">
/// <item>血条配身体框：血条在框上方、横向落在框里（略放宽）就是同一只怪；顶部血条（中心 Y &lt; 120）下面有身体框的，是离得很近的高个子怪，
///       不再当首领血条区滤掉（原来精英怪贴近时头顶血条整个被丢，模型只框到身体）；特写血条（颜色识别，放大后钉在顶部）没有身体框也算；</item>
/// <item>帧与帧之间按世界方位（小地图朝向 + 画面偏移）跟踪，镜头转动不影响；</item>
/// <item>箭头并入画面外的怪（按世界方位），找不到就新建一只画面外的怪；箭头在环顶部 = 怪在高处；</item>
/// <item>伤害数字落在哪只怪的框附近就记给它（还不分前台后台）；</item>
/// <item>看到过血条、箭头或被打中的怪算"已仇恨"；只有模型看到的怪不算（可能是远处还没发现角色的怪，用户 12-08 的顾虑）；</item>
/// <item>已仇恨的怪在镜头还对着它时 1.5 秒（只算主界面时间）不见了 → 死亡，记下方位；镜头转开了 → 暂时看不到，8 秒后作废。</item>
/// </list>
/// 第 1 步只做影子记录（写进诊断记录、离线回放），第 2 步的战斗状态判断用 <see cref="EnemyTableSnapshot.LastAliveTime"/>。
/// </remarks>
public sealed class EnemyTable
{
    /// <summary>参数</summary>
    public EnemyTableOptions Options { get; }

    /// <summary>画面几何（瞄准点、焦距、箭头环），和接敌判断共用</summary>
    private readonly EngagementTrackerOptions _geometry;

    /// <summary>特写血条往下多高（像素）算打在这只怪身上：它的身体占了大半个画面</summary>
    private const int CloseUpHitHeight = 800;

    /// <summary>当前的记录（含暂时看不到的和刚死的）</summary>
    private readonly List<Track> _tracks = [];

    /// <summary>下一条记录的编号</summary>
    private int _nextId = 1;

    /// <summary>上一帧的时间，用来累计主界面时间</summary>
    private double? _lastTime;

    /// <summary>最近一次"还有已仇恨的怪"的证据时间</summary>
    private double? _lastAliveTime;

    /// <summary>最近一次伤害数字的时间</summary>
    private double? _lastHitTime;

    /// <summary>
    /// 创建敌人表
    /// </summary>
    /// <param name="geometry">画面几何（和接敌判断共用）</param>
    /// <param name="options">参数，为 null 时用默认值</param>
    public EnemyTable(EngagementTrackerOptions? geometry = null, EnemyTableOptions? options = null)
    {
        _geometry = geometry ?? new EngagementTrackerOptions();
        Options = options ?? new EnemyTableOptions();
    }

    /// <summary>
    /// 处理一帧
    /// </summary>
    /// <param name="input">本帧输入</param>
    /// <returns>本帧的敌人表</returns>
    public EnemyTableSnapshot Update(EnemyTableInput input)
    {
        var obs = input.Observation;
        var t = obs.Time;
        var dt = _lastTime is { } last ? Math.Clamp(t - last, 0, 1) : 0;
        _lastTime = t;
        foreach (var track in _tracks)
        {
            track.BeginFrame();
        }

        // 1. 过滤：玩家框、不压在玩家身上的怪框、置信度够的血条
        var players = (obs.Players ?? []).Where(p => p.Confidence >= Options.BodyMinConfidence).ToList();
        // 怪框先按较低门槛收下，配不上血条的再按正常门槛筛（见 BuildUnits）
        var bodyBoxes = (obs.Enemies ?? [])
            .Where(e => e.Confidence >= Math.Min(Options.PairedBodyMinConfidence, Options.BodyMinConfidence)
                        && players.All(p => EngagementTracker.IoU(e.Rect, p.Rect) < Options.BodyPlayerIoU))
            .ToList();
        var bodies = bodyBoxes.Select(e => e.Rect).ToList();
        var bodyConfident = bodyBoxes.Select(e => e.Confidence >= Options.BodyMinConfidence).ToList();
        var bars = obs.HealthBars.Where(b => b.Confidence >= Options.BarMinConfidence).Select(b => b.Rect).ToList();

        // 1.5 特写血条：和 YOLO 看到的同一条不重复加；加进来以后照样先配身体框，配不上就单独算一只贴脸的怪
        int? closeUp = null;
        if (obs.CloseUpBar is { } near)
        {
            var same = bars.FindIndex(b => CenterY(b) < Options.TopBarCenterY && b.Left < near.Right && b.Right > near.Left);
            closeUp = same >= 0 ? same : bars.Count;
            if (same < 0)
            {
                bars.Add(near);
            }
        }

        // 2. 血条配身体框，得到本帧画面里的"观测单元"（一只怪一个）
        var units = BuildUnits(bars, bodies, bodyConfident, closeUp, out var barsWithBody, out var topBars, out var topBarsWithBody, out var unpairedTopBars);
        var yaw = obs.CameraYaw;
        foreach (var unit in units)
        {
            unit.World = yaw is { } y ? EngagementTracker.Wrap360(y + EngagementTracker.ScreenBearing(unit.ScreenX, _geometry)) : null;
        }

        // 3. 观测单元并入已有记录（按世界方位，读不出朝向时按画面位置），并不进去的新建
        MatchUnits(units, t, input.Rotating);

        // 4. 箭头：并入画面外的怪，找不到就新建；读不出朝向时只算"还有怪"的证据
        var arrows = obs.Indicators
            .Where(b => b.Confidence >= _geometry.IndicatorMinConfidence)
            .Select(b => EngagementTracker.IndicatorBearing(b.Rect, _geometry))
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();
        if (yaw is { } yawForArrows)
        {
            MatchArrows(arrows, yawForArrows, t);
        }

        // 5. 伤害数字：记给框附近的那只怪
        if (obs.DamageNumbers.Count > 0)
        {
            _lastHitTime = t;
            AssignHits(obs.DamageNumbers, t);
        }

        // 6. 没看到的记录：累计看不到的主界面时间，判死亡、暂时看不到、过期
        AgeTracks(t, dt, input, yaw);

        // 7. "还有已仇恨的怪"的证据：已仇恨的怪本帧看得到、有箭头、有首领血条、有伤害数字，或者有没配上框的顶部血条（也是血条）
        var alive = _tracks.Any(k => k.SeenThisFrame && k.Engaged) || arrows.Count > 0 || obs.BossBarWidth.HasValue
                    || obs.DamageNumbers.Count > 0 || unpairedTopBars > 0;
        if (alive && input.MainUi)
        {
            _lastAliveTime = t;
        }

        return new EnemyTableSnapshot(t, _tracks.Select(k => k.View(t)).ToList(), bars.Count, barsWithBody, topBars, topBarsWithBody,
            obs.BossBarWidth.HasValue, obs.Enemies != null, _lastAliveTime, _lastHitTime);
    }

    /// <summary>
    /// 死了的怪的方位（度，最近死的在前），供战后拾取先看这些方向
    /// </summary>
    public IReadOnlyList<double> DeathBearings() => _tracks
        .Where(k => k is { State: EnemyTrackState.Dead, World: not null })
        .OrderByDescending(k => k.DeathTime)
        .Select(k => k.World!.Value)
        .ToList();

    /// <summary>
    /// 血条配身体框：血条在框上方、横向落在框里（略放宽）。贪心按距离配，一个框最多配一个血条。
    /// 置信度不够正常门槛的框只有配上血条才用。<paramref name="closeUp"/> 是特写血条的序号（没有时为 null），配不上身体框也是一只怪
    /// </summary>
    private List<Unit> BuildUnits(List<Rect> bars, List<Rect> bodies, List<bool> bodyConfident, int? closeUp, out int barsWithBody, out int topBars, out int topBarsWithBody,
        out int unpairedTopBars)
    {
        var pairs = new List<(int Bar, int Body, double Cost)>();
        for (var i = 0; i < bars.Count; i++)
        {
            for (var j = 0; j < bodies.Count; j++)
            {
                if (BarFitsBody(bars[i], bodies[j]) is { } cost)
                {
                    pairs.Add((i, j, cost));
                }
            }
        }

        var barOf = new int?[bodies.Count];
        var barUsed = new bool[bars.Count];
        foreach (var (bar, body, _) in pairs.OrderBy(p => p.Cost))
        {
            if (barUsed[bar] || barOf[body] != null)
            {
                continue;
            }

            barUsed[bar] = true;
            barOf[body] = bar;
        }

        var units = new List<Unit>();
        barsWithBody = 0;
        topBarsWithBody = 0;
        for (var j = 0; j < bodies.Count; j++)
        {
            Rect? bar = barOf[j] is { } i ? bars[i] : null;
            if (bar == null && !bodyConfident[j])
            {
                continue;
            }

            var top = bar is { } b && CenterY(b) < Options.TopBarCenterY;
            if (bar != null)
            {
                barsWithBody++;
                if (top)
                {
                    topBarsWithBody++;
                }
            }

            units.Add(new Unit(bodies[j], bar, top, CenterX(bodies[j]), Inflate(bodies[j], 30)));
        }

        // 没配上框的血条：顶部的当首领血条区（不建记录，但仍算"还有怪"），其余单独成一只怪，命中范围是血条下方一块
        topBars = bars.Count(b => CenterY(b) < Options.TopBarCenterY);
        unpairedTopBars = 0;
        for (var i = 0; i < bars.Count; i++)
        {
            if (barUsed[i])
            {
                continue;
            }

            var b = bars[i];
            if (i == closeUp)
            {
                // 特写血条下面就是怪的身体，占了大半个画面：算贴脸的怪（和有身体框的顶部血条一样，移动规则当作够得着）
                units.Add(new Unit(null, b, true, CenterX(b), new Rect(b.X - 50, b.Y, b.Width + 100, CloseUpHitHeight)));
                continue;
            }

            if (CenterY(b) < Options.TopBarCenterY)
            {
                unpairedTopBars++;
                continue;
            }

            units.Add(new Unit(null, b, false, CenterX(b), new Rect(b.X - 50, b.Y, b.Width + 100, b.Height + 200)));
        }

        return units;
    }

    /// <summary>血条能不能配这个身体框；能配时返回代价（横向偏差，像素），不能时返回 null</summary>
    private double? BarFitsBody(Rect bar, Rect body)
    {
        var cx = CenterX(bar);
        var slack = body.Width * Options.BarBodySideSlack;
        if (cx < body.Left - slack || cx > body.Right + slack)
        {
            return null;
        }

        var above = Math.Max(Options.BarBodyAboveMinPixels, body.Height * Options.BarBodyAboveRatio);
        if (bar.Bottom < body.Top - above || bar.Bottom > body.Top + body.Height * Options.BarBodyBelowRatio)
        {
            return null;
        }

        return Math.Abs(cx - CenterX(body)) + Math.Abs(bar.Bottom - body.Top) * 0.5;
    }

    /// <summary>
    /// 观测单元并入已有记录：按世界方位（读不出朝向时按上一帧的画面位置），贪心取差最小的；并不进去的新建
    /// </summary>
    private void MatchUnits(List<Unit> units, double t, bool rotating)
    {
        var pairs = new List<(Unit Unit, Track Track, double Cost)>();
        foreach (var unit in units)
        {
            foreach (var track in _tracks)
            {
                if (track.State == EnemyTrackState.Dead && t - (track.DeathTime ?? t) > Options.ReviveSeconds)
                {
                    continue;
                }

                if (UnitCost(unit, track, t, rotating) is { } cost)
                {
                    pairs.Add((unit, track, cost));
                }
            }
        }

        var used = new HashSet<Unit>();
        foreach (var (unit, track, _) in pairs.OrderBy(p => p.Cost))
        {
            if (used.Contains(unit) || track.SeenThisFrame)
            {
                continue;
            }

            used.Add(unit);
            track.Observe(unit, t, rotating);
        }

        foreach (var unit in units.Where(u => !used.Contains(u)))
        {
            var track = new Track(_nextId++);
            track.Observe(unit, t, rotating);
            _tracks.Add(track);
        }
    }

    /// <summary>观测单元和记录的关联代价（度）；超出门限时为 null</summary>
    private double? UnitCost(Unit unit, Track track, double t, bool rotating)
    {
        if (unit.World is { } world && track.World is { } known)
        {
            var diff = Math.Abs(EngagementTracker.Wrap180(world - known));
            var gate = rotating ? Options.RotatingMatchDegrees
                : t - track.LastSeen <= Options.RecentSeconds ? Options.MatchDegrees : Options.LostMatchDegrees;
            // 离得很近的大怪在画面里很宽，中心随动作晃得多：门限加上框的半宽对应的角度
            if (unit.Body is { } body)
            {
                gate += Math.Atan(body.Width / 2.0 / _geometry.FocalPixels) * 180 / Math.PI * 0.5;
            }

            return diff <= gate ? diff : null;
        }

        // 读不出朝向：只和上一帧在画面里的位置比（150 像素以内），换算成大致的角度
        if (track.LastScreenX is { } x && t - track.LastSeen <= Options.RecentSeconds)
        {
            var dx = Math.Abs(unit.ScreenX - x);
            return dx <= 150 ? dx * 0.08 : null;
        }

        return null;
    }

    /// <summary>箭头并入画面外的怪（本帧没在画面里看到的），按世界方位贪心配；并不进去的新建一只画面外的怪</summary>
    private void MatchArrows(List<double> arrows, double yaw, double t)
    {
        var pairs = new List<(int Arrow, Track Track, double Cost)>();
        for (var i = 0; i < arrows.Count; i++)
        {
            var world = EngagementTracker.Wrap360(yaw + arrows[i]);
            foreach (var track in _tracks.Where(k => !k.SeenThisFrame && k.State != EnemyTrackState.Dead && k.World != null))
            {
                var diff = Math.Abs(EngagementTracker.Wrap180(world - track.World!.Value));
                if (diff <= Options.ArrowMatchDegrees)
                {
                    pairs.Add((i, track, diff));
                }
            }
        }

        var used = new bool[arrows.Count];
        foreach (var (arrow, track, _) in pairs.OrderBy(p => p.Cost))
        {
            if (used[arrow] || track.SeenThisFrame)
            {
                continue;
            }

            used[arrow] = true;
            track.ObserveArrow(EngagementTracker.Wrap360(yaw + arrows[arrow]), Math.Abs(arrows[arrow]) <= Options.ArrowAboveDegrees, t);
        }

        for (var i = 0; i < arrows.Count; i++)
        {
            if (used[i])
            {
                continue;
            }

            var track = new Track(_nextId++);
            track.ObserveArrow(EngagementTracker.Wrap360(yaw + arrows[i]), Math.Abs(arrows[i]) <= Options.ArrowAboveDegrees, t);
            _tracks.Add(track);
        }
    }

    /// <summary>伤害数字记给本帧在画面里、框离数字最近（<see cref="EnemyTableOptions.HitRadiusPixels"/> 以内）的那只怪</summary>
    private void AssignHits(IReadOnlyList<Rect> lines, double t)
    {
        foreach (var line in lines)
        {
            var cx = CenterX(line);
            var cy = CenterY(line);
            var best = _tracks
                .Where(k => k.SeenThisFrame && k.HitRegion != null)
                .Select(k => (Track: k, Distance: DistanceToRect(cx, cy, k.HitRegion!.Value)))
                .Where(p => p.Distance <= Options.HitRadiusPixels)
                .OrderBy(p => p.Distance)
                .FirstOrDefault();
            if (best.Track != null)
            {
                best.Track.LastHit = t;
                best.Track.Engaged = true;
            }
        }
    }

    /// <summary>
    /// 本帧没看到的记录：累计看不到的主界面时间；已仇恨的怪在镜头还对着它时看不到够久就判死亡，镜头转开了就记为暂时看不到；
    /// 过期的删掉
    /// </summary>
    private void AgeTracks(double t, double dt, EnemyTableInput input, double? yaw)
    {
        foreach (var track in _tracks.Where(k => !k.SeenThisFrame))
        {
            if (input.MainUi)
            {
                track.UnseenMainUi += dt;
            }

            if (track.State == EnemyTrackState.Dead)
            {
                continue;
            }

            // 已仇恨、最后是在画面里看到的（不是箭头）、镜头还对着那边、看不到够久：死了
            var facing = yaw is { } y && track.World is { } w && Math.Abs(EngagementTracker.Wrap180(w - y)) <= Options.DeathViewDegrees;
            var lastOnScreen = track.LastOnScreen is { } screen && (track.LastArrow is not { } arrow || arrow <= screen);
            if (track.Engaged && lastOnScreen && facing && input.MainUi && !input.Rotating && track.UnseenMainUi >= Options.DeathSeconds)
            {
                track.State = EnemyTrackState.Dead;
                track.DeathTime = track.LastSeen;
                continue;
            }

            if (t - track.LastSeen > Options.RecentSeconds)
            {
                track.State = EnemyTrackState.Lost;
            }
        }

        _tracks.RemoveAll(k =>
            k.State == EnemyTrackState.Dead ? t - (k.DeathTime ?? t) > Options.DeadKeepSeconds
            : !k.Engaged ? t - k.LastSeen > Options.BodyOnlyExpireSeconds
            : t - k.LastSeen > Options.LostExpireSeconds);
    }

    /// <summary>点到矩形的距离（在矩形里为 0）</summary>
    private static double DistanceToRect(double x, double y, Rect r)
    {
        var dx = Math.Max(Math.Max(r.Left - x, 0), x - r.Right);
        var dy = Math.Max(Math.Max(r.Top - y, 0), y - r.Bottom);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>矩形向四周扩大</summary>
    private static Rect Inflate(Rect r, int by) => new(r.X - by, r.Y - by, r.Width + 2 * by, r.Height + 2 * by);

    /// <summary>外接框中心 X</summary>
    private static double CenterX(Rect r) => r.X + r.Width / 2.0;

    /// <summary>外接框中心 Y</summary>
    private static double CenterY(Rect r) => r.Y + r.Height / 2.0;

    /// <summary>
    /// 本帧画面里的一只怪（血条和身体框已配好）
    /// </summary>
    /// <param name="Body">身体框，只看到血条时为 null</param>
    /// <param name="Bar">血条，只看到身体时为 null</param>
    /// <param name="TopBar">血条在画面顶部、下面有身体框</param>
    /// <param name="ScreenX">定方位用的画面 X（有身体框用框中心，否则用血条中心）</param>
    /// <param name="HitRegion">伤害数字落在这附近算打在它身上</param>
    private sealed record Unit(Rect? Body, Rect? Bar, bool TopBar, double ScreenX, Rect HitRegion)
    {
        /// <summary>世界方位（度），读不出朝向时为 null</summary>
        public double? World { get; set; }
    }

    /// <summary>
    /// 一只怪的记录（只在敌人表内部改）
    /// </summary>
    /// <param name="id">编号</param>
    private sealed class Track(int id)
    {
        /// <summary>编号</summary>
        public int Id { get; } = id;

        /// <summary>状态</summary>
        public EnemyTrackState State { get; set; } = EnemyTrackState.Live;

        /// <summary>是否已仇恨</summary>
        public bool Engaged { get; set; }

        /// <summary>最近的世界方位（度）</summary>
        public double? World { get; private set; }

        /// <summary>最近一次看到（画面里或箭头）的时间</summary>
        public double LastSeen { get; private set; }

        /// <summary>最近一次在画面里看到（血条或身体框）的时间</summary>
        public double? LastOnScreen { get; private set; }

        /// <summary>最近一次看到箭头的时间</summary>
        public double? LastArrow { get; private set; }

        /// <summary>最近一次被打中的时间</summary>
        public double? LastHit { get; set; }

        /// <summary>最近一次在画面里时的 X（读不出朝向时按它关联）</summary>
        public double? LastScreenX { get; private set; }

        /// <summary>最近一次看到的箭头在环顶部（怪在高处）</summary>
        public bool Elevated { get; private set; }

        /// <summary>最后一次看到以后累计的主界面时间（秒）</summary>
        public double UnseenMainUi { get; set; }

        /// <summary>判为死亡的时间（最后一次看到的时间）</summary>
        public double? DeathTime { get; set; }

        /// <summary>本帧是否看到了它（画面里或箭头）</summary>
        public bool SeenThisFrame { get; private set; }

        /// <summary>本帧的身体框</summary>
        private Rect? _body;

        /// <summary>本帧的血条</summary>
        private Rect? _bar;

        /// <summary>本帧血条在顶部、下面有身体框</summary>
        private bool _topBar;

        /// <summary>本帧的命中范围（只有在画面里看到时才有）</summary>
        public Rect? HitRegion { get; private set; }

        /// <summary>新的一帧：清掉本帧的观测</summary>
        public void BeginFrame()
        {
            SeenThisFrame = false;
            _body = null;
            _bar = null;
            _topBar = false;
            HitRegion = null;
        }

        /// <summary>在画面里看到了它</summary>
        /// <param name="unit">观测单元</param>
        /// <param name="t">时间</param>
        /// <param name="rotating">镜头在快速转动（世界方位不可信，已有方位时不更新）</param>
        public void Observe(Unit unit, double t, bool rotating)
        {
            if (unit.World is { } world && (!rotating || World == null))
            {
                World = world;
            }

            LastSeen = t;
            LastOnScreen = t;
            LastScreenX = unit.ScreenX;
            SeenThisFrame = true;
            UnseenMainUi = 0;
            State = EnemyTrackState.Live;
            DeathTime = null;
            Elevated = false;
            _body = unit.Body;
            _bar = unit.Bar;
            _topBar = unit.TopBar;
            HitRegion = unit.HitRegion;
            if (unit.Bar != null)
            {
                Engaged = true;
            }
        }

        /// <summary>看到了指向它的箭头（它在画面外）</summary>
        /// <param name="world">箭头的世界方位</param>
        /// <param name="above">箭头在环顶部</param>
        /// <param name="t">时间</param>
        public void ObserveArrow(double world, bool above, double t)
        {
            // 最近还在画面里看到过时，画面里的方位比箭头准，不用箭头覆盖
            if (World == null || LastOnScreen is not { } screen || t - screen > 0.6)
            {
                World = world;
            }

            LastSeen = t;
            LastArrow = t;
            SeenThisFrame = true;
            UnseenMainUi = 0;
            State = EnemyTrackState.Live;
            Elevated = above;
            Engaged = true;
        }

        /// <summary>对外视图</summary>
        /// <param name="t">当前时间</param>
        public EnemyTrackView View(double t) => new(Id, State, Engaged, World is { } w ? Math.Round(w, 1) : null, _body, _bar, _topBar,
            Elevated, Math.Round(t - LastSeen, 2), LastHit is { } hit ? Math.Round(t - hit, 2) : null, DeathTime);
    }
}
