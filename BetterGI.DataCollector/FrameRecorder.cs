using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Fischless.GameCapture;
using OpenCvSharp;

namespace BetterGI.DataCollector;

/// <summary>
/// 按固定节拍截图：只在游戏窗口处于前台且未最小化时保存，缩放到保存尺寸后存图片（images 模式）或交给视频写入器（video 模式），
/// 并在 frames.jsonl 记录截图前后的时间。
/// 节拍按绝对时间排，处理慢了就跳过错过的拍子，不会累积漂移；持续跟不上时可以自动降到 MinFramesPerSecond。
/// 开了 IdlePauseSeconds 时，一段时间没有真人键鼠输入就不保存画面，有输入立刻恢复。
/// </summary>
public sealed class FrameRecorder
{
    /// <summary>判断"跟不上"的统计窗口（毫秒）</summary>
    private const long LoadWindowMs = 10_000;

    /// <summary>窗口内跳拍加丢帧超过这个比例就降帧率</summary>
    private const double DegradeMissRatio = 0.1;

    private readonly CollectorConfig _config;
    private readonly RecordingSession _session;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stopEvent = new();
    private readonly int[] _jpegParams;

    /// <summary>video 模式的视频写入器，images 模式为 null</summary>
    private readonly VideoRecorder? _video;

    private long _skippedSlots;
    private long _emptyCaptures;
    private long _captureErrors;

    /// <summary>空闲暂停的累计时长（Stopwatch 计数）</summary>
    private long _idleTicks;

    /// <summary>当前帧率（自动降帧率后会变小），按 double 的位存放以便跨线程读</summary>
    private long _currentFpsBits;

    /// <summary>当前视频分段序号：按时间换段，降帧率时也换段</summary>
    private int _videoSegment;

    public long SkippedSlots => Interlocked.Read(ref _skippedSlots);

    public long EmptyCaptures => Interlocked.Read(ref _emptyCaptures);

    public long CaptureErrors => Interlocked.Read(ref _captureErrors);

    /// <summary>视频写入队列满而丢掉的帧数</summary>
    public long DroppedFrames => _video?.DroppedFrames ?? 0;

    /// <summary>ffmpeg 累计 CPU 时间（毫秒）</summary>
    public long EncoderCpuMs => _video?.EncoderCpuMs ?? 0;

    /// <summary>空闲暂停的累计时长（毫秒）</summary>
    public double IdleMs => Interlocked.Read(ref _idleTicks) * 1000.0 / Stopwatch.Frequency;

    /// <summary>当前帧率</summary>
    public double CurrentFramesPerSecond => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _currentFpsBits));

    /// <summary>截图器或视频编码无法继续时的错误</summary>
    public string? Fault { get; private set; }

    /// <summary>最近一次判断的前台状态</summary>
    public bool GameForeground { get; private set; }

    /// <summary>当前是否因为没有键鼠输入而暂停保存</summary>
    public bool Idle { get; private set; }

    public FrameRecorder(CollectorConfig config, RecordingSession session)
    {
        _config = config;
        _session = session;
        _jpegParams = [(int)ImwriteFlags.JpegQuality, config.JpegQuality];
        _currentFpsBits = BitConverter.DoubleToInt64Bits(config.FramesPerSecond);
        _video = config.IsVideo ? new VideoRecorder(config, session.Directory) : null;
        _thread = new Thread(Run) { IsBackground = true, Name = "DataCollector Capture" };
    }

    public void Start() => _thread.Start();

    /// <summary>
    /// 停止截图；video 模式下等视频写完当前分段
    /// </summary>
    public void Stop()
    {
        _stopEvent.Set();
        _thread.Join();
        _stopEvent.Dispose();
        _video?.Dispose();
        Fault ??= _video?.Fault;
    }

    /// <summary>
    /// 启动截图器并等待第一帧；WGC 启动后要过一小会儿才有帧
    /// </summary>
    public static IGameCapture StartCapture(CollectorConfig config, nint hWnd)
    {
        var capture = GameCaptureFactory.Create(config.CaptureMode);
        try
        {
            capture.Start(hWnd, new Dictionary<string, object>
            {
                // BitBlt 必须传这个键，否则 Start 直接返回
                { "autoFixWin11BitBlt", config.AutoFixWin11BitBlt && Environment.OSVersion.Version.Build >= 22000 },
                { "MinUpdateIntervalMs", 0 },
                { "UseCpuConvert", false },
            });
            return capture;
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 按配置缩放并编码一帧。保存尺寸和原图相同时不缩放，保证 PNG 模式下像素与游戏画面完全一致；
    /// PNG 模式缩放时用双线性插值，和 BetterGI 的 GameCaptureRegion.DeriveTo1080P 一致，离线识别看到的像素与游戏内相同；
    /// PNG 用最快的压缩级别，避免编码太慢而跳拍
    /// </summary>
    /// <param name="config">采集配置</param>
    /// <param name="bgr">BGR 三通道原图</param>
    /// <param name="jpegParams">JPEG 编码参数</param>
    /// <returns>编码后的文件内容</returns>
    public static byte[] Encode(CollectorConfig config, Mat bgr, int[] jpegParams)
    {
        var sameSize = bgr.Width == config.OutputWidth && bgr.Height == config.OutputHeight;
        using var resized = sameSize ? null : new Mat();
        if (resized != null)
        {
            var interpolation = config.IsPng ? InterpolationFlags.Linear : InterpolationFlags.Area;
            Cv2.Resize(bgr, resized, new Size(config.OutputWidth, config.OutputHeight), 0, 0, interpolation);
        }

        var image = resized ?? bgr;
        if (config.IsPng)
        {
            Cv2.ImEncode(".png", image, out var png, [(int)ImwriteFlags.PngCompression, 1]);
            return png;
        }

        Cv2.ImEncode(".jpg", image, out var jpeg, jpegParams);
        return jpeg;
    }

    private void Run()
    {
        IGameCapture? capture = null;
        var intervalTicks = (long)(Stopwatch.Frequency / CurrentFramesPerSecond);
        var segmentTicks = Stopwatch.Frequency * 60L * _config.SegmentMinutes;
        var idleTicks = Stopwatch.Frequency * _config.IdlePauseSeconds;
        var loadWindowTicks = Stopwatch.Frequency * LoadWindowMs / 1000;
        var consecutiveErrors = 0;
        var frameIndex = 0L;
        var lastForeground = (bool?)null;

        // 降帧率判断用的统计窗口：窗口内的拍子数和"没存下来"的拍子数（跳拍 + 丢帧）
        var windowStart = Stopwatch.GetTimestamp();
        var windowSlots = 0L;
        var windowMisses = 0L;
        var segmentStart = windowStart;
        var lastTick = windowStart;

        try
        {
            capture = StartCapture(_config, _session.Game.Handle);
            // 截图器启动要几百毫秒，节拍从启动完成后开始排
            var next = Stopwatch.GetTimestamp();

            while (!_stopEvent.IsSet)
            {
                if (_video?.Fault is { } videoFault)
                {
                    Fault = videoFault;
                    break;
                }

                var wait = next - Stopwatch.GetTimestamp();
                if (wait > 0 && _stopEvent.Wait(TimeSpan.FromTicks(wait * TimeSpan.TicksPerSecond / Stopwatch.Frequency)))
                {
                    break;
                }

                next += intervalTicks;
                var now = Stopwatch.GetTimestamp();
                var tickTicks = now - lastTick;
                lastTick = now;
                if (now > next)
                {
                    // 处理跟不上：跳过错过的拍子，从下一拍重新对齐
                    var missed = (now - next) / intervalTicks + 1;
                    Interlocked.Add(ref _skippedSlots, missed);
                    next += missed * intervalTicks;
                    windowMisses += missed;
                    windowSlots += missed;
                }

                var game = _session.Game;
                var foreground = game.IsForeground && !game.IsMinimized;
                GameForeground = foreground;
                if (foreground != lastForeground)
                {
                    lastForeground = foreground;
                    _session.PostInput($"{{\"t\":{RecordingSession.F(_session.ElapsedMs(now))},\"e\":\"focus\",\"fg\":{(foreground ? 1 : 0)}}}");
                }

                if (!foreground)
                {
                    continue;
                }

                // 空闲暂停：一段时间没有真人输入就不存画面，有输入的下一拍立刻恢复
                if (idleTicks > 0)
                {
                    var idle = now - _session.LastHumanInputTicks > idleTicks;
                    if (idle != Idle)
                    {
                        Idle = idle;
                        _session.PostInput($"{{\"t\":{RecordingSession.F(_session.ElapsedMs(now))},\"e\":\"idle\",\"on\":{(idle ? 1 : 0)}}}");
                    }

                    if (idle)
                    {
                        Interlocked.Add(ref _idleTicks, tickTicks);
                        continue;
                    }
                }

                // 视频按时间换段
                if (_video != null && now - segmentStart >= segmentTicks)
                {
                    _videoSegment++;
                    segmentStart = now;
                }

                windowSlots++;
                try
                {
                    if (SaveFrame(capture, frameIndex, segmentTicks))
                    {
                        frameIndex++;
                    }
                    else if (_video != null)
                    {
                        windowMisses++;
                    }

                    consecutiveErrors = 0;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Interlocked.Increment(ref _captureErrors);
                    consecutiveErrors++;
                    if (consecutiveErrors >= 25)
                    {
                        // 连续 5 秒左右失败（比如游戏切换了分辨率），重建截图器
                        consecutiveErrors = 0;
                        capture.Dispose();
                        capture = null;
                        capture = StartCapture(_config, game.Handle);
                    }
                }

                // 每 10 秒看一次负载：没存下来的拍子超过一成，就降到最低帧率（本次录制不再升回去）
                if (now - windowStart >= loadWindowTicks)
                {
                    var minFps = _config.MinFramesPerSecond;
                    if (minFps > 0 && CurrentFramesPerSecond > minFps && windowSlots > 0
                        && (double)windowMisses / windowSlots > DegradeMissRatio)
                    {
                        var ratio = (double)windowMisses / windowSlots;
                        Interlocked.Exchange(ref _currentFpsBits, BitConverter.DoubleToInt64Bits(minFps));
                        intervalTicks = (long)(Stopwatch.Frequency / minFps);
                        // 帧率变了，视频换一段，让每个文件的帧率一致
                        _videoSegment++;
                        segmentStart = now;
                        _session.PostInput($"{{\"t\":{RecordingSession.F(_session.ElapsedMs(now))},\"e\":\"fps\",\"fps\":{RecordingSession.F(minFps)},\"missRatio\":{RecordingSession.F(ratio)}}}");
                    }

                    windowStart = now;
                    windowSlots = 0;
                    windowMisses = 0;
                }
            }
        }
        catch (Exception ex)
        {
            Fault = $"截图器异常：{ex.Message}";
        }
        finally
        {
            capture?.Dispose();
        }
    }

    private bool SaveFrame(IGameCapture capture, long frameIndex, long segmentTicks)
    {
        var t0 = Stopwatch.GetTimestamp();
        using var frame = capture.Capture();
        var t1 = Stopwatch.GetTimestamp();
        if (frame == null || frame.Frame.Empty())
        {
            Interlocked.Increment(ref _emptyCaptures);
            return false;
        }

        var src = frame.Frame;
        var sourceWidth = src.Width;
        var sourceHeight = src.Height;

        string location;
        if (_video != null)
        {
            // 视频：缩成保存尺寸的 BGRA 交给写入器，颜色转换和编码在显卡上做；写入器跟不上时这帧丢掉，不记 frames.jsonl
            var scaled = ToVideoFrame(src);
            var indexInSegment = _video.TryEnqueue(scaled, _videoSegment, CurrentFramesPerSecond);
            if (indexInSegment < 0)
            {
                return false;
            }

            location = $"\"v\":\"{VideoRecorder.SegmentRelativePath(_videoSegment)}\",\"vi\":{indexInSegment}";
        }
        else
        {
            using var bgr = src.Channels() == 4 ? src.CvtColor(ColorConversionCodes.BGRA2BGR) : null;
            var encoded = Encode(_config, bgr ?? src, _jpegParams);

            var segment = (t0 - _session.StartTicks) / segmentTicks;
            var relativeDir = $"frames/seg_{segment:D4}";
            var directory = Path.Combine(_session.Directory, "frames", $"seg_{segment:D4}");
            System.IO.Directory.CreateDirectory(directory);
            var fileName = $"{frameIndex:D7}{_config.ImageExtension}";
            // OpenCV 的 imwrite 不支持非 ASCII 路径，编码后自己写文件
            File.WriteAllBytes(Path.Combine(directory, fileName), encoded);
            location = $"\"f\":\"{relativeDir}/{fileName}\"";
        }

        var cursor = new NativeMethods.CURSORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.CURSORINFO>() };
        var cursorVisible = NativeMethods.GetCursorInfo(ref cursor)
                            && (cursor.flags & NativeMethods.CURSOR_SHOWING) != 0
                            && cursor.hCursor != 0;

        _session.PostFrame(
            $"{{\"i\":{frameIndex},\"t\":{RecordingSession.F(_session.ElapsedMs(t0))},\"t1\":{RecordingSession.F(_session.ElapsedMs(t1))}," +
            $"\"w\":{sourceWidth},\"h\":{sourceHeight},\"cur\":{(cursorVisible ? 1 : 0)},\"cx\":{cursor.ptScreenPos.X},\"cy\":{cursor.ptScreenPos.Y}," +
            $"{location}}}");
        return true;
    }

    /// <summary>
    /// 把截到的画面变成视频要的 BGRA 帧：缩到保存尺寸（双线性，4K 到 1080p 正好是 2×2 平均，和 BetterGI 缩到 1080P 一致），
    /// 返回一份独立的内存，交给视频写入器后由它释放
    /// </summary>
    /// <param name="src">截图器给的原图（BGRA 或 BGR）</param>
    public Mat ToVideoFrame(Mat src) => ToVideoFrame(_config, src);

    /// <summary>
    /// 把画面变成视频要的保存尺寸 BGRA 帧（自检模式也用它，保证和正式录制完全一致）
    /// </summary>
    /// <param name="config">采集配置</param>
    /// <param name="src">原图（BGRA 或 BGR）</param>
    public static Mat ToVideoFrame(CollectorConfig config, Mat src)
    {
        using var bgra = src.Channels() == 4 ? null : src.CvtColor(ColorConversionCodes.BGR2BGRA);
        var input = bgra ?? src;
        var output = new Mat();
        if (input.Width == config.OutputWidth && input.Height == config.OutputHeight)
        {
            input.CopyTo(output);
        }
        else
        {
            Cv2.Resize(input, output, new Size(config.OutputWidth, config.OutputHeight), 0, 0, InterpolationFlags.Linear);
        }

        return output;
    }
}
