using System.IO;
using BetterGenshinImpact.Helpers;

namespace BetterGenshinImpact.UnitTest.HelperTests;

/// <summary>同样的未处理异常一分钟最多记一次，不同的异常互不影响。</summary>
public sealed class RepeatedErrorFilterTests
{
    /// <summary>测试用的当前时间。</summary>
    private DateTime _now = new(2026, 12, 25, 5, 0, 0, DateTimeKind.Utc);

    /// <summary>第一次要记，一分钟内的重复只计数，过了一分钟再记一次并带上略过的次数。</summary>
    [Fact]
    public void SameError_IsLoggedOncePerMinute()
    {
        var filter = new RepeatedErrorFilter(() => _now);
        Assert.True(filter.ShouldLog(FontError(), out var skipped));
        Assert.Equal(0, skipped);

        for (var i = 0; i < 300; i++)
        {
            _now += TimeSpan.FromMilliseconds(100);
            Assert.False(filter.ShouldLog(FontError(), out _));
        }

        _now += TimeSpan.FromSeconds(30);
        Assert.True(filter.ShouldLog(FontError(), out skipped));
        Assert.Equal(300, skipped);
        Assert.False(filter.ShouldLog(FontError(), out skipped));
        Assert.Equal(1, skipped);
    }

    /// <summary>内容不同就是另一种报错，照常记录。</summary>
    [Fact]
    public void DifferentErrors_AreLoggedSeparately()
    {
        var filter = new RepeatedErrorFilter(() => _now);
        Assert.True(filter.ShouldLog(FontError(), out _));
        Assert.True(filter.ShouldLog(new InvalidOperationException("另一个问题"), out _));
        Assert.True(filter.ShouldLog(new FileNotFoundException("找不到字体"), out _));
    }

    /// <summary>内容每次都变的报错再多，也不影响继续记录和识别最近的重复。</summary>
    [Fact]
    public void ManyKinds_KeepRecentOnes()
    {
        var filter = new RepeatedErrorFilter(() => _now);
        for (var i = 0; i < 1000; i++)
        {
            _now += TimeSpan.FromMilliseconds(1);
            Assert.True(filter.ShouldLog(new InvalidOperationException($"第 {i} 个"), out _));
        }

        Assert.False(filter.ShouldLog(new InvalidOperationException("第 999 个"), out _));
    }

    /// <summary>和实际一样，外层是排版异常，里层是找不到字体文件。</summary>
    private static Exception FontError() => new InvalidOperationException("排版失败", new FileNotFoundException("找不到字体"));
}
