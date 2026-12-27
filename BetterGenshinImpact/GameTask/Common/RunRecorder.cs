using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>
/// 录像模式：计划开了“录像”，它的每个任务从开始到结束一直存画面，连同按着哪些键、走到哪、出了什么事，不设上限（用户 2026-12-22）。
/// 用处：给大模型出题的素材。只管旁边看着记，不影响任务怎么跑。
/// </summary>
/// <remarks>
/// 放在日志目录下的 recordings\{开跑时间}-{计划}\{第几个}-{任务}，里面 frames\00001.jpg 往后排，events.jsonl 一行一件事，
/// t 是离这个任务开始多少秒。格式和撞东西录像脚本一致，出题的程序两种都能读。
/// 1080p 约 0.3 秒一张，一小时约 5 GB。画面带 UID，只留在本机；登录账号的计划不要开录像。
/// </remarks>
public sealed class RunRecorder
{
    /// <summary>两张画面至少隔多久（秒）</summary>
    private const double Interval = 0.3;

    /// <summary>画面最多宽多少像素，高按比例；比这小的不放大</summary>
    private const int FrameWidth = 1920;

    /// <summary>JPEG 质量</summary>
    private const int JpegQuality = 90;

    /// <summary>目录名里任务名最多留多少字，免得路径太长</summary>
    private const int MaxNameLength = 40;

    /// <summary>每张画面都看一眼有没有按着的键。写法和 4b 回话里的一致，另加放技能和打人的</summary>
    private static readonly (string Name, GIActions Action)[] Keys =
    [
        ("w", GIActions.MoveForward), ("s", GIActions.MoveBackward), ("a", GIActions.MoveLeft), ("d", GIActions.MoveRight),
        ("jump", GIActions.Jump), ("dash", GIActions.SprintMouse), ("x", GIActions.Drop), ("f", GIActions.PickUpOrInteract),
        ("attack", GIActions.NormalAttack), ("e", GIActions.ElementalSkill), ("q", GIActions.ElementalBurst),
    ];

    /// <summary>存到哪个目录</summary>
    private readonly string _root;

    /// <summary>看现在按着哪些键</summary>
    private readonly Func<IEnumerable<string>> _readKeys;

    /// <summary>画面在后台压缩，记事在任务线程，下面几项都要加锁</summary>
    private readonly object _gate = new();

    /// <summary>正在录的任务；没在录为空</summary>
    private Recording? _current;

    /// <summary>正在压缩的那一张：上一张没压完就跳过，不让画面排队</summary>
    private Task _encoding = Task.CompletedTask;

    /// <summary>上一张画面的时刻（秒）</summary>
    private double _lastAt = double.NegativeInfinity;

    /// <summary>跟着截图器收画面，出事存图报的事也记进来</summary>
    /// <param name="dispatcher">截图器</param>
    /// <param name="incidents">出事存图</param>
    public RunRecorder(TaskTriggerDispatcher dispatcher, IncidentRecorder incidents) : this(AppPaths.LogPath("recordings"), KeysDown)
    {
        dispatcher.FrameCaptured += frame => Add(frame, DropMap.Clock);
        incidents.Happened += (reason, place, details) => Note("incident", new { reason, place, details });
    }

    /// <summary>只指定目录和按键，画面由调用方送进来（单元测试用）</summary>
    /// <param name="root">存到哪个目录</param>
    /// <param name="readKeys">看现在按着哪些键</param>
    internal RunRecorder(string root, Func<IEnumerable<string>> readKeys) => (_root, _readKeys) = (root, readKeys);

    /// <summary>正在录</summary>
    public bool IsRecording => _current != null;

    /// <summary>开始录一个任务，返回的对象释放时停。建不了目录就不录，任务照跑</summary>
    /// <param name="run">这次运行的目录名，同一次运行的任务放在一起</param>
    /// <param name="node">任务名</param>
    /// <param name="type">任务类型</param>
    public IDisposable? Start(string run, string node, string type) => Start(run, node, type, DropMap.Clock);

    /// <summary>开始录一个任务，时刻由调用方给</summary>
    internal IDisposable? Start(string run, string node, string type, double seconds)
    {
        try
        {
            lock (_gate)
            {
                // 1. 上一个还没停的先停（任务一个接一个跑，正常不会碰到）
                Stop(_current);

                // 2. 按先后编号建目录
                var parent = Path.Combine(_root, SafeName(run));
                Directory.CreateDirectory(parent);
                var number = Directory.EnumerateDirectories(parent).Count() + 1;
                var recording = new Recording(Path.Combine(parent, $"{number:000}-{SafeName(node)}"), seconds);
                _current = recording;
                _lastAt = double.NegativeInfinity;

                // 3. 开头记下是哪个任务、几点
                Write("node", new { name = node, type, wall = DateTimeOffset.Now }, seconds);
                return new Session(this, recording);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TaskControl.Logger.LogWarning("[录像] 录不了：{Message}", e.Message);
            _current = null;
            return null;
        }
    }

    /// <summary>记一件事，没在录就不记</summary>
    /// <param name="kind">什么事：pos 走到哪、action 做动作、incident 出事</param>
    /// <param name="details">内容</param>
    public void Note(string kind, object details) => Note(kind, details, DropMap.Clock);

    /// <summary>记一件事，时刻由调用方给</summary>
    internal void Note(string kind, object details, double seconds)
    {
        lock (_gate)
        {
            Guard(() => Write(kind, details, seconds));
        }
    }

    /// <summary>收一张画面：缩小后交给后台压缩，不占用截图线程</summary>
    /// <param name="frame">画面，只在这次调用里有效</param>
    /// <param name="seconds">截图的时刻（秒）</param>
    internal void Add(Mat frame, double seconds)
    {
        if (_current is not { } recording || seconds - _lastAt < Interval || !_encoding.IsCompleted)
        {
            return;
        }

        _lastAt = seconds;
        var keys = _readKeys().ToArray();
        var small = new Mat();
        if (frame.Width > FrameWidth)
        {
            Cv2.Resize(frame, small, new Size(FrameWidth, FrameWidth * frame.Height / frame.Width), 0, 0, InterpolationFlags.Area);
        }
        else
        {
            frame.CopyTo(small);
        }

        _encoding = Task.Run(() => Keep(recording, small, keys, seconds));
    }

    /// <summary>等手上的这一张处理完（单元测试用）</summary>
    internal Task IdleAsync() => _encoding;

    /// <summary>压缩一张，写盘并记一行</summary>
    /// <param name="recording">截图时在录的任务</param>
    /// <param name="frame">缩小后的画面，这里释放</param>
    /// <param name="keys">截图时按着的键</param>
    /// <param name="seconds">截图的时刻（秒）</param>
    private void Keep(Recording recording, Mat frame, string[] keys, double seconds)
    {
        using (frame)
        {
            Cv2.ImEncode(".jpg", frame, out var jpeg, [(int)ImwriteFlags.JpegQuality, JpegQuality]);
            lock (_gate)
            {
                // 压缩时任务已经跑完：这一张不要了
                if (_current != recording)
                {
                    return;
                }

                Guard(() =>
                {
                    var file = $"{recording.Frames + 1:00000}.jpg";
                    File.WriteAllBytes(Path.Combine(recording.FrameDirectory, file), jpeg);
                    recording.Frames++;
                    Write("frame", new { file, keys }, seconds);
                });
            }
        }
    }

    /// <summary>写一行事件；调用方已加锁</summary>
    private void Write(string kind, object details, double seconds)
    {
        if (_current is not { } recording)
        {
            return;
        }

        var line = new JObject { ["t"] = Math.Round(seconds - recording.At, 3), ["k"] = kind };
        line.Merge(JObject.FromObject(details));
        recording.Events.WriteLine(line.ToString(Formatting.None));
    }

    /// <summary>写盘出错（多半是磁盘满了）就提醒一次，这个任务不再录，任务照跑；调用方已加锁</summary>
    private void Guard(Action write)
    {
        try
        {
            write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TaskControl.Logger.LogWarning("[录像] 写不进去，这个任务不再录：{Message}", e.Message);
            _current = null;
        }
    }

    /// <summary>停掉一个任务的录像，已经停了就不动；调用方已加锁</summary>
    private void Stop(Recording? recording)
    {
        if (recording == null || _current != recording)
        {
            return;
        }

        Guard(() =>
        {
            Write("end", new { frames = recording.Frames, wall = DateTimeOffset.Now }, DropMap.Clock);
            recording.Events.Dispose();
        });
        _current = null;
    }

    /// <summary>现在按着的键</summary>
    private static IEnumerable<string> KeysDown() =>
        Keys.Where(key => InputHub.Foreground.IsKeyDown(key.Action.ToActionKey().ToVK())).Select(key => key.Name);

    /// <summary>去掉目录名不允许的字符，太长的截短；末尾的点和空格 Windows 不认，也去掉</summary>
    private static string SafeName(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(text.Take(MaxNameLength).Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return name.TrimEnd('.', ' ');
    }

    /// <summary>一个任务的录像</summary>
    private sealed class Recording
    {
        /// <summary>建好目录，打开事件文件</summary>
        /// <param name="directory">存在哪</param>
        /// <param name="at">开始的时刻（秒）</param>
        public Recording(string directory, double at)
        {
            At = at;
            FrameDirectory = Path.Combine(directory, "frames");
            Directory.CreateDirectory(FrameDirectory);
            // 每行都落盘：BGI 半路被关掉也只丢最后一行
            Events = new StreamWriter(Path.Combine(directory, "events.jsonl")) { AutoFlush = true, NewLine = "\n" };
        }

        /// <summary>开始的时刻（秒）</summary>
        public double At { get; }

        /// <summary>画面存在哪</summary>
        public string FrameDirectory { get; }

        /// <summary>事件文件</summary>
        public StreamWriter Events { get; }

        /// <summary>存了几张</summary>
        public int Frames { get; set; }
    }

    /// <summary>一个任务录着的这一段，释放就停</summary>
    /// <param name="recorder">录像的那一个</param>
    /// <param name="recording">这个任务的录像</param>
    private sealed class Session(RunRecorder recorder, Recording recording) : IDisposable
    {
        /// <summary>停</summary>
        public void Dispose()
        {
            lock (recorder._gate)
            {
                recorder.Stop(recording);
            }
        }
    }
}
