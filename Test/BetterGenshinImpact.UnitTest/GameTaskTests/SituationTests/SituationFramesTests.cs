using BetterGenshinImpact.GameTask.Common.Situation;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SituationTests;

/// <summary>提问时挑约 2 秒前、1 秒前、现在三张</summary>
public class SituationFramesTests
{
    /// <summary>每 0.5 秒放一张，图的内容就是它的时刻（十分之一秒）</summary>
    private static SituationFrames Every(double step, double from, double to)
    {
        var frames = new SituationFrames();
        for (var t = from; t <= to + 1e-9; t += step)
        {
            frames.Add(t, [(byte)(t * 10)]);
        }

        return frames;
    }

    [Fact]
    public void Picks_TwoOneNow_OldFirst()
    {
        var picked = Every(0.5, 0, 5).Pick(5)!;
        Assert.Equal([30, 40, 50], picked.Select(p => (int)p[0]));
    }

    [Fact]
    public void TooShort_IsNull()
    {
        Assert.Null(Every(0.5, 4, 5).Pick(5));
    }

    /// <summary>中间一段不在主界面（按 L 看队伍）：平常不问，放宽到 1 秒能问</summary>
    [Fact]
    public void Gap_NeedsWiderTolerance()
    {
        var frames = new SituationFrames();
        foreach (var t in new[] { 2.0, 2.5, 3.0, 3.5, 5.0 })
        {
            frames.Add(t, [(byte)(t * 10)]);
        }

        Assert.Null(frames.Pick(5));
        Assert.Equal([30, 35, 50], frames.Pick(5, 1.0)!.Select(p => (int)p[0]));
    }

    [Fact]
    public void OldFrames_AreDropped()
    {
        var frames = Every(0.5, 0, 10);
        Assert.Null(frames.Pick(5));
    }
}
