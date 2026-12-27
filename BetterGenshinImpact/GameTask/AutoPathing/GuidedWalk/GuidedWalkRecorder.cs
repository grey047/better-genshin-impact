using System;
using System.IO;
using System.Linq;
using System.Text;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;

/// <summary>
/// 记下一趟带路：每次提问的画面、位置、收到的方向，最后的结果。走没走通由前后位置就能算出来，事后直接当教材。
/// 放在日志目录下的 guided-walk-{进程号}\{这一趟的名字}：steps.jsonl 一次提问一行，画面按提问次数编号
/// </summary>
public sealed class GuidedWalkRecorder : IDisposable
{
    /// <summary>这一趟的目录</summary>
    private readonly string _directory;

    /// <summary>逐行写的记录</summary>
    private readonly StreamWriter _steps;

    /// <param name="run">这一趟的名字</param>
    public GuidedWalkRecorder(string run)
    {
        _directory = AppPaths.LogPath("guided-walk-" + Environment.ProcessId, run);
        Directory.CreateDirectory(_directory);
        _steps = new StreamWriter(Path.Combine(_directory, "steps.jsonl"), append: true, new UTF8Encoding(false)) { AutoFlush = true };
    }

    /// <summary>记一次提问和它的画面</summary>
    /// <param name="request">提问</param>
    public void Ask(GuidedWalkRequest request)
    {
        File.WriteAllBytes(Path.Combine(_directory, $"{request.Step:D4}.jpg"), request.Jpeg);
        Write(new
        {
            kind = "ask", why = request.Reason, step = request.Step, t = request.Time, pos = request.Position, pos_estimated = request.PositionEstimated,
            goal = request.Goal, route = request.Route,
            cam = request.Camera, held = request.HeldSeconds, bumps = request.Bumps, mode = request.Mode,
            hp = request.Health, fights = request.Fights, air = request.InAir, boxes = request.Boxes,
        });
    }

    /// <summary>记一次回答</summary>
    /// <param name="step">对应第几次提问</param>
    /// <param name="time">收到时离出发多少秒</param>
    /// <param name="answer">回答</param>
    public void Answer(int step, double time, GuidedWalkAnswer answer) => Write(new
    {
        kind = "answer", step, t = time, heading = answer.Heading, look = answer.Look, jump = answer.Jump, fight = answer.Fight, note = answer.Note,
    });

    /// <summary>记路上打的一场</summary>
    /// <param name="time">开打时离出发多少秒</param>
    /// <param name="reason">为什么打</param>
    /// <param name="seconds">打了多少秒</param>
    public void Fight(double time, string reason, double seconds) => Write(new { kind = "fight", t = time, reason, seconds });

    /// <summary>记结果</summary>
    /// <param name="result">结果</param>
    public void End(GuidedWalkResult result) => Write(new { kind = "end", result });

    /// <summary>去掉文件名不允许的字符，用作这一趟的名字</summary>
    /// <param name="text">路线名</param>
    public static string SafeName(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(text.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    /// <inheritdoc />
    public void Dispose() => _steps.Dispose();

    /// <summary>写一行；写不进去只提醒，不影响走路。提问在后台线程上记，其余在走路线程上记，所以加锁</summary>
    private void Write(object line)
    {
        try
        {
            lock (_steps)
            {
                _steps.WriteLine(JsonConvert.SerializeObject(line));
            }
        }
        catch (IOException e)
        {
            TaskControl.Logger.LogWarning("[带路] 记录写不进去：{Message}", e.Message);
        }
    }
}
