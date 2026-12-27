using BetterGenshinImpact.GameTask.AutoPathing;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>什么时候开风之翼（FallWatch）的规则测试：只有一直往下掉才开，路线本来要掉的不管</summary>
public class FallWatchTests
{
    /// <summary>每 0.25 秒看一眼，返回按下的时刻</summary>
    private static List<double> Run(FallWatch watch, double from, double to, FootingState footing)
    {
        var presses = new List<double>();
        for (var i = 0; from + i * 0.25 < to - 1e-9; i++)
        {
            if (watch.Observe(footing, from + i * 0.25))
            {
                presses.Add(from + i * 0.25);
            }
        }

        return presses;
    }

    /// <summary>从地上掉下去：1.2 秒后开；打开以后不再按</summary>
    [Fact]
    public void LongFall_OpensGliderOnce()
    {
        var watch = new FallWatch();
        Assert.Empty(Run(watch, 10, 11, FootingState.OnGround));
        Assert.Equal([12.25], Run(watch, 11, 12.5, FootingState.Unsupported));
        Assert.Empty(Run(watch, 12.5, 18, FootingState.GliderOrClimb));
        Assert.True(watch.IsGliding);

        // 落地时有一小会儿还换不了人，不能当成又在掉
        Assert.Empty(Run(watch, 18, 18.8, FootingState.Unsupported));
        Assert.Empty(Run(watch, 18.8, 20, FootingState.OnGround));
        Assert.False(watch.IsGliding);
    }

    /// <summary>冲刺、跳一下、换人：都不到 1.2 秒，不按</summary>
    [Theory]
    [InlineData(0.3)]
    [InlineData(1.0)]
    [InlineData(1.1)]
    public void ShortUnsupportedTime_IsIgnored(double seconds)
    {
        var watch = new FallWatch();
        Run(watch, 10, 11, FootingState.OnGround);
        Assert.Empty(Run(watch, 11, 11 + seconds, FootingState.Unsupported));
        Assert.Empty(Run(watch, 11 + seconds, 14, FootingState.OnGround));
    }

    /// <summary>中间停下来放了技能、换了人，前后两段不能连起来算</summary>
    [Fact]
    public void PauseBetweenLooks_RestartsTheClock()
    {
        var watch = new FallWatch();
        Assert.False(watch.Observe(FootingState.Unsupported, 10));
        Assert.False(watch.Observe(FootingState.Unsupported, 12));
        Assert.False(watch.Observe(FootingState.Unsupported, 12.4));
    }

    /// <summary>
    /// 2026-12-26 神樱大祓精确接近时两次踩空的时刻：转镜头时不看，两眼隔太久，落地前没开；转镜头时每 0.1 秒也看，落地前一秒多就开
    /// </summary>
    /// <param name="left">离开地面的时刻（秒）</param>
    /// <param name="landed">落地的时刻（秒）</param>
    /// <param name="looks">当时在空中看的那几眼（秒）</param>
    [Theory]
    [InlineData(61.6, 64.5, new[] { 62.19, 63.66, 64.23 })]
    [InlineData(153.1, 156.2, new[] { 153.66, 154.65, 155.27, 155.54, 155.84, 156.10 })]
    public void FallWhileTurningCamera_OpensGliderBeforeLanding(double left, double landed, double[] looks)
    {
        var before = new FallWatch();
        before.Observe(FootingState.OnGround, left - 0.3);
        Assert.DoesNotContain(looks, look => before.Observe(FootingState.Unsupported, look));

        var now = new FallWatch();
        now.Observe(FootingState.OnGround, left - 0.05);
        var opened = Enumerable.Range(0, (int)((landed - left) * 10)).Select(i => left + i * 0.1)
            .First(look => now.Observe(FootingState.Unsupported, look));
        Assert.True(landed - opened > 1, $"落地前 {landed - opened:F1} 秒才开");
    }

    /// <summary>按了没打开会再按；在水里按了没用，最多按 3 次，上岸后重新计</summary>
    [Fact]
    public void Swimming_StopsAfterThreePresses()
    {
        var watch = new FallWatch();
        Assert.Equal(3, Run(watch, 10, 20, FootingState.Unsupported).Count);
        Run(watch, 20, 21, FootingState.OnGround);
        Assert.Single(Run(watch, 21, 22.5, FootingState.Unsupported));
    }

    /// <summary>飞过了头，轮到走路的点时还在空中往下掉：不用等落地，1.2 秒后就开</summary>
    [Fact]
    public void FallingAfterFlyPoint_OpensGlider()
    {
        var watch = new FallWatch();
        for (var i = 0; i < 20; i++)
        {
            watch.Skip();
        }

        Assert.Equal([16.25], Run(watch, 15, 16.5, FootingState.Unsupported));
    }

    /// <summary>飞着轮到走路的点，风之翼还开着：不按，也不当成是自己开的</summary>
    [Fact]
    public void StillGlidingAfterFlyPoint_DoesNothing()
    {
        var watch = new FallWatch();
        watch.Skip();
        Assert.Empty(Run(watch, 10, 15, FootingState.GliderOrClimb));
        Assert.False(watch.IsGliding);
    }

    /// <summary>路线要下落攻击，或自己刚放了技能：站到地上以前都不管，之后恢复</summary>
    [Fact]
    public void IgnoredUntilOnGround()
    {
        var watch = new FallWatch();
        watch.IgnoreUntilOnGround(10);
        Assert.Empty(Run(watch, 10, 15, FootingState.Unsupported));
        Run(watch, 15, 16, FootingState.OnGround);
        Assert.NotEmpty(Run(watch, 16, 18, FootingState.Unsupported));
    }

    /// <summary>刚按下技能时队伍栏还亮着，过一会儿才变暗：不能一看到亮就恢复</summary>
    [Fact]
    public void IgnoredForAtLeastTwoSeconds()
    {
        var watch = new FallWatch();
        watch.IgnoreUntilOnGround(10);
        Assert.Empty(Run(watch, 10, 10.5, FootingState.OnGround));
        Assert.Empty(Run(watch, 10.5, 12.5, FootingState.Unsupported));
    }

    /// <summary>看不出来（过场、浅色背景）：不按</summary>
    [Fact]
    public void Unknown_NeverPresses()
    {
        Assert.Empty(Run(new FallWatch(), 10, 20, FootingState.Unknown));
    }
}
