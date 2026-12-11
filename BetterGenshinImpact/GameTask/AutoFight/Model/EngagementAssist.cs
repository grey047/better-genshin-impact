using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 接敌辅助（步骤 3，开关默认关闭）：执行器在每条命令前调用 <see cref="BeforeCommandAsync"/>，
/// 按 <see cref="EngagementMonitor"/> 的最新判断决定要不要提前检查战斗结束、要不要转向目标冲刺过去。
/// 规则在 <see cref="EngagementAssistPolicy"/>，这里只负责执行：
/// <list type="bullet">
/// <item>提前结束检测走执行器传进来的结束检测，和 check 指令同一套；</item>
/// <item>冲刺前按小地图朝向闭环转向目标的世界方位；冲刺中目标被特效挡住时按记住的方位继续，不原地转圈；</item>
/// <item>只有用户选定的冲刺角色、在它上场以后才冲刺；其余角色只做提前结束检测，approach 指令照旧；</item>
/// <item>开打前第一次判断：冲刺角色已在场上（例如它就是行走位）时，等监视器出第一帧，怪够不着就先冲过去贴着打；</item>
/// <item>找怪：游戏说还在战斗、画面里却看不到怪时，先朝最后看到怪的方向去，再原地转一圈（提前结束检测判"没结束"后紧接着做）；</item>
/// <item>打不到（连续一段时间没有进展、也看不到可冲的血条）时，先按上一条找完，还找不到才结束本场，由战后拾取接着看；</item>
/// <item>策略里的 stick 指令（<see cref="RunStickCommand"/>）：朝怪的方向走近，不冲刺，技能放完站场普攻前用；</item>
/// <item>给持续索敌提供"往哪边转"（<see cref="Seek"/>）：看得见的血条；没有血条时跟着左、右、下方的箭头转（当帧方向，转完再看）；
///       箭头都在环顶部（怪在高处）或没有任何敌人迹象时原地不转；</item>
/// <item>转向和冲刺期间暂停持续索敌，按键在 finally 里松开，失焦、暂停、取消时立刻松键退出。</item>
/// </list>
/// 一场战斗一个实例。除 <see cref="Seek"/> 在持续索敌的线程上调用外，其余只在战斗命令所在的线程上调用。
/// </summary>
public sealed class EngagementAssist : IDisposable
{
    /// <summary>当前战斗的接敌辅助，没有时为 null；approach 指令通过它改走冲刺接近</summary>
    private static EngagementAssist? _current;

    /// <summary>截图、转向所用的运行环境</summary>
    private readonly GameRuntime _runtime;

    /// <summary>提供最新判断的监视器</summary>
    private readonly EngagementMonitor _monitor;

    /// <summary>执行器的战斗结束检测，返回是否判定结束；本场关闭了结束检测时为 null，不做提前结束</summary>
    private readonly Func<Task<bool>>? _checkFinish;

    /// <summary>战斗的取消令牌</summary>
    private readonly CancellationToken _ct;

    /// <summary>规则</summary>
    private readonly EngagementAssistPolicy _policy;

    /// <summary>本场记下的"走不过去"的方位</summary>
    private readonly List<EngagementUnreachableMark> _unreachable = new();

    /// <summary>本场已用掉的冲刺时间（秒）</summary>
    private double _sprintUsedSeconds;

    /// <summary>上次判断的时间（监视器时钟）</summary>
    private double? _lastEvaluation;

    /// <summary>提前结束检测连续判"没结束"的次数，用来加长下一次的间隔</summary>
    private int _finishCheckMisses;

    /// <summary>策略按住、还没松开的按键和鼠标数（keydown/mousedown 加一，keyup/mouseup 减一）</summary>
    private int _heldInputs;

    /// <summary>本场提前结束检测的次数</summary>
    private int _finishChecks;

    /// <summary>本场冲刺的次数</summary>
    private int _sprints;

    /// <summary>负责冲刺接近的角色（用户选定）；为空时只提前检查结束，不冲刺</summary>
    private readonly IReadOnlySet<string> _sprintAvatars;

    /// <summary>
    /// 按命令顺序推断的在场角色：命令执行时会切到它的角色。只用来判断"冲刺的是不是选定的角色"，
    /// 不处理切人失败、宏类命令不切人这类少见情况。开打时为识别到的出战角色（通常是行走位），识别失败时为 null
    /// </summary>
    private string? _onFieldAvatar;

    /// <summary>本场是否已经做过"没见过怪，结束前转一圈看看"</summary>
    private bool _lookedAround;

    /// <summary>本场因为"画面里还有血条"拦下"已结束"的次数</summary>
    private int _endVetoes;

    /// <summary>本场第一次拦下"已结束"的时间（监视器时钟），没拦过时为 null</summary>
    private double? _firstEndVeto;

    /// <summary>本场是否已经记过"打不到但由任务判定结束、不收工"（结束检测关闭的战斗只记一次）</summary>
    private bool _giveUpSuppressed;

    /// <summary>这一段"看不到怪"里找到哪一步（0 还没找，1 朝最后看到怪的方向去过，2 原地转过一圈）；又看到怪或打中时清零</summary>
    private int _searchStage;

    /// <summary>上次清零找怪阶段时的"最近一次进展"时间（监视器时钟），进展更新了才清零</summary>
    private double? _searchProgressTime;

    /// <summary>本场找怪的次数（朝最后看到怪的方向去 + 原地转一圈）</summary>
    private int _searches;

    /// <summary>本场只按住前进走近（不冲刺）的次数：stick 指令、非冲刺角色找怪和"走过去让怪发现"</summary>
    private int _walks;

    private EngagementAssist(GameRuntime runtime, EngagementMonitor monitor, Func<Task<bool>>? checkFinish,
        IReadOnlySet<string> sprintAvatars, string? onFieldAvatar, EngagementAssistOptions? options, CancellationToken ct)
    {
        _runtime = runtime;
        _monitor = monitor;
        _checkFinish = checkFinish;
        _sprintAvatars = sprintAvatars;
        _onFieldAvatar = onFieldAvatar;
        _policy = new EngagementAssistPolicy(options);
        _ct = ct;
    }

    /// <summary>当前战斗的接敌辅助，没有时为 null</summary>
    public static EngagementAssist? Current => Volatile.Read(ref _current);

    /// <summary>已经朝着建议方向（差值不超过此角度，度）时持续索敌不再转，和 <see cref="Seek"/> 判断"对着指示标"用同一个值</summary>
    public double SeekHoldDegrees => _policy.Options.SeekHoldDegrees;

    /// <summary>
    /// 开关打开且监视器已启动时创建本场的接敌辅助，否则返回 null
    /// </summary>
    /// <param name="enabled">本场是否打开接敌辅助</param>
    /// <param name="runtime">运行环境</param>
    /// <param name="monitor">接敌监视器</param>
    /// <param name="checkFinish">执行器的战斗结束检测；本场关闭了结束检测时传 null</param>
    /// <param name="sprintAvatars">负责冲刺接近的角色，逗号分隔；留空表示都不冲刺</param>
    /// <param name="onFieldAvatar">开打时的出战角色，识别不出时为 null（这时开打前不冲刺）</param>
    /// <param name="ct">战斗的取消令牌</param>
    public static EngagementAssist? TryStart(bool enabled, GameRuntime runtime, EngagementMonitor? monitor,
        Func<Task<bool>>? checkFinish, string? sprintAvatars, string? onFieldAvatar, CancellationToken ct)
    {
        if (!enabled || monitor == null)
        {
            return null;
        }

        var avatars = EngagementAssistPolicy.ParseSprintAvatars(sprintAvatars);
        var assist = new EngagementAssist(runtime, monitor, checkFinish, avatars, onFieldAvatar, null, ct);
        Volatile.Write(ref _current, assist);
        Logger.LogInformation("[接敌辅助] 已开启：怪打完提前检查结束，打不到就收工；冲刺接近的角色：{Avatars}；开打时在场：{OnField}",
            avatars.Count > 0 ? string.Join("、", avatars) : "未选，不冲刺", onFieldAvatar ?? "未识别");
        return assist;
    }

    /// <summary>
    /// 命令前调用：按规则判断，需要时提前检查战斗结束或冲刺接近，做完再执行这条命令
    /// </summary>
    /// <param name="avatar">执行这条命令的角色</param>
    /// <param name="command">即将执行的命令</param>
    /// <returns>是否已判定战斗结束（这时执行器应结束本场，不再执行这条命令）</returns>
    public async Task<bool> BeforeCommandAsync(string avatar, CombatCommand command)
    {
        var ended = false;
        var now = _monitor.Now;
        var attackLike = IsAttackLike(command.Method);
        if (_policy.ShouldEvaluate(attackLike, _heldInputs > 0, now, _lastEvaluation))
        {
            // 冲刺只在选定的角色已经上场后做：要换人的命令执行时才切人，命令前冲的会是上一个角色（2026-11-29 第 2 场）。
            // approach 指令的冲刺留到切人之后的 TryRunApproachCommand
            var sprintAllowed = command.Method != Method.Approach && avatar == _onFieldAvatar && _sprintAvatars.Contains(avatar);

            // 开打前：冲刺角色已经在场上（行走位就是它）时，等监视器出第一帧再判断，怪够不着就先贴过去再放技能
            var opening = _lastEvaluation == null && sprintAllowed && attackLike;
            if (opening)
            {
                now = await WaitFirstStateAsync();
            }

            ended = await EvaluateAsync(avatar, false, sprintAllowed, now, opening);
        }

        // 这条命令执行时会切到这个角色；"当前角色"不切人
        if (command.Name != CombatScriptParser.CurrentAvatarName)
        {
            _onFieldAvatar = avatar;
        }

        // 这条命令会按下或松开按键时，更新"策略正按着键"的计数，按着键的连段中间不插入动作
        if (command.Method == Method.KeyDown || command.Method == Method.MouseDown)
        {
            _heldInputs++;
        }
        else if ((command.Method == Method.KeyUp || command.Method == Method.MouseUp) && _heldInputs > 0)
        {
            _heldInputs--;
        }

        return ended;
    }

    /// <summary>
    /// approach 指令（已切到这个角色）：角色是选定的冲刺角色时，按 approach 的要求判断一次并冲刺接近（不提前检查结束），返回 true；
    /// 不是时返回 false，由调用方照旧接近
    /// </summary>
    /// <param name="avatar">角色</param>
    public bool TryRunApproachCommand(string avatar)
    {
        _onFieldAvatar = avatar;
        if (!_sprintAvatars.Contains(avatar))
        {
            return false;
        }

        EvaluateAsync(avatar, true, true, _monitor.Now, false).GetAwaiter().GetResult();
        return true;
    }

    /// <summary>
    /// stick 指令（已切到这个角色）：按监视器看到的怪转过去走近，不冲刺、不占冲刺时间，规则见 <see cref="EngagementAssistPolicy.DecideStick"/>。
    /// 已经贴着、怪在高处、不知道怪在哪时不动
    /// </summary>
    /// <param name="avatar">角色</param>
    /// <param name="maxSeconds">最长走多久（秒）</param>
    public void RunStickCommand(string avatar, double maxSeconds)
    {
        _onFieldAvatar = avatar;
        var decision = _policy.DecideStick(_monitor.LastState, _monitor.Now, _unreachable, _monitor.TrackerOptions, maxSeconds);
        if (decision.Action != EngagementAssistAction.Walk)
        {
            Logger.LogDebug("[接敌辅助] {Avatar} 贴身不走：{Reason}", avatar, decision.Reason);
            _monitor.Event("assist", new { action = "stick", avatar, moved = false, reason = decision.Reason });
            return;
        }

        SprintAsync(avatar, decision, false).GetAwaiter().GetResult();
    }

    /// <summary>
    /// 持续索敌找不到怪、准备转视角时调用（持续索敌线程），返回转向建议（世界方位，由调用方闭环转过去）：
    /// <list type="number">
    /// <item>没有新鲜的识别结果：Known 为 false，持续索敌照旧按固定步长转；</item>
    /// <item>画面里现在看得见可冲的血条：转向它的世界方位；</item>
    /// <item>只看得到箭头、箭头在左、右、下方：按当帧箭头的方向转（左右约 90°、下方约 180°）。转完再看，箭头还在同一侧就接着转，
    ///       直到看到血条。不取平均：怪在移动时平均值落后好几秒（2026-11-29 22:46 那场怪绕到身后，晚了约 5 秒才转）；</item>
    /// <item>箭头都在环顶部：怪在高处，水平转镜头看不到它，原地不转；镜头正在快速转动的帧方位不可信，等下一帧；</item>
    /// <item>画面里没有任何敌人迹象：原地不转。没有遮挡时面前的怪一定看得到，没有箭头就没有看不到的怪；
    ///       原来会盲转，草里的怪不过来时 5 秒转一整圈也找不到（2026-11-29 第二轮锄地实测第 2 场）。</item>
    /// </list>
    /// 已经朝着建议方向（差值不超过 <see cref="EngagementAssistOptions.SeekHoldDegrees"/>）时由调用方决定不转
    /// </summary>
    /// <param name="cameraYaw">当前镜头朝向（度，小地图读出）</param>
    public EngagementSeekAdvice Seek(double cameraYaw)
    {
        var options = _policy.Options;
        var state = _monitor.LastState;
        var now = _monitor.Now;
        if (state == null || now - state.Time > options.MaxStateAge)
        {
            return new(false, null, "没有新鲜的识别结果");
        }

        // 1. 看得见可冲的血条：朝它转
        if (state.Target is { WorldBearing: { } world } target && now - target.SeenTime <= options.FreshTargetSeconds)
        {
            return new(true, world, "看得见血条");
        }

        // 1.5 没有可用血条也没有箭头，只有怪物模型看到怪（例如精英怪的血条在画面顶部被滤掉）：朝它转，不走；
        //     镜头在快速转动的帧方位不可信，等下一帧
        if (state.Source == EngagementDirectionSource.EnemyBody)
        {
            return state.Rotating || state.WorldBearing is not { } body
                ? new(true, null, "怪物模型看到怪，镜头在转或读不出朝向，等下一帧")
                : new(true, body, "怪物模型看到怪");
        }

        // 2. 只看得到箭头：顶部是高处，不转；左、右、下方按当帧方向转
        if (state.Source == EngagementDirectionSource.Indicator)
        {
            if (state.Elevated)
            {
                return new(true, null, "箭头在顶部，怪在高处");
            }

            if (state.Rotating)
            {
                return new(true, null, "镜头在转，等下一帧");
            }

            if (state.WorldBearing is { } arrow)
            {
                return new(true, arrow, $"箭头在{ArrowSide(state.Bearing ?? 0)}");
            }
        }

        // 3. 没有任何敌人迹象：不盲转。还有别的迹象（首领血条、背后的血条）时照旧按固定步长转
        return state.EnemySignal ? new(false, null, "有敌人迹象但定不出方向") : new(true, null, "没有敌人迹象");
    }

    /// <summary>箭头在环上的哪一侧（写日志用）：左、右，或者身后（偏开 135° 以上）</summary>
    /// <param name="bearing">箭头相对镜头的方位（度）</param>
    private static string ArrowSide(double bearing) => Math.Abs(bearing) > 135 ? "身后" : bearing < 0 ? "左边" : "右边";

    /// <summary>
    /// 开打前等监视器出第一帧（最多 <see cref="EngagementAssistOptions.OpeningWaitSeconds"/>），返回等完时的监视器时钟
    /// </summary>
    private async Task<double> WaitFirstStateAsync()
    {
        var timer = Stopwatch.StartNew();
        while (_monitor.LastState == null && timer.Elapsed.TotalSeconds < _policy.Options.OpeningWaitSeconds)
        {
            await Task.Delay(50, _ct);
        }

        return _monitor.Now;
    }

    /// <summary>
    /// 判断一次并执行决定
    /// </summary>
    /// <param name="avatar">角色</param>
    /// <param name="forced">是否由 approach 指令触发</param>
    /// <param name="sprintAllowed">这次能不能冲刺（选定的冲刺角色、并且已经在场上）</param>
    /// <param name="now">当前时间（监视器时钟）</param>
    /// <param name="opening">是否为开打前的第一次判断</param>
    /// <returns>是否已判定战斗结束</returns>
    private async Task<bool> EvaluateAsync(string avatar, bool forced, bool sprintAllowed, double now, bool opening)
    {
        _lastEvaluation = now;
        var state = _monitor.LastState;

        // 又看到敌人或命中了：之前"提前检查判没结束"的次数清零，下一次安静时按基础间隔检查
        if (state is { QuietSeconds: { } quiet } && quiet < _policy.Options.QuietSeconds)
        {
            _finishCheckMisses = 0;
        }

        // 又打中了：这一段"打不到、找不到"结束，下一段从头找起。只看到箭头或血条不算：
        // 怪在墙后够不着时侧面的箭头一直在，按"看到"清零会一直找下去、永远不收工
        if (state?.LastProgressTime is { } progress && progress != _searchProgressTime)
        {
            _searchProgressTime = progress;
            _searchStage = 0;
        }

        var sinceCheck = (DateTime.Now - AutoFightTask.LastFightFinishCheckTime).TotalSeconds;
        var context = new EngagementAssistContext(now, forced, _sprintUsedSeconds, sinceCheck,
            _policy.Options.FinishCheckCooldown * Math.Pow(2, Math.Min(_finishCheckMisses, 2)), _unreachable, sprintAllowed, opening,
            _searchStage, _monitor.LastGameVerdict);
        var decision = _policy.Decide(state, context);
        if (decision.Action == EngagementAssistAction.CheckFinish)
        {
            // 提前检查判了结束也一样：画面里还有血条就不收工
            if (_checkFinish == null)
            {
                return false;
            }

            if (await CheckFinishAsync(avatar, _checkFinish, decision.Reason))
            {
                return !await KeepFightingAsync();
            }

            // 游戏说还在战斗、画面里却没有怪：紧接着按找怪规则再判断一次（结束检测刚更新了游戏的判断）
            decision = _policy.Decide(_monitor.LastState, context with { Now = _monitor.Now, GameVerdict = _monitor.LastGameVerdict });
            if (decision.Action is not (EngagementAssistAction.Search or EngagementAssistAction.LookAround))
            {
                return false;
            }
        }

        switch (decision.Action)
        {
            case EngagementAssistAction.Sprint:
                await SprintAsync(avatar, decision, true);
                return false;
            case EngagementAssistAction.Search:
                // 朝最后看到怪的方向去：冲刺角色在场、冲刺时间没用完时冲，否则走过去；路上看到血条按血条判断，到位就停
                _searchStage = 1;
                _searches++;
                var remaining = (state!.BossFight ? _policy.Options.BossSprintBudgetSeconds : _policy.Options.FightSprintBudgetSeconds) - _sprintUsedSeconds;
                var dash = sprintAllowed && remaining > 0.2;
                _monitor.Event("assist", new { action = "search", avatar, reason = decision.Reason, dash, world = decision.WorldBearing });
                await SprintAsync(avatar, dash ? decision with { MaxSeconds = Math.Min(decision.MaxSeconds, remaining) } : decision, dash);
                return false;
            case EngagementAssistAction.LookAround:
                _searchStage = 2;
                _searches++;
                Logger.LogInformation("[接敌辅助] {Avatar} {Reason}", avatar, decision.Reason);
                _monitor.Event("assist", new { action = "searchLookAround", avatar, reason = decision.Reason });
                await LookAroundAsync();
                return false;
            case EngagementAssistAction.GiveUp:
                // 关闭了结束检测的战斗（秘境、地脉花）由任务自己判定结束，提前收工会把还没打完的战斗丢下，这里只记一次不执行
                if (_checkFinish == null)
                {
                    if (!_giveUpSuppressed)
                    {
                        _giveUpSuppressed = true;
                        Logger.LogInformation("[接敌辅助] {Avatar} {Reason}，本场由任务判定结束，不收工", avatar, decision.Reason);
                        _monitor.Event("assist", new { action = "giveUpSuppressed", avatar, reason = decision.Reason });
                    }

                    return false;
                }

                Logger.LogWarning("[接敌辅助] {Avatar} {Reason}，找过也没找到，判定打不到，结束本场继续走路线（拾取时又看到敌人会回来再打）", avatar, decision.Reason);
                _monitor.Event("assist", new { action = "giveUp", avatar, reason = decision.Reason });
                return true;
            default:
                if (opening)
                {
                    Logger.LogInformation("[接敌辅助] 开打前不冲刺：{Reason}", decision.Reason);
                }

                return false;
        }
    }

    /// <summary>
    /// 提前做一次战斗结束检测
    /// </summary>
    /// <param name="avatar">角色</param>
    /// <param name="checkFinish">执行器的战斗结束检测</param>
    /// <param name="reason">原因</param>
    /// <returns>是否判定结束</returns>
    private async Task<bool> CheckFinishAsync(string avatar, Func<Task<bool>> checkFinish, string reason)
    {
        _finishChecks++;
        var ended = await checkFinish();
        _finishCheckMisses = ended ? 0 : _finishCheckMisses + 1;
        Logger.LogInformation("[接敌辅助] {Avatar} {Reason}，提前检查战斗结束：{Result}", avatar, reason, ended ? "已结束" : "还没结束");
        _monitor.Event("assist", new { action = "checkFinish", avatar, reason, ended });
        return ended;
    }

    /// <summary>
    /// 战斗结束检测判"已结束"时调用（执行器的检测和本类的提前检测都走这里），返回 true 表示不收工、接着打：
    /// <list type="number">
    /// <item>最近 1 秒画面里有普通血条：不管有没有打中过都拦下，等回到主界面、重新看到血条后走过去（冲刺角色在场时冲刺），
    ///       30 秒、4 次为限，见 <see cref="EngagementAssistPolicy.DecideEndVeto"/>；</item>
    /// <item>画面里没有血条：按 <see cref="LookAroundBeforeEndAsync"/>，本场没打中过时找一找（每场一次）。</item>
    /// </list>
    /// </summary>
    public async Task<bool> KeepFightingAsync()
    {
        var options = _policy.Options;
        var now = _monitor.Now;
        var veto = _policy.DecideEndVeto(_monitor.LastState, now, _endVetoes, _firstEndVeto);
        if (!veto.Veto)
        {
            if (veto.Reason == null)
            {
                return await LookAroundBeforeEndAsync();
            }

            // 拦够了：画面里还有血条，但当作打不到，照常结束
            Logger.LogInformation("[接敌辅助] 结束检测判已结束：{Reason}，照常结束本场", veto.Reason);
            _monitor.Event("assist", new { action = "endVeto", veto = false, count = _endVetoes, reason = veto.Reason });
            return false;
        }

        _endVetoes++;
        _firstEndVeto ??= now;
        Logger.LogInformation("[接敌辅助] 结束检测判已结束，但{Reason}，第 {Count} 次不收工，走过去接着打", veto.Reason, _endVetoes);
        _monitor.Event("assist", new { action = "endVeto", veto = true, count = _endVetoes, reason = veto.Reason });

        // 编队界面要一会儿才关上，期间小地图朝向读不准：等回到主界面，再等监视器重新看到血条，按新看到的方位走过去。
        // 没再看到（怪走开了、被挡住）就不走，接着按战斗脚本打，下一次结束检测再判
        await WaitMainUiAsync();
        var resumed = _monitor.Now;
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalSeconds < options.EndVetoReacquireSeconds)
        {
            if (_monitor.LastState?.Target is { WorldBearing: { } world } target && target.SeenTime > resumed)
            {
                await EngageBarAsync(target, world, "结束检测判已结束但画面里还有血条，走近");
                return true;
            }

            await Task.Delay(50, _ct);
        }

        Logger.LogInformation("[接敌辅助] 回到主界面后 {Seconds:F1} 秒内没再看到血条，不走过去，接着按战斗脚本打", options.EndVetoReacquireSeconds);
        return true;
    }

    /// <summary>
    /// 等回到主界面（结束检测按 L、X 以后编队界面要 0.5～1 秒才关上），最多 <see cref="EngagementAssistOptions.MainUiWaitMs"/> 毫秒
    /// </summary>
    private async Task WaitMainUiAsync()
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < _policy.Options.MainUiWaitMs)
        {
            using (var region = _runtime.CaptureToRectArea())
            {
                if (Bv.IsInMainUi(region))
                {
                    return;
                }
            }

            await Task.Delay(100, _ct);
        }
    }

    /// <summary>
    /// 战斗结束检测判"已结束"、画面里也没有血条时：本场从开打到现在一次都没打中过，按 L 的结果不可信——多半是怪还没发现角色，
    /// 游戏没进入战斗，所以编队界面能打开（2026-11-29 第四轮：15:44 楼梯边的机器人，画面里有血条但 3.7 秒没打中；
    /// 16:02 台子上的盗宝团，画面里没有怪。两场都判了结束，之后在路上被怪追上）。按下面的顺序处理，每场只做一次：
    /// <list type="number">
    /// <item>箭头在左、右、下方：不收工，交给持续索敌跟着箭头转；箭头都在顶部（怪在高处，打不到）：照常结束；</item>
    /// <item>没有箭头：原地转一圈找（没发现角色的怪不显示箭头），看到血条就走过去。</item>
    /// </list>
    /// 原来的第一步"最近 1 秒画面里有血条就走过去"已并入 <see cref="KeepFightingAsync"/>，不再要求没打中过
    /// 返回 true 表示调用方不结束本场；转完一圈什么都没有返回 false，照常结束
    /// </summary>
    private async Task<bool> LookAroundBeforeEndAsync()
    {
        if (_lookedAround)
        {
            return false;
        }

        _lookedAround = true;
        var state = _monitor.LastState;

        // 打中过：是正常打完，照常结束
        if (state == null || state.HasHit)
        {
            return false;
        }

        // 1. 有箭头：在顶部是怪在高处，打不到，照常结束；在左、右、下方就不收工，交给持续索敌转过去
        if (state.Source == EngagementDirectionSource.Indicator)
        {
            if (state.Elevated)
            {
                Logger.LogInformation("[接敌辅助] 开打以来没打中过，只剩顶部的箭头（怪在高处），照常结束本场");
                _monitor.Event("assist", new { action = "lookAround", found = false, step = 0, source = "IndicatorAbove" });
                return false;
            }

            Logger.LogInformation("[接敌辅助] 开打以来没打中过，{Side}还有箭头，不按 L 的结果收工", ArrowSide(state.Bearing ?? 0));
            _monitor.Event("assist", new { action = "lookAround", found = true, step = 0, source = "Indicator" });
            return true;
        }

        // 2. 什么都没有：等回到主界面再原地转一圈找
        Logger.LogInformation("[接敌辅助] 开打以来没打中过，画面里也没有怪，结束前原地转一圈找找");
        if (await LookAroundAsync())
        {
            return true;
        }

        Logger.LogInformation("[接敌辅助] 转了一圈也没看到怪，照常结束本场");
        return false;
    }

    /// <summary>
    /// 原地转一圈找怪：等回到主界面后每步转 <see cref="EngagementAssistOptions.LookAroundStepDegrees"/> 度、停一下看，
    /// 看到敌人迹象就停；看到的是血条就走过去（怪可能还没发现角色，不会自己过来）。
    /// 原来紧接着结束检测就转，编队界面还没关上，前几步白转（2026-11-29 18:12:08 那场判结束后 0.9 秒内都是编队界面，第 5 步才看到怪）
    /// </summary>
    /// <returns>是否看到了怪</returns>
    private async Task<bool> LookAroundAsync()
    {
        var options = _policy.Options;
        var dpi = _runtime.SystemInfo.DpiScale;
        await WaitMainUiAsync();
        var started = _monitor.Now;
        using (AvatarRecognition.BeginExclusiveOperation())
        {
            for (var step = 0; step < 360 / options.LookAroundStepDegrees; step++)
            {
                if (!CanMove())
                {
                    break;
                }

                InputHub.Foreground.Mouse.MoveMouseBy((int)(options.LookAroundStepDegrees * AvatarRecognition.SeekCountsPerDegree * dpi), 0);
                await Task.Delay(options.LookAroundDwellMs, _ct);
                var seen = _monitor.LastState;
                if (seen is not { EnemySignal: true } || seen.Time <= started)
                {
                    continue;
                }

                Logger.LogInformation("[接敌辅助] 转到第 {Step} 步看到了怪（{Source}），接着打", step + 1, seen.Source);
                _monitor.Event("assist", new { action = "lookAround", found = true, step = step + 1, source = seen.Source.ToString() });
                if (seen.Target is { WorldBearing: { } world } target && seen.Time - target.SeenTime <= 1.0)
                {
                    await EngageBarAsync(target, world, "转一圈找到了怪，走过去");
                }

                return true;
            }
        }

        _monitor.Event("assist", new { action = "lookAround", found = false });
        return false;
    }

    /// <summary>
    /// 朝还没进战的怪的血条走过去，贴近到停止长度（冲刺角色在场时冲刺，否则只走），让它发现角色
    /// </summary>
    /// <param name="target">血条目标</param>
    /// <param name="world">它的世界方位（度）</param>
    /// <param name="reason">原因</param>
    private async Task EngageBarAsync(EngagementTarget target, double world, string reason)
    {
        var dash = _onFieldAvatar != null && _sprintAvatars.Contains(_onFieldAvatar);
        var decision = new EngagementAssistDecision(EngagementAssistAction.Sprint, reason, target, _policy.Options.SprintMaxSeconds, world);
        using (AvatarRecognition.BeginExclusiveOperation())
        {
            await SprintAsync(_onFieldAvatar ?? "", decision, dash);
        }
    }

    /// <summary>
    /// 转向并冲刺（或只按住前进走）接近：到停止长度、或者已经够得着且血条不再变长就算到位；目标丢失、判定走不过去或到时间也停。
    /// 决定里没有目标（只按箭头、怪物模型或记住的方向走）时，按方向一直走到看见血条再按血条判断，没看见就走到时间
    /// </summary>
    /// <param name="avatar">角色</param>
    /// <param name="decision">冲刺或走近的决定（含目标、方向和最长时长）</param>
    /// <param name="dash">是否按住冲刺键；为 false 时只按住前进走过去</param>
    private async Task SprintAsync(string avatar, EngagementAssistDecision decision, bool dash)
    {
        var options = _policy.Options;
        var tracker = _monitor.TrackerOptions;
        var target = decision.Target;
        var world = decision.WorldBearing!.Value;
        // 没有目标时看到第一个血条再定是小怪还是大怪
        bool? elite = target?.Elite;
        var startLength = target?.Length ?? 0;
        var bestLength = startLength;
        var seenTarget = target != null;
        var samples = new List<int>();
        var result = "到时间";
        var forward = false;
        var sprint = false;
        var timer = Stopwatch.StartNew();
        if (dash)
        {
            _sprints++;
        }
        else
        {
            _walks++;
        }

        Logger.LogInformation("[接敌辅助] {Avatar} {Reason}，转向 {World:F0}° {Mode}", avatar, decision.Reason, world, dash ? "冲刺接近" : "走近");

        // 转向和冲刺期间暂停持续索敌，两边不同时动鼠标
        using var exclusive = AvatarRecognition.BeginExclusiveOperation();
        try
        {
            if (!CanMove())
            {
                result = "失焦或暂停";
                return;
            }

            // 1. 转向：小地图朝向闭环（大角度转身时镜头只跟到 75%～85%，必须边转边核对）
            var rotate = new CameraRotateTask(_runtime, _ct);
            await rotate.WaitUntilRotatedTo((int)Math.Round(world), options.TurnTolerance, options.TurnMaxSteps);

            // 2. 冲刺：先按住前进建立方向，再按住冲刺键
            if (!CanMove())
            {
                result = "失焦或暂停";
                return;
            }

            forward = true;
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
            if (dash)
            {
                await Task.Delay(50, _ct);
                sprint = true;
                InputHub.Foreground.SimulateAction(GIActions.SprintKeyboard, KeyType.KeyDown);
            }

            // 时间都按监视器时钟算；"走不过去"从开始冲刺算起，不含转向的时间
            var sprintStarted = _monitor.Now;
            var lastSeen = sprintStarted;                          // 最近一次看到目标（或开始冲刺）的时间
            var lastGrowth = sprintStarted;                        // 中位长度最近一次明显变长的时间
            var lastSampleTime = target?.SeenTime ?? double.NegativeInfinity; // 已经用过的识别帧，同一帧不重复计

            // 3. 边跑边看
            while (_monitor.Now - sprintStarted < decision.MaxSeconds)
            {
                // 按着键时不能用会等焦点恢复的 runtime.Delay，只做普通等待并自己检查焦点
                await Task.Delay(options.SprintPollMs, _ct);
                if (!CanMove())
                {
                    result = "失焦或暂停";
                    break;
                }

                var now = _monitor.Now;
                var state = _monitor.LastState;
                var seen = state?.Target;
                var fresh = seen != null && now - seen.SeenTime <= options.FreshTargetSeconds && seen.SeenTime > lastSampleTime;

                // 3.1 用最近几帧的中位长度判断远近（同一只怪相邻帧会跳十几像素）。
                //     原来还有"按指示标方向冲"的分支，2026-11-29 第二轮锄地实测后去掉：只冲向画面里看得见的血条
                if (fresh)
                {
                    lastSampleTime = seen!.SeenTime;
                    lastSeen = now;
                    seenTarget = true;
                    if (seen.WorldBearing is { } w)
                    {
                        world = w;
                    }

                    elite ??= seen.Elite;
                    if (seen.Elite == elite)
                    {
                        var reachLength = ReachLength(tracker, seen.Elite);
                        var stopLength = seen.Elite ? tracker.EliteStopLength : tracker.NormalStopLength;
                        samples.Add(seen.Length);
                        var median = Median(samples.TakeLast(options.LengthMedianSamples));
                        if (median >= bestLength * 1.03)
                        {
                            bestLength = median;
                            lastGrowth = now;
                        }

                        if (median >= stopLength)
                        {
                            result = "到位";
                            break;
                        }

                        // 已经够得着、血条又不再变长：贴着蕈兽这类小怪、或者怪浮在头顶时，血条到不了停止长度
                        if (median >= reachLength && now - lastGrowth >= options.ReachStallSeconds)
                        {
                            result = "到位（不再变近）";
                            break;
                        }
                    }

                    if (Math.Abs(seen.Bearing) > options.SteerThreshold)
                    {
                        using var screen = _runtime.CaptureToRectArea();
                        rotate.RotateToApproach((float)world, screen);
                    }
                }
                else if (seenTarget && now - lastSeen > options.TargetLostSeconds)
                {
                    // 只按方向走、还没看到过血条时不算丢失，按方向走到时间
                    result = "目标丢失";
                    break;
                }

                // 冲了一阵还没够到、中位长度也没怎么变长：地形挡住或怪在高处
                if (elite is { } known && now - sprintStarted >= options.UnreachableProbeSeconds && samples.Count > 0
                    && Median(samples.TakeLast(options.LengthMedianSamples)) < ReachLength(tracker, known)
                    && bestLength < startLength * (1 + options.UnreachableMinGrowth))
                {
                    result = "走不过去";
                    _unreachable.Add(new EngagementUnreachableMark(now, world));
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            result = "取消";
            throw;
        }
        finally
        {
            try
            {
                if (sprint)
                {
                    InputHub.Foreground.SimulateAction(GIActions.SprintKeyboard, KeyType.KeyUp);
                }
            }
            finally
            {
                if (forward)
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                }
            }

            // 只按住前进走过去时不算冲刺时间
            if (sprint)
            {
                _sprintUsedSeconds += timer.Elapsed.TotalSeconds;
            }

            Logger.LogInformation("[接敌辅助] {Avatar} {Mode}结束：{Result}，用时 {Ms} 毫秒，血条长 {From}→{To}，本场冲刺累计 {Used:F1} 秒",
                avatar, sprint ? "冲刺" : "走近", result, timer.ElapsedMilliseconds, startLength, bestLength, _sprintUsedSeconds);
            _monitor.Event("assist", new
            {
                action = "sprint",
                mode = target != null ? "bar" : "direction",
                kind = decision.Action.ToString(),
                dash,
                avatar,
                reason = decision.Reason,
                result,
                ms = timer.ElapsedMilliseconds,
                from = startLength,
                to = bestLength,
                samples,
                elite,
                world = Math.Round(world, 1),
                used = Math.Round(_sprintUsedSeconds, 1),
            });
        }
    }

    /// <summary>这一类血条长到多少算够得着</summary>
    /// <param name="tracker">接敌判断的参数</param>
    /// <param name="elite">是否为大怪</param>
    private static int ReachLength(EngagementTrackerOptions tracker, bool elite) => elite ? tracker.EliteReachLength : tracker.NormalReachLength;

    /// <summary>整数中位数（偶数个时取较小的中间值）</summary>
    /// <param name="values">非空的长度序列</param>
    private static int Median(IEnumerable<int> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[(sorted.Count - 1) / 2];
    }

    /// <summary>能不能动：没有暂停，且游戏窗口在前台（不要求前台的运行环境除外）</summary>
    private bool CanMove() => !RunnerContext.Instance.IsSuspend
                              && (_runtime.Window is { RequiresForeground: false } || _runtime.Window.IsForeground);

    /// <summary>是否为需要够得着的命令：技能、大招、普攻、重击、approach、stick、单次按键（如 keypress(e)）</summary>
    /// <param name="method">命令类型</param>
    private static bool IsAttackLike(Method method) =>
        method == Method.Skill || method == Method.Burst || method == Method.Attack || method == Method.Charge
        || method == Method.Approach || method == Method.Stick || method == Method.KeyPress;

    /// <summary>结束本场：写一行汇总，清掉当前实例</summary>
    public void Dispose()
    {
        Interlocked.CompareExchange(ref _current, null, this);
        Logger.LogInformation("[接敌辅助] 本场：提前结束检测 {Checks} 次，冲刺 {Sprints} 次共 {Used:F1} 秒，走近 {Walks} 次，找怪 {Searches} 次，看得到血条不收工 {Vetoes} 次",
            _finishChecks, _sprints, _sprintUsedSeconds, _walks, _searches, _endVetoes);
    }
}
