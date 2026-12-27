using BetterGenshinImpact.GameTask.AutoPathing.Model;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>走路途中，这一眼认出来的位置能不能用</summary>
public enum WalkPositionState
{
    /// <summary>认出来了，也说得通</summary>
    Known,

    /// <summary>刚丢了一两眼：按上一次的位置接着走，免得走路一顿一顿</summary>
    Brief,

    /// <summary>丢了一阵：要停下来重新认，不能拿旧位置继续走</summary>
    Lost,
}

/// <summary>
/// 走路时判断自己的位置丢没丢，纯计算，便于单元测试。走向一个路线点用一个实例。
/// 「丢了」有三种：小地图没认出来；离要去的点远得不可能；和上一次的位置比，跳得比人能走的还远。
/// </summary>
/// <remarks>
/// 来历：认不出位置时一直按着前进，2026-11-29 层岩巨渊走下了桥，2026-12-11 沙之眼走了 6 秒后全队倒下。
/// </remarks>
/// <param name="unitsPerMeter">1 米是多少地图图像坐标</param>
public sealed class WalkPositionGuard(double unitsPerMeter)
{
    /// <summary>离要去的点超过这么远（地图图像坐标）就是认错了：路线上相邻两点没有这么远的</summary>
    public const double TooFarFromTarget = 500;

    /// <summary>人最快一秒能走多少米：冲刺约 7，赶路技能更快，留足余量</summary>
    private const double MaxSpeed = 30;

    /// <summary>认位置本身的误差，加上大招、传动机关这类一下子的位移（米）</summary>
    private const double JumpSlack = 15;

    /// <summary>连着这么多眼都认不出，才可能算丢了</summary>
    private const int LostLooks = 3;

    /// <summary>认不出持续这么久（秒），才可能算丢了</summary>
    private const double LostSeconds = 0.5;

    /// <summary>上一次说得通的位置（地图图像坐标）；还没有为空</summary>
    public Point2f? LastKnown { get; private set; }

    /// <summary>上一次说得通的时刻（秒）</summary>
    private double _knownAt;

    /// <summary>连着几眼认不出</summary>
    private int _badLooks;

    /// <summary>从什么时候开始认不出（秒）</summary>
    private double _badSince;

    /// <summary>这一眼的位置说不说得通，说得通就记下来</summary>
    /// <param name="position">这一眼认出来的位置（地图图像坐标），没认出来为空</param>
    /// <param name="target">要去的点</param>
    /// <param name="seconds">当前时刻（秒）</param>
    public bool Accept(Point2f? position, Waypoint target, double seconds)
    {
        if (position is not { } here || Navigation.GetDistance(target, here) > TooFarFromTarget)
        {
            return false;
        }

        // 隔得越久，人能走到的范围越大，所以真的换了地方时，等一会儿也会被接受
        if (LastKnown is { } last && last.DistanceTo(here) / unitsPerMeter > MaxSpeed * (seconds - _knownAt) + JumpSlack)
        {
            return false;
        }

        LastKnown = here;
        _knownAt = seconds;
        _badLooks = 0;
        return true;
    }

    /// <summary>看一眼位置丢没丢</summary>
    /// <param name="position">这一眼认出来的位置（地图图像坐标），没认出来为空</param>
    /// <param name="target">要去的点</param>
    /// <param name="seconds">当前时刻（秒）</param>
    public WalkPositionState Observe(Point2f? position, Waypoint target, double seconds)
    {
        if (Accept(position, target, seconds))
        {
            return WalkPositionState.Known;
        }

        // 从头就没认出来过，没有旧位置可用，一步都不能走
        if (LastKnown == null)
        {
            return WalkPositionState.Lost;
        }

        if (_badLooks++ == 0)
        {
            _badSince = seconds;
        }

        return _badLooks >= LostLooks && seconds - _badSince >= LostSeconds ? WalkPositionState.Lost : WalkPositionState.Brief;
    }
}
