using System;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 战斗阶段（从敌人表判断）
/// </summary>
public enum CombatPhase
{
    /// <summary>开打以来还没看到过已仇恨的怪</summary>
    NotEngaged,

    /// <summary>有已仇恨的怪（或刚刚还有）</summary>
    Engaged,

    /// <summary>看到过怪，现在已仇恨的怪都没了，而且已经安静了一阵：收尾</summary>
    Clearing,
}

/// <summary>
/// 要不要按 L 让游戏确认战斗结束
/// </summary>
/// <param name="Confirm">要不要按</param>
/// <param name="Reason">原因（写日志）</param>
public readonly record struct CombatConfirmAdvice(bool Confirm, string Reason);

/// <summary>
/// 战斗状态参数
/// </summary>
/// <remarks>
/// 2026-12-11 用 7 次运行、119 场的战斗记录回放调参（CombatProbe --replay-events，结果在 E:\DevCaches\BetterGI\combat\replay-20261211）：
/// 安静 0.8/1.0/1.2 秒差别很小，取 1.0；开打没看到怪 3 秒比 2 秒少按 20 次 L（开打 2 秒时怪多半还没走到画面里）；
/// 兜底 15 秒时 59 次里 58 次游戏都说还在战斗，改 20 秒。按 L 从 454 次降到 198 次，结束确认中位晚约 1.3 秒
/// </remarks>
public sealed record CombatStateOptions
{
    /// <summary>已仇恨的怪都没了以后，安静这么久（秒，只算主界面时间）算收尾，按一次 L 确认。人在最后一下命中后就走了（中位 0 秒）</summary>
    public double ClearSeconds { get; init; } = 1.0;

    /// <summary>开打以后这么久（秒，只算主界面时间）一只已仇恨的怪都没看到，按一次 L：多半是这个点没有怪</summary>
    public double StartQuietSeconds { get; init; } = 3.0;

    /// <summary>
    /// 同上，但开打以来连可疑的迹象（血条、怪物框、箭头、伤害数字）都没有过时，提前到这么久就问。
    /// 只在动作之间能问，3 秒常常刚好错过补完盾那一下，要多打一套三 E 才问得上。
    /// 2026-12-12 回放 91 场：6 个空战斗点全都没有任何迹象，其中 4 个能提前 2.3～5.6 秒问，没有一场因此问早了
    /// </summary>
    public double StartNoSignSeconds { get; init; } = 2.2;

    /// <summary>游戏说还在战斗后，同一段安静里再确认的基础间隔（秒）；连续说还在战斗时翻倍（3、6、12 秒）</summary>
    public double RetrySeconds { get; init; } = 3;

    /// <summary>两次确认之间至少隔多久（秒）</summary>
    public double MinConfirmGapSeconds { get; init; } = 2;

    /// <summary>
    /// 有怪的证据一直在、却这么久（秒）没按过 L，也确认一次：防止误识别（比如一直认成血条的红色东西）让战斗拖到超时。
    /// 原来每 0.4 秒按一次 L，这是兜底，不是常规
    /// </summary>
    public double SafetySeconds { get; init; } = 20;
}

/// <summary>
/// 战斗状态判断（v5 设计 5.2）：敌人表是主判断，按 L 只做确认。
/// 原来 JSON 执行器每 0.4 秒、几乎每个动作切人后都按一次 L，BGI 战斗时间里 33% 在按 L；
/// 现在只在这几种时候按：收尾（已仇恨的怪都没了、安静 1 秒）、开打 3 秒什么都没看到、游戏说还在战斗后隔一阵再问、长时间没问过的兜底。
/// </summary>
/// <remarks>
/// 监视循环每帧调用 <see cref="Observe"/>，执行器在动作之间调用 <see cref="Advise"/>，按 L 的结果（不管谁按的）由 <see cref="OnVerdict"/> 记下。
/// 两边在不同线程，内部加锁。
/// </remarks>
public sealed class CombatStateArbiter
{
    /// <summary>参数</summary>
    public CombatStateOptions Options { get; }

    /// <summary>保护下面所有状态</summary>
    private readonly object _lock = new();

    /// <summary>开打时间（监视器时钟）</summary>
    private readonly double _start;

    /// <summary>本场看到过已仇恨的怪</summary>
    private bool _hasEngaged;

    /// <summary>本场有过怪的迹象（不要求已仇恨）：敌人表里有过任何一只、有过血条、首领血条或伤害数字</summary>
    private bool _hasSign;

    /// <summary>最后一次"还有怪"以后累计的主界面时间（秒）；没看到过怪时从开打算起</summary>
    private double _quiet;

    /// <summary>上一帧的时间</summary>
    private double? _lastFrame;

    /// <summary>上一帧里敌人表的"还有怪"时间，用来判断本帧有没有新证据</summary>
    private double? _lastAlive;

    /// <summary>最近一次按 L 的时间（监视器时钟），没按过时为 null</summary>
    private double? _lastConfirm;

    /// <summary>这一段安静里已经确认过（游戏说还在战斗）</summary>
    private bool _episodeConfirmed;

    /// <summary>游戏连续说还在战斗的次数</summary>
    private int _misses;

    /// <summary>
    /// 创建本场的战斗状态判断
    /// </summary>
    /// <param name="start">开打时间（监视器时钟）</param>
    /// <param name="options">参数，为 null 时用默认值</param>
    public CombatStateArbiter(double start, CombatStateOptions? options = null)
    {
        _start = start;
        Options = options ?? new CombatStateOptions();
    }

    /// <summary>当前阶段</summary>
    public CombatPhase Phase
    {
        get
        {
            lock (_lock)
            {
                return PhaseLocked();
            }
        }
    }

    /// <summary>最后一次"还有怪"以后累计的主界面时间（秒）</summary>
    public double QuietSeconds
    {
        get
        {
            lock (_lock)
            {
                return _quiet;
            }
        }
    }

    /// <summary>
    /// 监视循环每帧调用：本帧有新的"还有怪"证据就清零安静时长，否则在主界面时累计
    /// </summary>
    /// <param name="table">本帧的敌人表</param>
    /// <param name="mainUi">本帧是否在主界面（大招动画、编队界面里看不到怪不算安静）</param>
    public void Observe(EnemyTableSnapshot table, bool mainUi)
    {
        lock (_lock)
        {
            var dt = _lastFrame is { } last ? Math.Clamp(table.Time - last, 0, 1) : Math.Max(0, table.Time - _start);
            _lastFrame = table.Time;
            _hasSign |= table.Tracks.Count > 0 || table.Bars > 0 || table.BossVisible || table.LastHitTime != null;
            var fresh = table.LastAliveTime is { } alive && alive != _lastAlive;
            _lastAlive = table.LastAliveTime;
            if (fresh)
            {
                _hasEngaged = true;
                _quiet = 0;
                _episodeConfirmed = false;
                return;
            }

            if (mainUi)
            {
                _quiet += dt;
            }
        }
    }

    /// <summary>
    /// 执行器在动作之间问：现在要不要按 L 确认
    /// </summary>
    /// <param name="now">当前时间（监视器时钟）</param>
    public CombatConfirmAdvice Advise(double now)
    {
        lock (_lock)
        {
            var sinceConfirm = _lastConfirm is { } last ? now - last : double.MaxValue;
            if (sinceConfirm < Options.MinConfirmGapSeconds)
            {
                return new(false, "刚确认过");
            }

            var retry = Options.RetrySeconds * Math.Pow(2, Math.Min(Math.Max(_misses - 1, 0), 2));
            if (!_hasEngaged)
            {
                if (_quiet >= (_hasSign ? Options.StartQuietSeconds : Options.StartNoSignSeconds) && (_lastConfirm == null || sinceConfirm >= retry))
                {
                    return new(true, $"开打 {_quiet:F1} 秒没看到已仇恨的怪");
                }

                return new(false, "还没看到怪");
            }

            if (_quiet >= Options.ClearSeconds)
            {
                if (!_episodeConfirmed || sinceConfirm >= retry)
                {
                    return new(true, $"已仇恨的怪都没了，安静 {_quiet:F1} 秒");
                }

                return new(false, "游戏刚说还在战斗");
            }

            if (now - _start >= Options.SafetySeconds && sinceConfirm >= Options.SafetySeconds)
            {
                return new(true, $"{Options.SafetySeconds:F0} 秒没确认过（兜底）");
            }

            return new(false, "还有怪");
        }
    }

    /// <summary>
    /// 记下一次按 L 的结果（执行器、check 指令、接敌辅助按的都算）
    /// </summary>
    /// <param name="time">检测完的时间（监视器时钟）</param>
    /// <param name="ended">游戏是否说战斗已结束</param>
    public void OnVerdict(double time, bool ended)
    {
        lock (_lock)
        {
            _lastConfirm = time;
            _misses = ended ? 0 : _misses + 1;
            if (!ended && _quiet > 0)
            {
                _episodeConfirmed = true;
            }
        }
    }

    /// <summary>当前阶段（已在锁里）</summary>
    private CombatPhase PhaseLocked() => !_hasEngaged ? CombatPhase.NotEngaged
        : _quiet >= Options.ClearSeconds ? CombatPhase.Clearing
        : CombatPhase.Engaged;
}
