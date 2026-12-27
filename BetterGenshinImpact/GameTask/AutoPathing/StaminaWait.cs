namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 传送落地后，要不要接着等体力回满，纯计算，便于单元测试。等一次用一个实例。
/// </summary>
/// <remarks>
/// 来历：2026-12-23 桓那兰那的路线开头要一口气滑翔三百米，第一次走丢后传送回来，体力只剩四分之一就又起飞，半路用光摔死。
/// 平时落地看一眼，没有体力弧就走，不耽误时间。重走时体力可能刚用光，弧是红的，要过一会儿才有黄色，所以多看一阵。
/// 2026-12-24 帕克斯神庙的传送点旁边有一桶黄漆，被当成弧，两次都白等满 12 秒：真的弧一直在长，不长的就不是。
/// </remarks>
/// <param name="retrying">是不是失败后从传送点重走</param>
public sealed class StaminaWait(bool retrying)
{
    /// <summary>最多等多少秒。体力从零回满约 10 秒，再久就是认错了</summary>
    public const double MaxSeconds = 12;

    /// <summary>弧消失这么多秒，才算真的满了</summary>
    public const double SettleSeconds = 1;

    /// <summary>每隔这么多秒，看一次弧有没有变长</summary>
    public const double GrowSeconds = 2.5;

    /// <summary>
    /// 这段时间里至少要长这么多（1080p 像素）。录像里真的弧每秒长约 37，长满一格时会停 0.7 秒左右
    /// </summary>
    public const double MinGrowth = 40;

    /// <summary>上一次比长短是第几秒、当时多长；还没看到弧为空</summary>
    private (double Seconds, double Arc)? _compared;

    /// <summary>看到的黄色一直不长，不是体力弧</summary>
    public bool IsFalseAlarm { get; private set; }

    /// <summary>最近一次看到没满的弧是第几秒；为空表示不用等。重走时从落地算起</summary>
    private double? _lastSeen = retrying ? 0 : null;

    /// <summary>记下这一眼，返回还要不要接着等</summary>
    /// <param name="arc">没满的体力弧有多长（<see cref="StaminaReader.ReadArc"/>），0 是没看到</param>
    /// <param name="seconds">落地以后第几秒</param>
    public bool Next(double arc, double seconds)
    {
        if (seconds >= MaxSeconds)
        {
            return false;
        }

        if (arc > 0)
        {
            _lastSeen = seconds;
            _compared ??= (seconds, arc);
            if (seconds - _compared.Value.Seconds >= GrowSeconds)
            {
                IsFalseAlarm = arc - _compared.Value.Arc < MinGrowth;
                _compared = (seconds, arc);
            }
        }

        if (IsFalseAlarm)
        {
            return false;
        }

        return _lastSeen is { } last && seconds - last < SettleSeconds;
    }
}
