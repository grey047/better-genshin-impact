using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Assets;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Helpers;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;
using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;
using BetterGenshinImpact.GameTask.AutoPick.Assets;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Situation;
using BetterGenshinImpact.GameTask.AutoPathing.Handler;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.SoloTask;

namespace BetterGenshinImpact.GameTask.AutoFight;

/// <summary>
/// 自动战斗（JSON 策略实现）。不直接出现在任务菜单中，由 <see cref="AutoFightEntryTask"/> 或其他任务按策略类型选择调用
/// </summary>
public class AutoFightJsonTask : ISoloTask<AutoFightParam, NoData>
{
    /// <summary>
    /// 原因码：当前队伍没有可执行的 JSON 策略动作，战斗未执行
    /// </summary>
    public const string NoUsableActionReason = "no_usable_action";

    /// <summary>
    /// 本次运行的战斗参数，在 RunAsync 开头赋值
    /// </summary>
    private AutoFightParam _taskParam = null!;

    /// <summary>
    /// 按参数中的策略路径解析得到的 JSON 战斗策略，在 RunAsync 开头赋值
    /// </summary>
    private JsonCombatStrategy _strategy = null!;
    private CancellationToken _ct;

    private DateTime _lastFightFlagTime = DateTime.Now;
    private int _skipCheckCounter;

    /// <summary>
    /// 本次战斗所在的运行环境
    /// </summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 配置根
    /// </summary>
    private readonly AllConfig _config;

    private readonly ReturnMainUiTask _returnMainUiTask;

    /// <summary>
    /// 构造时取的素材缩放比例快照，运行环境生命周期内不变
    /// </summary>
    private readonly double _assetScale;

    /// <summary>
    /// 构造时取的 DPI 快照，运行环境生命周期内不变
    /// </summary>
    private readonly double _dpi;

    private static readonly object PickLock = new object();

    /// <summary>
    /// 当前队伍中的角色名集合（用于过滤动作节点）
    /// </summary>
    private HashSet<string> _teamCharacterNames = new(StringComparer.OrdinalIgnoreCase);

    // 日志防刷：1秒内同一动作名至多输出一次日志
    private string _lastLoggedActionName = "";
    private DateTime _lastLogTime = DateTime.MinValue;

    /// <summary>
    /// 当前操作的角色名（私有状态，不污染全局 CurrentAvatarName）
    /// </summary>
    private string _currentAvatarName = "";

    /// <summary>
    /// 展开后的优先级动作条目
    /// 每个 JsonAction 展开为 1+N 个条目（1个主条件 + N个 morePriorities）
    /// </summary>
    private class PrioritizedAction
    {
        public JsonAction Action { get; set; }
        public string Expression { get; set; }
        public int Priority { get; set; }
    }

    // 战斗点位
    public static WaypointForTrack? FightWaypoint { get; set; } = null;

    /// <summary>
    /// 由本次战斗参数换算得到的战斗结束检测配置，在 RunAsync 开头赋值
    /// </summary>
    private AutoFightTask.TaskFightFinishDetectConfig _finishDetectConfig = null!;

    /// <summary>
    /// 创建自动战斗任务（JSON 策略）
    /// </summary>
    /// <param name="runtime">本次战斗所在的运行环境</param>
    /// <param name="config">配置根</param>
    public AutoFightJsonTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime;
        _config = config;
        _returnMainUiTask = new ReturnMainUiTask(runtime);
        _assetScale = runtime.SystemInfo.AssetScale;
        _dpi = runtime.SystemInfo.DpiScale;
    }

    /// <summary>
    /// 依赖本次战斗参数的初始化：保存参数、读取并解析 JSON 策略文件、换算战斗结束检测配置
    /// </summary>
    /// <param name="param">本次战斗参数</param>
    private void Initialize(AutoFightParam param)
    {
        _taskParam = param;
        _strategy = JsonCombatStrategyParser.ParseFile(_taskParam.CombatStrategyPath);

        _finishDetectConfig = new AutoFightTask.TaskFightFinishDetectConfig(_taskParam);
    }

    /// <summary>
    /// 运行自动战斗（JSON策略模式）：按优先级循环求值并执行动作，直至检测到战斗结束或超时，随后按参数执行战后拾取。
    /// 战斗是否真正清场没有确认手段，正常结束时返回 Unverified；当前队伍没有可执行动作时返回 Skipped；取消时抛出 OperationCanceledException
    /// </summary>
    /// <param name="param">本次战斗参数</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>任务结果</returns>
    public async Task<SoloTaskResult<NoData>> RunAsync(AutoFightParam param, CancellationToken ct)
    {
        // 依赖参数的初始化必须在读取 _taskParam 之前完成
        Initialize(param);

        _ct = ct;
        AvatarRecognition.SetCurrentAutoFightParam(_taskParam);
        AvatarRecognition.ClearLegendaryBarTracker();
        CancellationTokenSource? cts2 = null;
        CancellationTokenRegistration cts2Registration = default;
        ExperienceDetector? expDetector = null;

        async Task StopExperienceDetectorAsync()
        {
            var detector = expDetector;
            if (detector == null) return;

            expDetector = null;
            try
            {
                await detector.StopAsync();
            }
            finally
            {
                detector.Dispose();
            }
        }

        try
        {
            LogScreenResolution();
            using var combatScenes = await CombatScenes.CreateForBattleAsync(_runtime, _config, ct,
                _taskParam.TeamSession, _strategy.Info.RequiredCharacters.Count > 0 ? _strategy.Info.RequiredCharacters.Count : null);
            // 与TXT入口一致，把本次配置组的手动CD应用到新建角色，不能只读全局默认值。
            combatScenes.UpdateActionSchedulerByCd(_taskParam.ActionSchedulerByCd);
            Logger.LogInformation("[COMBAT_CONFIG] 本次手动冷却：{Cooldowns}", _taskParam.ActionSchedulerByCd);
    
            // 收集当前队伍角色名
            foreach (var avatar in combatScenes.GetAvatars())
            {
                _teamCharacterNames.Add(avatar.Name);
            }
            Logger.LogInformation("JSON 策略：当前队伍角色：{Names}", string.Join(", ", _teamCharacterNames));
            if (_strategy.Info.RequiredCharacters.Count > 0 &&
                !_teamCharacterNames.ToHashSet().SetEquals(_strategy.Info.RequiredCharacters))
                throw new CombatActionFailureException("JSON策略要求的完整队伍与实际角色不符，停止战斗。");
    
            // 过滤可用动作：Character 为空（通用）或在当前队伍中
            var filteredActions = _strategy.Actions
                .Where(a => string.IsNullOrEmpty(a.Character) || _teamCharacterNames.Contains(a.Character))
                .ToList();
    
            // 展开为优先级条目：每个动作产生 1个主条目 + N个 morePriorities 条目
            var validActions = new List<PrioritizedAction>();
            foreach (var action in filteredActions)
            {
                validActions.Add(new PrioritizedAction
                {
                    Action = action,
                    Expression = action.Condition.Expression,
                    Priority = action.Index
                });
    
                foreach (var morePriority in action.MorePriorities)
                {
                    validActions.Add(new PrioritizedAction
                    {
                        Action = action,
                        Expression = morePriority.Expression,
                        Priority = morePriority.Priority
                    });
                }
            }
    
            // 按优先级排序（LINQ OrderBy 为稳定排序）：同优先级条目保持策略中的出现顺序，
            // 即动作声明顺序（每个动作的主条件条目在前、morePriorities 紧随其后，添加顺序即出现顺序）
            validActions = validActions
                .OrderBy(p => p.Priority)
                .ToList();
    
            Logger.LogInformation("JSON 策略：共 {Total} 个动作，展开为 {Expanded} 个优先级条目",
                _strategy.Actions.Count, validActions.Count);
    
            if (validActions.Count == 0)
            {
                Logger.LogWarning("JSON 策略：没有可用的动作节点，跳过战斗");
                // 当前队伍与策略不匹配，战斗未执行
                return SoloTaskResult.Skipped(NoUsableActionReason, "JSON 策略：没有可用的动作节点，跳过战斗");
            }
    
            // 新的取消token
            cts2 = new CancellationTokenSource();
            cts2Registration = ct.Register(cts2.Cancel);
    
            combatScenes.BeforeTask(cts2.Token);
            // 设置初始当前角色名（用于无 Character 字段的通用 action 回退）
            _currentAvatarName = combatScenes.GetAvatars().FirstOrDefault()?.Name ?? _currentAvatarName;
            TimeSpan fightTimeout = TimeSpan.FromSeconds(_taskParam.Timeout);
            Stopwatch timeoutStopwatch = Stopwatch.StartNew();
    
            AutoFightSeek.RotationCount = 0;
            AutoFightTask.FightStatusFlag = true;
    
            var fightEndFlag = false;
            var timeOutFlag = false;
            string lastFightName = "";
    
            // 初始化条件求值器（传入策略动作名，供条件词法按名称合并连字符）
            var evaluator = new ConditionEvaluator(combatScenes, () => _runtime.CaptureToRectArea(),
                _strategy.Actions.Where(a => !string.IsNullOrEmpty(a.Name)).Select(a => a.Name));
    
            // 基于经验值的战后拾取检测
            if (_taskParam.KazuhaPickupEnabled && _taskParam.ExpBasedPickupEnabled)
            {
                using var gameCaptureRegion = _runtime.CaptureToRectArea();
                var expRos = AutoFightAssets.Get(gameCaptureRegion).ExperienceRecognitionObjects;
                expDetector = new ExperienceDetector(_runtime, expRos, cts2.Token);
                expDetector.Start();
            }

            // 战斗前动作
            await RunPreActions(combatScenes, evaluator);

            // 接敌监视：打开接敌辅助或日志目录下的 combat-debug.enabled 存在时才启动，否则为 null
            var engagement = EngagementMonitor.TryStart(_runtime, "json",
                new { avatars = combatScenes.GetAvatars().Select(a => a.Name).ToList(), actions = _strategy.Actions.Count, timeout = _taskParam.Timeout },
                _taskParam.EngagementAssistEnabled, _taskParam.EnemyBodyAssistEnabled, cts2.Token,
                PickupLocator.TryCreate(_taskParam.MapName, _taskParam.MapMatchMethod), _taskParam.EngagementNormalReachLength, _taskParam.DropMap);

            // 按战斗状态确认结束（默认开启）：要接敌监视在跑才能用，没在跑时照旧按快速检查参数
            var stateFinish = _taskParam.CombatStateFinishEnabled && engagement != null;
            if (_taskParam.CombatStateFinishEnabled && engagement == null)
            {
                Logger.LogWarning("[战斗状态] 开了按战斗状态确认结束，但接敌监视没在跑（要开接敌辅助或接敌诊断），本场照旧按快速检查参数");
            }

            // 接敌辅助（默认开启）：动作里的每条命令前判断；关闭了结束检测时不做提前结束。
            // 开打时的出战角色（通常是行走位）用来判断开打前能不能先冲过去贴着怪打，规则和文本执行器相同。
            // 原来 JSON 传 null，开打冲刺一次都没做过（2026-12-11 梳理第 3.3 节第 2 条）。边走边打也要知道开打时在场的是谁（近战才走近）
            var onFieldAvatar = engagement != null ? AutoFightTask.TryRecognizeOnFieldAvatar(combatScenes) : null;
            // 谁冲过去打由策略决定，策略没写才用设置里的名单
            var sprintAvatars = _strategy.Info.SprintCharacters.Count > 0
                ? string.Join(",", _strategy.Info.SprintCharacters)
                : _taskParam.EngagementSprintAvatars;
            _assist = EngagementAssist.TryStart(_taskParam.EngagementAssistEnabled, _runtime, engagement,
                _taskParam.FightFinishDetectEnabled
                    ? () => AutoFightTask.CheckFightFinish(_runtime, _finishDetectConfig, _ct, _finishDetectConfig.DelayTime, _finishDetectConfig.DetectDelayTime)
                    : null,
                sprintAvatars,
                _taskParam.EngagementAssistEnabled ? onFieldAvatar : null,
                cts2.Token, stateFinish);

            // 边走边打（第 3 步，默认开启）：监视器在跑就创建，关着时只把在场角色告诉监视器、判断写进记录，不按键。
            // 打开时接敌辅助不再冲刺接近和贴身，腿只有它一个主人
            _mover = CombatMover.TryStart(_taskParam.CombatMoveEnabled, _runtime, engagement, sprintAvatars,
                onFieldAvatar, cts2.Token);
            _assist?.SetMoveByRule(_mover is { Acting: true });

            // 挣脱：被冻结、被困住时自动连按跳跃
            _breakFree = CombatBreakFree.Start(_runtime, cts2.Token);

            // 战斗操作
            var fightTask = Task.Run(async () =>
            {
                try
                {
                    JsonAction? lastExecutedAction = null;
                    // "确保放出来"的动作已经连着几次没放出来
                    var ensureCastFailures = 0;
                    // 战斗开始时重置最近一次检查时间，供更快触发战斗结束检查判断间隔使用
                    AutoFightTask.LastFightFinishCheckTime = DateTime.Now;
                    // 记录开战时间，供"开战后一段时间阻断战斗结束检查"使用
                    AutoFightTask.FightStartTime = DateTime.Now;
                    // 每场新战斗重置"敌人可见时跳过战斗结束检查"的连续跳过计数
                    AutoFightTask.ResetSkipCheckCounter();
                    // 4b 一直看：这段时间是"战斗"阶段；BGI 判打完以后最多问它几次"真打完了吗"
                    var situation = SituationWatcher.Active;
                    if (situation != null)
                    {
                        situation.Phase = SituationPhase.Fight;
                    }

                    var fightDoneAsks = 0;
                    TimeSpan checkFightFinishTime = TimeSpan.FromSeconds(_finishDetectConfig.CheckTime); //检查战斗结束的超时时间

                    // 更快触发战斗结束检查（参照 txt 逻辑）：满足时间/人名条件时触发一次检查，无论是否发生换人；
                    // 未发生换人时没有切人动作提供后摇等待，因此仍需要应用前摇等待
                    // 返回是否检测到战斗结束
                    async Task<bool> FastCheckFightFinishAsync(string prevName, string actionName, bool afterSwitch = false)
                    {
                        if (_taskParam is not { FightFinishDetectEnabled: true } || (!stateFinish && !_finishDetectConfig.FastCheckEnabled))
                            return false;

                        // 本动作执行后的实际角色（无 Character 时沿用当前角色）
                        var checkAvatarName = string.IsNullOrEmpty(actionName) ? _currentAvatarName : actionName;

                        // 按战斗状态确认结束：由敌人表决定要不要按 L（怪都没了安静一会儿、开打一会儿什么都没看到、游戏说还在战斗后隔一阵再问），
                        // 不再按快速检查参数的间隔。原来每 0.4 秒、几乎每个动作切人后都按一次，战斗时间里 33% 在按 L（2026-12-11 统计）
                        bool shouldCheck;
                        if (stateFinish)
                        {
                            var advice = engagement!.Arbiter.Advise(engagement.Now);
                            shouldCheck = advice.Confirm;
                            if (shouldCheck)
                            {
                                Logger.LogInformation("[战斗状态] {Reason}，按 L 确认", advice.Reason);
                                engagement.Event("stateConfirm", new { reason = advice.Reason });
                            }
                        }
                        else
                        {
                            shouldCheck = (_finishDetectConfig.CheckTime > 0 &&
                                           (DateTime.Now - AutoFightTask.LastFightFinishCheckTime) > checkFightFinishTime)
                                          || _finishDetectConfig.CheckNames.Contains(prevName);
                        }

                        if (shouldCheck)
                        {
                            // LastFightFinishCheckTime 由 CheckFightFinish 内部更新（动作中的 check 指令也会更新）
                            // 切人后检查：切人动作已包含上一个动作后摇的等待，前置延时缩短为 50ms，仅保留检测界面打开后的 DetectDelayTime；
                            // 若本动作未发生换人，则没有切人动作提供后摇等待，仍需应用前摇等待
                            int delayTime = _finishDetectConfig.DelayTime;
                            if (afterSwitch && checkAvatarName != prevName)
                            {
                                delayTime = 50;
                            }
                            else if (_finishDetectConfig.DelayTimes.TryGetValue(prevName, out var characterDelayTime))
                            {
                                delayTime = characterDelayTime;
                            }

                            var endFlag = await AutoFightTask.CheckFightFinish(_runtime, _finishDetectConfig, _ct,
                                delayTime, _finishDetectConfig.DetectDelayTime);
                            if (endFlag)
                            {
                                Logger.LogInformation("{Name} 检测到战斗结束", actionName);
                                return true;
                            }
                        }
                        return false;
                    }

                    while (!cts2.Token.IsCancellationRequested)
                    {
                        if (timeoutStopwatch.Elapsed > fightTimeout)
                        {
                            Logger.LogInformation("战斗超时结束");
                            fightEndFlag = true;
                            timeOutFlag = true;
                            break;
                        }
    
                        // 4b 要接手（掉水往岸上游、贴墙挪开等）：等上一条策略动作做完才照做，这时键都已经松开。
                        // 接手时不让持续索敌转镜头
                        if (situation?.TakeOrder() is { } order)
                        {
                            using (AvatarRecognition.BeginExclusiveOperation())
                            {
                                await situation.TakeOverAsync(order, null, cts2.Token);
                            }
                        }

                        // 被冻结、被困住时什么都放不出来，也换不了人：先等脱身再判断放什么
                        await _breakFree.WaitFreeAsync(cts2.Token);

                        // 每次循环开始：截图一次，供所有条件求值复用
                        using var capture = _runtime.CaptureToRectArea();
                        evaluator.SetCachedCapture(capture);

                        // 有人倒下：和切到倒下的人时弹出复苏界面一样处理，去七天神像复活后重试，不等切到他才发现
                        if (evaluator.FindDefeatedMember() is { } defeated)
                        {
                            Logger.LogWarning("{Name} 倒下了，前往七天神像复活", defeated);
                            Avatar.TpForRecover(_runtime, _config, _ct, new RetryException($"{defeated} 倒下，前往七天神像复活"));
                        }

                        var anyExecuted = false;

                        // 记录本轮循环开始时的角色，用于检测是否发生换人
                        var prevAvatarName = _currentAvatarName;

                        foreach (var prioritizedAction in validActions)
                            {
                                if (cts2.Token.IsCancellationRequested) break;
    
                                var action = prioritizedAction.Action;
    
                                // 求值条件表达式：当前动作序号（用于 since/last-exec/count 缺省指代本动作）传动作真实 Index，
                                // 不能传排序用的 Priority（MorePriority 条目的 Priority 与该动作 Index 不同，会导致缺省查询查不到记录）
                                var conditionMet = evaluator.Evaluate(
                                    prioritizedAction.Expression,
                                    action.Index,
                                    action.Character,
                                    action.Name);
    
                                if (!conditionMet)
                                {
                                    continue;
                                }

                                // 接敌诊断：要换人时是检查点
                                if (engagement != null && !string.IsNullOrEmpty(action.Character) && action.Character != _currentAvatarName)
                                {
                                    engagement.Checkpoint(action.Character, "换人前");
                                }

                                // 更快触发战斗结束检查（默认在切人前触发；开启"切人后再执行战斗结束检查"时改为切人后触发）
                                var fightEndDetected = false;

                                // 切人前检查（默认时机）
                                if (!_finishDetectConfig.CheckAfterSwitchAvatar)
                                {
                                    fightEndDetected = await FastCheckFightFinishAsync(prevAvatarName, action.Character);
                                }

                                // 指定角色的动作：执行前确保切换到该角色（战斗已结束时跳过切人）
                                if (!fightEndDetected && !string.IsNullOrEmpty(action.Character))
                                {
                                    var avatar = combatScenes.SelectAvatar(action.Character);
                                    if (avatar == null) continue;

                                    avatar.Switch();
                                    _currentAvatarName = action.Character;
                                    // 接敌辅助马上知道换了人，切人后第一条命令就按新角色判断能不能冲刺
                                    _assist?.OnAvatarSwitched(action.Character);
                                    _mover?.OnAvatarSwitched(action.Character);
                                }

                                // 切人后再执行战斗结束检查：复用切人等待上一个动作后摇的时间，检查无需再等待
                                if (_finishDetectConfig.CheckAfterSwitchAvatar)
                                {
                                    fightEndDetected = await FastCheckFightFinishAsync(prevAvatarName, action.Character, afterSwitch: true);
                                }

                                if (fightEndDetected)
                                {
                                    _fightEndFlag = true;
                                    // 战斗结束则跳过当前动作（切人、执行均不进行）
                                    break;
                                }
    
                                // 执行动作（接敌诊断记下动作起止）
                                engagement?.CommandStart(_currentAvatarName, $"{action.Name}: {action.Action}");
                                await ExecuteAction(combatScenes, action);
                                engagement?.CommandEnd(_currentAvatarName, action.Name ?? "");
                                // 动作结束时执行器已经松开所有键
                                _mover?.ActionEnd();
    
                                // 确保E技能释放成功：没放出来就不记"放过了"，回到开头重新判断一遍，通常还是它，有人快死了就先救人。
                                // 原来在这里闷头连放 5 次，十几秒里不看血量，5 次都没放出来也照样记成放过了（2026-12-12 稻妻雨天两场）
                                if (action.EnsureCast && !_fightEndFlag
                                    && !await IsSkillCastAsync(combatScenes, action)
                                    && ++ensureCastFailures <= MaxEnsureCastRetries)
                                {
                                    Logger.LogWarning("{Name} 未检测到技能冷却，重新执行", action.Name);
                                    // 防止在纳塔飞天或爬墙
                                    InputHub.ReleaseAll();
                                    InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                    InputHub.Foreground.SimulateAction(GIActions.Drop);
                                    await _runtime.Delay(200, _ct);
                                    anyExecuted = true;
                                    break;
                                }

                                if (action.EnsureCast)
                                {
                                    ensureCastFailures = 0;
                                }
    
                                evaluator.UpdateLastExecTime(action.Index, action.Name);
                                lastExecutedAction = action;
                                anyExecuted = true;
                                lastFightName = action.Character ?? "";
    
                                if (_fightEndFlag) break;

                                // 执行完第一个满足条件的动作后重新判断
                                break;
                            }
    
                        // BGI 刚判打完：问 4b 一次，它说还有怪就接着打（每场最多 MaxFightDoneAsks 次，超时结束的不问）
                        if (_fightEndFlag && !fightEndFlag && situation != null && fightDoneAsks < MaxFightDoneAsks)
                        {
                            fightDoneAsks++;
                            if (await situation.StillFightingAsync(cts2.Token))
                            {
                                _fightEndFlag = false;
                                continue;
                            }
                        }

                        if (fightEndFlag || _fightEndFlag) break;
    
                        if (!anyExecuted)
                        {
                            await _runtime.Delay(200, _ct);
                        }
                    }
                }
                catch (Exception e)
                {
                    Debug.WriteLine(e.Message);
                    Debug.WriteLine(e.StackTrace);
                    throw;
                }
                finally
                {
                    InputHub.ReleaseAll();
                    AutoFightTask.FightStatusFlag = false;
                    // 打完（含打输、超时）回到"赶路"阶段：接着是捡东西、走路线
                    if (SituationWatcher.Active is { } watching)
                    {
                        watching.Phase = SituationPhase.Travel;
                    }
                }
            }, cts2.Token);
    
            // 在持续索敌循环启动前标记战斗进行中，避免索敌循环因 FightStatusFlag 仍为 false 而立即退出
            AutoFightTask.FightStatusFlag = true;
    
            // 启动持续索敌循环（异步后台运行，与战斗任务并发）
            // 使用独立的 CancellationTokenSource，以便在战后独立取消索敌循环，不影响 cts2 关联的其他组件（如 expDetector）
            using var targetingCts = CancellationTokenSource.CreateLinkedTokenSource(cts2.Token);
            Task? targetingTask = null;
            if (_taskParam.EnableCombatTargeting)
            {
                targetingTask = Task.Run(async () =>
                {
                    try
                    {
                        await AvatarRecognition.ContinuousTargetingLoopAsync(_runtime, targetingCts.Token, () => !AutoFightTask.FightStatusFlag);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception e)
                    {
                        Logger.LogError(e, "持续索敌循环异常");
                    }
                }, targetingCts.Token);
            }
    
            try
            {
                await fightTask;
            }
            finally
            {
                // 边走边打先停：松开前进，不让它在收尾、拾取时再按下
                _mover?.Dispose();
                _mover = null;
                _breakFree?.Dispose();
                _breakFree = null;

                // 战斗结束后（无论正常/异常），停止并等待索敌循环完成清理（ReleaseAllKey / MiddleButtonClick），
                // 避免其 finally 在拾取/切人过程中释放按键，干扰万叶E吸怪等操作
                if (targetingTask != null)
                {
                    await targetingCts.CancelAsync();
                    try { await targetingTask; } catch (OperationCanceledException) { }
                }
                AutoFightTask.FightStatusFlag = false;

                // 接敌辅助、接敌诊断随战斗一起结束，在拾取之前
                _assist?.Dispose();
                _assist = null;
                if (engagement != null)
                {
                    await engagement.StopAsync(timeOutFlag);
                }
            }
    
            try
            {
                // 超时仅表示停止执行，并不表示清场；让路径调用方保留失败战斗的断点。
                if (timeOutFlag)
                    return SoloTaskResult.Failed("combat_timeout", "战斗超时，未确认清场，停止本条路线。");

                // 基于经验值检测结果的拾取判断
                if (_taskParam.KazuhaPickupEnabled && _taskParam.ExpBasedPickupEnabled && expDetector != null)
                {
                    if (!expDetector.HasDetectedExperience)
                    {
                        Logger.LogInformation("基于经验值判断：等待经验值检测结果");
                        var waitMs = 1100;
                        while (!expDetector.HasDetectedExperience && waitMs > 0)
                        {
                            await _runtime.Delay(100, _ct);
                            waitMs -= 100;
                        }
                    }
    
                    var shouldPickup = expDetector.HasDetectedExperience;
                    Logger.LogInformation("基于经验值判断：{Result} 战后拾取", shouldPickup ? "执行" : "不执行");
    
                    if (!shouldPickup)
                    {
                        if (_taskParam is { PickDropsAfterFightEnabled: true })
                        {
                            await new ScanPickTask(_runtime, _config, _taskParam.PickOreAfterFightEnabled) { ApproachV2Enabled = _taskParam.PickupApproachV2Enabled, FilterEnabled = _taskParam.PickupTargetFilterEnabled }.Start(_ct, _taskParam.PickDropsAfterFightSeconds);
                        }
                        return SoloTaskResult.Unverified("战斗结束，未检测到经验值，跳过万叶拾取");
                    }
                }
            }
            finally
            {
                await StopExperienceDetectorAsync();
            }
    
            // 战后拾取（完全参照 AutoFightTask）
            // 战后拾取复用公共逻辑，保留 JSON 读取队伍失败时直接结束的行为。
            var pickup = new FightPickupHelper(_runtime, _config, _taskParam) { DropMap = engagement?.DropMap ?? _taskParam.DropMap };
            await pickup.RunAsync(combatScenes, timeOutFlag, lastFightName, _ct, stopOnPartyReadFailure: true);

            // 拾取中又看到敌人：交回调用方再打一轮
            if (pickup.EnemyAlert is { } alert)
            {
                return new SoloTaskResult(SoloTaskResultKind.Unverified, alert, FightPickupHelper.EnemyAfterPickupReason);
            }

            // 战斗与战后拾取流程正常走完；是否清场没有确认手段
            return SoloTaskResult.Unverified("战斗结束");
        }
        finally
        {
            // 战斗可能在创建 fightTask 前因复活/恢复异常退出，统一清理战斗状态。
            AutoFightTask.FightStatusFlag = false;
            AvatarRecognition.ClearCurrentAutoFightParam();
            try
            {
                await StopExperienceDetectorAsync();
            }
            catch (Exception e)
            {
                Logger.LogWarning(e, "停止 JSON 战斗经验检测时发生异常");
            }
            try
            {
                cts2?.Cancel();
            }
            catch (Exception e)
            {
                Logger.LogWarning(e, "取消 JSON 战斗令牌时发生异常");
            }
            finally
            {
                cts2Registration.Dispose();
                cts2?.Dispose();
            }
        }
    }

    private bool _fightEndFlag;

    /// <summary>BGI 判打完以后一场最多问 4b 几次"真打完了吗"：4b 一直说还有、BGI 一直判打完时，不能一直打下去</summary>
    private const int MaxFightDoneAsks = 2;

    /// <summary>本场的接敌辅助（开关关闭时为 null），在 <see cref="ExecuteAction"/> 的每条命令前调用（只在动作的第一条命令前做判断）</summary>
    private EngagementAssist? _assist;

    /// <summary>本场的边走边打（监视器没在跑时为 null；开关关着时只记录），在 <see cref="ExecuteAction"/> 的每条命令前告诉它在执行什么</summary>
    private CombatMover? _mover;

    /// <summary>"确保放出来"的动作没放出来时，最多连着重来几次，之后按放过了处理</summary>
    private const int MaxEnsureCastRetries = 5;

    /// <summary>挣脱（被冻结、被困住时自动连按跳跃），没在战斗时为 null</summary>
    private CombatBreakFree? _breakFree;

    /// <summary>这个动作的 E 放出来了没有（看技能图标上有没有冷却数字）；找不到角色时当作放出来了</summary>
    /// <param name="combatScenes">当前队伍</param>
    /// <param name="action">刚执行完的动作</param>
    private async Task<bool> IsSkillCastAsync(CombatScenes combatScenes, JsonAction action)
    {
        var avatar = combatScenes.SelectAvatar(string.IsNullOrEmpty(action.Character) ? _currentAvatarName : action.Character);
        if (avatar == null)
        {
            return true;
        }

        using var screen = _runtime.CaptureToRectArea();
        var cast = await AutoFightSkill.AvatarSkillAsync(_runtime, Logger, avatar, false, 1, _ct, screen);
        if (cast)
        {
            // 顺便把冷却记下来：长按的技能动作做完才显示数字，放技能时等的 0.2 秒常常读不到，e-ready 就一直是真
            avatar.AfterUseSkill(screen);
        }

        return cast;
    }

    /// <summary>执行单个 JSON 动作节点</summary>
    private async Task ExecuteAction(CombatScenes combatScenes, JsonAction action)
    {
        try
        {
            var character = string.IsNullOrEmpty(action.Character)
                ? _currentAvatarName
                : action.Character;

            var commands = CombatScriptParser.ParseLinePart(action.Action, character);

            // 执行前输出日志
            LogActionOnce(action.Name);

            CombatCommand? lastSubCmd = null;
            foreach (var cmd in commands)
            {
                if (_ct.IsCancellationRequested) break;

                // 被冻结、被困住时按什么都没用，等脱身再放
                if (_breakFree != null) await _breakFree.WaitFreeAsync(_ct);

                // 接敌辅助：只在动作的第一条命令前判断（动作里的命令是一个连段，中间不插冲刺、找怪），怪已打完就结束本场，够不着就先冲过去
                if (_assist != null && await _assist.BeforeCommandAsync(character, cmd, actionStart: lastSubCmd == null))
                {
                    _fightEndFlag = true;
                    Logger.LogInformation("{Name} 检测到战斗结束", action.Name);
                    break;
                }

                // 边走边打：这条命令自己会动（移动、重击、长按 E、按住键）时先松开前进
                _mover?.BeforeCommand(character, cmd);
                cmd.Execute(combatScenes, lastSubCmd);
                lastSubCmd = cmd;

                if (_fightEndFlag) break;

                // 仅由 check 指令触发战斗结束检测
                if (cmd.Method == Method.Check && _taskParam.FightFinishDetectEnabled)
                {
                    _fightEndFlag = await AutoFightTask.CheckFightFinish(_runtime, _finishDetectConfig, _ct,
                        _finishDetectConfig.DelayTime, _finishDetectConfig.DetectDelayTime);
                    if (_fightEndFlag)
                    {
                        Logger.LogInformation("{Name} 检测到战斗结束", action.Name);
                        break;
                    }

                    // 接敌诊断：check 指令也是检查点
                    EngagementMonitor.Current?.Checkpoint(character, "check");
                }
            }

            // 更新当前角色名，供后续无指定角色动作使用
            _currentAvatarName = character;
        }
        catch (RetryException)
        {
            // 复活/恢复信号必须传递给 PathExecutor，以便重跑当前路径段。
            throw;
        }
        catch (CombatActionFailureException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            Logger.LogError("自动战斗：{Name} 执行失败：{Msg}", action.Name, e.Message);
        }
        finally
        {
            InputHub.ReleaseAll();
        }
    }

    /// <summary>日志防刷：同一动作名在1秒内至多输出一次日志</summary>
    private void LogActionOnce(string actionName)
    {
        if (actionName == _lastLoggedActionName && (DateTime.Now - _lastLogTime).TotalSeconds < 1)
        {
            return;
        }
        _lastLoggedActionName = actionName;
        _lastLogTime = DateTime.Now;
        Logger.LogInformation("自动战斗：{Name}", actionName);
    }

    /// <summary>执行战斗前动作</summary>
    private async Task RunPreActions(CombatScenes combatScenes, ConditionEvaluator evaluator)
    {
        if (_strategy.Info.PreActions == null || _strategy.Info.PreActions.Count == 0)
            return;

        Logger.LogInformation("JSON 策略：执行战斗前动作");
        using var capture = _runtime.CaptureToRectArea();
        evaluator.SetCachedCapture(capture);

        foreach (var preAction in _strategy.Info.PreActions)
        {
            if (_ct.IsCancellationRequested) break;

            var firstSpaceIndex = preAction.IndexOf(' ');
            var character = _currentAvatarName;
            var commands = preAction;
            if (firstSpaceIndex > 0)
            {
                character = preAction[..firstSpaceIndex];
                commands = preAction[(firstSpaceIndex + 1)..];
            }

            var cmdList = CombatScriptParser.ParseLineCommands(commands, character);
            var combatScript = new CombatScript([character], cmdList);

            try
            {
                await CombatScriptExecutor.ExecuteAsync(_runtime, combatScript, _ct, Logger, combatScenes);
            }
            catch (RetryException e)
            {
                Logger.LogWarning("战斗前动作要求中断当前战斗：{Msg}", e.Message);
                throw;
            }
            Logger.LogInformation("战斗前动作：{Action}", preAction);
            await _runtime.Delay(300, _ct);
        }
    }

    /// <summary>
    /// 检查并记录屏幕分辨率
    /// </summary>
    private void LogScreenResolution()
    {
        AssertUtils.CheckGameResolution(_runtime, "自动战斗");
    }
}
