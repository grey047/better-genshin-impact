using System.IO;
using BetterGenshinImpact.GameTask.AutoPathing;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>
/// 传送落地后等体力回满。样本取自 2026-12-23 的日常录像，只裁出体力弧那一块（1080p 画面从 1000,430 开始）
/// </summary>
public class StaminaTests
{
    /// <summary>把样本放回画面里原来的位置</summary>
    /// <param name="name">样本文件名</param>
    private static Mat Screen(string name)
    {
        using var crop = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Stamina", $"{name}.png"));
        var screen = new Mat(new Size(1920, 1080), MatType.CV_8UC3, Scalar.All(90));
        using var place = new Mat(screen, new Rect(1000, 430, crop.Width, crop.Height));
        crop.CopyTo(place);
        return screen;
    }

    /// <summary>黄色的弧还在就是没满，换个分辨率也一样</summary>
    [Theory]
    [InlineData("quarter", true)]
    [InlineData("nearly-full", true)]
    [InlineData("full", false)]
    [InlineData("full-yellow-ground", false)]
    public void ReadsArc(string name, bool recovering)
    {
        using var screen = Screen(name);
        var arc = StaminaReader.ReadArc(screen);
        Assert.Equal(recovering, arc > 0);

        using var larger = new Mat();
        Cv2.Resize(screen, larger, new Size(2560, 1440));
        Assert.InRange(StaminaReader.ReadArc(larger), arc * 0.8, arc * 1.2);
    }

    /// <summary>平时落地体力是满的，看一眼就走</summary>
    [Fact]
    public void FullStamina_GoesAtOnce() => Assert.False(new StaminaWait(false).Next(0, 0));

    /// <summary>没满就等，弧消失满一秒才走</summary>
    [Fact]
    public void Recovering_WaitsUntilArcIsGone()
    {
        var wait = new StaminaWait(false);

        Assert.True(wait.Next(100, 0));
        Assert.True(wait.Next(350, 7));
        Assert.True(wait.Next(0, 7.5));
        Assert.False(wait.Next(0, 8));
        Assert.False(wait.IsFalseAlarm);
    }

    /// <summary>重走时体力可能刚用光，弧还是红的：第一眼没看到黄色也再看一阵</summary>
    [Fact]
    public void Retrying_LooksAgainBeforeGoing()
    {
        var wait = new StaminaWait(true);

        Assert.True(wait.Next(0, 0));
        Assert.True(wait.Next(30, 0.8));
        Assert.True(wait.Next(0, 1.5));
        Assert.False(wait.Next(0, 1.8));
    }

    /// <summary>2026-12-24 录像里真的弧（每 0.3 秒一眼，中间停过 0.7 秒）：一直等到弧消失</summary>
    [Fact]
    public void RealArc_IsWaitedOut()
    {
        double[] arcs = [217, 230, 244, 259, 272, 284, 298, 311, 311, 312, 343, 351];
        var wait = new StaminaWait(false);
        for (var i = 0; i < arcs.Length; i++)
        {
            Assert.True(wait.Next(arcs[i], i * 0.33));
        }

        Assert.False(wait.Next(0, 5));
        Assert.False(wait.IsFalseAlarm);
    }

    /// <summary>旁边一桶黄漆，忽大忽小就是不长：两秒半就走</summary>
    [Fact]
    public void StillYellow_IsNotStamina()
    {
        var wait = new StaminaWait(false);
        Assert.True(wait.Next(24, 0));
        Assert.True(wait.Next(45, 0.8));
        Assert.True(wait.Next(0, 1.2));
        Assert.True(wait.Next(21, 2));
        Assert.False(wait.Next(30, 2.5));
        Assert.True(wait.IsFalseAlarm);
    }

    /// <summary>不管看到什么，到时间照走</summary>
    [Fact]
    public void NeverWaitsForever() => Assert.False(new StaminaWait(true).Next(300, StaminaWait.MaxSeconds));
}
