using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 盯怪：一次只盯一只怪，给持续索敌和找怪一个稳定的"现在朝哪只怪转"。只看敌人表，不动键鼠；监视器每帧在敌人表之后调用 <see cref="Update"/>。
/// </summary>
/// <remarks>
/// 用户 2026-12-11："一次找一个，用最小的行动（比如原地转向）先搜索一个，搜索不到了再去找下一个。方位都按照小地图的绝对方位"。规则：
/// <list type="number">
/// <item>方位一律是世界方位（小地图朝向 + 画面偏移，箭头也换算成世界方位，敌人表按它跟踪）：怪不动时角色怎么转方位都不变，已经朝着它就不用再转；</item>
/// <item>选定一只就一直盯着，直到它死了、过期了、或者"找过了没找到"。原来持续索敌按当帧的箭头转，同时有几个箭头时来回转
///       （2026-12-11 须弥丘丘人营地第 2 场：69 帧里 33 帧方向跳了 45° 以上）；</item>
/// <item>只有一种情况中途换：盯的怪在画面外（只有箭头或记住的方位，离开画面超过 0.6 秒），而画面里现在就有已仇恨的怪。
///       刚还在画面里的不换，两只怪的血条交替闪一下时不来回换；</item>
/// <item>"找过了没找到"：镜头已经朝着它（差 <see cref="EnemyFocusOptions.FacingDegrees"/> 以内）、在主界面里累计
///       <see cref="EnemyFocusOptions.ConfirmSeconds"/> 秒，画面里还是没看到它 → 记下，换下一只。被挡住、浮在空中、误认的箭头不会一直占着；</item>
/// <item>选下一只：画面里看得见的已仇恨怪 → 画面外有箭头的 → 画面里只有模型看到的 → 刚丢的（记住的方位）；同一档里转得最少的优先。
///       箭头在环顶部（怪在高处）的不选，水平转镜头看不到它。</item>
/// </list>
/// 一场战斗一个实例，只在监视器线程上调用。
/// </remarks>
public sealed class EnemyFocus
{
    /// <summary>参数</summary>
    public EnemyFocusOptions Options { get; }

    /// <summary>盯住的记录编号，没有时为 null</summary>
    private int? _id;

    /// <summary>朝着盯住的怪、却没看到它的主界面时间累计（秒）</summary>
    private double _facingSeconds;

    /// <summary>上一帧的时间，用来累计主界面时间</summary>
    private double? _lastTime;

    /// <summary>"找过了没找到"的记录：编号、当时的世界方位、记下的时间</summary>
    private readonly List<(int Id, double World, double Time)> _searched = [];

    /// <summary>盯住的怪最近一次在画面里的时间，换目标时清空</summary>
    private double? _currentOnScreenTime;

    /// <summary>盯住的怪离开画面这么久（秒）以内还算"刚在画面里"，不被别的画面里的怪抢走（和敌人表"刚看到过"一致）</summary>
    private const double RecentOnScreenSeconds = 0.6;

    /// <summary>
    /// 创建盯怪
    /// </summary>
    /// <param name="options">参数，为 null 时用默认值</param>
    public EnemyFocus(EnemyFocusOptions? options = null)
    {
        Options = options ?? new EnemyFocusOptions();
    }

    /// <summary>
    /// 处理一帧敌人表，返回现在盯住的怪
    /// </summary>
    /// <param name="table">本帧敌人表</param>
    /// <param name="yaw">本帧镜头朝向（度），读不出时为 null</param>
    /// <param name="mainUi">本帧是否在主界面（含秘境）；不在时不累计"朝着它没看到"的时间</param>
    /// <returns>盯住的怪，没有可盯的时为 null</returns>
    public EnemyFocusTarget? Update(EnemyTableSnapshot table, double? yaw, bool mainUi)
    {
        var t = table.Time;
        var dt = _lastTime is { } last ? Math.Clamp(t - last, 0, 0.5) : 0;
        _lastTime = t;

        // 1. 能盯的记录：没死、有世界方位、不在高处；"找过了"的记录过期了就忘掉，又出现在画面里的马上取消
        var views = table.Tracks.Where(k => k.State != EnemyTrackState.Dead && k.WorldBearing != null && !k.Elevated && KindOf(k) != null).ToList();
        _searched.RemoveAll(m => t - m.Time > Options.SearchedForgetSeconds || views.Any(v => v.Id == m.Id && OnScreen(v)));

        // 2. 盯着的那只还在不在；在画面外（离开画面超过 RecentOnScreenSeconds）、而画面里现在就有已仇恨的怪时换过去。
        //    刚还在画面里的不换：两只怪的血条交替闪一下时不来回换
        var current = _id is { } id ? views.FirstOrDefault(v => v.Id == id) : null;
        if (current != null && OnScreen(current))
        {
            _currentOnScreenTime = t;
        }

        var recentlyOnScreen = current != null && _currentOnScreenTime is { } seen && t - seen <= RecentOnScreenSeconds;
        if (current != null && !OnScreen(current) && !recentlyOnScreen && views.Any(v => OnScreen(v) && v.Engaged))
        {
            current = null;
        }

        // 3. 在画面外的：镜头朝着它累计够久还没看到，就记为"找过了没找到"
        if (current != null)
        {
            if (OnScreen(current))
            {
                _facingSeconds = 0;
            }
            else if (yaw is { } y && mainUi)
            {
                if (Math.Abs(EngagementTracker.Wrap180(current.WorldBearing!.Value - y)) <= Options.FacingDegrees)
                {
                    _facingSeconds += dt;
                    if (_facingSeconds >= Options.ConfirmSeconds)
                    {
                        _searched.Add((current.Id, current.WorldBearing.Value, t));
                        current = null;
                    }
                }
                else
                {
                    _facingSeconds = 0;
                }
            }
        }

        // 4. 没有盯着的：按类别、再按转得最少挑下一只
        if (current == null)
        {
            _facingSeconds = 0;
            current = views
                .Where(v => !IsSearched(v))
                .OrderBy(v => (int)KindOf(v)!.Value)
                .ThenBy(v => yaw is { } y ? Math.Abs(EngagementTracker.Wrap180(v.WorldBearing!.Value - y)) : 0)
                .ThenBy(v => v.LastSeenAge)
                .FirstOrDefault();
        }

        if (current?.Id != _id)
        {
            // 换了目标：它这一帧在画面里就从这一帧算，否则还没在画面里看到过
            _currentOnScreenTime = current != null && OnScreen(current) ? t : null;
        }

        _id = current?.Id;
        return current == null ? null : new EnemyFocusTarget(current.Id, current.WorldBearing!.Value, KindOf(current)!.Value, _searched.Count);
    }

    /// <summary>这条记录是不是"找过了没找到"（画面里看得见的不算）：编号对上，或者在找过的方位附近</summary>
    /// <param name="view">记录</param>
    private bool IsSearched(EnemyTrackView view) =>
        !OnScreen(view) && _searched.Any(m => m.Id == view.Id
                                              || Math.Abs(EngagementTracker.Wrap180(m.World - view.WorldBearing!.Value)) <= Options.SearchedBearingDegrees);

    /// <summary>本帧画面里看到了它（血条或身体框）</summary>
    /// <param name="view">记录</param>
    private static bool OnScreen(EnemyTrackView view) => view.Body != null || view.Bar != null;

    /// <summary>记录属于哪一类；没仇恨、也不在画面里的（模型看到过、已经离开画面）不盯，返回 null</summary>
    /// <param name="view">记录</param>
    private static EnemyFocusKind? KindOf(EnemyTrackView view)
    {
        if (OnScreen(view))
        {
            return view.Engaged ? EnemyFocusKind.OnScreen : EnemyFocusKind.BodyOnly;
        }

        if (!view.Engaged)
        {
            return null;
        }

        return view.State == EnemyTrackState.Live ? EnemyFocusKind.Arrow : EnemyFocusKind.Remembered;
    }
}
