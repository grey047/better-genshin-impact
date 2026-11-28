using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Fischless.GameCapture;
using OpenCvSharp;

namespace BetterGI.DataCollector;

/// <summary>
/// 按固定节拍截图：只在游戏窗口处于前台且未最小化时保存，缩放到训练尺寸后存 JPEG，并在 frames.jsonl 记录截图前后的时间。
/// 节拍按绝对时间排，处理慢了就跳过错过的拍子，不会累积漂移。
/// </summary>
public sealed class FrameRecorder
{
    private readonly CollectorConfig _config;
    private readonly RecordingSession _session;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stopEvent = new();
    private readonly int[] _jpegParams;

    private long _skippedSlots;
    private long _emptyCaptures;
    private long _captureErrors;

    public long SkippedSlots => Interlocked.Read(ref _skippedSlots);

    public long EmptyCaptures => Interlocked.Read(ref _emptyCaptures);

    public long CaptureErrors => Interlocked.Read(ref _captureErrors);

    /// <summary>截图器无法继续时的错误</summary>
    public string? Fault { get; private set; }

    /// <summary>最近一次判断的前台状态</summary>
    public bool GameForeground { get; private set; }

    public FrameRecorder(CollectorConfig config, RecordingSession session)
    {
        _config = config;
        _session = session;
        _jpegParams = [(int)ImwriteFlags.JpegQuality, config.JpegQuality];
        _thread = new Thread(Run) { IsBackground = true, Name = "DataCollector Capture" };
    }

    public void Start() => _thread.Start();

    public void Stop()
    {
        _stopEvent.Set();
        _thread.Join();
        _stopEvent.Dispose();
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
        var intervalTicks = (long)(Stopwatch.Frequency / _config.FramesPerSecond);
        var segmentTicks = Stopwatch.Frequency * 60L * _config.SegmentMinutes;
        var consecutiveErrors = 0;
        var frameIndex = 0L;
        var lastForeground = (bool?)null;

        try
        {
            capture = StartCapture(_config, _session.Game.Handle);
            // 截图器启动要几百毫秒，节拍从启动完成后开始排
            var next = Stopwatch.GetTimestamp();

            while (!_stopEvent.IsSet)
            {
                var wait = next - Stopwatch.GetTimestamp();
                if (wait > 0 && _stopEvent.Wait(TimeSpan.FromTicks(wait * TimeSpan.TicksPerSecond / Stopwatch.Frequency)))
                {
                    break;
                }

                next += intervalTicks;
                var now = Stopwatch.GetTimestamp();
                if (now > next)
                {
                    // 处理跟不上：跳过错过的拍子，从下一拍重新对齐
                    var missed = (now - next) / intervalTicks + 1;
                    Interlocked.Add(ref _skippedSlots, missed);
                    next += missed * intervalTicks;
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

                try
                {
                    if (SaveFrame(capture, frameIndex, segmentTicks))
                    {
                        frameIndex++;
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

        using var bgr = src.Channels() == 4 ? src.CvtColor(ColorConversionCodes.BGRA2BGR) : null;
        var encoded = Encode(_config, bgr ?? src, _jpegParams);

        var segment = (t0 - _session.StartTicks) / segmentTicks;
        var relativeDir = $"frames/seg_{segment:D4}";
        var directory = Path.Combine(_session.Directory, "frames", $"seg_{segment:D4}");
        System.IO.Directory.CreateDirectory(directory);
        var fileName = $"{frameIndex:D7}{_config.ImageExtension}";
        // OpenCV 的 imwrite 不支持非 ASCII 路径，编码后自己写文件
        File.WriteAllBytes(Path.Combine(directory, fileName), encoded);

        var cursor = new NativeMethods.CURSORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.CURSORINFO>() };
        var cursorVisible = NativeMethods.GetCursorInfo(ref cursor)
                            && (cursor.flags & NativeMethods.CURSOR_SHOWING) != 0
                            && cursor.hCursor != 0;

        _session.PostFrame(
            $"{{\"i\":{frameIndex},\"t\":{RecordingSession.F(_session.ElapsedMs(t0))},\"t1\":{RecordingSession.F(_session.ElapsedMs(t1))}," +
            $"\"w\":{sourceWidth},\"h\":{sourceHeight},\"cur\":{(cursorVisible ? 1 : 0)},\"cx\":{cursor.ptScreenPos.X},\"cy\":{cursor.ptScreenPos.Y}," +
            $"\"f\":\"{relativeDir}/{fileName}\"}}");
        return true;
    }
}
