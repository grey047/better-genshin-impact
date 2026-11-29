using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

public enum EnemyApproachAction { Stop, Observe, Turn, Forward }

public readonly record struct EnemyApproachStep(EnemyApproachAction Action, int Amount = 0);

/// <summary>
/// 普通血条的有限接近策略。血条高度只是沿用旧搜敌的远近启发式，不代表真实距离或命中。
/// 不用固定顶部血条或伤害数字引导前进；前进前要求连续两帧目标一致且已居中。
/// </summary>
public sealed class EnemyApproachTracker
{
    public const int MaximumForwardMilliseconds = 600;
    private Point? _previousTarget;
    private int _confirmations;
    private int _searchTurns;
    public int ForwardMilliseconds { get; private set; }
    public bool SeenTarget { get; private set; }

    public EnemyApproachStep Next(IReadOnlyList<Rect> bars, int width, int height)
    {
        if (ForwardMilliseconds >= MaximumForwardMilliseconds)
            return new(EnemyApproachAction.Stop);

        var scale = width / 1920d;
        var candidates = bars.Where(b => b.X > 200 * scale && b.Right < width - 300 * scale
            && b.Y >= 200 * scale && b.Bottom < height - 180 * scale
            && b.Width >= 12 * scale && b.Width <= 400 * scale
            && b.Height >= 3 * scale && b.Height <= 24 * scale && b.Width >= b.Height * 3).ToList();
        if (candidates.Count == 0)
        {
            _previousTarget = null;
            _confirmations = 0;
            return ++_searchTurns <= 4
                ? new(EnemyApproachAction.Turn, (int)(220 * scale))
                : new(EnemyApproachAction.Stop);
        }

        var aim = _previousTarget ?? new Point(width / 2, (int)(height * 480d / 1080));
        var target = candidates.MinBy(b => Math.Abs(b.X + b.Width / 2 - aim.X)
            + Math.Abs(b.Y + b.Height / 2 - aim.Y));
        var center = new Point(target.X + target.Width / 2, target.Y + target.Height / 2);
        _confirmations = _previousTarget is { } previous
            && Math.Abs(previous.X - center.X) <= 180 * scale
            && Math.Abs(previous.Y - center.Y) <= 80 * scale ? _confirmations + 1 : 1;
        _previousTarget = center;
        _searchTurns = 0;
        SeenTarget = true;

        var offset = center.X - width / 2;
        if (Math.Abs(offset) > 120 * scale)
            return new(EnemyApproachAction.Turn, (int)Math.Clamp(offset * 0.3, -160 * scale, 160 * scale));
        if (target.Height >= 7 * scale)
            return new(EnemyApproachAction.Stop);
        if (_confirmations < 2)
            return new(EnemyApproachAction.Observe);

        var pulse = Math.Min(150, MaximumForwardMilliseconds - ForwardMilliseconds);
        ForwardMilliseconds += pulse;
        return new(EnemyApproachAction.Forward, pulse);
    }
}

/// <summary>同步执行一个有时限的接近动作，只在显式 approach 指令的连段边界调用。</summary>
public static class EnemyApproach
{
    public static void Execute(GameRuntime runtime, string avatarName, double seconds, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var tracker = new EnemyApproachTracker();
        using var exclusive = AvatarRecognition.BeginExclusiveOperation();
        while (timer.Elapsed.TotalSeconds < seconds)
        {
            ct.ThrowIfCancellationRequested();
            EnemyApproachStep step;
            using (var capture = runtime.CaptureToRectArea())
            {
                if (!Bv.IsInMainUi(capture) && !Bv.IsInDomain(capture))
                    break;
                var bars = AvatarRecognition.FindBloodBars(runtime, capture)
                    .Select(b => new Rect(b.x, b.y, b.width, b.height)).ToList();
                step = tracker.Next(bars, capture.Width, capture.Height);
            }
            if (step.Action == EnemyApproachAction.Stop)
                break;
            if (step.Action == EnemyApproachAction.Turn)
            {
                InputHub.Foreground.Mouse.MoveMouseBy((int)(step.Amount * runtime.SystemInfo.DpiScale), 0);
            }
            else if (step.Action == EnemyApproachAction.Forward)
            {
                // 仅释放本次动作持有的前进键，不能在连段中 ReleaseAll。
                try
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                    var remaining = Math.Max(0, (int)((seconds - timer.Elapsed.TotalSeconds) * 1000));
                    runtime.Sleep(Math.Min(step.Amount, remaining), ct);
                }
                finally
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                }
            }
            // 按键/镜头响应及采集缓存刷新后才读取下一帧。
            runtime.Sleep(80, ct);
        }
        if (!tracker.SeenTarget)
            Logger.LogWarning("{Name} 接近目标：未找到可安全接近的普通血条，已结束本次有限搜索", avatarName);
        else
            Logger.LogInformation("{Name} 接近目标：本次前进预算使用 {Milliseconds} 毫秒", avatarName, tracker.ForwardMilliseconds);
        // 接敌诊断开启时记下本次接近的结果
        EngagementMonitor.Current?.Event("approach", new { avatar = avatarName, seen = tracker.SeenTarget, forwardMs = tracker.ForwardMilliseconds, elapsedMs = (int)timer.ElapsedMilliseconds });
    }
}
