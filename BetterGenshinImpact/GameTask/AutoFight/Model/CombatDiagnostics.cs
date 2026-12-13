using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BetterGenshinImpact.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 战斗诊断记录，日志目录下存在 combat-debug.enabled 时启用（照拾取诊断 ScanPickDiagnostics 的做法）。
/// 每场战斗一个 events-NNN.jsonl：识别结果、检查点上"会怎么做"、命令起止、结束检测结果，全部用同一个时钟；
/// 截图交给后台有界队列保存为 PNG（两张至少间隔 0.5 秒，每个进程最多 5000 张），队列满或达到上限时丢弃并计数，不阻塞战斗。
/// </summary>
public sealed class CombatDiagnostics : IDisposable
{
    /// <summary>
    /// 每个进程最多保存的截图数，只用来防止意外写满磁盘，正常跑不到（约 13 GB；实测最长的一次 135 场要 4051 张）。
    /// 原来是 1200，长跑时后半段的场次一张图都没有
    /// </summary>
    private const int MaxImagesPerProcess = 5000;

    /// <summary>截图队列容量</summary>
    private const int ImageQueueCapacity = 4;

    /// <summary>两张截图的最小间隔（毫秒）</summary>
    private const long MinImageIntervalMs = 500;

    /// <summary>本进程已排队的截图数</summary>
    private static int _imageCount;

    /// <summary>本进程已开始的诊断场次</summary>
    private static int _sessionCount;

    /// <summary>上一次排队截图的时刻（TickCount64）</summary>
    private static long _lastImageAt;

    /// <summary>本场序号</summary>
    private readonly int _session;

    /// <summary>输出目录</summary>
    private readonly string _directory;

    /// <summary>本场时钟，所有记录的 t 都取自它（毫秒）</summary>
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>事件文件</summary>
    private readonly StreamWriter _events;

    /// <summary>事件写入锁（监视循环和战斗线程都会写）</summary>
    private readonly object _eventsLock = new();

    /// <summary>后台截图队列</summary>
    private readonly Channel<(string Path, Mat Image)> _images =
        Channel.CreateBounded<(string Path, Mat Image)>(new BoundedChannelOptions(ImageQueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

    /// <summary>后台写图任务</summary>
    private readonly Task _imageWriter;

    /// <summary>已写出的截图数</summary>
    private int _writtenImages;

    /// <summary>因队列满而丢弃的截图数</summary>
    private int _droppedImages;

    /// <summary>是否已关闭</summary>
    private bool _disposed;

    private CombatDiagnostics(string directory)
    {
        _directory = directory;
        _session = Interlocked.Increment(ref _sessionCount);
        _events = new StreamWriter(Path.Combine(directory, $"events-{_session:D3}.jsonl"), true, new UTF8Encoding(false));
        _imageWriter = Task.Run(WriteImagesAsync);
    }

    /// <summary>开关文件：日志目录下的 combat-debug.enabled</summary>
    public static string SwitchFile => AppPaths.LogPath("combat-debug.enabled");

    /// <summary>本进程的诊断输出目录：日志目录下的 combat-debug-{进程号}</summary>
    public static string OutputDirectory => AppPaths.LogPath("combat-debug-" + Environment.ProcessId);

    /// <summary>开关文件是否存在</summary>
    public static bool IsEnabled => File.Exists(SwitchFile);

    /// <summary>本场时钟（毫秒）</summary>
    public double ElapsedMs => _clock.Elapsed.TotalMilliseconds;

    /// <summary>
    /// 开关文件存在时开始一场诊断，否则返回 null
    /// </summary>
    /// <param name="start">开始记录的内容（执行器、策略等）</param>
    public static CombatDiagnostics? TryStart(object start)
    {
        if (!IsEnabled)
        {
            return null;
        }

        try
        {
            var directory = OutputDirectory;
            Directory.CreateDirectory(directory);
            var diag = new CombatDiagnostics(directory);
            diag.Write("start", new { time = DateTimeOffset.Now, detail = start });
            return diag;
        }
        catch (Exception e)
        {
            Logger.LogWarning("战斗诊断初始化失败: {Message}", e.Message);
            return null;
        }
    }

    /// <summary>
    /// 按间隔把一帧截图排进保存队列，返回文件名；没排上时返回 null
    /// </summary>
    /// <param name="frame">1080P BGR 截图（会复制一份）</param>
    public string? TryQueueImage(Mat frame)
    {
        var at = Environment.TickCount64;
        if (Volatile.Read(ref _imageCount) >= MaxImagesPerProcess || at - Interlocked.Read(ref _lastImageAt) < MinImageIntervalMs)
        {
            return null;
        }

        Interlocked.Exchange(ref _lastImageAt, at);
        var index = Interlocked.Increment(ref _imageCount);
        if (index > MaxImagesPerProcess)
        {
            return null;
        }

        var name = $"s{_session:D3}-f{index:D5}.png";
        var clone = frame.Clone();
        if (_images.Writer.TryWrite((Path.Combine(_directory, name), clone)))
        {
            return name;
        }

        clone.Dispose();
        Interlocked.Decrement(ref _imageCount);
        Interlocked.Increment(ref _droppedImages);
        return null;
    }

    /// <summary>
    /// 写一条事件
    /// </summary>
    /// <param name="ev">事件类型</param>
    /// <param name="detail">内容</param>
    public void Write(string ev, object detail)
    {
        try
        {
            var line = JsonConvert.SerializeObject(new { ev, t = Math.Round(_clock.Elapsed.TotalMilliseconds, 1), detail }, Formatting.None);
            lock (_eventsLock)
            {
                if (!_disposed)
                {
                    _events.WriteLine(line);
                }
            }
        }
        catch (Exception e)
        {
            Logger.LogWarning("战斗诊断记录失败: {Message}", e.Message);
        }
    }

    /// <summary>
    /// 结束本场：写结束记录（含截图统计），等待截图队列写完（最多 3 秒）后关闭
    /// </summary>
    /// <param name="end">结束记录的内容</param>
    public async Task FinishAsync(object end)
    {
        _images.Writer.TryComplete();
        var drained = await Task.WhenAny(_imageWriter, Task.Delay(3000)) == _imageWriter;
        Write("end", new
        {
            detail = end,
            writtenImages = Volatile.Read(ref _writtenImages),
            droppedImages = Volatile.Read(ref _droppedImages),
            drained,
        });
        Dispose();
    }

    public void Dispose()
    {
        lock (_eventsLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _events.Dispose();
        }

        // 异常路径没有经过 FinishAsync 时，后台任务排空队列后自行退出
        _images.Writer.TryComplete();
    }

    /// <summary>后台写图：OpenCV 的 ImWrite 不支持非 ASCII 路径，编码后自己写文件</summary>
    private async Task WriteImagesAsync()
    {
        await foreach (var (path, image) in _images.Reader.ReadAllAsync())
        {
            using (image)
            {
                try
                {
                    Cv2.ImEncode(".png", image, out var png, [(int)ImwriteFlags.PngCompression, 1]);
                    await File.WriteAllBytesAsync(path, png);
                    Interlocked.Increment(ref _writtenImages);
                }
                catch (Exception e)
                {
                    Logger.LogWarning("战斗诊断截图保存失败: {Message}", e.Message);
                }
            }
        }
    }
}
