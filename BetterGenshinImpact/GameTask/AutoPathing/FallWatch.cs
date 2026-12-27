namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 走路途中判断什么时候该开风之翼，纯计算，便于单元测试。整条路线用一个实例。
/// 只有一直往下掉才开：跳一下、刚换过人、从小坡坎上走下来都不算。
/// </summary>
public sealed class FallWatch
{
    /// <summary>
    /// 掉了这么久（秒）才开风之翼。跳一次最多 1.1 秒，换人 1 秒；手动游玩录像里掉 1～2 秒再开都没有掉血
    /// </summary>
    private const double FallSeconds = 1.2;

    /// <summary>两次看画面隔这么久（秒）以上，中间做了别的动作，重新计时</summary>
    private const double MaxGapSeconds = 0.6;

    /// <summary>按了一次没打开，隔多久（秒）再按</summary>
    private const double RetrySeconds = 0.5;

    /// <summary>落地之前最多按几次：游泳时也换不了人，按了没用，不一直按</summary>
    private const int MaxPresses = 3;

    /// <summary>放完技能至少这么久（秒）不管：刚按下时队伍栏还亮着，过一会儿才变暗</summary>
    private const double IgnoreSeconds = 2;

    /// <summary>从什么时候开始往下掉（秒）；没在往下掉为空</summary>
    private double? _since;

    /// <summary>上一次看画面的时刻（秒）</summary>
    private double _lookedAt;

    /// <summary>上一次按下的时刻（秒）</summary>
    private double _pressedAt;

    /// <summary>这次落地之前已经按了几次</summary>
    private int _presses;

    /// <summary>换不了人是下落攻击或者自己的技能造成的，看到站在地上以前不管</summary>
    private bool _ignored;

    /// <summary>最早什么时刻（秒）恢复</summary>
    private double _ignoredUntil;

    /// <summary>正开着由这里打开的风之翼</summary>
    public bool IsGliding { get; private set; }

    /// <summary>
    /// 看到站在地上以前都不管。两种时候用：路线要下落攻击；自己刚放了技能，放的时候也换不了人
    /// </summary>
    /// <param name="seconds">当前时刻（秒）</param>
    public void IgnoreUntilOnGround(double seconds)
    {
        _ignored = true;
        _ignoredUntil = seconds + IgnoreSeconds;
        _since = null;
        IsGliding = false;
    }

    /// <summary>
    /// 这一眼不管：路线正要飞、跳、爬，开不开风之翼由那边决定。轮到走路的点就重新计时，不用等落地。
    /// 2026-12-24 神里屋敷飞过了头，轮到走路的点时人还在空中，那时要等落地才恢复，掉了 5 秒没开，摔死了
    /// </summary>
    public void Skip()
    {
        _since = null;
        IsGliding = false;
    }

    /// <summary>看一眼，返回现在要不要开风之翼</summary>
    /// <param name="footing">人脚下有没有着落</param>
    /// <param name="seconds">当前时刻（秒）</param>
    public bool Observe(FootingState footing, double seconds)
    {
        var gap = seconds - _lookedAt;
        _lookedAt = seconds;
        IsGliding = footing == FootingState.GliderOrClimb && _presses > 0;
        if (footing != FootingState.Unsupported)
        {
            _since = null;
            if (footing == FootingState.OnGround)
            {
                _presses = 0;
                _ignored &= seconds < _ignoredUntil;
            }

            return false;
        }

        if (_since == null || gap > MaxGapSeconds)
        {
            _since = seconds;
        }

        if (_ignored || seconds - _since < FallSeconds || _presses >= MaxPresses || _presses > 0 && seconds - _pressedAt < RetrySeconds)
        {
            return false;
        }

        _presses++;
        _pressedAt = seconds;
        return true;
    }
}
