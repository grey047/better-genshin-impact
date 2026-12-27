using BetterGenshinImpact.GameTask.Common;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

/// <summary>录像模式：任务从开始到结束一直存画面和事件，没有上限；没在录时什么都不写</summary>
public sealed class RunRecorderTests : IDisposable
{
    /// <summary>临时目录，测完删掉</summary>
    private readonly string _root = Path.Combine(Path.GetTempPath(), "recordings-" + Guid.NewGuid().ToString("N"));

    /// <summary>现在按着的键</summary>
    private string[] _keys = [];

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    /// <summary>每个任务一个目录，按先后编号；画面隔 0.3 秒一张，事件按时间排，都从任务开始算秒数</summary>
    [Fact]
    public async Task Start_RecordsEachNodeInItsOwnPlace()
    {
        var recorder = new RunRecorder(_root, () => _keys);
        await FeedAsync(recorder, 0, 5);
        Assert.False(Directory.Exists(_root));

        // 1. 第一个任务：5 秒里每 0.1 秒送一张，按着 w
        _keys = ["w"];
        using (recorder.Start("20261223-050000-日常", "路线:1", "pathing", 100))
        {
            Assert.True(recorder.IsRecording);
            await FeedAsync(recorder, 100, 105);
            recorder.Note("pos", new { p = new[] { 1.5, 2.5 } }, 103.25);
        }

        // 2. 两个任务中间不存；第二个任务另起一个目录
        Assert.False(recorder.IsRecording);
        await FeedAsync(recorder, 105.1, 107);
        recorder.Note("pos", new { p = new[] { 9, 9 } }, 106);
        using (recorder.Start("20261223-050000-日常", "路线2", "pathing", 200))
        {
            await FeedAsync(recorder, 200, 200.5);
        }

        // 3. 核对两个目录里的画面和事件
        var run = Path.Combine(_root, "20261223-050000-日常");
        Assert.Equal(["001-路线_1", "002-路线2"], Directory.GetDirectories(run).Select(Path.GetFileName).Order());
        var first = Path.Combine(run, "001-路线_1");
        var events = File.ReadAllLines(Path.Combine(first, "events.jsonl")).Select(JObject.Parse).ToArray();
        Assert.Equal(("node", "end"), (events[0].Value<string>("k"), events[^1].Value<string>("k")));
        Assert.Equal("路线:1", events[0].Value<string>("name"));

        var frames = events.Where(e => e.Value<string>("k") == "frame").ToArray();
        Assert.InRange(frames.Length, 12, 17);
        Assert.Equal(frames.Length, Directory.GetFiles(Path.Combine(first, "frames")).Length);
        Assert.Equal("00001.jpg", frames[0].Value<string>("file"));
        Assert.Equal(["w"], frames[0]["keys"]!.Values<string>());
        Assert.All(frames, frame => Assert.InRange(frame.Value<double>("t"), 0, 5.001));
        Assert.Equal(3.25, Assert.Single(events, e => e.Value<string>("k") == "pos").Value<double>("t"));
    }

    /// <summary>画面大于 1080p 时缩小，小的原样存</summary>
    [Theory]
    [InlineData(3840, 2160, 1920, 1080)]
    [InlineData(1280, 720, 1280, 720)]
    public async Task Add_ScalesDownOnly(int width, int height, int savedWidth, int savedHeight)
    {
        var recorder = new RunRecorder(_root, () => _keys);
        using var frame = new Mat(height, width, MatType.CV_8UC3, Scalar.Gray);
        using (recorder.Start("跑一次", "任务", "javascript", 0))
        {
            recorder.Add(frame, 0);
            await recorder.IdleAsync();
        }

        using var saved = Cv2.ImDecode(File.ReadAllBytes(Directory.GetFiles(_root, "00001.jpg", SearchOption.AllDirectories).Single()), ImreadModes.Color);
        Assert.Equal((savedWidth, savedHeight), (saved.Width, saved.Height));
    }

    /// <summary>目录建不了：不录，也不抛异常，任务照跑</summary>
    [Fact]
    public void Start_WhenFolderCannotBeMade_DoesNotRecord()
    {
        File.WriteAllText(_root, "占住这个名字");
        try
        {
            var recorder = new RunRecorder(_root, () => _keys);
            Assert.Null(recorder.Start("跑一次", "任务", "pathing", 0));
            Assert.False(recorder.IsRecording);
        }
        finally
        {
            File.Delete(_root);
        }
    }

    /// <summary>出事存图报的事，一天的名额用完了也照样通知</summary>
    [Fact]
    public void IncidentRecorder_TellsAboutEveryIncident()
    {
        var incidents = new IncidentRecorder(_root);
        var heard = new List<string>();
        incidents.Happened += (reason, place, _) => heard.Add(reason + "/" + place);
        for (var i = 0; i < 160; i++)
        {
            incidents.Save("卡住", "路线", null, i * 10);
        }

        Assert.Equal(160, heard.Count);
        Assert.Equal("卡住/路线", heard[0]);
    }

    /// <summary>每 0.1 秒送一张画面，每张都等它处理完</summary>
    private static async Task FeedAsync(RunRecorder recorder, double from, double to)
    {
        using var frame = new Mat(72, 128, MatType.CV_8UC3, Scalar.Gray);
        for (var at = from; at <= to; at += 0.1)
        {
            recorder.Add(frame, at);
            await recorder.IdleAsync();
        }
    }
}
