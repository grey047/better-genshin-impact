using System.Reflection;
using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 进怪堆前先放的动作：谁放、怎么放只由 JSON 策略决定，换人、换站位都不用改代码和计划
/// </summary>
public class PreFightActionsTests
{
    /// <summary>两个盾位和一个输出；只有盾位写了 beforeFight</summary>
    private const string Strategy = """
        {
          "info": { "name": "test", "sprintCharacters": ["迪卢克"] },
          "actions": [
            { "index": 5, "name": "输出", "character": "迪卢克", "action": "e", "condition": { "expression": "true" } },
            { "index": 3, "name": "猫盾", "character": "迪奥娜", "action": "e(hold)", "beforeFight": "wait(0.01)", "condition": { "expression": "e-ready && since>11" } },
            { "index": 2, "name": "绮良良盾", "character": "绮良良", "action": "e", "beforeFight": "wait(0.01)", "condition": { "expression": "e-ready" } }
          ]
        }
        """;

    /// <summary>解析测试策略</summary>
    private static JsonCombatStrategy Parse(string json = Strategy) => JsonCombatStrategyParser.Parse(json, NullLogger.Instance);

    /// <summary>按站位顺序组一支队伍，不识别画面</summary>
    private static CombatScenes Team(params string[] names)
    {
        var runtime = TestGameRuntime.Create(new FakeSystemInfo(new RECT(0, 0, 1920, 1080), 1));
        var scene = (CombatScenes)RuntimeHelpers.GetUninitializedObject(typeof(CombatScenes));
        var avatars = names.Select((name, index) =>
        {
            var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
            typeof(Avatar).GetField("_runtime", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(avatar, runtime);
            avatar.Name = name;
            avatar.Index = index + 1;
            return avatar;
        }).ToArray();
        typeof(CombatScenes).GetProperty("Avatars", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(scene, avatars);
        return scene;
    }

    /// <summary>按队伍创建，不读文件</summary>
    private static PreFightActions Create(params string[] names) =>
        new(Parse(), Team(names), () => throw new InvalidOperationException("测试里不截图"), NullLogger.Instance);

    /// <summary>空白截图，条件里不读画面</summary>
    private static ImageRegion Screen() => new(new Mat(4, 4, MatType.CV_8UC3, Scalar.Black), 0, 0);

    /// <summary>按人名找，站几号位都一样；不在队里、没写 beforeFight 的都不放</summary>
    [Fact]
    public void Select_FollowsStrategyNotSlot()
    {
        Assert.Equal(["绮良良盾", "猫盾"], PreFightActions.Select(Parse(), ["迪卢克", "迪奥娜", "绮良良"]).Select(a => a.Name));
        Assert.Equal(["猫盾"], PreFightActions.Select(Parse(), ["迪奥娜", "迪卢克"]).Select(a => a.Name));
        Assert.Empty(PreFightActions.Select(Parse(), ["迪卢克", "神里绫华"]));
    }

    /// <summary>补血只看 heal 标记：开盾的动作不会被拿来补血，奶不在队里就没有</summary>
    [Fact]
    public void Select_HealUsesItsOwnMark()
    {
        var strategy = Parse("""
            {
              "info": { "name": "test" },
              "actions": [
                { "index": 2, "name": "盾", "character": "钟离", "action": "e(hold)", "beforeFight": "e(hold)", "condition": { "expression": "true" } },
                { "index": 50, "name": "奶", "character": "七七", "action": "e", "heal": "e,wait(0.2)", "condition": { "expression": "e-ready" } }
              ]
            }
            """);

        Assert.Equal(["奶"], PreFightActions.Select(strategy, ["钟离", "七七"], a => a.Heal).Select(a => a.Name));
        Assert.Equal(["盾"], PreFightActions.Select(strategy, ["钟离", "七七"]).Select(a => a.Name));
        Assert.Empty(PreFightActions.Select(strategy, ["钟离"], a => a.Heal));
    }

    /// <summary>每个战斗点每个动作放一次，走向下一个战斗点重新算</summary>
    [Fact]
    public void Next_OncePerFight()
    {
        using var screen = Screen();
        var actions = Create("迪卢克", "绮良良");
        var action = actions.Next((0, 3), screen);
        Assert.Equal("绮良良盾", action?.Name);
        actions.Run(action!, CancellationToken.None);
        Assert.Null(actions.Next((0, 3), screen));
        Assert.Equal("绮良良盾", actions.Next((0, 7), screen)?.Name);
    }

    /// <summary>用动作自己的条件：技能还在冷却就不放</summary>
    [Fact]
    public void Next_UsesActionCondition()
    {
        using var screen = Screen();
        var actions = Create("迪奥娜");
        Assert.Equal("猫盾", actions.Next((0, 1), screen)?.Name);
        ESkillCdTracker.Record("迪奥娜", 15);
        Assert.Null(actions.Next((0, 1), screen));
    }

    /// <summary>冲刺角色写在策略里；旧策略两项都没有，照旧能读</summary>
    [Fact]
    public void Parse_OptionalFields()
    {
        Assert.Equal(["迪卢克"], Parse().Info.SprintCharacters);
        var old = Parse("""{ "info": { "name": "old" }, "actions": [ { "index": 1, "name": "a", "character": "迪卢克", "action": "e" } ] }""");
        Assert.Empty(old.Info.SprintCharacters);
        Assert.Empty(PreFightActions.Select(old, ["迪卢克"]));
    }
}
