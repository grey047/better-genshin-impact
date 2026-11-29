using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using OpenCvSharp;

namespace BetterGI.DataCollector;

/// <summary>
/// 视频写入：把缩放好的 BGRA 帧通过标准输入交给 ffmpeg 编码（默认显卡 HEVC），每段一个 MKV 文件（video/seg_NNNN.mkv）。
/// 截图线程只负责入队，队列满就丢帧，绝不阻塞截图；写管道、换段和 ffmpeg 进程管理都在单独的写入线程里。
/// 分段内的帧序号在入队时就定下，写入线程按入队顺序写，所以 frames.jsonl 的 (v, vi) 和视频帧一一对应。
/// MKV 在程序崩溃时也能播放已经写下的部分，最多丢正在写的那一小段。
/// </summary>
public sealed class VideoRecorder : IDisposable
{
    /// <summary>写入线程等 ffmpeg 收尾的最长时间</summary>
    private const int FfmpegExitTimeoutMs = 15_000;

    /// <summary>保留的 ffmpeg 错误输出行数，出错时附在错误信息里</summary>
    private const int StderrKeepLines = 8;

    /// <summary>采集配置</summary>
    private readonly CollectorConfig _config;

    /// <summary>会话目录，视频写到它下面的 video/</summary>
    private readonly string _sessionDirectory;

    /// <summary>待写入的帧</summary>
    private readonly BlockingCollection<Item> _queue;

    /// <summary>写入线程</summary>
    private readonly Thread _thread;

    /// <summary>ffmpeg 最近的错误输出</summary>
    private readonly ConcurrentQueue<string> _stderr = new();

    /// <summary>当前正在写的 ffmpeg 进程</summary>
    private Process? _ffmpeg;

    /// <summary>当前 ffmpeg 的标准输入</summary>
    private Stream? _stdin;

    /// <summary>当前打开的分段，-1 表示还没打开</summary>
    private int _openSegment = -1;

    /// <summary>入队侧（截图线程）当前的分段，用来给分段内序号归零</summary>
    private int _enqueueSegment = -1;

    /// <summary>入队侧下一帧在分段内的序号</summary>
    private long _nextIndexInSegment;

    /// <summary>因队列满丢掉的帧数</summary>
    private long _droppedFrames;

    /// <summary>已写进 ffmpeg 的帧数</summary>
    private long _writtenFrames;

    /// <summary>已结束的 ffmpeg 进程累计 CPU 时间（毫秒）</summary>
    private long _encoderCpuMs;

    /// <summary>是否已结束写入</summary>
    private int _completed;

    /// <summary>
    /// 创建视频写入器并启动写入线程
    /// </summary>
    /// <param name="config">采集配置，需要是 video 模式</param>
    /// <param name="sessionDirectory">会话目录</param>
    public VideoRecorder(CollectorConfig config, string sessionDirectory)
    {
        _config = config;
        _sessionDirectory = sessionDirectory;
        _queue = new BlockingCollection<Item>(new ConcurrentQueue<Item>(), config.VideoQueueFrames);
        _thread = new Thread(Run) { IsBackground = true, Name = "DataCollector Video" };
        _thread.Start();
    }

    /// <summary>因队列满丢掉的帧数</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>已写进 ffmpeg 的帧数</summary>
    public long WrittenFrames => Interlocked.Read(ref _writtenFrames);

    /// <summary>ffmpeg 累计 CPU 时间（毫秒，只统计已结束的分段）</summary>
    public long EncoderCpuMs => Interlocked.Read(ref _encoderCpuMs);

    /// <summary>编码出错时的错误信息，出错后不再接收新帧</summary>
    public string? Fault { get; private set; }

    /// <summary>
    /// 分段视频相对会话目录的路径
    /// </summary>
    /// <param name="segment">分段序号</param>
    public static string SegmentRelativePath(int segment) => $"video/seg_{segment:D4}.mkv";

    /// <summary>
    /// 入队一帧。成功时返回这帧在分段里的序号，帧交给写入器、写完后由它释放；
    /// 队列满或已出错时返回 -1，帧立即释放，调用方不要为它记 frames.jsonl
    /// </summary>
    /// <param name="bgra">BGRA 四通道、连续内存、已经是保存尺寸的帧</param>
    /// <param name="segment">分段序号；和上一帧不同时写入线程会换一个新文件</param>
    /// <param name="framesPerSecond">这一段的帧率（写进视频文件，供播放器参考；对齐以 frames.jsonl 为准）</param>
    public long TryEnqueue(Mat bgra, int segment, double framesPerSecond)
    {
        if (Fault != null || Volatile.Read(ref _completed) != 0)
        {
            bgra.Dispose();
            return -1;
        }

        if (segment != _enqueueSegment)
        {
            _enqueueSegment = segment;
            _nextIndexInSegment = 0;
        }

        bool added;
        try
        {
            added = _queue.TryAdd(new Item(bgra, segment, framesPerSecond));
        }
        catch (InvalidOperationException)
        {
            added = false;
        }

        if (!added)
        {
            Interlocked.Increment(ref _droppedFrames);
            bgra.Dispose();
            return -1;
        }

        return _nextIndexInSegment++;
    }

    /// <summary>
    /// 不再接收新帧，等队列写完、当前 ffmpeg 收尾后返回
    /// </summary>
    public void Complete()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        _queue.CompleteAdding();
        _thread.Join();
    }

    /// <summary>
    /// 结束写入并释放队列
    /// </summary>
    public void Dispose()
    {
        Complete();
        _queue.Dispose();
    }

    /// <summary>
    /// 写入线程：按入队顺序把帧写进 ffmpeg，分段变化时先收尾旧文件再开新文件
    /// </summary>
    private void Run()
    {
        var buffer = Array.Empty<byte>();
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable())
            {
                using (item.Frame)
                {
                    if (item.Segment != _openSegment)
                    {
                        CloseSegment();
                        OpenSegment(item.Segment, item.FramesPerSecond, item.Frame.Width, item.Frame.Height);
                    }

                    var bytes = checked((int)(item.Frame.Total() * item.Frame.ElemSize()));
                    if (buffer.Length != bytes)
                    {
                        buffer = new byte[bytes];
                    }

                    Marshal.Copy(item.Frame.Data, buffer, 0, bytes);
                    _stdin!.Write(buffer, 0, bytes);
                    Interlocked.Increment(ref _writtenFrames);
                }
            }

            CloseSegment();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or OverflowException)
        {
            Fault = $"视频编码失败：{ex.Message}{StderrTail()}";
            KillFfmpeg();
            // 出错后丢掉还在队列里的帧，释放内存
            while (_queue.TryTake(out var rest))
            {
                rest.Frame.Dispose();
            }
        }
    }

    /// <summary>
    /// 启动一个 ffmpeg 进程写新分段：输入是标准输入上的原始 BGRA 帧，颜色转换和编码都交给编码器（显卡）
    /// </summary>
    /// <param name="segment">分段序号</param>
    /// <param name="framesPerSecond">帧率</param>
    /// <param name="width">帧宽</param>
    /// <param name="height">帧高</param>
    private void OpenSegment(int segment, double framesPerSecond, int width, int height)
    {
        var path = Path.Combine(_sessionDirectory, SegmentRelativePath(segment).Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var fps = framesPerSecond.ToString("0.###", CultureInfo.InvariantCulture);
        var arguments = $"-hide_banner -nostdin -loglevel error -f rawvideo -pix_fmt bgra -s {width}x{height} -framerate {fps} -i - " +
                        $"{_config.BuildVideoEncoderArgs(framesPerSecond)} -an -y \"{path}\"";
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(_config.FfmpegFullPath, arguments)
            {
                RedirectStandardInput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8,
            },
        };
        process.ErrorDataReceived += (sender, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data))
            {
                return;
            }

            _stderr.Enqueue(e.Data);
            while (_stderr.Count > StderrKeepLines && _stderr.TryDequeue(out _))
            {
            }
        };
        process.Start();
        process.BeginErrorReadLine();
        try
        {
            // 编码器只是把帧交给显卡，优先级降低也不会跟不上；这样不会和游戏抢 CPU
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // 改不了优先级不影响录制
        }

        _ffmpeg = process;
        _stdin = process.StandardInput.BaseStream;
        _openSegment = segment;
    }

    /// <summary>
    /// 关闭当前分段：关掉标准输入让 ffmpeg 写完文件尾，等它退出并检查退出码
    /// </summary>
    private void CloseSegment()
    {
        if (_ffmpeg == null)
        {
            return;
        }

        var process = _ffmpeg;
        _ffmpeg = null;
        try
        {
            _stdin?.Close();
            _stdin = null;
            if (!process.WaitForExit(FfmpegExitTimeoutMs))
            {
                process.Kill();
                throw new IOException($"ffmpeg 在 {FfmpegExitTimeoutMs / 1000} 秒内没有写完第 {_openSegment} 段");
            }

            process.WaitForExit();
            Interlocked.Add(ref _encoderCpuMs, (long)process.TotalProcessorTime.TotalMilliseconds);
            if (process.ExitCode != 0)
            {
                throw new IOException($"ffmpeg 退出码 {process.ExitCode}");
            }
        }
        finally
        {
            process.Dispose();
            _openSegment = -1;
        }
    }

    /// <summary>
    /// 出错时强制结束 ffmpeg
    /// </summary>
    private void KillFfmpeg()
    {
        var process = _ffmpeg;
        _ffmpeg = null;
        _stdin = null;
        if (process == null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // 进程已经退出
        }
        finally
        {
            process.Dispose();
        }
    }

    /// <summary>
    /// ffmpeg 最近的错误输出，拼在错误信息后面
    /// </summary>
    private string StderrTail()
    {
        var lines = _stderr.ToArray();
        return lines.Length == 0 ? "" : "（ffmpeg：" + string.Join(" / ", lines) + "）";
    }

    /// <summary>
    /// 一帧待写入的画面
    /// </summary>
    /// <param name="Frame">BGRA 帧，写完后释放</param>
    /// <param name="Segment">分段序号</param>
    /// <param name="FramesPerSecond">这一段的帧率</param>
    private readonly record struct Item(Mat Frame, int Segment, double FramesPerSecond);
}
