using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace BetterGI.DataCollector;

/// <summary>
/// 一次连续录制：一个会话目录，键鼠事件写 inputs.jsonl，截图写 frames/ 并在 frames.jsonl 记一行。
/// 所有时间都是 Stopwatch 计时、相对会话开始的毫秒数，键鼠和截图共用同一个时钟。
/// 写盘在单独线程完成，钩子回调只负责入队，避免阻塞输入。
/// </summary>
public sealed class RecordingSession
{
    private readonly BlockingCollection<(bool IsFrame, string Line)> _queue = new(new ConcurrentQueue<(bool, string)>());
    private readonly Thread _writerThread;
    private readonly StreamWriter _inputsWriter;
    private readonly StreamWriter _framesWriter;
    private readonly CollectorConfig _config;
    private readonly FrameRecorder _frameRecorder;

    private long _inputEvents;
    private long _frames;
    private long _discards;
    private int _stopped;

    /// <summary>最近一次真人（非注入）键鼠输入的时刻，空闲暂停用；会话开始时视为刚有过输入</summary>
    private long _lastHumanInputTicks;

    public string Directory { get; }

    public GameWindowInfo Game { get; }

    public DateTime StartedAtUtc { get; }

    public long StartTicks { get; }

    /// <summary>写盘失败时的错误，主循环看到后停止录制</summary>
    public string? Fault { get; private set; }

    public long InputEvents => Interlocked.Read(ref _inputEvents);

    public long Frames => Interlocked.Read(ref _frames);

    public long Discards => Interlocked.Read(ref _discards);

    public FrameRecorder FrameRecorder => _frameRecorder;

    /// <summary>最近一次真人键鼠输入的时刻（Stopwatch 计数）</summary>
    public long LastHumanInputTicks => Interlocked.Read(ref _lastHumanInputTicks);

    private RecordingSession(CollectorConfig config, GameWindowInfo game, string directory)
    {
        _config = config;
        Game = game;
        Directory = directory;
        StartedAtUtc = DateTime.UtcNow;
        StartTicks = Stopwatch.GetTimestamp();
        _lastHumanInputTicks = StartTicks;

        var utf8 = new UTF8Encoding(false);
        _inputsWriter = new StreamWriter(Path.Combine(directory, "inputs.jsonl"), false, utf8, 1 << 16);
        _framesWriter = new StreamWriter(Path.Combine(directory, "frames.jsonl"), false, utf8, 1 << 14);

        _writerThread = new Thread(WriteLoop) { IsBackground = true, Name = "DataCollector Writer" };
        _frameRecorder = new FrameRecorder(config, this);
    }

    public static RecordingSession Start(CollectorConfig config, GameWindowInfo game)
    {
        var directory = Path.Combine(config.OutputRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        // images 模式图片在 frames/ 下，video 模式视频在 video/ 下（由视频写入器创建）
        System.IO.Directory.CreateDirectory(config.IsVideo ? directory : Path.Combine(directory, "frames"));

        var session = new RecordingSession(config, game, directory);
        session.WriteMeta(null);
        session._writerThread.Start();
        session._frameRecorder.Start();
        return session;
    }

    public double ElapsedMs(long ticks) => (ticks - StartTicks) * 1000.0 / Stopwatch.Frequency;

    public void PostInput(string line)
    {
        if (TryPost(false, line))
        {
            Interlocked.Increment(ref _inputEvents);
        }
    }

    public void PostFrame(string line)
    {
        if (TryPost(true, line))
        {
            Interlocked.Increment(ref _frames);
        }
    }

    /// <summary>
    /// 记下一次真人（非注入）键鼠输入，空闲暂停据此恢复录制
    /// </summary>
    /// <param name="ticks">输入发生的时刻（Stopwatch 计数）</param>
    public void NoteHumanInput(long ticks) => Interlocked.Exchange(ref _lastHumanInputTicks, ticks);

    /// <summary>
    /// 标记丢弃最近 DiscardSeconds 秒；只写标记不删文件，转换时跳过这段
    /// </summary>
    public void MarkDiscard(long ticks)
    {
        var to = ElapsedMs(ticks);
        var from = Math.Max(0, to - _config.DiscardSeconds * 1000.0);
        PostInput($"{{\"t\":{F(to)},\"e\":\"discard\",\"from\":{F(from)},\"to\":{F(to)}}}");
        Interlocked.Increment(ref _discards);
    }

    /// <summary>
    /// 停止截图、写完队列并更新 meta.json。调用前需要先让输入线程解除绑定，保证最后一批鼠标位移已入队
    /// </summary>
    public void Stop(string reason)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        _frameRecorder.Stop();
        PostInput($"{{\"t\":{F(ElapsedMs(Stopwatch.GetTimestamp()))},\"e\":\"stop\"}}");
        _queue.CompleteAdding();
        _writerThread.Join();
        _inputsWriter.Dispose();
        _framesWriter.Dispose();
        _queue.Dispose();
        WriteMeta(reason);
    }

    private bool TryPost(bool isFrame, string line)
    {
        try
        {
            return _queue.TryAdd((isFrame, line));
        }
        catch (InvalidOperationException)
        {
            // 已停止（CompleteAdding 之后，或队列已释放的 ObjectDisposedException）
            return false;
        }
    }

    private void WriteLoop()
    {
        var flushWatch = Stopwatch.StartNew();
        try
        {
            while (!_queue.IsCompleted)
            {
                if (_queue.TryTake(out var item, 500))
                {
                    Write(item);
                    while (_queue.TryTake(out item))
                    {
                        Write(item);
                    }
                }

                if (flushWatch.ElapsedMilliseconds >= 500)
                {
                    _inputsWriter.Flush();
                    _framesWriter.Flush();
                    flushWatch.Restart();
                }
            }

            _inputsWriter.Flush();
            _framesWriter.Flush();
        }
        catch (IOException ex)
        {
            Fault = $"写入数据失败：{ex.Message}";
        }
    }

    private void Write((bool IsFrame, string Line) item)
    {
        if (item.IsFrame)
        {
            _framesWriter.WriteLine(item.Line);
        }
        else
        {
            _inputsWriter.WriteLine(item.Line);
        }
    }

    private void WriteMeta(string? stopReason)
    {
        var (width, height) = Game.ClientSize;
        var meta = new
        {
            format = "bettergi-datacollector/1",
            collectorVersion = typeof(RecordingSession).Assembly.GetName().Version?.ToString(),
            configFile = Path.GetFileName(_config.ConfigFile),
            startedAtUtc = StartedAtUtc,
            timeUnit = "毫秒，Stopwatch 计时，相对会话开始；键鼠与截图共用",
            stopwatchFrequency = Stopwatch.Frequency,
            game = new
            {
                processName = Game.ProcessName,
                processId = Game.ProcessId,
                clientWidth = width,
                clientHeight = height,
                dpiScale = Game.DpiScale,
            },
            capture = new
            {
                mode = _config.CaptureMode.ToString(),
                recordMode = _config.IsVideo ? "video" : "images",
                framesPerSecond = _config.FramesPerSecond,
                minFramesPerSecond = _config.MinFramesPerSecond,
                idlePauseSeconds = _config.IdlePauseSeconds,
                outputWidth = _config.OutputWidth,
                outputHeight = _config.OutputHeight,
                imageFormat = _config.IsVideo ? null : _config.IsPng ? "png" : "jpg",
                jpegQuality = _config.IsVideo || _config.IsPng ? (int?)null : _config.JpegQuality,
                segmentMinutes = _config.SegmentMinutes,
                video = _config.IsVideo
                    ? new
                    {
                        container = "mkv",
                        inputPixelFormat = "bgra",
                        encoderArgs = _config.BuildVideoEncoderArgs(_config.FramesPerSecond),
                        bitrateKbps = _config.VideoBitrateKbps,
                        maxBitrateKbps = _config.VideoMaxBitrateKbps,
                        queueFrames = _config.VideoQueueFrames,
                        ffmpeg = _config.FfmpegFullPath,
                    }
                    : null,
            },
            // 影响"鼠标计数对应多少角度"的系统设置；游戏内镜头灵敏度读不到，仍写在 notes 里
            system = SystemMouseSettings.Read(),
            input = new
            {
                mouseSource = "RawInput（相对位移，按 mouseBucketMs 累加）",
                mouseBucketMs = _config.MouseBucketMs,
                keySource = "WH_KEYBOARD_LL / WH_MOUSE_LL（仅游戏窗口在前台时记录）",
                toggleHotkey = _config.ToggleHotkey,
                discardHotkey = _config.DiscardHotkey,
                discardSeconds = _config.DiscardSeconds,
            },
            notes = _config.Notes,
            os = Environment.OSVersion.VersionString,
            summary = stopReason == null
                ? null
                : new
                {
                    endedAtUtc = DateTime.UtcNow,
                    durationMs = ElapsedMs(Stopwatch.GetTimestamp()),
                    stopReason,
                    frames = Frames,
                    inputEvents = InputEvents,
                    discards = Discards,
                    skippedFrameSlots = _frameRecorder.SkippedSlots,
                    droppedFrames = _frameRecorder.DroppedFrames,
                    finalFramesPerSecond = _frameRecorder.CurrentFramesPerSecond,
                    fpsDowngrades = _frameRecorder.FpsDowngrades,
                    fpsRecoveries = _frameRecorder.FpsRecoveries,
                    idleMs = _frameRecorder.IdleMs,
                    encoderCpuMs = _frameRecorder.EncoderCpuMs,
                    emptyCaptures = _frameRecorder.EmptyCaptures,
                    captureErrors = _frameRecorder.CaptureErrors,
                    fault = Fault ?? _frameRecorder.Fault,
                },
        };
        File.WriteAllText(Path.Combine(Directory, "meta.json"), JsonConvert.SerializeObject(meta, Formatting.Indented), new UTF8Encoding(false));
    }

    /// <summary>
    /// 毫秒数统一保留两位小数，固定用 InvariantCulture
    /// </summary>
    public static string F(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
