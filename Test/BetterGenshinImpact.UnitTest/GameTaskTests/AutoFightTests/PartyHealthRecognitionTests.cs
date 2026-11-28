using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>使用真实生存/倒下画面与缺失HUD验证队伍观测，测试不启动游戏或应用服务。</summary>
public class PartyHealthRecognitionTests
{
    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PartyHealth", name));

    [Fact]
    public void RealBattle_ActiveAndOffFieldFullHealthRemainAlive()
    {
        using var frame = Load("healthy.png");
        Assert.False(frame.Empty());
        var result = PartyHealthRecognition.Read(frame, 1);
        Assert.All(result, member => Assert.False(member.Defeated));
        Assert.All(result, member => Assert.True(member.Ratio > .9, $"slot={member.Index} ratio={member.Ratio}"));
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(3840, 2160)]
    public void RealDefeat_SeparatesDeadSlotFromActiveAndPartialHealth(int width, int height)
    {
        using var original = Load("defeated.png");
        using var frame = new Mat();
        Cv2.Resize(original, frame, new Size(width, height));
        var result = PartyHealthRecognition.Read(frame, 2);
        Assert.True(result[0].Defeated);
        Assert.Equal(0d, result[0].Ratio);
        Assert.InRange(result[1].Ratio!.Value, .60, .75);
        Assert.InRange(result[2].Ratio!.Value, .40, .60);
        Assert.InRange(result[3].Ratio!.Value, .40, .60);
        Assert.All(result.Skip(1), member => Assert.False(member.Defeated));
    }

    [Fact]
    public void BlankFrame_DoesNotInventDeathOrFullHealth()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var result = PartyHealthRecognition.Read(frame, 0);
        Assert.All(result, m => { Assert.Null(m.Ratio); Assert.False(m.Defeated); Assert.False(m.IsLow()); });
    }

    [Fact]
    public void ShortRedHealthBar_IsLowAndDoesNotBecomeDead()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(100, 100, 100));
        Cv2.Rectangle(frame, new Rect(1690, 378, 14, 7), new Scalar(90, 90, 255), -1);
        var member = PartyHealthRecognition.Read(frame, 0)[1];
        Assert.True(member.IsLow());
        Assert.InRange(member.Ratio!.Value, .18, .22);
        Assert.False(member.Defeated);
    }

    [Fact]
    public void Defeat_RequiresTwoSeparatedObservationsAndResetsOnUnknown()
    {
        var monitor = new PartyDefeatConfirmation();
        var now = DateTimeOffset.UtcNow;
        PartyMemberHealth[] dead = [new(1, 0, true)];
        Assert.Null(monitor.Observe(dead, now));
        Assert.Null(monitor.Observe(dead, now.AddMilliseconds(100)));
        Assert.Equal(1, monitor.Observe(dead, now.AddMilliseconds(250)));
        Assert.Null(monitor.Observe([new(1, null, false)], now.AddMilliseconds(300)));
        Assert.Null(monitor.Observe(dead, now.AddMilliseconds(600)));
    }

    [Fact]
    public void PartyHealthCondition_IsRecognizedAsBuiltIn()
    {
        Assert.Contains("any-low-hp", ConditionEvaluator.FunctionNames);
        Assert.False(ConditionEvaluator.IsValidActionName("any-low-hp", []));
        Assert.True(ConditionEvaluator.IsValidActionName("救急补盾", ["救急补盾", "七七救急"]));
    }
}
