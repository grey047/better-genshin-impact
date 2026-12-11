using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 地图上的一个点（游戏坐标，1 单位约 1 米）
/// </summary>
/// <param name="X">游戏坐标 X</param>
/// <param name="Y">游戏坐标 Y</param>
public readonly record struct MapPoint(double X, double Y)
{
    /// <summary>两点距离（米）</summary>
    /// <param name="other">另一点</param>
    public double DistanceTo(MapPoint other) => Math.Sqrt((X - other.X) * (X - other.X) + (Y - other.Y) * (Y - other.Y));
}

/// <summary>
/// 画面里的一根光柱换算成的观测
/// </summary>
/// <param name="OffsetDegrees">相对画面正中的水平偏角（度，右为正）</param>
/// <param name="Distance">按框底高低粗估的离人物距离（米）</param>
public readonly record struct DropSight(double OffsetDegrees, double Distance);

/// <summary>
/// 一条"连线"：从镜头位置沿某个世界方位看到了掉落物
/// </summary>
/// <param name="Character">看到时的人物位置</param>
/// <param name="Origin">镜头位置（人物位置往视野朝向反方向退 <see cref="DropMap.CameraDistance"/>），线从这里出发</param>
/// <param name="Bearing">世界方位（度，和小地图视野朝向同一套）</param>
/// <param name="Distance">粗估的离人物距离（米），判断远近对不对得上时用</param>
/// <param name="Along">同一个距离换成沿线（从镜头算起）的距离（米），求位置时用</param>
/// <param name="DistanceWeight">粗估距离的可信度：越小越只信两线交点，只有一条线时它决定物品在线上的哪一段</param>
/// <param name="Time">看到的时间（秒，<see cref="DropMap.Clock"/>）</param>
public readonly record struct DropRay(MapPoint Character, MapPoint Origin, double Bearing, double Distance, double Along,
    double DistanceWeight, double Time);

/// <summary>
/// 地图里一处掉落物的状态
/// </summary>
public enum DropGroupState
{
    /// <summary>还没捡</summary>
    Open,

    /// <summary>自动拾取在人物附近按过 F，算捡了；之后又看到会重新打开（一堆里还剩的）</summary>
    Picked,

    /// <summary>正对着看了几次都没有：没了，或者被挡住看不到</summary>
    Gone,

    /// <summary>追踪器判为走不过去或拾取被跳过，不再去</summary>
    Abandoned,
}

/// <summary>
/// 地图里的一处掉落物：一根光柱，或者挨在一起的一堆（不必分清，走到中间让自动拾取一件件捡）
/// </summary>
public sealed class DropGroup
{
    /// <summary>每组最多保留的连线数，旧的先丢</summary>
    private const int MaxRays = 16;

    private readonly List<DropRay> _rays = [];

    /// <summary>编号（本张地图内唯一）</summary>
    public int Id { get; init; }

    /// <summary>当前状态</summary>
    public DropGroupState State { get; set; } = DropGroupState.Open;

    /// <summary>估计位置（游戏坐标）：多条线时是交点附近，只有一条线时是线上按粗估距离的那一点</summary>
    public MapPoint Position { get; private set; }

    /// <summary>记下的连线</summary>
    public IReadOnlyList<DropRay> Rays => _rays;

    /// <summary>在它附近按过 F 的次数</summary>
    public int Picks { get; set; }

    /// <summary>最近一次在它附近按 F 的时间（秒）</summary>
    public double PickedAt { get; set; } = double.NegativeInfinity;

    /// <summary>正对着看却没看到的次数（看到一次就清零）</summary>
    public int Misses { get; set; }

    /// <summary>拾取时专门转过去看它的次数</summary>
    public int Visits { get; set; }

    /// <summary>最后一次看到的时间（秒）</summary>
    public double LastSeen { get; private set; }

    /// <summary>加一条线并重新估计位置</summary>
    /// <param name="ray">新的连线</param>
    internal void Add(DropRay ray)
    {
        _rays.Add(ray);
        if (_rays.Count > MaxRays)
        {
            _rays.RemoveAt(0);
        }

        LastSeen = ray.Time;
        Position = Solve(_rays);
    }

    /// <summary>
    /// 求离所有连线最近的点：每条线的垂直距离平方和，加上沿线方向离粗估距离的平方乘以可信度。
    /// 有两条以上夹角够大的线时交点说了算；线几乎平行、或者只有一条时，粗估距离决定它在线上的位置
    /// </summary>
    /// <param name="rays">连线</param>
    private static MapPoint Solve(IReadOnlyList<DropRay> rays)
    {
        // 法方程 A x = b：A = Σ(I − (1−λ)ddᵀ)，b = Σ((I − ddᵀ)o + λd(d·o + s))
        double a11 = 0, a12 = 0, a22 = 0, b1 = 0, b2 = 0;
        foreach (var ray in rays)
        {
            var (dx, dy) = DropMap.Direction(ray.Bearing);
            var l = ray.DistanceWeight;
            var (ox, oy) = (ray.Origin.X, ray.Origin.Y);
            a11 += 1 - (1 - l) * dx * dx;
            a12 += -(1 - l) * dx * dy;
            a22 += 1 - (1 - l) * dy * dy;
            var dot = dx * ox + dy * oy;
            b1 += ox - dx * dot + l * dx * (dot + ray.Along);
            b2 += oy - dy * dot + l * dy * (dot + ray.Along);
        }

        // λ > 0 时 A 正定，行列式不会为 0
        var det = a11 * a22 - a12 * a12;
        return new MapPoint((a22 * b1 - a12 * b2) / det, (a11 * b2 - a12 * b1) / det);
    }
}

/// <summary>
/// 掉落物地图（2026-11-29 用户提议的"连线"做法）：每次在稳定的画面里看到光柱，记一条线：
/// 从镜头位置出发，方向是视野朝向加上画面里的偏角。线粗一点没关系，离得近的线归成一组（一根或一堆）；
/// 从两个位置看到同一组，交点就是它的位置。地图的主要用处是知道哪几块地方有东西，拾取时有意转过去看，不靠盲转，也不会捡一件忘一件。
/// - 战斗中由接敌监视记（只看不动键鼠），战后拾取接着用同一张地图，边捡边记；
/// - 自动拾取按 F 时，把人物附近那一组记为已捡；之后又看到会重新打开（一堆里还剩的）；
/// - 拾取时正对着它看了 <see cref="MaxMisses"/> 次都没看到，记为没了；专门转过去看了 <see cref="MaxVisits"/> 次还没捡到，不再去。
/// 坐标用游戏坐标（1 单位约 1 米），方位和小地图视野朝向同一套。纯逻辑，不访问游戏，参数为未标定的初始值。
/// 只在主线程或监视循环里单线程使用：监视器停下以后才交给拾取。
/// </summary>
public sealed class DropMap
{
    /// <summary>
    /// 镜头在人物身后多远（米，未标定）。物品在画面正中时镜头、人物、物品在一条线上，和这个值无关；偏离正中时线的起点要退到镜头位置
    /// </summary>
    public const double CameraDistance = 4;

    /// <summary>
    /// 拾取时的粗估距离可信度：回正镜头、俯仰已知，框底高低能大致反映远近。取得小，两条夹角够大的线交出来的点不被粗估距离拉偏
    /// （单元测试：两线夹角约 60°、粗估差了一倍时，交点偏不到 0.5 m；取 0.05 时偏 1.7 m）
    /// </summary>
    public const double PickupDistanceWeight = 0.01;

    /// <summary>战斗中的粗估距离可信度：俯仰不知道，框底高低只能当很粗的参考，主要靠交点</summary>
    public const double CombatDistanceWeight = 0.003;

    /// <summary>一组的线方向差到这么多度以上，才算从不同角度看过、位置由交点定（否则位置只是按粗估距离推的）</summary>
    private const double TriangulatedDegrees = 10;

    /// <summary>两条线夹角小于这个（度）当作平行，不求交点</summary>
    private const double ParallelDegrees = 5;

    /// <summary>新的线离已有一组的方向差在这以内（度），或者垂直距离在 <see cref="AssociateRadius"/> 以内，算同一组（"粗线"）</summary>
    private const double AssociateDegrees = 6;

    private const double AssociateRadius = 1.5;

    /// <summary>自动拾取按 F 时，离人物这么近（米）的最近一组记为已捡；位置是粗估的，所以放宽</summary>
    private const double PickRadius = 4;

    /// <summary>刚捡过的一组这么久（秒）以内又看到不重新打开：被捡走的光柱可能还要晃一两帧才消失</summary>
    private const double ReopenDelay = 1.0;

    /// <summary>正对着看却没看到这么多次，记为没了</summary>
    public const int MaxMisses = 2;

    /// <summary>拾取时专门转过去看它最多这么多次</summary>
    public const int MaxVisits = 3;

    /// <summary>算"正对着看"的范围：离画面正中这么多度以内（画面左右约 ±40°，边上认得差）</summary>
    private const double MissHalfFov = 30;

    /// <summary>离人物太近（脚下、身后）或太远的不算没看到</summary>
    private const double MissMinDistance = 2;

    private const double MissMaxDistance = 25;

    /// <summary>人物挡住的那一列（画面正中左右约 200 像素，约 8.5°）里、不太远的，被人物身体挡住，不算没看到</summary>
    private const double CharacterColumnDegrees = 8.5;

    private const double CharacterColumnDistance = 12;

    /// <summary>太远的不去规划（多半是别处的光柱）</summary>
    private const double MaxPlanDistance = 30;

    /// <summary>规划时转身角度折成的距离：每转 30° 算多走 1 米（先近后远、少折返）</summary>
    private const double TurnDegreesPerMeter = 30;

    /// <summary>
    /// 转过去看近处一组（离人物在 <see cref="CharacterColumnDistance"/> 以内）时，让它落在画面正中偏开这么多度：正中那一列会被人物挡住，
    /// 偏开以后看不到才算真的没看到
    /// </summary>
    private const double NearAimOffset = 12;

    /// <summary>
    /// 框底高低（1080p，回正镜头、没抬高）粗估的离人物距离（米）。按 2026-11-29 诊断记录里"第一次看到到捡到"跑了多久推的，未标定：
    /// 框底 300～500 约跑 2 s，500～600 约 1 s，700 以下约 0.5 s
    /// </summary>
    private static readonly (double Bottom, double Meters)[] DistanceByBottom =
    [
        (80, 25), (150, 16), (250, 12), (350, 9), (450, 7), (550, 4.5), (650, 3), (750, 2), (850, 1.5), (950, 0.8), (1080, 0.5),
    ];

    private readonly List<DropGroup> _groups = [];
    private int _nextId = 1;
    private long? _lastInteractions;

    /// <summary>战斗和拾取共用的时钟（秒）</summary>
    public static double Clock => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>全部记录（含已捡、没了、放弃的）</summary>
    public IReadOnlyList<DropGroup> Groups => _groups;

    /// <summary>还没捡的</summary>
    public IEnumerable<DropGroup> OpenGroups => _groups.Where(g => g.State == DropGroupState.Open);

    /// <summary>
    /// 把画面里的一个检测框换算成观测
    /// </summary>
    /// <param name="box">检测框</param>
    /// <param name="width">画面宽</param>
    /// <param name="height">画面高</param>
    /// <param name="pitch">回正以后又把镜头抬高了多少（鼠标纵向单位，往下为正）；抬高后画面整体上移，按 <see cref="ScanPickTracker.PitchPixelsPerUnit"/> 补回</param>
    public static DropSight Sight(Rect box, int width, int height, int pitch)
    {
        var sx = width / 1920.0;
        var sy = height / 1080.0;
        var ex = (box.X + box.Width / 2.0 - width / 2.0) / sx;
        var bottom = box.Bottom / sy + pitch * ScanPickTracker.PitchPixelsPerUnit;
        return new DropSight(ex * ScanPickTracker.DegreesPerPixel1080, DistanceFromBottom(bottom));
    }

    /// <summary>框底高低（1080p）粗估的离人物距离（米），分段线性插值</summary>
    /// <param name="bottom1080">框底（1080p，已按抬镜头量补回）</param>
    public static double DistanceFromBottom(double bottom1080)
    {
        if (bottom1080 <= DistanceByBottom[0].Bottom)
        {
            return DistanceByBottom[0].Meters;
        }

        for (var i = 1; i < DistanceByBottom.Length; i++)
        {
            var (b1, m1) = DistanceByBottom[i];
            if (bottom1080 <= b1)
            {
                var (b0, m0) = DistanceByBottom[i - 1];
                return m0 + (m1 - m0) * (bottom1080 - b0) / (b1 - b0);
            }
        }

        return DistanceByBottom[^1].Meters;
    }

    /// <summary>
    /// 自动拾取的累计按键数变多了：把人物附近最近的一组记为已捡。第一次调用只记基准
    /// </summary>
    /// <param name="position">人物位置</param>
    /// <param name="interactions">自动拾取累计按交互键次数</param>
    /// <param name="time">时间（秒）</param>
    public void OnInteractions(MapPoint position, long interactions, double time)
    {
        var last = _lastInteractions;
        _lastInteractions = interactions;
        if (last is not { } before || interactions <= before)
        {
            return;
        }

        var nearest = _groups
            .Where(g => g.State is DropGroupState.Open or DropGroupState.Picked && g.Position.DistanceTo(position) <= PickRadius)
            .MinBy(g => g.Position.DistanceTo(position));
        if (nearest != null)
        {
            nearest.Picks += (int)(interactions - before);
            nearest.PickedAt = time;
            nearest.State = DropGroupState.Picked;
            nearest.Misses = 0;
        }
    }

    /// <summary>
    /// 记一帧（只在视野朝向稳定的帧调用）：每个观测找一组归进去，找不到就新开一组；
    /// 拾取中、手上没有目标时（<paramref name="looking"/>），正对着却没看到的组记一次没看到
    /// </summary>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    /// <param name="sights">这一帧的观测</param>
    /// <param name="time">时间（秒）</param>
    /// <param name="distanceWeight">粗估距离的可信度（<see cref="PickupDistanceWeight"/> 或 <see cref="CombatDistanceWeight"/>）</param>
    /// <param name="looking">正在找东西（没有在追的目标、镜头没抬高），这时才记"没看到"</param>
    /// <returns>每个观测归进的组，顺序和 <paramref name="sights"/> 相同</returns>
    public IReadOnlyList<DropGroup> Observe(MapPoint position, double yaw, IReadOnlyList<DropSight> sights, double time,
        double distanceWeight, bool looking)
    {
        var origin = CameraOrigin(position, yaw);
        var band = distanceWeight >= PickupDistanceWeight ? 2.0 : 3.0;
        var seen = new HashSet<DropGroup>();
        var result = new List<DropGroup>(sights.Count);
        foreach (var sight in sights)
        {
            var bearing = Normalize(yaw + sight.OffsetDegrees);
            var group = Associate(position, origin, bearing, sight.Distance, band);
            if (group == null)
            {
                group = new DropGroup { Id = _nextId++ };
                _groups.Add(group);
            }
            else if (group.State != DropGroupState.Open && !(group.State == DropGroupState.Picked && time - group.PickedAt < ReopenDelay))
            {
                // 捡过、判没了的又看到：一堆里还剩的，或者刚才只是被挡住
                group.State = DropGroupState.Open;
            }

            group.Add(new DropRay(position, origin, bearing, sight.Distance, AlongFromDistance(sight.Distance, sight.OffsetDegrees),
                distanceWeight, time));
            group.Misses = 0;
            seen.Add(group);
            result.Add(group);
        }

        if (looking)
        {
            CountMisses(position, yaw, origin, seen);
        }

        return result;
    }

    /// <summary>
    /// 追踪器判为走不过去、拾取被跳过的目标：它归进的那一组不再去
    /// </summary>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    /// <param name="sight">目标最后一次的观测</param>
    public void Abandon(MapPoint position, double yaw, DropSight sight)
    {
        var bearing = Normalize(yaw + sight.OffsetDegrees);
        if (Associate(position, CameraOrigin(position, yaw), bearing, sight.Distance, 3.0) is { } group)
        {
            group.State = DropGroupState.Abandoned;
        }
    }

    /// <summary>
    /// 下一处要去看的：还没捡、没专门看够次数、不太远的，按"距离 + 转身角度折成的距离"挑最小的（先近后远、少折返）
    /// </summary>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    public DropGroup? PickNext(MapPoint position, double yaw) => OpenGroups
        .Where(g => g.Visits < MaxVisits && g.Position.DistanceTo(position) <= MaxPlanDistance)
        .MinBy(g => g.Position.DistanceTo(position) + Math.Abs(Wrap180(BearingTo(position, g.Position) - yaw)) / TurnDegreesPerMeter);

    /// <summary>
    /// 要看 <paramref name="group"/> 时镜头该转到的朝向：远的放在画面正中（在人物头顶上方，挡不住）；近的偏开 <see cref="NearAimOffset"/>，
    /// 偏在转过来的那一侧（少转一点），不让它正好落在人物身后被挡住。镜头在人物身后，按镜头位置迭代几次修正视差
    /// </summary>
    /// <param name="group">要看的一组</param>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">当前视野朝向（度）</param>
    public static double AimYaw(DropGroup group, MapPoint position, double yaw)
    {
        var direct = BearingTo(position, group.Position);
        var turn = Wrap180(direct - yaw);
        var desired = group.Position.DistanceTo(position) <= CharacterColumnDistance ? (turn >= 0 ? NearAimOffset : -NearAimOffset) : 0;
        var aim = direct - desired;
        for (var i = 0; i < 4; i++)
        {
            var offset = Wrap180(BearingTo(CameraOrigin(position, aim), group.Position) - aim);
            aim += offset - desired;
        }

        return Normalize(aim);
    }

    /// <summary>方位对应的单位方向（游戏坐标）。小地图视野朝向是在地图图像坐标里量的，游戏坐标和图像坐标方向相反</summary>
    /// <param name="bearing">方位（度）</param>
    public static (double X, double Y) Direction(double bearing)
    {
        var rad = bearing * Math.PI / 180;
        return (-Math.Cos(rad), -Math.Sin(rad));
    }

    /// <summary>从 <paramref name="from"/> 看 <paramref name="to"/> 的方位（度，0～360）</summary>
    /// <param name="from">起点</param>
    /// <param name="to">终点</param>
    public static double BearingTo(MapPoint from, MapPoint to) =>
        Normalize(Math.Atan2(-(to.Y - from.Y), -(to.X - from.X)) * 180 / Math.PI);

    /// <summary>镜头位置：人物位置往视野朝向反方向退 <see cref="CameraDistance"/></summary>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    public static MapPoint CameraOrigin(MapPoint position, double yaw)
    {
        var (dx, dy) = Direction(yaw);
        return new MapPoint(position.X - CameraDistance * dx, position.Y - CameraDistance * dy);
    }

    /// <summary>诊断记录用的精简形式</summary>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    /// <param name="steady">这一帧是否稳定（只有稳定帧会记线）</param>
    public object Snapshot(MapPoint position, double yaw, bool steady) => new
    {
        pos = new[] { Math.Round(position.X, 1), Math.Round(position.Y, 1) },
        yaw = Math.Round(yaw, 1),
        steady,
        groups = _groups.Select(g => new
        {
            id = g.Id, state = g.State.ToString(), x = Math.Round(g.Position.X, 1), y = Math.Round(g.Position.Y, 1),
            rays = g.Rays.Count, g.Picks, g.Misses, g.Visits,
            dist = Math.Round(g.Position.DistanceTo(position), 1),
            bearing = Math.Round(BearingTo(position, g.Position), 0),
        }),
    };

    /// <summary>日志用的一句话统计</summary>
    public string Describe()
    {
        var counts = _groups.GroupBy(g => g.State).ToDictionary(g => g.Key, g => g.Count());
        int Count(DropGroupState s) => counts.GetValueOrDefault(s);
        return $"记下 {_groups.Count} 处：未捡 {Count(DropGroupState.Open)}，已捡 {Count(DropGroupState.Picked)}，" +
               $"没看到 {Count(DropGroupState.Gone)}，放弃 {Count(DropGroupState.Abandoned)}";
    }

    /// <summary>
    /// 新的线归进哪一组，按两种情况：
    /// - 组的位置在线的前方、离线方向差够小或垂直距离够近（"粗线"），离人物的远近和粗估的对得上；
    /// - 组还没从不同角度看过（位置只是按粗估距离推的）：新线穿过它那条线上可能的那一段，交点离两次看到时的人物远近都和各自的粗估对得上。
    ///   从侧面再看到同一件时，第一条线推的位置可能偏得远，只按位置比会另开一组。
    /// 第二种排在第一种后面（方向差加 <see cref="AssociateDegrees"/>），都有时选方向差最小的。放弃的组不再归。
    /// 远近按离人物算，不按离镜头算：镜头在人物身后几米，离镜头的距离会把"2 m 和 8 m"压成"6 m 和 12 m"，分不开
    /// </summary>
    /// <param name="position">人物位置</param>
    /// <param name="origin">镜头位置（线的起点）</param>
    /// <param name="bearing">线的方位（度）</param>
    /// <param name="distance">粗估的离人物距离（米）</param>
    /// <param name="band">远近对得上的倍数范围</param>
    private DropGroup? Associate(MapPoint position, MapPoint origin, double bearing, double distance, double band)
    {
        var (dx, dy) = Direction(bearing);
        DropGroup? best = null;
        var bestScore = double.MaxValue;
        foreach (var g in _groups)
        {
            if (g.State == DropGroupState.Abandoned)
            {
                continue;
            }

            var vx = g.Position.X - origin.X;
            var vy = g.Position.Y - origin.Y;
            var t = vx * dx + vy * dy;
            var perp = Math.Abs(vx * dy - vy * dx);
            var angle = Math.Atan2(perp, t) * 180 / Math.PI;
            double score;
            // 同一个方向上一近一远的两件不能合成一组：离人物的远近要和粗估的对得上（粗估不准，放得很宽）
            if (t > 0 && (angle <= AssociateDegrees || perp <= AssociateRadius) && InBand(g.Position.DistanceTo(position), distance, band))
            {
                score = angle;
            }
            else if (!IsTriangulated(g) && CrossesRay(g.Rays[^1], position, origin, dx, dy, distance, band))
            {
                score = angle + AssociateDegrees;
            }
            else
            {
                continue;
            }

            if (score < bestScore)
            {
                best = g;
                bestScore = score;
            }
        }

        return best;
    }

    /// <summary>距离 <paramref name="actual"/> 在粗估 <paramref name="guess"/> 的范围里（放宽到 1/band～band 倍再加一点余量）</summary>
    private static bool InBand(double actual, double guess, double band) => actual >= guess / band - 1 && actual <= guess * band + 2;

    /// <summary>一组的线是不是从不同角度看过（方向差够大），这时位置由交点定</summary>
    private static bool IsTriangulated(DropGroup g) =>
        g.Rays.Any(r => Math.Abs(Wrap180(r.Bearing - g.Rays[0].Bearing)) >= TriangulatedDegrees);

    /// <summary>新线和旧线 <paramref name="old"/> 的交点，是否在两条线前方，离两次看到时的人物远近都和各自的粗估对得上</summary>
    private static bool CrossesRay(DropRay old, MapPoint position, MapPoint origin, double dx, double dy, double distance, double band)
    {
        var (ox, oy) = Direction(old.Bearing);
        var cross = ox * dy - oy * dx;
        if (Math.Abs(cross) < Math.Sin(ParallelDegrees * Math.PI / 180))
        {
            return false;
        }

        // 解 old.Origin + t1·o = origin + t2·d
        var wx = origin.X - old.Origin.X;
        var wy = origin.Y - old.Origin.Y;
        var t1 = (wx * dy - wy * dx) / cross;
        var t2 = (wx * oy - wy * ox) / cross;
        if (t1 <= 0 || t2 <= 0)
        {
            return false;
        }

        var crossing = new MapPoint(origin.X + t2 * dx, origin.Y + t2 * dy);
        var oldBand = old.DistanceWeight >= PickupDistanceWeight ? 2.0 : 3.0;
        return InBand(crossing.DistanceTo(old.Character), old.Distance, oldBand) && InBand(crossing.DistanceTo(position), distance, band);
    }

    /// <summary>
    /// 正对着却没看到的组记一次没看到；够次数记为没了。离人物太近或太远、在人物挡住的那一列里的不算
    /// </summary>
    private void CountMisses(MapPoint position, double yaw, MapPoint origin, HashSet<DropGroup> seen)
    {
        foreach (var g in _groups.Where(g => g.State == DropGroupState.Open && !seen.Contains(g)))
        {
            var r = g.Position.DistanceTo(position);
            if (r < MissMinDistance || r > MissMaxDistance)
            {
                continue;
            }

            var offset = Math.Abs(Wrap180(BearingTo(origin, g.Position) - yaw));
            if (offset > MissHalfFov || (offset <= CharacterColumnDegrees && r <= CharacterColumnDistance))
            {
                continue;
            }

            g.Misses++;
            if (g.Misses >= MaxMisses)
            {
                g.State = DropGroupState.Gone;
            }
        }
    }

    /// <summary>离人物 <paramref name="distance"/> 米、偏离正中 <paramref name="offsetDegrees"/> 的物品，沿镜头那条线的距离</summary>
    private static double AlongFromDistance(double distance, double offsetDegrees)
    {
        // 镜头在人物身后 D 处，线从镜头出发偏开 α：解 |t·d − D·u| = r，取正根；r 太小（人物脚下偏开的）时取最近点
        var a = offsetDegrees * Math.PI / 180;
        var sin = CameraDistance * Math.Sin(a);
        return CameraDistance * Math.Cos(a) + Math.Sqrt(Math.Max(0, distance * distance - sin * sin));
    }

    /// <summary>角度归一到 [0, 360)</summary>
    private static double Normalize(double degrees) => (degrees % 360 + 360) % 360;

    /// <summary>角度归一到 (-180, 180]</summary>
    public static double Wrap180(double degrees)
    {
        var d = ((degrees + 180) % 360 + 360) % 360 - 180;
        return d == -180 ? 180 : d;
    }
}
