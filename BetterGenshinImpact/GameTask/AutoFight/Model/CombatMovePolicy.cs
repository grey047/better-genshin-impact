using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 移动规则（v5 设计 5.3"边走边打"，第 3 步）：每帧按敌人表和盯住的怪判断要不要按住前进、要不要冲一下。
/// <list type="number">
/// <item>不在主界面、不知道在场是谁、远程角色（法器、弓，先不走近）、首领战：不走；</item>
/// <item>画面里任何一只已仇恨的怪够得着：站住打。够得着按人的录像：框高比 ≥0.6 且竖直偏移 ≥−1.3 个玩家高；没有框时按血条长度；</item>
/// <item>朝盯住的那只怪走（一次一只，见 <see cref="EnemyFocus"/>）：它在画面里、离画面中心不远时往前走；
///       在画面外时（箭头、刚丢的怪）第一版不走（<see cref="CombatMoveOptions.OffscreenWalk"/>，由找怪原地转向去找）；打开后要镜头已经朝着它的世界方位、箭头还新鲜（刚丢的不超过 3 秒）、并且已经盯住它一会儿才走；
///       刚丢的怪刚才还够得着（被特效挡住、跑到脚下）时不走，免得走过头；
///       只有模型看到的怪（没仇恨，可能是远处的怪）不走过去；</item>
/// <item>冲一下：只给用户选定的角色，目标明显很远时，按住前进的同时点一下冲刺，两次至少隔 1.5 秒，每场有次数上限；</item>
/// <item>走不通：朝画面里的怪走了 2 秒没明显变近、朝画面外的怪走了 3 秒还没看到它，或者执行器发现在爬墙、踩空（<see cref="Block"/>），
///       就把这个方向记 10 秒，不再往那边走。不侧走绕（v5 设计第 4 节：侧走绕行被否决过）。</item>
/// </list>
/// 转镜头不在这里：持续索敌照旧负责把目标转到前方，这里只管腿。一场战斗一个实例；<see cref="Update"/> 只在监视器线程上调用，
/// <see cref="Block"/> 可以在执行器线程上调用（加锁）
/// </summary>
public sealed class CombatMovePolicy
{
    /// <summary>接敌判断的参数：画面方位换算、血条够得着的长度、大怪血条的长宽比</summary>
    private readonly EngagementTrackerOptions _tracker;

    /// <summary>保护 <see cref="_blocked"/>（执行器线程也会加）</summary>
    private readonly object _lock = new();

    /// <summary>走不通的方向：记下的时间、世界方位、原因</summary>
    private readonly List<(double Time, double World, string Reason)> _blocked = new();

    /// <summary>最近一次框到的玩家框（这一帧没框到时还能用一会儿）</summary>
    private Rect? _player;

    /// <summary>最近一次框到玩家框的时间</summary>
    private double _playerTime;

    /// <summary>当前目标（敌人表编号）</summary>
    private int? _targetId;

    /// <summary>开始盯当前目标的时间</summary>
    private double _targetSince;

    /// <summary>朝当前目标真的在走的累计时间（秒，只算主界面里按着前进的时间）</summary>
    private double _walkedSeconds;

    /// <summary>当前目标最近的一次远近（按够得着的比例），还没有时为 null</summary>
    private double? _best;

    /// <summary>记下 <see cref="_best"/> 时的累计行走时间：从这以后走了多久没变近</summary>
    private double _bestWalked;

    /// <summary>当前目标最近一次在画面里时是不是够得着：刚丢的怪刚才还够得着（被特效挡住、在脚下）时不往前走，免得走过头</summary>
    private bool _targetWasInReach;

    /// <summary>上一帧的时间</summary>
    private double? _lastTime;

    /// <summary>本场第几次冲一下（见 <see cref="CombatMoveDecision.DashSeq"/>）</summary>
    private int _dashSeq;

    /// <summary>上次冲一下的时间</summary>
    private double? _lastDash;

    /// <summary>本场记过几次走不通</summary>
    private int _blockedCount;

    /// <summary>创建本场的移动规则</summary>
    /// <param name="tracker">接敌判断的参数（和监视器同一份）</param>
    /// <param name="options">移动规则的参数，为 null 时用默认值</param>
    public CombatMovePolicy(EngagementTrackerOptions tracker, CombatMoveOptions? options = null)
    {
        _tracker = tracker;
        Options = options ?? new CombatMoveOptions();
    }

    /// <summary>参数</summary>
    public CombatMoveOptions Options { get; }

    /// <summary>本场冲了（或者只记录时：想冲）几下</summary>
    public int Dashes => _dashSeq;

    /// <summary>本场记过几次走不通</summary>
    public int BlockedCount
    {
        get
        {
            lock (_lock)
            {
                return _blockedCount;
            }
        }
    }

    /// <summary>
    /// 判断一帧
    /// </summary>
    /// <param name="table">本帧的敌人表</param>
    /// <param name="focus">本帧盯住的怪，没有时为 null</param>
    /// <param name="yaw">镜头朝向（度，小地图读出），读不出时为 null</param>
    /// <param name="player">本帧的玩家框（1080P），没框到时为 null</param>
    /// <param name="mainUi">本帧是否在主界面（含秘境）</param>
    /// <param name="context">在场角色和角色是不是真的在走</param>
    public CombatMoveDecision Update(EnemyTableSnapshot table, EnemyFocusTarget? focus, double? yaw, Rect? player, bool mainUi,
        CombatMoveContext context)
    {
        var t = table.Time;
        var dt = _lastTime is { } last ? Math.Clamp(t - last, 0, 0.5) : 0;
        _lastTime = t;

        // 0. 准备：玩家框（这一帧没框到时用最近的）、过期的"走不通"、换了目标就重新计
        if (player is { } p)
        {
            _player = p;
            _playerTime = t;
        }

        var playerBox = _player is { } kept && t - _playerTime <= Options.PlayerMemorySeconds ? kept : (Rect?)null;
        lock (_lock)
        {
            _blocked.RemoveAll(b => t - b.Time > Options.BlockedSeconds);
        }

        if (focus?.TrackId != _targetId)
        {
            _targetId = focus?.TrackId;
            _targetSince = t;
            _walkedSeconds = 0;
            _best = null;
            _bestWalked = 0;
            _targetWasInReach = false;
        }

        if (context.Walking && mainUi)
        {
            _walkedSeconds += dt;
        }

        // 1. 不走的情况
        if (!mainUi)
        {
            return Stand(t, "不在主界面", focus?.TrackId, null);
        }

        if (context.Melee == null)
        {
            return Stand(t, "不知道在场的是谁", focus?.TrackId, null);
        }

        if (context.Melee == false)
        {
            return Stand(t, "远程角色先不走近", focus?.TrackId, null);
        }

        if (table.BossVisible)
        {
            return Stand(t, "首领战先不走", focus?.TrackId, null);
        }

        // 2. 画面里有已仇恨的怪够得着：站住打
        foreach (var k in table.Tracks)
        {
            if (k.State != EnemyTrackState.Dead && k.Engaged && InReach(k, playerBox))
            {
                if (k.Id == focus?.TrackId)
                {
                    _targetWasInReach = true;
                }

                return Stand(t, $"{k.Id} 号够得着", k.Id, Closeness(k, playerBox));
            }
        }

        // 3. 朝盯住的怪走
        if (focus == null)
        {
            return Stand(t, "没有要追的怪", null, null);
        }

        var id = focus.TrackId;
        var view = table.Tracks.FirstOrDefault(k => k.Id == id);
        if (view == null)
        {
            return Stand(t, $"{id} 号不在表里", id, null);
        }

        if (BlockedReason(focus.WorldBearing) is { } blocked)
        {
            return Stand(t, $"{id} 号那边走不通（{blocked}）", id, Closeness(view, playerBox));
        }

        if (focus.Kind == EnemyFocusKind.BodyOnly)
        {
            return Stand(t, $"{id} 号只有模型看到、没仇恨，不走过去", id, Closeness(view, playerBox));
        }

        return view.Body != null || view.Bar != null
            ? TowardOnScreen(t, focus, view, playerBox, context)
            : TowardOffScreen(t, focus, view, yaw);
    }

    /// <summary>
    /// 记下一个走不通的方向（执行器发现在爬墙、踩空时也调用）
    /// </summary>
    /// <param name="time">时间（监视器时钟）</param>
    /// <param name="world">走不通的世界方位（度）</param>
    /// <param name="reason">原因</param>
    public void Block(double time, double world, string reason)
    {
        lock (_lock)
        {
            _blocked.Add((time, world, reason));
            _blockedCount++;
        }
    }

    /// <summary>朝画面里的目标走：离中心不远才走；走了一阵没变近就记"走不通"；明显很远时冲一下</summary>
    private CombatMoveDecision TowardOnScreen(double t, EnemyFocusTarget focus, EnemyTrackView view, Rect? playerBox, CombatMoveContext context)
    {
        var id = focus.TrackId;
        var rect = view.Body ?? view.Bar!.Value;
        // 走到这里说明它在画面里、够不着
        _targetWasInReach = false;
        var bearing = EngagementTracker.ScreenBearing(rect.X + rect.Width / 2.0, _tracker);
        var closeness = Closeness(view, playerBox);
        if (closeness is not { } c)
        {
            return Stand(t, $"{id} 号看不出远近（没框到角色也没有血条）", id, null);
        }

        // 远近明显变大（怪走过来也算）就从这时起重新计"走了多久没变近"
        if (_best == null || c >= _best.Value * (1 + Options.StuckMinGrowth))
        {
            _best = c;
            _bestWalked = _walkedSeconds;
        }

        if (Math.Abs(bearing) > Options.FrontDegrees)
        {
            return Stand(t, $"{id} 号在画面边上（{bearing:F0}°），等镜头转过去", id, c);
        }

        if (_walkedSeconds - _bestWalked >= Options.StuckSeconds)
        {
            Block(t, focus.WorldBearing, $"走了 {Options.StuckSeconds:F0} 秒没变近");
            return Stand(t, $"朝 {id} 号走了 {Options.StuckSeconds:F0} 秒没变近，这个方向记为走不通", id, c);
        }

        var reason = $"朝 {id} 号走（远近 {c:F2}）";
        if (context.SprintAllowed && context.Walking && _walkedSeconds >= Options.DashAfterWalkSeconds && c < Options.FarCloseness
            && _dashSeq < Options.DashBudget && (_lastDash == null || t - _lastDash.Value >= Options.DashCooldownSeconds))
        {
            _dashSeq++;
            _lastDash = t;
            reason += $"，明显很远，冲一下（第 {_dashSeq} 下）";
        }

        return new CombatMoveDecision(t, true, reason, id, c, _dashSeq);
    }

    /// <summary>朝画面外的目标走：盯住一会儿、镜头已经朝着它、方位还新鲜才走；走了一阵还没看到就记"走不通"</summary>
    private CombatMoveDecision TowardOffScreen(double t, EnemyFocusTarget focus, EnemyTrackView view, double? yaw)
    {
        var id = focus.TrackId;
        if (!Options.OffscreenWalk)
        {
            return Stand(t, $"{id} 号不在画面里，先原地转向找，不朝看不见的怪走", id, null);
        }

        if (t - _targetSince < Options.FocusSettleSeconds)
        {
            return Stand(t, $"刚盯上 {id} 号，先看清", id, null);
        }

        if (yaw is not { } y)
        {
            return Stand(t, "读不出镜头朝向", id, null);
        }

        var turn = EngagementTracker.Wrap180(focus.WorldBearing - y);
        if (Math.Abs(turn) > Options.FacingDegrees)
        {
            return Stand(t, $"{id} 号在 {turn:F0}°，等镜头转过去", id, null);
        }

        // 刚丢的怪刚才还够得着（被技能特效挡住、跑到脚下）：站着打，不朝它的方位走过头
        if (focus.Kind == EnemyFocusKind.Remembered && _targetWasInReach)
        {
            return Stand(t, $"{id} 号刚才还够得着，看不到了也先不走", id, null);
        }

        var arrow = focus.Kind == EnemyFocusKind.Arrow;
        var trust = arrow ? Options.ArrowFreshSeconds : Options.RememberedTrustSeconds;
        if (view.LastSeenAge > trust)
        {
            return Stand(t, $"{id} 号的方位太旧（{view.LastSeenAge:F1} 秒前）", id, null);
        }

        if (_walkedSeconds >= Options.OffscreenWalkSeconds)
        {
            Block(t, focus.WorldBearing, $"朝方位走了 {Options.OffscreenWalkSeconds:F0} 秒没看到怪");
            return Stand(t, $"朝 {id} 号的方位走了 {Options.OffscreenWalkSeconds:F0} 秒还没看到，这个方向记为走不通", id, null);
        }

        return new CombatMoveDecision(t, true, $"朝 {id} 号的方位走（{(arrow ? "箭头" : "刚丢的怪")}，{focus.WorldBearing:F0}°）", id, null, _dashSeq);
    }

    /// <summary>
    /// 一只怪够不够得着：顶部血条（离得很近的高个子怪）算够得着；有身体框和玩家框时按人的录像的规则；否则按血条长度
    /// </summary>
    /// <param name="view">敌人表里的一只怪</param>
    /// <param name="player">玩家框，没有时为 null</param>
    private bool InReach(EnemyTrackView view, Rect? player)
    {
        if (view.TopBar)
        {
            return true;
        }

        if (view.Body is { } body && player is { Height: > 0 } p)
        {
            var heightRatio = (double)body.Height / p.Height;
            var dy = (double)(body.Bottom - p.Bottom) / p.Height;
            return heightRatio >= Options.ReachHeightRatio && dy >= Options.ReachMinDy;
        }

        return view.Bar is { } bar && bar.Width >= ReachLength(bar);
    }

    /// <summary>
    /// 一只怪的远近，按够得着的比例（1 为刚够得着）：顶部血条算 1；有身体框和玩家框时按框高比；否则按血条长度；都没有时为 null
    /// </summary>
    /// <param name="view">敌人表里的一只怪</param>
    /// <param name="player">玩家框，没有时为 null</param>
    private double? Closeness(EnemyTrackView view, Rect? player)
    {
        if (view.TopBar)
        {
            return 1;
        }

        if (view.Body is { } body && player is { Height: > 0 } p)
        {
            return Math.Round((double)body.Height / p.Height / Options.ReachHeightRatio, 3);
        }

        return view.Bar is { } bar ? Math.Round((double)bar.Width / ReachLength(bar), 3) : null;
    }

    /// <summary>这条血条长到多少算够得着：大怪（长宽比大）和小怪分开，和接敌判断同一套</summary>
    /// <param name="bar">血条框</param>
    private int ReachLength(Rect bar) =>
        bar.Height > 0 && (double)bar.Width / bar.Height >= _tracker.EliteLengthRatio ? _tracker.EliteReachLength : _tracker.NormalReachLength;

    /// <summary>这个世界方位在不在走不通的方向附近，在时返回原因</summary>
    /// <param name="world">世界方位（度）</param>
    private string? BlockedReason(double world)
    {
        lock (_lock)
        {
            foreach (var b in _blocked)
            {
                if (Math.Abs(EngagementTracker.Wrap180(world - b.World)) <= Options.BlockedDegrees)
                {
                    return b.Reason;
                }
            }
        }

        return null;
    }

    /// <summary>不走的判断</summary>
    private CombatMoveDecision Stand(double t, string reason, int? targetId, double? closeness) =>
        new(t, false, reason, targetId, closeness, _dashSeq);
}
