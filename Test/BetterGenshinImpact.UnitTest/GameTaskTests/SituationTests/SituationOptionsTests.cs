using BetterGenshinImpact.GameTask.Common.Situation;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SituationTests;

/// <summary>4b 一直看的参数：不填不看，只收本机地址</summary>
public class SituationOptionsTests
{
    [Fact]
    public void Empty_IsOff()
    {
        Assert.Null(SituationOptions.Parse(""));
        Assert.Null(SituationOptions.Parse(null));
    }

    [Fact]
    public void Defaults_To20Seconds()
    {
        var options = SituationOptions.Parse("server=http://127.0.0.1:8024")!;
        Assert.Equal(8024, options.Server.Port);
        Assert.Equal(20, options.Seconds);
        Assert.Equal(15, SituationOptions.Parse("server=http://127.0.0.1:8024;seconds=15")!.Seconds);
    }

    [Theory]
    [InlineData("server=http://192.168.1.5:8024")]
    [InlineData("seconds=20")]
    [InlineData("server=http://127.0.0.1:8024;mode=eyes")]
    public void Bad_Throws(string text)
    {
        Assert.Throws<FormatException>(() => SituationOptions.Parse(text));
    }
}
