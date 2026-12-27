using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Collections.Generic;
using BetterGenshinImpact.GameTask.AutoPick;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 光柱扫描诊断，日志目录下存在 pickup-debug.enabled 时启用。
/// 每次检测、每个动作和退出原因按时间顺序写入 events-NNN.jsonl；
/// 截图交给后台有界队列保存为 PNG，队列满或达到上限时丢弃并计数，不阻塞移动。
/// </summary>
public sealed class ScanPickDiagnostics : IDisposable
{
    // 每张 1080p PNG 约 2.6 MB，2000 张约 5 GB（日志目录在 E 盘）。原来 250 张，一轮锄地第 15 次扫描就存满了，后面的扫描没有截图可查
    private const int MaxImagesPerProcess = 2000;
    private const int ImageQueueCapacity = 8;
    private const long MinImageIntervalMs = 500;

    private static int _imageCount;
    private static int _sessionCount;
    private static long _frameSeq;
    private static long _lastImageAt;

    private readonly int _session;
    private readonly string _directory;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly StreamWriter _events;
    private readonly object _eventsLock = new();

    private readonly Channel<(string Path, Mat Image)> _images =
        Channel.CreateBounded<(string Path, Mat Image)>(new BoundedChannelOptions(ImageQueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

    private readonly Task _imageWriter;
    private int _queuedImages;
    private int _writtenImages;
    private int _failedImages;
    private int _droppedImages;
    private bool _disposed;

    private ScanPickDiagnostics(string directory)
    {
        _directory = directory;
        _session = Interlocked.Increment(ref _sessionCount);
        EventsPath = Path.Combine(directory, $"events-{_session:D3}.jsonl");
        _events = new StreamWriter(EventsPath, true, new UTF8Encoding(false));
        _imageWriter = Task.Run(WriteImagesAsync);
    }

    /// <summary>
    /// 开关文件是否存在（日志目录下的 pickup-debug.enabled）
    /// </summary>
    public static bool IsEnabled => File.Exists(AppPaths.LogPath("pickup-debug.enabled"));

    /// <summary>
    /// 本次扫描的事件文件
    /// </summary>
    public string EventsPath { get; }

    /// <param name="force">实验入口可强制开启，不依赖 pickup-debug.enabled 文件</param>
    public static ScanPickDiagnostics? TryStart(bool force, bool includeOre, bool filterEnabled, int seconds)
    {
        if (!force && !IsEnabled)
        {
            return null;
        }

        try
        {
            var directory = AppPaths.LogPath("pickup-debug-" + Environment.ProcessId);
            Directory.CreateDirectory(directory);
            var diag = new ScanPickDiagnostics(directory);
            diag.Write(new
            {
                ev = "start", session = diag._session, time = DateTimeOffset.Now, includeOre, filterEnabled, seconds,
                sourceFrameTimeAvailable = false,
            });
            return diag;
        }
        catch (Exception e)
        {
            Logger.LogWarning("拾取诊断初始化失败: {Message}", e.Message);
            return null;
        }
    }

    /// <summary>
    /// 记录一次检测并按需排队保存截图。F 提示与视野朝向由调用方算好传入（signalsMs 为其耗时）；
    /// 本方法自身耗时记为 diagMs，两者之和是诊断带来的开销上限。keepImage 为 true 时不受截图间隔限制（看一圈时每个方向都要留图）
    /// </summary>
    public void Frame(string phase, ScanPickFrame frame, ImageRegion ra, double captureMs, double detectMs, double signalsMs,
        PickPromptKind? prompt, double? cameraDeg, long pickInteractions, int zoomed = 0, bool keepImage = false)
    {
        var start = _clock.Elapsed.TotalMilliseconds;
        var seq = Interlocked.Increment(ref _frameSeq);
        var image = TryQueueImage(seq, ra.SrcMat, keepImage);
        var target = frame.Targets.Count > 0 ? IndexOf(frame, frame.Targets[0]) : -1;
        Write(new
        {
            ev = "frame", session = _session, seq, t = Math.Round(start, 1), phase,
            size = new[] { ra.SrcMat.Width, ra.SrcMat.Height },
            captureMs = Math.Round(captureMs, 1), detectMs = Math.Round(detectMs, 1), signalsMs = Math.Round(signalsMs, 1),
            diagMs = Math.Round(_clock.Elapsed.TotalMilliseconds - start, 1),
            // zoomed：整张画面没有目标时，切块又看到的框数（已经并进 boxes）
            // fPrompt：有没有 F 键；promptKind：提示指的是什么（能捡的、别的动作、上面几行有能捡的）
            fPrompt = prompt is null ? (bool?)null : prompt != PickPromptKind.None, promptKind = prompt?.ToString(),
            cameraDeg, pickInteractions, image, target, zoomed,
            boxes = frame.Candidates.Select(c => new
            {
                c = c.Detection.Name, p = Math.Round(c.Detection.Confidence, 3),
                x = c.Detection.Rect.X, y = c.Detection.Rect.Y, w = c.Detection.Rect.Width, h = c.Detection.Rect.Height,
                reject = c.Accepted ? null : c.Reject.ToString(), seen = c.SeenFrames, confirmed = c.Confirmed,
            }),
        });
    }

    public void Action(string action, object? detail = null)
    {
        Write(new { ev = "action", session = _session, t = Math.Round(_clock.Elapsed.TotalMilliseconds, 1), action, detail });
    }

    /// <summary>
    /// 新接近逻辑的一步：事实判断结果与随后执行的动作
    /// </summary>
    public void Decision(ScanPickAction action, PickupTarget? target, IReadOnlyList<ScanPickFact> facts, bool extended)
    {
        Write(new
        {
            ev = "decision", session = _session, t = Math.Round(_clock.Elapsed.TotalMilliseconds, 1),
            action = action.Kind.ToString(), action.Why, turnDx = action.TurnDx, walkMs = action.WalkMs, backMs = action.BackMs,
            waitMs = action.WaitMs, pitchDy = action.PitchDy, sideMs = action.SideMs * action.SideDir,
            targetYaw = action.TargetYaw is { } yaw ? Math.Round(yaw, 1) : (double?)null,
            reason = action.Kind == ScanPickActionKind.Finish ? action.Reason.ToString() : null,
            extended,
            target = target == null
                ? null
                : new
                {
                    id = target.Id, state = target.State.ToString(), x = target.Box.X, y = target.Box.Y, w = target.Box.Width, h = target.Box.Height,
                    target.LostFrames, target.StepsWithoutProgress, target.DetourAttempts, target.PromptSeen, target.PromptFramesWithoutPick,
                    target.Interactions,
                    bearing = target.Bearing is { } b ? Math.Round(b, 1) : (double?)null,
                },
            facts = facts.Select(f => new { id = f.TargetId, state = f.State.ToString(), f.Evidence }),
        });
    }

    /// <summary>
    /// 扫描结束（已松开按键）后调用：等待截图队列写完（有上限），再写结束记录并关闭文件。
    /// 写入数在排空之后统计，进程随后退出也不会把未写完的截图算作已保存
    /// </summary>
    public async Task FinishAsync(ScanPickResult result, TimeSpan drainTimeout)
    {
        _images.Writer.TryComplete();
        var drained = await Task.WhenAny(_imageWriter, Task.Delay(drainTimeout)) == _imageWriter;
        Write(new
        {
            ev = "end", session = _session, t = Math.Round(_clock.Elapsed.TotalMilliseconds, 1), reason = result.Reason.ToString(),
            result.Frames, lastObservedTargets = result.Targets, lastObservedConfirmed = result.Confirmed,
            lastObservationAgeMs = result.LastObservationAgeMs is { } age ? Math.Round(age, 1) : (double?)null,
            queuedImages = Volatile.Read(ref _queuedImages), writtenImages = Volatile.Read(ref _writtenImages),
            failedImages = Volatile.Read(ref _failedImages), droppedImages = Volatile.Read(ref _droppedImages), drained,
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

    private static int IndexOf(ScanPickFrame frame, PickupCandidate candidate)
    {
        for (var i = 0; i < frame.Candidates.Count; i++)
        {
            if (ReferenceEquals(frame.Candidates[i], candidate))
            {
                return i;
            }
        }

        return -1;
    }

    private string? TryQueueImage(long seq, Mat source, bool keep)
    {
        var at = Environment.TickCount64;
        if (Volatile.Read(ref _imageCount) >= MaxImagesPerProcess || (!keep && at - Interlocked.Read(ref _lastImageAt) < MinImageIntervalMs))
        {
            return null;
        }

        Interlocked.Exchange(ref _lastImageAt, at);
        if (Interlocked.Increment(ref _imageCount) > MaxImagesPerProcess)
        {
            return null;
        }

        var name = $"f{seq:D5}.png";
        var clone = source.Clone();
        if (_images.Writer.TryWrite((Path.Combine(_directory, name), clone)))
        {
            Interlocked.Increment(ref _queuedImages);
            return name;
        }

        clone.Dispose();
        Interlocked.Decrement(ref _imageCount);
        Interlocked.Increment(ref _droppedImages);
        return null;
    }

    private async Task WriteImagesAsync()
    {
        await foreach (var (path, image) in _images.Reader.ReadAllAsync())
        {
            using (image)
            {
                try
                {
                    if (Cv2.ImWrite(path, image))
                    {
                        Interlocked.Increment(ref _writtenImages);
                    }
                    else
                    {
                        Interlocked.Increment(ref _failedImages);
                    }
                }
                catch (Exception e)
                {
                    Interlocked.Increment(ref _failedImages);
                    Logger.LogWarning("拾取诊断截图保存失败: {Message}", e.Message);
                }
            }
        }
    }

    private void Write(object record)
    {
        try
        {
            var line = JsonConvert.SerializeObject(record, Formatting.None);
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
            Logger.LogWarning("拾取诊断记录失败: {Message}", e.Message);
        }
    }
}
