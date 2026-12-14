using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>真实JSON解析、血量分支及图标匹配；输入设备、实时截图和角色切换不在离线测试中执行。</summary>
public class FarmingStrategyTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Farming", name);

    [Fact]
    public void ActualJson_UsesNativeCommandsAndRetainsMulticastDirections()
    {
        var strategy = JsonCombatStrategyParser.ParseFile(Fixture("锄地-钟芙奥神.json"), NullLogger.Instance);
        Assert.Equal(new[] { "钟离", "芙宁娜", "奥黛塔", "八重神子" }, strategy.Info.RequiredCharacters);
        foreach (var action in strategy.Actions)
            Assert.NotEmpty(CombatScriptParser.ParseLinePart(action.Action, action.Character));
        var actions = strategy.Actions.ToDictionary(a => a.Index);
        Assert.Equal("e-ready && since>11", actions[1].Condition.Expression);
        Assert.Equal("approach(2,sprint)", actions[11].Action);
        Assert.Contains("since>6", actions[11].Condition.Expression);
        Assert.Equal("wait(0.35),e,wait(1.0),e,wait(0.7)", actions[30].Action);
        Assert.Equal("wait(0.35),e,wait(1.0),q,wait(0.8),e,wait(0.7)", actions[31].Action);
        Assert.Contains("e,wait(0.8),e,wait(0.8),keydown(VK_W),wait(0.1),e,wait(0.2),keyup(VK_W)", actions[40].Action);
        Assert.Contains("e,wait(0.8),e,wait(0.8),keydown(VK_W),wait(0.1),e,wait(0.2),keyup(VK_W)", actions[45].Action);
    }

    /// <summary>注入观测结果，只替换画面来源；实际表达式解析、动作记录和条件求值保持原生。</summary>
    private static ConditionEvaluator Evaluator(double?[] ratios, out Action<double?[]> update)
    {
        var names = new[] { "钟离", "芙宁娜", "奥黛塔", "八重神子" };
        var scene = (CombatScenes)RuntimeHelpers.GetUninitializedObject(typeof(CombatScenes));
        var avatars = names.Select((name, index) =>
        {
            var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
            avatar.Name = name; avatar.Index = index + 1; return avatar;
        }).ToArray();
        typeof(CombatScenes).GetProperty("Avatars", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(scene, avatars);
        var result = new ConditionEvaluator(scene, () => throw new InvalidOperationException("No live capture in tests"), null, NullLogger.Instance);
        update = values =>
        {
            var health = values.Select((r, i) => new PartyMemberHealth(i + 1, r, r == 0)).ToArray();
            typeof(ConditionEvaluator).GetField("_partyHealthCache", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(result, health);
        };
        update(ratios);
        return result;
    }

    [Fact]
    public void Healing_StaysLatchedAboveRedAndWaitsForEveryKnownMember()
    {
        var strategy = JsonCombatStrategyParser.ParseFile(Fixture("锄地-钟芙奥神.json"), NullLogger.Instance);
        var actions = strategy.Actions.ToDictionary(a => a.Index);
        var evaluator = Evaluator([1, .20, .45, 1], out var update);
        bool Evaluate(int index) => evaluator.Evaluate(actions[index].Condition.Expression, index,
            actions[index].Character, actions[index].Name);
        Assert.True(Evaluate(2));
        evaluator.UpdateLastExecTime(2, actions[2].Name);
        Assert.False(Evaluate(2));
        Assert.False(Evaluate(11)); // No chase while recovering.
        Assert.True(Evaluate(6)); // Furina needs healing first.
        Assert.True(Evaluate(7)); // Ode also remains below the exit threshold.
        update([1, .40, .45, 1]);
        Assert.False(evaluator.Evaluate("any-low-hp", 2));
        Assert.True(Evaluate(6)); // Leaving red does not exit recovery.
        Assert.False(Evaluate(3));
        update([1, .70, null, 1]);
        Assert.False(Evaluate(3));
        update([1, .70, .60, 1]);
        Assert.True(Evaluate(3));
        evaluator.UpdateLastExecTime(3, actions[3].Name);
        Assert.False(Evaluate(9));
        Assert.True(Evaluate(1000));
    }

    [Fact]
    public void LowHp_IsDecidedByTheCurrentReadingWithoutWaiting()
    {
        var evaluator = Evaluator([1, 1, 1, .06], out var update);
        Assert.True(evaluator.Evaluate("any-low-hp", 1));
        Assert.True(evaluator.Evaluate("low-hp(八重神子)", 1));
        Assert.False(evaluator.Evaluate("low-hp(钟离)", 1));
        // 读不出来、已经倒下都不算低血量
        update([1, 1, 1, null]);
        Assert.False(evaluator.Evaluate("any-low-hp", 1));
        update([1, 1, 1, 0]);
        Assert.False(evaluator.Evaluate("any-low-hp", 1));
        update([1, 1, 1, .5]);
        Assert.False(evaluator.Evaluate("low-hp(八重神子)", 1));
        Assert.True(evaluator.Evaluate("low-hp(八重神子,.6)", 1));
    }

    [Fact]
    public void DefeatedMember_IsNamedOnlyAfterTwoReadings()
    {
        var evaluator = Evaluator([1, 1, 1, 0], out _);
        Assert.Null(evaluator.FindDefeatedMember());
        Thread.Sleep(250);
        Assert.Equal("八重神子", evaluator.FindDefeatedMember());
    }

    [Theory]
    [InlineData(.2, false)]
    [InlineData(.59, false)]
    [InlineData(.60, true)]
    [InlineData(0d, false)]
    [InlineData(null, false)]
    public void RecoveryGate_DoesNotConfuseUnknownOrDeadWithHealthy(double? ratio, bool expected)
    {
        var health = new[] { new PartyMemberHealth(1, ratio, ratio == 0), new(2, 1, false), new(3, 1, false), new(4, 1, false) };
        Assert.Equal(expected, ConditionEvaluator.PartyRecovered(health, .6));
    }

    [Fact]
    public void Form_UnknownProducesNoToggle()
    {
        var inputs = 0;
        Assert.Throws<CombatActionFailureException>(() => FurinaFormControl.Ensure(FurinaForm.White,
            () => FurinaForm.Unknown, () => inputs++, _ => { }, CancellationToken.None));
        Assert.Equal(0, inputs);
    }

    [Fact]
    public void Form_OnlyOneToggleAndRequiresPositiveTargetReadback()
    {
        var readings = new Queue<FurinaForm>([FurinaForm.Black, FurinaForm.Black, FurinaForm.Unknown, FurinaForm.White, FurinaForm.White]);
        var inputs = 0;
        FurinaFormControl.Ensure(FurinaForm.White, () => readings.Dequeue(), () => inputs++, _ => { }, CancellationToken.None);
        Assert.Equal(1, inputs);
        Assert.Empty(readings);
        Assert.Throws<CombatActionFailureException>(() => FurinaFormControl.Ensure(FurinaForm.White,
            () => FurinaForm.Black, () => inputs++, _ => { }, CancellationToken.None));
        Assert.Equal(2, inputs); // Failed readback does not repeat a toggle.
    }

    [Theory]
    [InlineData("Black")]
    [InlineData("White")]
    public void Form_AlreadyCorrectHasNoInput(string name)
    {
        var form = Enum.Parse<FurinaForm>(name);
        FurinaFormControl.Ensure(form, () => form, () => throw new Exception("Unexpected toggle"), _ => { }, CancellationToken.None);
    }

    [Fact]
    public void Form_CancellationStopsBeforeToggle()
    {
        using var cts = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => FurinaFormControl.Ensure(FurinaForm.White,
            () => FurinaForm.Black, () => throw new Exception("Unexpected toggle"), _ => cts.Cancel(), cts.Token));
    }

    [Fact]
    public void NativeImageMatcher_RecognizesRealBlackAndRejectsOtherAvatars()
    {
        using var black = Cv2.ImRead(Fixture("furina-black.png"));
        using var white = Cv2.ImRead(Fixture("furina-white.png"));
        using var battle = Cv2.ImRead(Fixture("furina-black-battle.png"));
        Assert.Equal(FurinaForm.Black, FurinaFormControl.Recognize(battle, black, white));
        using var unrelated = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PartyHealth", "healthy.png"));
        Assert.Equal(FurinaForm.Unknown, FurinaFormControl.Recognize(unrelated, black, white));
        using var missing = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        Assert.Equal(FurinaForm.Unknown, FurinaFormControl.Recognize(missing, black, white));
    }

    [Fact]
    public void NativeImageMatcher_WhiteTemplateCompositeAndCooldownMask()
    {
        using var black = Cv2.ImRead(Fixture("furina-black.png"));
        using var white = Cv2.ImRead(Fixture("furina-white.png"));
        // A deliberate composite proves matching/masking, not live-game white-form performance.
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(50));
        using (var roi = new Mat(frame, new Rect(1680, 967, white.Width, white.Height))) white.CopyTo(roi);
        Assert.Equal(FurinaForm.White, FurinaFormControl.Recognize(frame, black, white));
        Cv2.Rectangle(frame, new Rect(1680, 967 + white.Height / 4, white.Width, white.Height / 2), Scalar.All(255), -1);
        Assert.Equal(FurinaForm.White, FurinaFormControl.Recognize(frame, black, white));
    }
}
