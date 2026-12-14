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
/// <param name="Distance">粗估的离人物距离（米）</param>
public readonly record struct DropSight(double OffsetDegrees, double Distance);

/// <summary>
/// 从哪里、朝哪边看
/// </summary>
/// <param name="From">人物位置</param>
/// <param name="Yaw">视野朝向（度）</param>
public readonly record struct DropView(MapPoint From, double Yaw);

/// <summary>
/// 地图里一件掉落物的状态
/// </summary>
public enum DropSpotState
{
    /// <summary>还没捡</summary>
    Open,

    /// <summary>自动拾取按过 F，算捡了；过一会儿又看到会重新打开（同一处还剩的）</summary>
    Picked,

    /// <summary>正对着看了几次都没有：没了，或者被挡住看不到</summary>
    Gone,

    /// <summary>走不过去、拾取被跳过，或者顺手捡没捡到，不再去</summary>
    Abandoned,
}

/// <summary>
/// 地图里的一件掉落物：一根光柱记一条。位置只取最好的那一眼（人离得最近的），不拿几次看到的方向求交点
/// </summary>
public sealed class DropSpot
{
    /// <summary>新的一眼估出来的距离不超过记着的这么多倍，就用新的位置（人走近以后估得更准）</summary>
    private const double ReplaceRatio = 1.15;

    /// <summary>记着的位置是从多远估出来的（米）</summary>
    private double _lookDistance = double.PositiveInfinity;

    /// <summary>编号（本张地图内唯一）</summary>
    public int Id { get; init; }

    /// <summary>当前状态</summary>
    public DropSpotState State { get; set; } = DropSpotState.Open;

    /// <summary>估计位置（游戏坐标）</summary>
    public MapPoint Position { get; private set; }

    /// <summary>位置只来自战斗中的粗看（边打边晃时的朝向和远近都不准）</summary>
    public bool Rough { get; private set; } = true;

    /// <summary>看到过的次数</summary>
    public int Looks { get; private set; }

    /// <summary>在它附近按过 F 的次数</summary>
    public int Picks { get; set; }

    /// <summary>最近一次在它附近按 F 的时间（秒）</summary>
    public double PickedAt { get; set; } = double.NegativeInfinity;

    /// <summary>正对着看却没看到的次数（看到一次就清零）</summary>
    public int Misses { get; set; }

    /// <summary>最近一次记"没看到"的时间（秒）</summary>
    public double MissedAt { get; set; } = double.NegativeInfinity;

    /// <summary>专门去看、去捡它的次数</summary>
    public int Visits { get; set; }

    /// <summary>最后一次看到的时间（秒）</summary>
    public double LastSeen { get; private set; } = double.NegativeInfinity;

    /// <summary>倒数第二次看到的时间（秒）</summary>
    public double PreviousSeen { get; private set; } = double.NegativeInfinity;

    /// <summary>
    /// 最近一次站定看到它时，人在哪、朝着哪边：从那里朝那边看，中间没有东西挡着。
    /// null 是只在战斗中、走路时瞥见过，多半是技能特效
    /// </summary>
    public DropView? ClearView { get; private set; }

    /// <summary>上一次专门转过去看，却没看到：人在哪、转到了哪边。又看到它就清掉</summary>
    public DropView? FailedView { get; set; }

    /// <summary>又看到一次：记时间，这一眼更准就换成它的位置</summary>
    /// <param name="position">这一眼估出来的位置</param>
    /// <param name="distance">这一眼离人物多远（米）</param>
    /// <param name="time">时间（秒）</param>
    /// <param name="rough">是不是战斗中的粗看</param>
    /// <param name="clearView">站定看到的这一眼人在哪、朝着哪边；战斗中、走路时瞥见的为 null</param>
    internal void See(MapPoint position, double distance, double time, bool rough, DropView? clearView)
    {
        Looks++;
        Misses = 0;
        FailedView = null;
        ClearView = clearView ?? ClearView;
        (PreviousSeen, LastSeen) = (LastSeen, time);
        if (rough && !Rough || rough == Rough && distance > _lookDistance * ReplaceRatio)
        {
            return;
        }

        Position = position;
        Rough = rough;
        _lookDistance = distance;
    }
}

/// <summary>
/// 掉落物地图：看到一根光柱就按"当时的视野朝向 + 画面里的偏角 + 粗估的远近"记一个位置，一件一条，捡了哪件划哪件。
/// 战斗中由接敌监视粗记，战后站定看一圈记准，捡的途中、走路线的途中接着记，整条路线共用一张。
/// - 2026-11-29 的第一版把方向相近的几根记成一组、从两个位置看到就求交点。几根混在一起时交点会跑到别处
///   （2026-12-12 稻妻水边五根记成了"身后 2.2 米"），按一次 F 又把整组划掉，所以改成现在这样（2026-12-13）；
/// - 站定看一眼的方位足够准：走开 4～8 米以后，九成以上还在画面 ±35° 里（回放 12-11、12-12 的扫描）；
/// - 自动拾取按 F 时，划掉正在追的那一件，没有在追的就划掉身边最近的；过一会儿又看到会重新打开；
/// - 正对着它看了 <see cref="MaxMisses"/> 次（隔开 <see cref="MissGap"/> 秒以上）都没看到，记为没了。
/// 坐标用游戏坐标（1 单位约 1 米），方位和小地图视野朝向同一套。纯逻辑，不访问游戏。
/// 只在一个线程里使用：监视器停下以后才交给拾取，拾取结束才回到走路。
/// </summary>
public sealed class DropMap
{
    /// <summary>镜头在人物身后多远（米，水平）。物品不在画面正中时，方向要从镜头位置算起</summary>
    public const double CameraDistance = 4;

    /// <summary>看到的光柱和记着的方向差在这以内（度），或者垂直距离在 <see cref="SameRadius"/> 以内，才可能是同一件</summary>
    private const double SameDegrees = 8;

    private const double SameRadius = 1.5;

    /// <summary>同一帧里方向差不到这么多度、远近也差不多的两个框当成同一根</summary>
    private const double TwinDegrees = 1;

    private const double TwinRatio = 1.15;

    /// <summary>自动拾取按 F 时，离人物这么近（米）的才可能是刚捡的：够得着约 1.5 米，加上位置的误差</summary>
    private const double PickRadius = 3;

    /// <summary>正在追的那一件放宽到这么远（米）：快走到时它常被人物挡住，记着的还是几步以前估的位置</summary>
    private const double ChasedPickRadius = 6;

    /// <summary>一次观察之间按了这么多下 F，算捡了两件（同一件有时会连按两下）</summary>
    private const int TwoPicksPresses = 3;

    /// <summary>刚捡过的这么久（秒）以内又看到不重新打开：被捡走的光柱可能还要晃一两帧才消失</summary>
    private const double ReopenDelay = 1.0;

    /// <summary>正对着看却没看到这么多次，记为没了</summary>
    public const int MaxMisses = 2;

    /// <summary>两次"没看到"至少隔这么久（秒）才算两次：同一眼连看两帧不算</summary>
    private const double MissGap = 1.0;

    /// <summary>专门去看它最多这么多次，第二次换个角度；只在战斗中、走路时瞥见过的只去一次</summary>
    public const int MaxVisits = 2;

    /// <summary>离上次看的地方不到这么多米，算没走开：同一个角度看到的还是一样，要换角度</summary>
    private const double SameStandDistance = 1.5;

    /// <summary>朝向差不到这么多度，算同一个角度</summary>
    private const double SameViewDegrees = 10;

    /// <summary>转回当初看到它的朝向时，让它离画面正中不超过这么多度：边上认得差，记的朝向也有几度误差</summary>
    private const double ClearViewOffset = 25;

    /// <summary>算"正对着看"的范围：离画面正中这么多度以内（画面左右约 ±40°，边上认得差）</summary>
    private const double MissHalfFov = 30;

    /// <summary>离人物太近（脚下、身后）或太远的不算没看到</summary>
    private const double MissMinDistance = 2;

    private const double MissMaxDistance = 25;

    /// <summary>人物挡住的那一列（画面正中左右约 200 像素，约 8.5°）里、不太远的，被人物身体挡住，不算没看到</summary>
    private const double CharacterColumnDegrees = 8.5;

    private const double CharacterColumnDistance = 12;

    /// <summary>默认太远的不去（多半是别处的光柱）</summary>
    public const double MaxPlanDistance = 30;

    /// <summary>规划时转身角度折成的距离：每转 30° 算多走 1 米（先近后远、少折返）</summary>
    private const double TurnDegreesPerMeter = 30;

    /// <summary>规划时只在战斗中粗看到的多算这么多米：先去站定看准的</summary>
    private const double RoughPenalty = 5;

    /// <summary>规划时每去过一次多算这么多米：去过没捡到的先放一放，把别的捡完再说</summary>
    private const double VisitPenalty = 6;

    /// <summary>
    /// 转过去看近处的一件（离人物在 <see cref="CharacterColumnDistance"/> 以内）时，让它落在画面正中偏开这么多度：正中那一列会被人物挡住，
    /// 偏开以后看不到才算真的没看到
    /// </summary>
    private const double NearAimOffset = 12;

    /// <summary>
    /// 框底高低（1080p，回正镜头、没抬高）对应的离人物距离（米）。2026-12-13 用 1349 帧标定：真值是之后按 F 捡到它时走了多远，
    /// 中位偏 0.92 倍；原来凭跑动时间推的表偏近约三分之一
    /// </summary>
    private static readonly (double Pixels, double Meters)[] DistanceByBottom =
    [
        (80, 25), (150, 17), (250, 12.5), (350, 10.5), (450, 8.6), (550, 6.9), (650, 5.2), (750, 3.7), (850, 2.5), (950, 1.3), (1080, 0.6),
    ];

    /// <summary>框高（1080p）对应的离人物距离（米），同一批画面标定。和镜头俯仰基本无关，战斗中、走路时只能靠它</summary>
    private static readonly (double Pixels, double Meters)[] DistanceByHeight =
    [
        (40, 28), (65, 18.5), (75, 15), (90, 12.8), (110, 9.3), (135, 7), (165, 5), (200, 3.8), (260, 2.7), (350, 1.8), (450, 1),
    ];

    private readonly List<DropSpot> _spots = [];
    private int _nextId = 1;
    private long? _lastInteractions;

    /// <summary>战斗、拾取和走路共用的时钟（秒）</summary>
    public static double Clock => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>全部记录（含已捡、没了、放弃的）</summary>
    public IReadOnlyList<DropSpot> Spots => _spots;

    /// <summary>还没捡的</summary>
    public IEnumerable<DropSpot> OpenSpots => _spots.Where(s => s.State == DropSpotState.Open);

    /// <summary>
    /// 把画面里的一个检测框换算成观测。知道俯仰时远近取框底、框高两个估计的几何平均（6 米以外 84% 的误差在 ±35% 以内，只用框底是 78%），
    /// 不知道时只用框高
    /// </summary>
    /// <param name="box">检测框</param>
    /// <param name="width">画面宽</param>
    /// <param name="height">画面高</param>
    /// <param name="pitch">
    /// 回正以后又把镜头抬高了多少（鼠标纵向单位，往下为正），抬高后画面整体上移，按 <see cref="ScanPickTracker.PitchPixelsPerUnit"/> 补回；
    /// 俯仰不知道（战斗中、走路时）为 null
    /// </param>
    public static DropSight Sight(Rect box, int width, int height, int? pitch)
    {
        var sx = width / 1920.0;
        var sy = height / 1080.0;
        var ex = (box.X + box.Width / 2.0 - width / 2.0) / sx;
        var distance = Interpolate(DistanceByHeight, box.Height / sy);
        if (pitch is { } raised)
        {
            var byBottom = Interpolate(DistanceByBottom, box.Bottom / sy + raised * ScanPickTracker.PitchPixelsPerUnit);
            distance = Math.Sqrt(distance * byBottom);
        }

        return new DropSight(ex * ScanPickTracker.DegreesPerPixel1080, distance);
    }

    /// <summary>
    /// 自动拾取的累计按键数变多了：划掉正在追的那一件，没有在追的（或者离得还远）就划掉身边最近的。第一次调用只记基准
    /// </summary>
    /// <param name="position">人物位置</param>
    /// <param name="interactions">自动拾取累计按交互键次数</param>
    /// <param name="time">时间（秒）</param>
    /// <param name="chasing">正在追的那一件，没有时为 null</param>
    public void OnInteractions(MapPoint position, long interactions, double time, DropSpot? chasing = null)
    {
        var last = _lastInteractions;
        _lastInteractions = interactions;
        if (last is not { } before || interactions <= before)
        {
            return;
        }

        var near = OpenSpots
            .Where(s => s.Position.DistanceTo(position) <= (s == chasing ? ChasedPickRadius : PickRadius))
            .OrderByDescending(s => s == chasing)
            .ThenBy(s => s.Position.DistanceTo(position))
            .Take(interactions - before >= TwoPicksPresses ? 2 : 1)
            .ToList();
        foreach (var spot in near)
        {
            MarkPicked(spot, time);
        }
    }

    /// <summary>这一件捡到了（追踪器认定，或者在它附近按了 F）</summary>
    /// <param name="spot">哪一件</param>
    /// <param name="time">时间（秒）</param>
    public static void MarkPicked(DropSpot spot, double time)
    {
        spot.Picks++;
        spot.PickedAt = time;
        spot.State = DropSpotState.Picked;
        spot.Misses = 0;
    }

    /// <summary>
    /// 记一帧：每个观测和记着的一对一配上，配不上的新开一条。没看到的只在 <paramref name="looking"/> 时记
    /// </summary>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    /// <param name="sights">这一帧的观测</param>
    /// <param name="time">时间（秒）</param>
    /// <param name="rough">战斗中的粗看：朝向和远近都不准，配的时候放宽，不覆盖看准的位置</param>
    /// <param name="looking">正在找东西（没有在追的目标、镜头停稳、没抬高），这时正对着却没看到的要记一次</param>
    /// <returns>每个观测对应的那一件，顺序和 <paramref name="sights"/> 相同</returns>
    public IReadOnlyList<DropSpot> Observe(MapPoint position, double yaw, IReadOnlyList<DropSight> sights, double time, bool rough, bool looking)
    {
        var origin = CameraOrigin(position, yaw);
        var result = Match(position, yaw, origin, sights, rough);
        for (var i = 0; i < sights.Count; i++)
        {
            // 同一根光柱被认成两个框：跟前一个共用一条
            var twin = Enumerable.Range(0, i).FirstOrDefault(j => IsTwin(sights[i], sights[j]), -1);
            if (result[i] == null && twin >= 0)
            {
                result[i] = result[twin];
                continue;
            }

            var spot = result[i];
            if (spot == null)
            {
                spot = new DropSpot { Id = _nextId++ };
                _spots.Add(spot);
                result[i] = spot;
            }
            else if (spot.State == DropSpotState.Gone)
            {
                // 判没了的又看到：刚才只是被挡住
                spot.State = DropSpotState.Open;
            }
            else if (spot.State == DropSpotState.Picked && time - spot.PickedAt >= ReopenDelay)
            {
                // 捡过的又看到：同一处还剩，当作新的一件，去过几次重新数
                spot.State = DropSpotState.Open;
                spot.Visits = 0;
            }

            var beyond = Math.Max(0, Math.Abs(sights[i].OffsetDegrees) - ClearViewOffset);
            DropView? clearView = looking || !rough
                ? new DropView(position, Normalize(yaw + Math.Sign(sights[i].OffsetDegrees) * beyond))
                : null;
            spot.See(PositionOf(origin, yaw, sights[i]), sights[i].Distance, time, rough, clearView);
        }

        if (looking)
        {
            CountMisses(position, yaw, origin, result, time);
        }

        return result.Select(s => s!).ToList();
    }

    /// <summary>
    /// 下一件要去的：还没捡、没去够次数、不太远的，按"距离 + 转身角度折成的距离"挑最小的（先近后远、少折返），只粗看到的排后面。
    /// 只在战斗中、走路时瞥见，站定后正对着却没看到的不去：多半是技能特效。站定看到过的是真的，没找到还会换个角度再去一次
    /// </summary>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    /// <param name="maxDistance">最远去多远的（米）</param>
    public DropSpot? PickNext(MapPoint position, double yaw, double maxDistance = MaxPlanDistance) => OpenSpots
        .Where(s => (s.ClearView == null ? s.Visits < 1 && s.Misses == 0 : s.Visits < MaxVisits) && s.Position.DistanceTo(position) <= maxDistance)
        .MinBy(s => s.Position.DistanceTo(position) + Math.Abs(Wrap180(BearingTo(position, s.Position) - yaw)) / TurnDegreesPerMeter
                    + (s.Rough ? RoughPenalty : 0) + s.Visits * VisitPenalty);

    /// <summary>
    /// 要看 <paramref name="spot"/> 时镜头该转到的朝向：远的放在画面正中（在人物头顶上方，挡不住）；近的偏开 <see cref="NearAimOffset"/>，
    /// 偏在转过来的那一侧（少转一点），不让它正好落在人物身后被挡住。
    /// 上次在这里看过、没看到的，换个角度：还站在当初看到它的地方，就转回那个朝向；不然让它落在人物另一侧。
    /// 镜头绕着人物转，换了朝向，挡在中间的杀生樱之类就错开了
    /// （2026-12-14：第二次看 38 回只找到 5 回，大多转到了和第一次一样的角度）
    /// </summary>
    /// <param name="spot">要看的那一件</param>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">当前视野朝向（度）</param>
    public static double AimYaw(DropSpot spot, MapPoint position, double yaw)
    {
        if (spot.FailedView is { } failed && failed.From.DistanceTo(position) <= SameStandDistance)
        {
            double FromFailed(double other) => Math.Abs(Wrap180(other - failed.Yaw));

            return spot.ClearView is { } clear && clear.From.DistanceTo(position) <= SameStandDistance && FromFailed(clear.Yaw) >= SameViewDegrees
                ? clear.Yaw
                : new[] { AimBeside(spot, position, NearAimOffset), AimBeside(spot, position, -NearAimOffset) }.MaxBy(FromFailed);
        }

        var turn = Wrap180(BearingTo(position, spot.Position) - yaw);
        return AimBeside(spot, position,
            spot.Position.DistanceTo(position) <= CharacterColumnDistance ? (turn >= 0 ? NearAimOffset : -NearAimOffset) : 0);
    }

    /// <summary>让 <paramref name="spot"/> 落在偏离画面正中 <paramref name="desired"/> 度处的朝向。镜头在人物身后，按镜头位置迭代几次修正视差</summary>
    /// <param name="spot">要看的那一件</param>
    /// <param name="position">人物位置</param>
    /// <param name="desired">希望它偏离画面正中多少度（右为正）</param>
    private static double AimBeside(DropSpot spot, MapPoint position, double desired)
    {
        var aim = BearingTo(position, spot.Position) - desired;
        for (var i = 0; i < 4; i++)
        {
            var offset = Wrap180(BearingTo(CameraOrigin(position, aim), spot.Position) - aim);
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
    /// <param name="steady">这一帧是否稳定</param>
    public object Snapshot(MapPoint position, double yaw, bool steady) => new
    {
        pos = new[] { Math.Round(position.X, 1), Math.Round(position.Y, 1) },
        yaw = Math.Round(yaw, 1),
        steady,
        spots = _spots.Where(s => s.Position.DistanceTo(position) <= 2 * MaxPlanDistance).Select(s => new
        {
            id = s.Id, state = s.State.ToString(), x = Math.Round(s.Position.X, 1), y = Math.Round(s.Position.Y, 1),
            rough = s.Rough, glimpse = s.ClearView == null, looks = s.Looks, s.Picks, s.Misses, s.Visits,
            dist = Math.Round(s.Position.DistanceTo(position), 1),
            bearing = Math.Round(BearingTo(position, s.Position), 0),
        }),
    };

    /// <summary>日志用的一句话统计</summary>
    public string Describe()
    {
        var counts = _spots.GroupBy(s => s.State).ToDictionary(g => g.Key, g => g.Count());
        int Count(DropSpotState s) => counts.GetValueOrDefault(s);
        return $"记下 {_spots.Count} 件：未捡 {Count(DropSpotState.Open)}，已捡 {Count(DropSpotState.Picked)}，" +
               $"没看到 {Count(DropSpotState.Gone)}，放弃 {Count(DropSpotState.Abandoned)}";
    }

    /// <summary>
    /// 这一帧的观测和记着的一对一配：方向差够小（或者垂直距离够近）、远近对得上的才能配，先配最像的。
    /// 放弃的也参加：它还在那里，配上才不会当成新的一件再去一次
    /// </summary>
    /// <param name="position">人物位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    /// <param name="origin">镜头位置</param>
    /// <param name="sights">这一帧的观测</param>
    /// <param name="rough">战斗中的粗看，放宽一半</param>
    private DropSpot?[] Match(MapPoint position, double yaw, MapPoint origin, IReadOnlyList<DropSight> sights, bool rough)
    {
        var slack = rough ? 1.5 : 1;
        var pairs = new List<(double Cost, int Sight, DropSpot Spot)>();
        for (var i = 0; i < sights.Count; i++)
        {
            var (dx, dy) = Direction(yaw + sights[i].OffsetDegrees);
            var guess = sights[i].Distance;
            foreach (var spot in _spots)
            {
                var vx = spot.Position.X - origin.X;
                var vy = spot.Position.Y - origin.Y;
                var along = vx * dx + vy * dy;
                var perp = Math.Abs(vx * dy - vy * dx);
                var angle = Math.Atan2(perp, along) * 180 / Math.PI;
                var distance = spot.Position.DistanceTo(position);
                // 同一个方向上一近一远的两件不能配成同一件：远近要大致对得上（粗估不准，放得宽）
                if (along <= 0 || (angle > SameDegrees * slack && perp > SameRadius * slack)
                               || distance < guess / (2 * slack) - 1 || distance > guess * 2 * slack + 2)
                {
                    continue;
                }

                pairs.Add((angle / SameDegrees + 0.5 * Math.Abs(Math.Log(Math.Max(0.3, distance) / Math.Max(0.3, guess))), i, spot));
            }
        }

        var result = new DropSpot?[sights.Count];
        var used = new HashSet<DropSpot>();
        foreach (var (_, sight, spot) in pairs.OrderBy(p => p.Cost))
        {
            if (result[sight] == null && used.Add(spot))
            {
                result[sight] = spot;
            }
        }

        return result;
    }

    /// <summary>同一帧里几乎同一个方向、差不多远的两个框</summary>
    private static bool IsTwin(DropSight a, DropSight b) =>
        Math.Abs(a.OffsetDegrees - b.OffsetDegrees) < TwinDegrees && Math.Max(a.Distance, b.Distance) <= Math.Min(a.Distance, b.Distance) * TwinRatio;

    /// <summary>
    /// 正对着却没看到的记一次没看到；够次数记为没了。离人物太近或太远、在人物挡住的那一列里的不算
    /// </summary>
    private void CountMisses(MapPoint position, double yaw, MapPoint origin, DropSpot?[] seen, double time)
    {
        // 刚看到过的不记：看一圈的六眼算同一时刻，这一眼看到、旁边那一眼没认出来的，不是没了
        foreach (var spot in OpenSpots.Where(s => !seen.Contains(s) && time - Math.Max(s.MissedAt, s.LastSeen) >= MissGap).ToList())
        {
            var r = spot.Position.DistanceTo(position);
            if (r < MissMinDistance || r > MissMaxDistance)
            {
                continue;
            }

            var offset = Math.Abs(Wrap180(BearingTo(origin, spot.Position) - yaw));
            if (offset > MissHalfFov || (offset <= CharacterColumnDegrees && r <= CharacterColumnDistance))
            {
                continue;
            }

            spot.MissedAt = time;
            spot.Misses++;
            if (spot.Misses >= MaxMisses)
            {
                spot.State = DropSpotState.Gone;
            }
        }
    }

    /// <summary>一个观测估出来的位置：线从镜头出发（镜头在人物身后），沿线走到离人物正好粗估那么远的地方</summary>
    /// <param name="origin">镜头位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    /// <param name="sight">观测</param>
    private static MapPoint PositionOf(MapPoint origin, double yaw, DropSight sight)
    {
        // 解 |t·d − D·u| = r，取正根；r 太小（人物脚下偏开的）时取最近点
        var a = sight.OffsetDegrees * Math.PI / 180;
        var sin = CameraDistance * Math.Sin(a);
        var along = CameraDistance * Math.Cos(a) + Math.Sqrt(Math.Max(0, sight.Distance * sight.Distance - sin * sin));
        var (dx, dy) = Direction(yaw + sight.OffsetDegrees);
        return new MapPoint(origin.X + along * dx, origin.Y + along * dy);
    }

    /// <summary>查表，分段线性插值，两头取端点</summary>
    private static double Interpolate((double Pixels, double Meters)[] table, double pixels)
    {
        if (pixels <= table[0].Pixels)
        {
            return table[0].Meters;
        }

        for (var i = 1; i < table.Length; i++)
        {
            var (p1, m1) = table[i];
            if (pixels <= p1)
            {
                var (p0, m0) = table[i - 1];
                return m0 + (m1 - m0) * (pixels - p0) / (p1 - p0);
            }
        }

        return table[^1].Meters;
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
