using System.IO;
using BetterGenshinImpact.GameTask.AutoPick;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ScanPickTests;

/// <summary>
/// F 交互提示里有没有能捡的东西。样本取自实际拾取截图，只裁出 F 键和列表（1080p 画面从 1080,330 开始的一块）。
/// </summary>
public class PickPromptReaderTests
{
    /// <summary>把样本放回 1080p 画面里原来的位置。</summary>
    private static Mat Screen(string name)
    {
        using var crop = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PickPrompt", name));
        var screen = new Mat(new Size(1920, 1080), MatType.CV_8UC3, Scalar.All(90));
        using var place = new Mat(screen, new Rect(1080, 330, crop.Width, crop.Height));
        crop.CopyTo(place);
        return screen;
    }

    [Theory]
    [InlineData("cook.png", 523, PickPromptKind.Other)]
    [InlineData("observe.png", 523, PickPromptKind.Other)]
    [InlineData("activate-on-snow.png", 523, PickPromptKind.Other)]
    // 两行都是动作：进入、称赞
    [InlineData("enter-and-praise.png", 559, PickPromptKind.Other)]
    [InlineData("items-only.png", 559, PickPromptKind.Item)]
    // 正在按：那一行整行发黄，F 键往右晃
    [InlineData("item-being-pressed.png", 523, PickPromptKind.Item)]
    // F 停在动作上，上面几行是材料
    [InlineData("dismantle-under-four-items.png", 667, PickPromptKind.ItemAbove)]
    public void ClassifiesPromptByIcon(string file, int keyTop, PickPromptKind expected)
    {
        using var screen = Screen(file);
        Assert.Equal(expected, PickPromptReader.Classify(screen, keyTop));
    }

    [Fact]
    public void ItemRowSelectedAboveAnActionIsPickable()
    {
        // F 停在材料上、最下面一行是「激活星辉棱晶」：自动拾取自己会按，不用滚
        using var screen = Screen("item-above-activate.png");
        Assert.Equal(PickPromptKind.Item, PickPromptReader.Classify(screen, 589));
    }

    [Fact]
    public void WorksAtOtherCaptureSizes()
    {
        using var screen = Screen("cook.png");
        using var smaller = new Mat();
        Cv2.Resize(screen, smaller, new Size(1600, 900), 0, 0, InterpolationFlags.Area);
        Assert.Equal(PickPromptKind.Other, PickPromptReader.Classify(smaller, 436));
    }

    [Fact]
    public void ListAtTheScreenEdgeDoesNotThrow()
    {
        using var screen = new Mat(new Size(1920, 1080), MatType.CV_8UC3, Scalar.All(0));
        Assert.Equal(PickPromptKind.Item, PickPromptReader.Classify(screen, 0));
        Assert.Equal(PickPromptKind.Item, PickPromptReader.Classify(screen, 1079));
    }
}
