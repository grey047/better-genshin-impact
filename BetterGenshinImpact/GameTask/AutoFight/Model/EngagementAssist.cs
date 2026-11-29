using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common;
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
/// <item>给持续索敌提供"怪大概在哪个方向"（<see cref="SeekWorldBearing"/>），让它转向那里而不是盲转；</item>
/// <item>转向和冲刺期间暂停持续索敌，按键在 finally 里松开，失焦、暂停、取消时立刻松键退出。</item>
/// </list>
/// 一场战斗一个实例，只在战斗命令所在的线程上调用。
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
    /// 不处理切人失败、宏类命令不切人这类少见情况
    /// </summary>
    private string? _onFieldAvatar;

    private EngagementAssist(GameRuntime runtime, EngagementMonitor monitor, Func<Task<bool>>? checkFinish,
        IReadOnlySet<string> sprintAvatars, EngagementAssistOptions? options, CancellationToken ct)
    {
        _runtime = runtime;
        _monitor = monitor;
        _checkFinish = checkFinish;
        _sprintAvatars = sprintAvatars;
        _policy = new EngagementAssistPolicy(options);
        _ct = ct;
    }

    /// <summary>当前战斗的接敌辅助，没有时为 null</summary>
    public static EngagementAssist? Current => Volatile.Read(ref _current);

    /// <summary>
    /// 开关打开且监视器已启动时创建本场的接敌辅助，否则返回 null
    /// </summary>
    /// <param name="enabled">本场是否打开接敌辅助</param>
    /// <param name="runtime">运行环境</param>
    /// <param name="monitor">接敌监视器</param>
    /// <param name="checkFinish">执行器的战斗结束检测；本场关闭了结束检测时传 null</param>
    /// <param name="sprintAvatars">负责冲刺接近的角色，逗号分隔；留空表示都不冲刺</param>
    /// <param name="ct">战斗的取消令牌</param>
    public static EngagementAssist? TryStart(bool enabled, GameRuntime runtime, EngagementMonitor? monitor,
        Func<Task<bool>>? checkFinish, string? sprintAvatars, CancellationToken ct)
    {
        if (!enabled || monitor == null)
        {
            return null;
        }

        var avatars = EngagementAssistPolicy.ParseSprintAvatars(sprintAvatars);
        var assist = new EngagementAssist(runtime, monitor, checkFinish, avatars, null, ct);
        Volatile.Write(ref _current, assist);
        Logger.LogInformation("[接敌辅助] 已开启：怪打完提前检查结束；冲刺接近的角色：{Avatars}",
            avatars.Count > 0 ? string.Join("、", avatars) : "未选，不冲刺");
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
        if (_policy.ShouldEvaluate(IsAttackLike(command.Method), _heldInputs > 0, now, _lastEvaluation))
        {
            // 冲刺只在选定的角色已经上场后做：要换人的命令执行时才切人，命令前冲的会是上一个角色（2026-11-29 第 2 场）。
            // approach 指令的冲刺留到切人之后的 TryRunApproachCommand
            var sprintAllowed = command.Method != Method.Approach && avatar == _onFieldAvatar && _sprintAvatars.Contains(avatar);
            ended = await EvaluateAsync(avatar, false, sprintAllowed, now);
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

        EvaluateAsync(avatar, true, true, _monitor.Now).GetAwaiter().GetResult();
        return true;
    }

    /// <summary>
    /// 持续索敌找不到怪、准备转视角时调用：画面里现在看得见可冲的血条时返回它的世界方位；
    /// 否则最近几秒只看得到指示标时返回指示标的平均世界方位；都没有时返回 null，由持续索敌自己按步转。
    /// 持续索敌据此转向怪的方向，已经朝着那边就不转，避免原地盲转（2026-11-29 第 9 场转了 30 多秒）
    /// </summary>
    public double? SeekWorldBearing()
    {
        var state = _monitor.LastState;
        var now = _monitor.Now;
        if (state == null || now - state.Time > _policy.Options.MaxStateAge)
        {
            return null;
        }

        if (state.Target is { WorldBearing: { } world } target && now - target.SeenTime <= _policy.Options.FreshTargetSeconds)
        {
            return world;
        }

        return state.IndicatorWorldBearing;
    }

    /// <summary>
    /// 判断一次并执行决定
    /// </summary>
    /// <param name="avatar">角色</param>
    /// <param name="forced">是否由 approach 指令触发</param>
    /// <param name="sprintAllowed">这次能不能冲刺（选定的冲刺角色、并且已经在场上）</param>
    /// <param name="now">当前时间（监视器时钟）</param>
    /// <returns>是否已判定战斗结束</returns>
    private async Task<bool> EvaluateAsync(string avatar, bool forced, bool sprintAllowed, double now)
    {
        _lastEvaluation = now;
        var state = _monitor.LastState;

        // 又看到敌人或命中了：之前"提前检查判没结束"的次数清零，下一次安静时按基础间隔检查
        if (state is { QuietSeconds: { } quiet } && quiet < _policy.Options.QuietSeconds)
        {
            _finishCheckMisses = 0;
        }

        var sinceCheck = (DateTime.Now - AutoFightTask.LastFightFinishCheckTime).TotalSeconds;
        var context = new EngagementAssistContext(now, forced, _sprintUsedSeconds, sinceCheck,
            _policy.Options.FinishCheckCooldown * Math.Pow(2, Math.Min(_finishCheckMisses, 2)), _unreachable, sprintAllowed);
        var decision = _policy.Decide(state, context);
        switch (decision.Action)
        {
            case EngagementAssistAction.CheckFinish:
                return _checkFinish != null && await CheckFinishAsync(avatar, _checkFinish, decision.Reason);
            case EngagementAssistAction.Sprint:
                await SprintAsync(avatar, decision);
                return false;
            default:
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
    /// 转向并冲刺接近。冲向血条时：到停止长度、或者已经够得着且血条不再变长就算到位；目标丢失、判定走不过去或到时间也停。
    /// 按指示标方向冲时：看到可冲的血条或指示标偏到侧后方就停，交给下一次判断
    /// </summary>
    /// <param name="avatar">角色</param>
    /// <param name="decision">冲刺决定（含目标、方向和最长时长）</param>
    private async Task SprintAsync(string avatar, EngagementAssistDecision decision)
    {
        var options = _policy.Options;
        var tracker = _monitor.TrackerOptions;
        var target = decision.Target;
        var world = decision.WorldBearing!.Value;
        var elite = target?.Elite ?? false;
        var reachLength = elite ? tracker.EliteReachLength : tracker.NormalReachLength;
        var stopLength = elite ? tracker.EliteStopLength : tracker.NormalStopLength;
        var startLength = target?.Length ?? 0;
        var bestLength = startLength;
        var samples = new List<int>();
        var result = "到时间";
        var forward = false;
        var sprint = false;
        var timer = Stopwatch.StartNew();
        _sprints++;
        Logger.LogInformation("[接敌辅助] {Avatar} {Reason}，转向 {World:F0}° 冲刺接近", avatar, decision.Reason, world);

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
            await Task.Delay(50, _ct);
            sprint = true;
            InputHub.Foreground.SimulateAction(GIActions.SprintKeyboard, KeyType.KeyDown);

            // 时间都按监视器时钟算；"走不过去"从开始冲刺算起，不含转向的时间
            var sprintStarted = _monitor.Now;
            var lastSeen = sprintStarted;                          // 最近一次看到目标（或开始冲刺）的时间
            var lastGrowth = sprintStarted;                        // 中位长度最近一次明显变长的时间
            var lastSampleTime = target?.SeenTime ?? double.MinValue; // 已经用过的识别帧，同一帧不重复计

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

                // 3.1 按指示标方向冲：看到可冲的血条就停，交给下一次判断；指示标偏到侧后方说明怪已经不在前面
                if (target == null)
                {
                    if (fresh && seen!.SeenTime > sprintStarted)
                    {
                        result = "看到血条";
                        break;
                    }

                    if (state is { Source: EngagementDirectionSource.Indicator, Rotating: false, Bearing: { } indicator }
                        && Math.Abs(indicator) > options.IndicatorStopBearing)
                    {
                        result = "方向变了";
                        break;
                    }

                    continue;
                }

                // 3.2 冲向血条：用最近几帧的中位长度判断远近（同一只怪相邻帧会跳十几像素）
                if (fresh)
                {
                    lastSampleTime = seen!.SeenTime;
                    lastSeen = now;
                    if (seen.WorldBearing is { } w)
                    {
                        world = w;
                    }

                    if (seen.Elite == elite)
                    {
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
                else if (now - lastSeen > options.TargetLostSeconds)
                {
                    result = "目标丢失";
                    break;
                }

                // 冲了一阵还没够到、中位长度也没怎么变长：地形挡住或怪在高处
                if (now - sprintStarted >= options.UnreachableProbeSeconds && samples.Count > 0
                    && Median(samples.TakeLast(options.LengthMedianSamples)) < reachLength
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

            _sprintUsedSeconds += timer.Elapsed.TotalSeconds;
            Logger.LogInformation("[接敌辅助] {Avatar} 冲刺结束：{Result}，用时 {Ms} 毫秒，血条长 {From}→{To}，本场累计 {Used:F1} 秒",
                avatar, result, timer.ElapsedMilliseconds, startLength, bestLength, _sprintUsedSeconds);
            _monitor.Event("assist", new
            {
                action = "sprint",
                mode = target == null ? "indicator" : "bar",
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

    /// <summary>是否为需要够得着的命令：技能、大招、普攻、重击、approach、单次按键（如 keypress(e)）</summary>
    /// <param name="method">命令类型</param>
    private static bool IsAttackLike(Method method) =>
        method == Method.Skill || method == Method.Burst || method == Method.Attack || method == Method.Charge
        || method == Method.Approach || method == Method.KeyPress;

    /// <summary>结束本场：写一行汇总，清掉当前实例</summary>
    public void Dispose()
    {
        Interlocked.CompareExchange(ref _current, null, this);
        Logger.LogInformation("[接敌辅助] 本场：提前结束检测 {Checks} 次，冲刺 {Sprints} 次共 {Used:F1} 秒",
            _finishChecks, _sprints, _sprintUsedSeconds);
    }
}
