using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Config;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 移动规则的执行（v5 设计 5.3"边走边打"，第 3 步，开关「边走边打」默认开启）：
/// 和策略命令同时跑，按 <see cref="EngagementMonitor.Move"/> 的判断按住或松开前进，需要时点一下冲刺；出招照旧由策略决定，
/// 就像人边按住 W 边按 E。
/// <list type="bullet">
/// <item>策略自己在动的时候让开：移动类命令（w/a/s/d、walk、dash、jump、moveby、aim）、重击、长按 E、大招、按住键的连段，
///       以及别的地方占着镜头（找怪转向、放大招、按 L 检查结束等独占操作）时，马上松开前进；</item>
/// <item>按住前进时每 0.3 秒看一眼角色状态：在爬墙就松开前进、按 X 下来；踩空了就松开前进；两种都把这个方向记为走不通；</item>
/// <item>每个动作结束时执行器会松开所有键，下一轮发现前进没按着、规则还要走，就再按下；</item>
/// <item>开关关着时也创建：只把在场角色告诉监视器，监视器照样每帧判断、写进记录（影子记录），这里不按任何键。</item>
/// </list>
/// 转镜头不在这里，仍由持续索敌负责。目前只接了 JSON 策略。一场战斗一个实例
/// </summary>
public sealed class CombatMover : IDisposable
{
    /// <summary>执行检查的间隔（毫秒）</summary>
    private const int TickMs = 100;

    /// <summary>判断超过这么久（秒）没更新就不按它走（监视器卡住或停了）</summary>
    private const double MaxDecisionAge = 0.6;

    /// <summary>按住前进时多久看一次角色状态（秒）：爬墙、踩空</summary>
    private const double MotionCheckSeconds = 0.3;

    /// <summary>点一下冲刺按住多久（毫秒）：短按是冲一下，长按会一直冲刺</summary>
    private const int DashPressMs = 80;

    /// <summary>不挡走路的命令：普攻、等待、ready、check、单次按键、点击、round、点按 E；E 只在长按时挡（见 <see cref="BlockingName"/>）</summary>
    private static readonly HashSet<Method> FreeMethods = [Method.Attack, Method.Skill, Method.Wait, Method.Ready, Method.Check, Method.KeyPress, Method.Click, Method.Round];

    /// <summary>截图、看角色状态所用的运行环境</summary>
    private readonly GameRuntime _runtime;

    /// <summary>提供判断的监视器</summary>
    private readonly EngagementMonitor _monitor;

    /// <summary>开关是否打开：关着时只记录，不按键</summary>
    private readonly bool _act;

    /// <summary>负责冲刺的角色（用户选定，和接敌辅助同一份设置）</summary>
    private readonly IReadOnlySet<string> _sprintAvatars;

    /// <summary>保护按键状态：命令线程（松开前进）和执行循环（按下、松开、冲一下）不同时动</summary>
    private readonly object _keyLock = new();

    /// <summary>停止执行循环</summary>
    private readonly CancellationTokenSource _cts;

    /// <summary>执行循环</summary>
    private readonly Task _loop;

    /// <summary>前进键（按键位配置）</summary>
    private readonly User32.VK _forwardKey;

    /// <summary>当前在场的角色（按命令顺序推断，和接敌辅助相同），不知道时为 null</summary>
    private volatile string? _onFieldAvatar;

    /// <summary>正在执行、挡着走路的命令名（写日志用），没有时为 null</summary>
    private volatile string? _blockingCommand;

    /// <summary>策略按住、还没松开的按键和鼠标数（keydown/mousedown 加一，keyup/mouseup 减一，动作结束清零）</summary>
    private int _heldInputs;

    /// <summary>是不是由这里按着前进</summary>
    private bool _holding;

    /// <summary>已经执行过的冲一下序号</summary>
    private int _lastDashSeq;

    /// <summary>上次看角色状态的时间（监视器时钟）</summary>
    private double _lastMotionCheck;

    /// <summary>上一轮写进记录的情况（走不走、目标、挡住的原因），变了才再写</summary>
    private (bool Walk, int? Target, string? Gate) _lastLogged = (false, null, "");

    /// <summary>本场按住前进的总时长（秒）；开关关着时是"规则想走、没被挡住"的总时长</summary>
    private double _walkSeconds;

    /// <summary>本场冲一下的次数（开关关着时为规则想冲的次数）</summary>
    private int _dashes;

    /// <summary>本场发现爬墙的次数</summary>
    private int _climbs;

    /// <summary>本场发现踩空的次数</summary>
    private int _falls;

    /// <summary>本场开始的时间（监视器时钟）</summary>
    private readonly double _started;

    private CombatMover(GameRuntime runtime, EngagementMonitor monitor, bool act, IReadOnlySet<string> sprintAvatars, string? onFieldAvatar, CancellationToken ct)
    {
        _runtime = runtime;
        _monitor = monitor;
        _act = act;
        _sprintAvatars = sprintAvatars;
        _onFieldAvatar = onFieldAvatar;
        _forwardKey = GIActions.MoveForward.ToActionKey().ToVK();
        _started = monitor.Now;
        PublishContext();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>
    /// 监视器在跑时创建本场的移动规则执行（开关关着时只记录），监视器没在跑时返回 null
    /// </summary>
    /// <param name="act">开关「边走边打」是否打开</param>
    /// <param name="runtime">运行环境</param>
    /// <param name="monitor">接敌监视器</param>
    /// <param name="sprintAvatars">负责冲刺的角色，逗号分隔；留空表示都不冲</param>
    /// <param name="onFieldAvatar">开打时的出战角色，识别不出时为 null</param>
    /// <param name="ct">战斗的取消令牌</param>
    public static CombatMover? TryStart(bool act, GameRuntime runtime, EngagementMonitor? monitor, string? sprintAvatars, string? onFieldAvatar,
        CancellationToken ct)
    {
        if (monitor == null)
        {
            if (act)
            {
                Logger.LogWarning("[移动规则] 开了边走边打，但接敌监视没在跑（要开接敌辅助或接敌诊断），本场不走");
            }

            return null;
        }

        var avatars = EngagementAssistPolicy.ParseSprintAvatars(sprintAvatars);
        if (act)
        {
            Logger.LogInformation("[移动规则] 边走边打已开启：朝盯住的怪走，够得着就站住打；冲一下的角色：{Avatars}",
                avatars.Count > 0 ? string.Join("、", avatars) : "未选，不冲");
        }

        return new CombatMover(runtime, monitor, act, avatars, onFieldAvatar, ct);
    }

    /// <summary>开关是否打开（这时接敌辅助不再冲刺、贴身，腿只有这里一个主人）</summary>
    public bool Acting => _act;

    /// <summary>执行器已经切到这个角色</summary>
    /// <param name="avatar">切到的角色</param>
    public void OnAvatarSwitched(string avatar)
    {
        _onFieldAvatar = avatar;
        PublishContext();
    }

    /// <summary>
    /// 命令执行前调用（命令线程）：记下在场角色；这条命令挡走路时马上松开前进
    /// </summary>
    /// <param name="avatar">执行这条命令的角色</param>
    /// <param name="command">即将执行的命令</param>
    public void BeforeCommand(string avatar, CombatCommand command)
    {
        if (command.Name != CombatScriptParser.CurrentAvatarName)
        {
            _onFieldAvatar = avatar;
        }

        if (command.Method == Method.KeyDown || command.Method == Method.MouseDown)
        {
            Interlocked.Increment(ref _heldInputs);
        }
        else if ((command.Method == Method.KeyUp || command.Method == Method.MouseUp) && Volatile.Read(ref _heldInputs) > 0)
        {
            Interlocked.Decrement(ref _heldInputs);
        }

        _blockingCommand = BlockingName(command);
        PublishContext();
        if (_blockingCommand != null || Volatile.Read(ref _heldInputs) > 0)
        {
            lock (_keyLock)
            {
                ReleaseForward();
            }
        }
    }

    /// <summary>这条命令挡不挡走路：挡时返回写日志用的命令名，不挡时返回 null</summary>
    /// <param name="command">即将执行的命令</param>
    public static string? BlockingName(CombatCommand command)
    {
        var hold = command.Method == Method.Skill && command.Args != null && command.Args.Contains("hold");
        return hold || !FreeMethods.Contains(command.Method) ? command.Method.Alias[0] + (hold ? "(hold)" : "") : null;
    }

    /// <summary>一个动作执行完（执行器已经松开所有键）：清掉"命令挡着"和按键计数</summary>
    public void ActionEnd()
    {
        _blockingCommand = null;
        Volatile.Write(ref _heldInputs, 0);
    }

    /// <summary>执行循环：每 100 毫秒按最新判断按住或松开前进</summary>
    private async Task LoopAsync()
    {
        var last = _monitor.Now;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(TickMs, _cts.Token);
                var now = _monitor.Now;
                var dt = Math.Clamp(now - last, 0, 0.5);
                last = now;
                lock (_keyLock)
                {
                    if (_cts.IsCancellationRequested)
                    {
                        break;
                    }

                    Tick(now, dt);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "[移动规则] 执行出错，本场不再走");
        }
        finally
        {
            lock (_keyLock)
            {
                ReleaseForward();
            }
        }
    }

    /// <summary>一轮：先看挡不挡，再按判断按住或松开前进、点冲刺、看角色状态</summary>
    /// <param name="now">当前时间（监视器时钟）</param>
    /// <param name="dt">距上一轮的秒数</param>
    private void Tick(double now, double dt)
    {
        var decision = _monitor.Move;
        var gate = Gate(decision, now);
        var want = decision is { Walk: true } && gate == null;

        // 执行器每个动作结束会松开所有键：前进已经不在按着时记为没按，下面按需要再按下
        if (_holding && !InputHub.Foreground.IsKeyDown(_forwardKey))
        {
            _holding = false;
        }

        if (want)
        {
            _walkSeconds += dt;
        }

        if (_act)
        {
            if (want && !_holding)
            {
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                _holding = true;
            }
            else if (!want)
            {
                ReleaseForward();
            }
        }

        // 冲一下：规则每次要冲时序号加一，这里按住前进的同时点一下冲刺键
        if (decision != null && decision.DashSeq > _lastDashSeq)
        {
            _lastDashSeq = decision.DashSeq;
            if (want)
            {
                _dashes++;
                if (_act && _holding)
                {
                    InputHub.Foreground.SimulateAction(GIActions.SprintKeyboard, KeyType.KeyDown);
                    Thread.Sleep(DashPressMs);
                    InputHub.Foreground.SimulateAction(GIActions.SprintKeyboard, KeyType.KeyUp);
                }

                Logger.LogInformation("[移动规则] {Reason}", decision.Reason);
                _monitor.Event("move", new { act = _act, action = "dash", reason = decision.Reason, target = decision.TargetId, closeness = decision.Closeness });
            }
        }

        if (_act && _holding && now - _lastMotionCheck >= MotionCheckSeconds)
        {
            _lastMotionCheck = now;
            CheckMotion(now);
        }

        PublishContext();
        LogTransition(decision, gate, want);
    }

    /// <summary>
    /// 现在挡不挡走路，挡时返回原因：判断太旧、失焦或暂停、别处占着镜头、策略的命令在动
    /// </summary>
    /// <param name="decision">最新判断</param>
    /// <param name="now">当前时间（监视器时钟）</param>
    private string? Gate(CombatMoveDecision? decision, double now)
    {
        if (decision == null || now - decision.Time > MaxDecisionAge)
        {
            return "判断太旧";
        }

        if (RunnerContext.Instance.IsSuspend || !(_runtime.Window is { RequiresForeground: false } || _runtime.Window.IsForeground))
        {
            return "失焦或暂停";
        }

        if (AvatarRecognition.ExclusiveActive)
        {
            return "别处占着镜头";
        }

        if (_blockingCommand is { } command)
        {
            return $"命令 {command} 在动";
        }

        return Volatile.Read(ref _heldInputs) > 0 ? "策略按着键" : null;
    }

    /// <summary>
    /// 按住前进时看一眼角色状态：在爬墙就松开前进、按 X 下来；踩空了（空中，能按空格滑翔）就松开前进。都把这个方向记为走不通
    /// </summary>
    /// <param name="now">当前时间（监视器时钟）</param>
    private void CheckMotion(double now)
    {
        MotionStatus status;
        using (var region = _runtime.CaptureToRectArea())
        {
            status = Bv.GetMotionStatus(region);
        }

        if (status == MotionStatus.Normal)
        {
            return;
        }

        ReleaseForward();
        var climbing = status == MotionStatus.Climb;
        if (climbing)
        {
            _climbs++;
            InputHub.Foreground.SimulateAction(GIActions.Drop);
        }
        else
        {
            _falls++;
        }

        var reason = climbing ? "在爬墙，按 X 下来" : "踩空了";
        var world = _monitor.Focus?.WorldBearing;
        if (world is { } w)
        {
            _monitor.MovePolicy.Block(now, w, reason);
        }

        Logger.LogInformation("[移动规则] {Reason}，松开前进{Where}", reason, world is { } b ? $"，{b:F0}° 这个方向记为走不通" : "");
        _monitor.Event("move", new { act = _act, action = climbing ? "climb" : "fall", world = world is { } x ? Math.Round(x, 1) : (double?)null });
    }

    /// <summary>松开由这里按着的前进</summary>
    private void ReleaseForward()
    {
        if (!_holding)
        {
            return;
        }

        _holding = false;
        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
    }

    /// <summary>把在场角色告诉监视器（下一帧判断用）</summary>
    private void PublishContext()
    {
        var avatar = _onFieldAvatar;
        bool? melee = avatar != null && DefaultAutoFightConfig.CombatAvatarMap.TryGetValue(avatar, out var info) ? CombatMoveWeapon.IsMelee(info.Weapon) : null;
        _monitor.SetMoveContext(new CombatMoveContext(melee, avatar != null && _sprintAvatars.Contains(avatar), _act && _holding));
    }

    /// <summary>走不走、目标、挡住的原因变了时写一条记录</summary>
    private void LogTransition(CombatMoveDecision? decision, string? gate, bool want)
    {
        var key = (want, decision?.TargetId, gate);
        if (key == _lastLogged)
        {
            return;
        }

        _lastLogged = key;
        if (_act)
        {
            Logger.LogDebug("[移动规则] {State}：{Reason}", want ? "走" : "停", gate ?? decision?.Reason ?? "没有判断");
        }

        _monitor.Event("move", new { act = _act, walk = want, gate, reason = decision?.Reason, target = decision?.TargetId, closeness = decision?.Closeness });
    }

    /// <summary>结束本场：停掉执行循环、松开前进，写一行汇总</summary>
    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
        }

        lock (_keyLock)
        {
            ReleaseForward();
        }

        var total = Math.Max(_monitor.Now - _started, 0.001);
        Logger.LogInformation("[移动规则] 本场{Mode}：{Verb1}走 {Walk:F1} 秒（占 {Share:P0}），{Verb2}冲一下 {Dashes} 次，走不通 {Blocked} 次，爬墙 {Climbs} 次，踩空 {Falls} 次",
            _act ? "" : "（只记录，没按键）", _act ? "" : "想", _walkSeconds, _walkSeconds / total, _act ? "" : "想", _dashes, _monitor.MovePolicy.BlockedCount, _climbs, _falls);
        _monitor.Event("moveSummary", new
        {
            act = _act,
            walk = Math.Round(_walkSeconds, 1),
            share = Math.Round(_walkSeconds / total, 3),
            dashes = _dashes,
            blocked = _monitor.MovePolicy.BlockedCount,
            climbs = _climbs,
            falls = _falls,
        });
        _cts.Dispose();
    }
}
