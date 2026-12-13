using BetterGenshinImpact.GameTask.AutoFight.Model;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// "挣脱"提示的识别测试（CombatBreakFree）：样张是实战截图里提示所在的小块，横着拼成一张，每块 80×112
/// </summary>
public class CombatBreakFreeTests
{
    /// <summary>取第几块样张，贴到一张黑的 1080p 画面上提示该在的位置</summary>
    private static Mat Screen(int index)
    {
        using var strip = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "CombatBreakFree", "prompts.png"));
        Assert.False(strip.Empty());
        var rect = CombatBreakFree.PromptRect;
        var screen = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var source = new Mat(strip, new Rect(index * rect.Width, 0, rect.Width, rect.Height));
        using var target = new Mat(screen, rect);
        source.CopyTo(target);
        return screen;
    }

    /// <summary>0～2 是提示（暗处、亮处、发光时），3、4 是按键那一下图标闪白，5～7 是画面里别的红色东西</summary>
    [Theory]
    [InlineData(0, false, true)]
    [InlineData(1, false, true)]
    [InlineData(2, false, true)]
    [InlineData(3, false, false)]
    [InlineData(3, true, true)]
    [InlineData(4, true, true)]
    [InlineData(5, false, false)]
    [InlineData(6, false, false)]
    [InlineData(7, false, false)]
    [InlineData(5, true, false)]
    [InlineData(6, true, false)]
    [InlineData(7, true, false)]
    public void IsPromptVisible_OnRealCrops(int index, bool trapped, bool expected)
    {
        using var screen = Screen(index);
        Assert.Equal(expected, CombatBreakFree.IsPromptVisible(screen, trapped));
    }
}
