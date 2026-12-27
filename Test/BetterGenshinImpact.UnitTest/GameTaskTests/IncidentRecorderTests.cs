using System.Globalization;
using BetterGenshinImpact.GameTask.Common;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

/// <summary>出事存图：平时不写盘，出事时前后几秒都留下</summary>
public sealed class IncidentRecorderTests : IDisposable
{
    /// <summary>临时目录，测完删掉</summary>
    private readonly string _root = Path.Combine(Path.GetTempPath(), "incidents-" + Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    /// <summary>没出事什么都不写；出事后写下前 12 秒和后 3 秒，再往后的不写</summary>
    [Fact]
    public async Task Save_KeepsSecondsBeforeAndAfter()
    {
        var recorder = new IncidentRecorder(_root);
        await FeedAsync(recorder, 0, 20);
        Assert.False(Directory.Exists(_root));

        recorder.Save("卡住", "路线:1", new { point = 3 }, 20);
        await FeedAsync(recorder, 20.5, 26);

        var incident = await WaitForFilesAsync(25 + 6);
        Assert.EndsWith("-卡住-路线_1", incident);
        var times = Times(incident);
        Assert.Equal((-12.0, 3.0), (times.Min(), times.Max()));
        Assert.Single(File.ReadAllLines(Path.Combine(incident, "info.jsonl")));
    }

    /// <summary>还没留完又出一件事：记在同一处，多留几秒</summary>
    [Fact]
    public async Task Save_AgainWhileOpen_StaysInOnePlace()
    {
        var recorder = new IncidentRecorder(_root);
        await FeedAsync(recorder, 0, 2);
        recorder.Save("掉血", "路线", null, 2);
        await FeedAsync(recorder, 2.5, 4);
        recorder.Save("掉下去", "路线", null, 4);
        await FeedAsync(recorder, 4.5, 10);

        var incident = await WaitForFilesAsync(5 + 10);
        Assert.Equal(5, Times(incident).Max());
        Assert.Equal(2, File.ReadAllLines(Path.Combine(incident, "info.jsonl")).Length);
    }

    /// <summary>一段持续的事（原路退回）：放开以前一直留，放开以后再留 3 秒，都在一个目录里</summary>
    [Fact]
    public async Task Hold_KeepsUntilReleased()
    {
        var recorder = new IncidentRecorder(_root);
        await FeedAsync(recorder, 0, 20);
        var hold = recorder.Hold("原路退回", "路线", null, 20);
        Assert.NotNull(hold);
        await FeedAsync(recorder, 20.5, 30);
        recorder.Save("卡住", "路线", null, 25);
        hold.Release(30);
        await FeedAsync(recorder, 30.5, 36);

        var incident = await WaitForFilesAsync(25 + 20 + 6);
        Assert.Equal((-12.0, 13.0), (Times(incident).Min(), Times(incident).Max()));
        Assert.Equal(2, File.ReadAllLines(Path.Combine(incident, "info.jsonl")).Length);
    }

    /// <summary>每 0.5 秒送一张画面，等它压缩完再送下一张</summary>
    private static async Task FeedAsync(IncidentRecorder recorder, double from, double to)
    {
        using var frame = new Mat(90, 160, MatType.CV_8UC3, Scalar.All(120));
        for (var t = from; t <= to; t += 0.5)
        {
            recorder.Add(frame, t);
            await recorder.IdleAsync();
        }
    }

    /// <summary>出事前的画面在后台写，等到数量够；只该有一个目录</summary>
    private async Task<string> WaitForFilesAsync(int count)
    {
        var incident = Assert.Single(Directory.GetDirectories(Assert.Single(Directory.GetDirectories(_root))));
        for (var i = 0; i < 50 && Times(incident).Count < count; i++)
        {
            await Task.Delay(100);
        }

        Assert.Equal(count, Times(incident).Count);
        return incident;
    }

    /// <summary>目录里的画面各是离出事多少秒</summary>
    private static List<double> Times(string incident) => Directory.GetFiles(incident, "*.jpg")
        .Select(f => double.Parse(Path.GetFileNameWithoutExtension(f).TrimEnd('s'), CultureInfo.InvariantCulture)).ToList();
}
