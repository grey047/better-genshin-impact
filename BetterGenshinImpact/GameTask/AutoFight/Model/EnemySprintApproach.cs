using BetterGenshinImpact.GameTask.Runtime;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

public enum SprintApproachAction { Observe, Turn, Sprint, Stop }
public readonly record struct SprintApproachDecision(SprintApproachAction Action, string Reason, int Turn = 0, Rect? Target = null);

/// <summary>Optional bounded approach; pixel heuristics never prove attack range or damage.</summary>
public sealed class SprintApproachTracker
{
    private Rect? _previous;
    private Rect? _beforePulse;
    private int _confirmations;
    private int _missing;
    private int _searchTurns;
    private bool _seen;
    public int Pulses { get; private set; }

    public void PulseCompleted(Rect target)
    {
        Pulses++;
        _beforePulse = target;
        _previous = null;
        _confirmations = 0;
    }

    public SprintApproachDecision Next(IReadOnlyList<Rect> bars, int width, int height)
    {
        if (width <= 0 || height <= 0) return new(SprintApproachAction.Stop, "InvalidFrame");
        var sx = width / 1920d;
        var sy = height / 1080d;
        var candidates = bars.Where(b => b.X > 200 * sx && b.Right < width - 300 * sx
            && b.Y >= 200 * sy && b.Bottom < height - 180 * sy
            && b.Width >= 12 * sx && b.Width <= 400 * sx
            && b.Height >= 3 * sy && b.Height <= 24 * sy && b.Width >= b.Height * 3).ToList();
        if (candidates.Count == 0)
        {
            _previous = null;
            _confirmations = 0;
            if (++_missing < 3) return new(SprintApproachAction.Observe, "MissingGrace");
            if (_seen) return new(SprintApproachAction.Stop, "TargetLost");
            if (++_searchTurns > 3) return new(SprintApproachAction.Stop, "NoTarget");
            _missing = 0;
            return new(SprintApproachAction.Turn, "Search", (int)(180 * sx));
        }

        _seen = true;
        _missing = 0;
        var anchor = _previous ?? _beforePulse;
        // A confirmed target cannot silently become an unrelated bar after a dash.
        if (anchor is { } last)
            candidates = candidates.Where(b => Math.Abs(Cx(b) - Cx(last)) <= 220 * sx
                && Math.Abs(b.Y - last.Y) <= 160 * sy).ToList();
        if (candidates.Count == 0) return new(SprintApproachAction.Stop, "TargetChanged");
        var aimX = anchor is { } a ? Cx(a) : width / 2d;
        var aimY = anchor?.Y ?? height * .45;
        var target = candidates.MinBy(b => Math.Abs(Cx(b) - aimX) + Math.Abs(b.Y - aimY));
        _confirmations = _previous is { } p && Math.Abs(Cx(p) - Cx(target)) <= 100 * sx
            && Math.Abs(p.Y - target.Y) <= 70 * sy ? _confirmations + 1 : 1;
        _previous = target;
        var offset = Cx(target) - width / 2d;
        if (Math.Abs(offset) > 90 * sx)
        {
            _confirmations = 0;
            return new(SprintApproachAction.Turn, "Align", (int)Math.Clamp(offset * .25, -140 * sx, 140 * sx), target);
        }
        if (_confirmations < 2) return new(SprintApproachAction.Observe, "Confirm", Target: target);
        // Thick bars alone no longer stop a distant approach. Still only a heuristic.
        if (target.Height >= 7 * sy && target.Y >= height * .52)
            return new(SprintApproachAction.Stop, "NearHeuristic", Target: target);
        if (_beforePulse is { } prior && Math.Abs(Cx(target) - Cx(prior)) < 6 * sx
            && Math.Abs(target.Y - prior.Y) < 6 * sy && Math.Abs(target.Height - prior.Height) < 2 * sy)
            return new(SprintApproachAction.Stop, "NoVisualProgress", Target: target);
        if (Pulses >= 2) return new(SprintApproachAction.Stop, "PulseLimit", Target: target);
        return new(SprintApproachAction.Sprint, "ConfirmedAligned", Target: target);
    }

    private static double Cx(Rect r) => r.X + r.Width / 2d;
}

/// <summary>Own only forward/sprint keys; never wait on focus recovery while holding them.</summary>
public static class SprintApproachInput
{
    public static bool Pulse(Action<GIActions, KeyType> send, Action<int, CancellationToken> wait,
        Func<int> remainingMs, Func<bool> canMove, CancellationToken ct)
    {
        var forward = false;
        var sprint = false;
        bool WaitPart(int duration)
        {
            while (duration > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (!canMove() || remainingMs() <= 0) return false;
                var slice = Math.Min(20, Math.Min(duration, remainingMs()));
                wait(slice, ct);
                duration -= slice;
            }
            ct.ThrowIfCancellationRequested();
            return canMove() && remainingMs() > 0;
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!canMove() || remainingMs() < 250) return false;
            forward = true;
            send(GIActions.MoveForward, KeyType.KeyDown);
            if (!WaitPart(50)) return false; // Establish direction before sprint.
            sprint = true;
            send(GIActions.SprintKeyboard, KeyType.KeyDown);
            return WaitPart(200);
        }
        finally
        {
            try { if (sprint) send(GIActions.SprintKeyboard, KeyType.KeyUp); }
            finally { if (forward) send(GIActions.MoveForward, KeyType.KeyUp); }
        }
    }
}

public static class EnemySprintApproach
{
    public static void Execute(GameRuntime runtime, string avatarName, double seconds, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var tracker = new SprintApproachTracker();
        var reason = "BudgetExhausted";
        using var exclusive = AvatarRecognition.BeginExclusiveOperation();
        int Remaining() => Math.Max(0, (int)(seconds * 1000 - timer.Elapsed.TotalMilliseconds));
        bool CanMove() => !RunnerContext.Instance.IsSuspend
            && (runtime.Window is { RequiresForeground: false }
                || runtime.Window.IsForeground);
        void Wait(int ms, CancellationToken token)
        {
            if (token.WaitHandle.WaitOne(ms)) token.ThrowIfCancellationRequested();
        }
        try
        {
            while (Remaining() > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (!CanMove()) { reason = "FocusLostOrPaused"; break; }
                SprintApproachDecision step;
                using (var frame = runtime.CaptureToRectArea())
                {
                    if (!Bv.IsInMainUi(frame) && !Bv.IsInDomain(frame)) { reason = "NotCombatUi"; break; }
                    var bars = AvatarRecognition.FindBloodBars(runtime, frame).Select(b => new Rect(b.x, b.y, b.width, b.height)).ToList();
                    step = tracker.Next(bars, frame.Width, frame.Height);
                }
                Logger.LogInformation("[COMBAT_APPROACH] {Avatar} action={Action} reason={Reason} target={Target} remainingMs={Remaining}",
                    avatarName, step.Action, step.Reason, step.Target, Remaining());
                // Inference may have consumed the remaining budget or focus may have changed.
                if (Remaining() <= 0) break;
                if (!CanMove()) { reason = "FocusLostOrPaused"; break; }
                if (step.Action == SprintApproachAction.Stop) { reason = step.Reason; break; }
                if (step.Action == SprintApproachAction.Turn)
                    InputHub.Foreground.Mouse.MoveMouseBy((int)(step.Turn * runtime.SystemInfo.DpiScale), 0);
                if (step.Action == SprintApproachAction.Sprint)
                {
                    var completed = SprintApproachInput.Pulse(
                        (action, type) =>
                        {
                            InputHub.Foreground.SimulateAction(action, type);
                            Logger.LogDebug("[COMBAT_APPROACH_INPUT] {Avatar} action={Action} type={Type} elapsedMs={Elapsed:F0}",
                                avatarName, action, type, timer.Elapsed.TotalMilliseconds);
                        }, Wait, Remaining, CanMove, ct);
                    if (!completed) { reason = CanMove() ? "BudgetExhausted" : "FocusLostOrPaused"; break; }
                    tracker.PulseCompleted(step.Target!.Value);
                    Logger.LogInformation("[COMBAT_APPROACH] {Avatar} sprintPulse={Pulse} requestedForwardMs=250 requestedSprintMs=200 keysReleased=true", avatarName, tracker.Pulses);
                }
                Wait(Math.Min(100, Remaining()), ct); // No owned movement key is held while observing.
            }
        }
        catch (OperationCanceledException) { reason = "Cancelled"; throw; }
        catch { reason = "Error"; throw; }
        finally
        {
            Logger.LogInformation("[COMBAT_APPROACH] {Avatar} end={Reason} pulses={Pulses} elapsedMs={Elapsed:F0}; 接近结束不代表已进入攻击范围",
                avatarName, reason, tracker.Pulses, timer.Elapsed.TotalMilliseconds);
            // 接敌诊断开启时记下本次冲刺接近的结果
            EngagementMonitor.Current?.Event("approach", new { avatar = avatarName, sprint = true, reason, pulses = tracker.Pulses, elapsedMs = (int)timer.ElapsedMilliseconds });
        }
    }
}
