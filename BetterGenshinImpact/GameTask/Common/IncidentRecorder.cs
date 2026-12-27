using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>
/// 出事存图：平时只在内存里留最近几秒的画面，真出了事（卡住、掉下去、掉血、认不出位置、节点失败）才写盘，连同出事以后的几秒。
/// 用处：事后看清楚怎么出的事；也是教大模型兜底的教材（见 Docs/design/bgi-4b-protocol.md）。
/// </summary>
/// <remarks>
/// 放在日志目录下的 incidents\{日期}\{时分秒}-{出了什么事}-{在哪}。画面的文件名是离出事多少秒，info.jsonl 记当时的情况。
/// 画面带 UID，只留在本机。只有任务在跑时才留画面。
/// </remarks>
public sealed class IncidentRecorder
{
    /// <summary>两张画面至少隔多久（秒）</summary>
    private const double Interval = 0.25;

    /// <summary>出事之前留多久（秒）。BGI 约 8 秒不动才判卡住，真正撞上多在判定前 8 秒左右，
    /// 留 12 秒才能连撞上之前的画面一起存下来，给 4b 出"早看出卡住"的题（2026-12-18）</summary>
    private const double Before = 12;

    /// <summary>出事以后再留多久（秒）</summary>
    private const double After = 3;

    /// <summary>一天最多存多少次，一次约 45 张、7 MB，免得反复出同一件事把磁盘占满</summary>
    private const int MaxPerDay = 150;

    /// <summary>留下的画面宽多少像素，高按比例</summary>
    private const int FrameWidth = 1280;

    /// <summary>JPEG 质量</summary>
    private const int JpegQuality = 85;

    /// <summary>存到哪个目录</summary>
    private readonly string _root;

    /// <summary>画面在后台压缩，出事在任务线程上报，下面几项都要加锁</summary>
    private readonly object _gate = new();

    /// <summary>最近几秒的画面，旧的在前</summary>
    private readonly Queue<Shot> _recent = new();

    /// <summary>正在留"出事以后"的那一次；没有为空</summary>
    private Incident? _open;

    /// <summary>正在压缩的那一张：上一张没压完就跳过，不让画面排队</summary>
    private Task _encoding = Task.CompletedTask;

    /// <summary>上一张画面的时刻（秒）</summary>
    private double _lastAt = double.NegativeInfinity;

    /// <summary>出事了：什么事、在哪、当时的情况。一天的名额用完了也照样通知（录像模式用，见 <see cref="RunRecorder"/>）</summary>
    public event Action<string, string, object?>? Happened;

    /// <summary>跟着截图器收画面，任务在跑时才收</summary>
    /// <param name="dispatcher">截图器</param>
    public IncidentRecorder(TaskTriggerDispatcher dispatcher) : this(AppPaths.LogPath("incidents"))
    {
        dispatcher.FrameCaptured += frame =>
        {
            if (TaskControl.TaskSemaphore.CurrentCount == 0)
            {
                Add(frame, DropMap.Clock);
            }
        };
    }

    /// <summary>只指定目录，画面由调用方送进来（单元测试用）</summary>
    /// <param name="root">存到哪个目录</param>
    internal IncidentRecorder(string root) => _root = root;

    /// <summary>出事了：把前几秒的画面写盘，并接着留后几秒。上一件事还没留完又出事，就记在同一处</summary>
    /// <param name="reason">出了什么事</param>
    /// <param name="place">在哪条路线或哪个节点</param>
    /// <param name="details">当时的情况，写进 info.jsonl</param>
    public void Save(string reason, string place, object? details = null) => Save(reason, place, details, DropMap.Clock);

    /// <summary>收一张画面：缩小后交给后台压缩，不占用截图线程</summary>
    /// <param name="frame">画面，只在这次调用里有效</param>
    /// <param name="seconds">截图的时刻（秒）</param>
    internal void Add(Mat frame, double seconds)
    {
        if (seconds - _lastAt < Interval || !_encoding.IsCompleted)
        {
            return;
        }

        _lastAt = seconds;
        var small = new Mat();
        Cv2.Resize(frame, small, new Size(FrameWidth, FrameWidth * frame.Height / frame.Width), 0, 0, InterpolationFlags.Area);
        _encoding = Task.Run(() => Keep(small, seconds));
    }

    /// <summary>等手上的这一张处理完（单元测试用）</summary>
    internal Task IdleAsync() => _encoding;

    /// <summary>
    /// 一段持续的事（例如原路退回）：从现在起一直留画面，直到返回的对象释放，再留几秒。一天的名额用完了返回空
    /// </summary>
    /// <param name="reason">出了什么事</param>
    /// <param name="place">在哪条路线或哪个节点</param>
    /// <param name="details">当时的情况，写进 info.jsonl</param>
    public IDisposable? Hold(string reason, string place, object? details = null) => Hold(reason, place, details, DropMap.Clock);

    /// <summary>一段持续的事，时刻由调用方给</summary>
    internal HeldIncident? Hold(string reason, string place, object? details, double seconds)
    {
        if (Open(reason, place, details, seconds) is not { } incident)
        {
            return null;
        }

        lock (_gate)
        {
            incident.Held++;
        }

        return new HeldIncident(at =>
        {
            lock (_gate)
            {
                incident.Held--;
                incident.Until = Math.Max(incident.Until, at + After);
            }
        });
    }

    /// <summary>出事了，时刻由调用方给</summary>
    internal void Save(string reason, string place, object? details, double seconds) => Open(reason, place, details, seconds);

    /// <summary>出事了：新的一件事建目录、写前几秒的画面，还没留完的就记在同一处</summary>
    /// <returns>记在哪一次；名额用完或写不了盘时为空</returns>
    private Incident? Open(string reason, string place, object? details, double seconds)
    {
        Happened?.Invoke(reason, place, details);
        try
        {
            lock (_gate)
            {
                if (_open is not { } open || open.Held == 0 && seconds > open.Until)
                {
                    // 1. 新的一件事：建目录，把前几秒的画面交给后台写
                    var now = DateTime.Now;
                    var day = Path.Combine(_root, now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                    if (Directory.Exists(day) && Directory.EnumerateDirectories(day).Count() >= MaxPerDay)
                    {
                        return null;
                    }

                    open = new Incident(Path.Combine(day, SafeName($"{now:HHmmss}-{reason}-{place}")), seconds);
                    Directory.CreateDirectory(open.Directory);
                    _open = open;
                    var shots = _recent.ToArray();
                    _ = Task.Run(() => Array.ForEach(shots, shot => Write(open, shot)));
                    TaskControl.Logger.LogInformation("[出事存图] {Reason}：{Directory}", reason, open.Directory);
                }

                // 2. 记下出了什么事，从这时起再留几秒
                open.Until = Math.Max(open.Until, seconds + After);
                var line = JsonConvert.SerializeObject(new { time = DateTime.Now, at = Math.Round(seconds - open.At, 2), reason, place, details });
                File.AppendAllText(Path.Combine(open.Directory, "info.jsonl"), line + "\n");
                return open;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TaskControl.Logger.LogWarning("[出事存图] 存不了：{Message}", e.Message);
            return null;
        }
    }

    /// <summary>压缩一张，放进最近几秒里；正在留"出事以后"的就直接写盘</summary>
    /// <param name="frame">缩小后的画面，这里释放</param>
    /// <param name="seconds">截图的时刻（秒）</param>
    private void Keep(Mat frame, double seconds)
    {
        using (frame)
        {
            Cv2.ImEncode(".jpg", frame, out var jpeg, [(int)ImwriteFlags.JpegQuality, JpegQuality]);
            var shot = new Shot(seconds, jpeg);
            Incident? open;
            lock (_gate)
            {
                _recent.Enqueue(shot);
                while (_recent.TryPeek(out var oldest) && seconds - oldest.Seconds > Before)
                {
                    _recent.Dequeue();
                }

                open = _open is { } current && (current.Held > 0 || seconds <= current.Until) ? current : null;
            }

            if (open != null)
            {
                Write(open, shot);
            }
        }
    }

    /// <summary>写一张，失败只提醒</summary>
    private static void Write(Incident incident, Shot shot)
    {
        try
        {
            var name = (shot.Seconds - incident.At).ToString("+00.00;-00.00", CultureInfo.InvariantCulture);
            File.WriteAllBytes(Path.Combine(incident.Directory, name + "s.jpg"), shot.Jpeg);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TaskControl.Logger.LogWarning("[出事存图] 画面写不进去：{Message}", e.Message);
        }
    }

    /// <summary>去掉文件名不允许的字符</summary>
    private static string SafeName(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(text.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    /// <summary>一张画面</summary>
    /// <param name="Seconds">截图的时刻（秒）</param>
    /// <param name="Jpeg">压缩好的画面</param>
    private sealed record Shot(double Seconds, byte[] Jpeg);

    /// <summary>一次出事</summary>
    /// <param name="directory">存在哪</param>
    /// <param name="at">出事的时刻（秒）</param>
    private sealed class Incident(string directory, double at)
    {
        /// <summary>存在哪</summary>
        public string Directory { get; } = directory;

        /// <summary>出事的时刻（秒）</summary>
        public double At { get; } = at;

        /// <summary>画面留到什么时刻（秒）</summary>
        public double Until { get; set; }

        /// <summary>还有几段持续的事没放开：没放开就一直留</summary>
        public int Held { get; set; }
    }

    /// <summary>一段持续的事：释放以后再留几秒，只放一次</summary>
    /// <param name="release">放开，参数是放开的时刻（秒）</param>
    internal sealed class HeldIncident(Action<double> release) : IDisposable
    {
        /// <summary>已经放开了</summary>
        private bool _released;

        /// <summary>现在放开</summary>
        public void Dispose() => Release(DropMap.Clock);

        /// <summary>在给定的时刻放开（单元测试用）</summary>
        /// <param name="seconds">放开的时刻（秒）</param>
        internal void Release(double seconds)
        {
            if (_released)
            {
                return;
            }

            _released = true;
            release(seconds);
        }
    }
}
