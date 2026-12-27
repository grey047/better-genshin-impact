using System.IO;
using System.Linq;
using BetterGenshinImpact.GameTask.Common.Situation;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SituationTests;

/// <summary>
/// 照回话写法解析 4b 的话。写法由服务给，这里用一份按同样格式写的小写法测解析规则；
/// 本机有训练会话的 answer_grammar.json 时，再拿它自带的正例、反例核对一遍
/// </summary>
public class SituationGrammarTests
{
    /// <summary>测试用的写法：格式和 answer_grammar.json 一样，内容只取几项</summary>
    private const string Grammar = """
        {
          "version": "test",
          "continue": "continue",
          "situations": { "stuck": "", "water": "", "unfinished": "", "climb": "" },
          "key_groups": [ "w", "s", "jump", "f", "x", "w+jump" ],
          "actions": { "fight": "" },
          "lanes": { "1": -45.0, "5": 0.0, "7": 22.5 },
          "back": 180,
          "tilts": { "up": 1, "down": -1 },
          "regex": "continue|(?:stuck|water|unfinished|climb) (?:(?:fight|w|s|jump|f|x|w\\+jump)(?: (?:[1-9]|back))?|(?:[1-9]|back|up|down))"
        }
        """;

    /// <summary>训练会话那份写法的位置，用环境变量 BGI_ANSWER_GRAMMAR 指定；没指定就跳过核对</summary>
    private static readonly string RealGrammar = Environment.GetEnvironmentVariable("BGI_ANSWER_GRAMMAR") ?? "";

    [Fact]
    public void Continue_IsNoOrder()
    {
        Assert.Null(SituationGrammar.FromJson(Grammar).Parse("continue"));
    }

    [Fact]
    public void KeysAndLane_AreSplit()
    {
        var order = SituationGrammar.FromJson(Grammar).Parse("stuck w+jump 7")!;
        Assert.Equal("stuck", order.Situation);
        Assert.Equal(["w", "jump"], order.Keys);
        Assert.Null(order.Action);
        Assert.Equal("7", order.Lane);
        Assert.Equal(22.5, order.Angle);
        Assert.False(order.LookOnly);
    }

    [Fact]
    public void Back_IsTurnAround()
    {
        var order = SituationGrammar.FromJson(Grammar).Parse("unfinished fight back")!;
        Assert.Equal("fight", order.Action);
        Assert.Empty(order.Keys);
        Assert.Equal(180, order.Angle);
    }

    [Fact]
    public void LaneOnly_IsLook()
    {
        var order = SituationGrammar.FromJson(Grammar).Parse("stuck 1")!;
        Assert.True(order.LookOnly);
        Assert.Equal(-45, order.Angle);
    }

    /// <summary>抬头、低头单独一段，不带按键：先看一眼</summary>
    [Theory]
    [InlineData("climb up", 1)]
    [InlineData("stuck down", -1)]
    public void Tilt_IsLook(string answer, int steps)
    {
        var order = SituationGrammar.FromJson(Grammar).Parse(answer)!;
        Assert.True(order.LookOnly);
        Assert.Equal(steps, order.Tilt);
        Assert.Null(order.Angle);
    }

    /// <summary>松手下墙，再转身</summary>
    [Fact]
    public void LetGo_ThenTurnBack()
    {
        var order = SituationGrammar.FromJson(Grammar).Parse("climb x back")!;
        Assert.Equal(["x"], order.Keys);
        Assert.Equal(180, order.Angle);
        Assert.Equal(0, order.Tilt);
    }

    [Theory]
    [InlineData("climb w up")]
    [InlineData("stuck")]
    [InlineData("stuck 7 w")]
    [InlineData("stuck jump+w")]
    [InlineData("Continue")]
    [InlineData("fight 3")]
    [InlineData("stuck w 10")]
    public void BadSentence_Throws(string answer)
    {
        Assert.Throws<FormatException>(() => SituationGrammar.FromJson(Grammar).Parse(answer));
    }

    /// <summary>第二轮的写法没有抬头低头那张表：旧的 4b 不认人的状态和下一个点，这一版不接</summary>
    [Fact]
    public void OldGrammar_IsRefused()
    {
        var old = JObject.Parse(Grammar);
        old.Remove("tilts");
        Assert.Throws<FormatException>(() => SituationGrammar.FromJson(old.ToString()));
    }

    [Fact]
    public void MissingPart_Throws()
    {
        Assert.Throws<FormatException>(() => SituationGrammar.FromJson("""{ "regex": "continue", "continue": "continue" }"""));
    }

    /// <summary>训练会话的写法：它自带的正例都能解析，反例都不行</summary>
    [Fact]
    public void RealGrammar_OwnExamples()
    {
        if (!File.Exists(RealGrammar))
        {
            return;
        }

        var json = File.ReadAllText(RealGrammar);
        var root = JObject.Parse(json);
        var grammar = SituationGrammar.FromJson(json);
        foreach (var ok in root["examples_ok"]!.Select(e => e.ToString()))
        {
            var order = grammar.Parse(ok);
            Assert.Equal(ok == "continue", order == null);
        }

        foreach (var bad in root["examples_bad"]!.Select(e => e.ToString()))
        {
            Assert.Throws<FormatException>(() => grammar.Parse(bad));
        }
    }
}
