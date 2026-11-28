using System.Text.RegularExpressions;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>用原生解析器验证换人后的策略，不启动游戏，也不把解析成功当成技能已实机释放。</summary>
public class ColumbinaFarmingStrategyTests
{
    [Fact]
    public void ReplacementUsesOnlyColumbinaSkillAndHasNoDanglingHealingDependencies()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Farming", "锄地-钟哥奥神.json");
        var text = File.ReadAllText(path);
        var strategy = JsonCombatStrategyParser.Parse(text, NullLogger.Instance);
        Assert.Equal(new[] { "钟离", "哥伦比娅", "奥黛塔", "八重神子" }, strategy.Info.RequiredCharacters);
        var actions = strategy.Actions.ToDictionary(a => a.Index);
        var columbina = Assert.Single(strategy.Actions.Where(a => a.Character == "哥伦比娅"));
        var commands = CombatScriptParser.ParseLinePart(columbina.Action, columbina.Character);
        Assert.Equal(new[] { Method.Wait, Method.Skill, Method.Wait }, commands.Select(c => c.Method));
        Assert.Empty(commands[1].Args!);
        Assert.DoesNotContain("芙宁娜", text);
        Assert.DoesNotContain("furina(", text);
        Assert.DoesNotContain("party-healthy", text);
        Assert.DoesNotContain("low-hp", text);
        foreach (var action in strategy.Actions)
        {
            Assert.NotEmpty(CombatScriptParser.ParseLinePart(action.Action, action.Character));
            foreach (Match reference in Regex.Matches(action.Condition.Expression, @"(?:count|since)\((\d+)\)"))
                Assert.Contains(int.Parse(reference.Groups[1].Value), actions.Keys);
        }
        var previous = JsonCombatStrategyParser.ParseFile(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "Farming", "锄地-钟芙奥神.json"), NullLogger.Instance).Actions.ToDictionary(a => a.Index);
        foreach (var index in new[] { 1, 11, 30, 31, 40, 45, 50, 1000 })
            Assert.Equal(previous[index].Action, actions[index].Action);
    }
}
