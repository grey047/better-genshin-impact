using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Strategy;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoFight.Script;

/// <summary>
/// 不在战斗里也要放的动作：走到怪堆跟前先开盾、走路途中血低先补血。谁放、怎么放、什么条件下放都写在 JSON 战斗策略里
/// （<see cref="JsonAction.BeforeFight"/>、<see cref="JsonAction.Heal"/>），这里只照着执行，不认角色也不认站位；策略没写就什么都不做
/// </summary>
public sealed class PreFightActions
{
    /// <summary>当前队伍</summary>
    private readonly CombatScenes _combatScenes;

    /// <summary>策略里标记了、角色也在队里的动作，按优先级排好</summary>
    private readonly List<JsonAction> _actions;

    /// <summary>每个动作解析好的指令，写错了在读策略时就报出来</summary>
    private readonly Dictionary<JsonAction, List<CombatCommand>> _commands;

    /// <summary>条件求值，和战斗中用同一套写法（e-ready、q-ready、since 等）</summary>
    private readonly ConditionEvaluator _evaluator;

    /// <summary>日志</summary>
    private readonly ILogger _logger;

    /// <summary>正在走向的战斗点（补血时是第几次补血），换了就重新算</summary>
    private (int Segment, int Point) _fight = (-1, -1);

    /// <summary>这个战斗点已经放过的动作：每个点每个动作只放一次，没放出来留给战斗</summary>
    private readonly HashSet<JsonAction> _done = [];

    /// <summary>按策略创建</summary>
    /// <param name="strategy">JSON 战斗策略</param>
    /// <param name="combatScenes">当前队伍</param>
    /// <param name="capture">条件求值需要时的截图</param>
    /// <param name="logger">日志</param>
    /// <param name="mark">看动作的哪个标记；不给就看 <see cref="JsonAction.BeforeFight"/></param>
    public PreFightActions(JsonCombatStrategy strategy, CombatScenes combatScenes, Func<ImageRegion> capture, ILogger logger,
        Func<JsonAction, string>? mark = null)
    {
        mark ??= a => a.BeforeFight;
        _combatScenes = combatScenes;
        _logger = logger;
        _actions = Select(strategy, combatScenes.GetAvatars().Select(a => a.Name).ToList(), mark);
        _commands = _actions.ToDictionary(a => a, a => CombatScriptParser.ParseLinePart(mark(a), a.Character));
        _evaluator = new ConditionEvaluator(combatScenes, capture,
            strategy.Actions.Where(a => !string.IsNullOrEmpty(a.Name)).Select(a => a.Name), logger);
    }

    /// <summary>读策略文件创建。只支持 JSON 策略；按队伍自动选择的策略要到战斗点才知道用哪个，暂不支持</summary>
    /// <param name="strategyName">策略名称或路径</param>
    /// <param name="combatScenes">当前队伍</param>
    /// <param name="capture">条件求值需要时的截图</param>
    /// <param name="logger">日志</param>
    /// <param name="mark">看动作的哪个标记；不给就看 <see cref="JsonAction.BeforeFight"/></param>
    /// <returns>没有标记过的动作时返回 null</returns>
    public static PreFightActions? Load(string? strategyName, CombatScenes combatScenes, Func<ImageRegion> capture, ILogger logger,
        Func<JsonAction, string>? mark = null)
    {
        var strategy = CombatStrategyResolver.Parse(strategyName);
        if (strategy is not { Kind: CombatStrategyKind.Json, Exists: true })
        {
            return null;
        }

        try
        {
            var actions = new PreFightActions(JsonCombatStrategyParser.ParseFile(strategy.Path, logger), combatScenes, capture, logger, mark);
            return actions._actions.Count > 0 ? actions : null;
        }
        catch (Exception e)
        {
            // 策略写错了由战斗报错，路照走
            logger.LogWarning("战斗策略读不了，路上不提前开盾、不补血：{Msg}", e.Message);
            return null;
        }
    }

    /// <summary>挑出有标记、角色在队里的动作，按优先级排好</summary>
    /// <param name="strategy">JSON 战斗策略</param>
    /// <param name="team">队里的角色名</param>
    /// <param name="mark">看动作的哪个标记；不给就看 <see cref="JsonAction.BeforeFight"/></param>
    public static List<JsonAction> Select(JsonCombatStrategy strategy, IReadOnlyCollection<string> team, Func<JsonAction, string>? mark = null) =>
        strategy.Actions.Where(a => !string.IsNullOrWhiteSpace((mark ?? (x => x.BeforeFight))(a)) && team.Contains(a.Character))
            .OrderBy(a => a.Index).ToList();

    /// <summary>现在该先放哪个动作；没有可放的返回 null</summary>
    /// <param name="fight">正在走向的战斗点（第几段、第几个点）</param>
    /// <param name="screen">当前截图</param>
    public JsonAction? Next((int Segment, int Point) fight, ImageRegion screen)
    {
        if (fight != _fight)
        {
            _fight = fight;
            _done.Clear();
        }

        _evaluator.SetCachedCapture(screen);
        try
        {
            return _actions.FirstOrDefault(a => !_done.Contains(a)
                                                && _evaluator.Evaluate(a.Condition.Expression, a.Index, a.Character, a.Name));
        }
        finally
        {
            _evaluator.SetCachedCapture(null);
        }
    }

    /// <summary>放这个动作：切到它的角色，照策略里的指令执行</summary>
    /// <param name="action"><see cref="Next"/> 给出的动作</param>
    /// <param name="ct">取消令牌</param>
    public void Run(JsonAction action, CancellationToken ct)
    {
        _done.Add(action);
        try
        {
            var commands = _commands[action];
            CombatCommand? last = null;
            foreach (var command in commands)
            {
                ct.ThrowIfCancellationRequested();
                command.Execute(_combatScenes, last);
                last = command;
            }

            _evaluator.UpdateLastExecTime(action.Index, action.Name);
            if (commands.Any(c => c.Method == Method.Skill))
            {
                _combatScenes.SelectAvatar(action.Character)?.RecordSkillCdLater(ct);
            }
        }
        catch (CombatActionFailureException e)
        {
            // 人没切出来，不值得为它断掉路线，到了战斗点再按策略放
            _logger.LogWarning("路上放 {Name} 没成功：{Msg}", action.Name, e.Message);
        }
    }
}
