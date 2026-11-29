using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.GameTask.Runtime;
using Compunet.YoloSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 战斗中的接敌监视。打开接敌辅助开关、或者日志目录下的 combat-debug.enabled 存在时启动：
/// 每秒约 4 次截图，跑小地图朝向、YOLO、颜色血条、伤害数字 + OCR 复核，喂给 <see cref="EngagementTracker"/>，
/// 最新判断由 <see cref="LastState"/> 提供给接敌辅助（步骤 3）。
/// 诊断开关文件存在时（步骤 2）还会写记录：在执行器报告的检查点（换人前、check 指令）记下"会怎么做"，同时记录命令起止和战斗结束检测结果。
/// 监视器本身不移动鼠标、不按键，与持续索敌互不干扰。
/// </summary>
public sealed class EngagementMonitor : IAsyncDisposable
{
    /// <summary>识别间隔（毫秒），约每秒 4 次</summary>
    private const int PeriodMs = 250;

    /// <summary>朝向置信度低于此值时，喂给接敌判断的朝向记为未知</summary>
    private const float MinYawConfidence = 0.5f;

    /// <summary>每帧最多用 OCR 复核的伤害数字行数（按面积从大到小）</summary>
    private const int MaxOcrLines = 3;

    /// <summary>当前战斗的监视器。同一时间只有一场战斗，接近命令、结束检测等没有监视器引用的地方通过它记录</summary>
    private static EngagementMonitor? _current;

    /// <summary>截图所用的运行环境</summary>
    private readonly GameRuntime _runtime;

    /// <summary>诊断记录；没有诊断开关文件时为 null，只识别不记录</summary>
    private readonly CombatDiagnostics? _diag;

    /// <summary>本场时钟，<see cref="EngagementState.Time"/> 和 <see cref="Now"/> 都用它</summary>
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>接敌判断（只在监视循环里调用）</summary>
    private readonly EngagementTracker _tracker = new();

    /// <summary>停止监视循环</summary>
    private readonly CancellationTokenSource _cts;

    /// <summary>监视循环任务</summary>
    private readonly Task _loop;

    /// <summary>最近一帧的判断结果，检查点读取</summary>
    private EngagementState? _lastState;

    /// <summary>已处理的帧数</summary>
    private int _frames;

    /// <summary>识别出错的帧数</summary>
    private int _errors;

    /// <summary>检查点上"会怎么做"不是"继续"的次数</summary>
    private int _wouldAct;

    /// <summary>单帧识别耗时（毫秒）的累计，用于结束时报告平均开销</summary>
    private double _totalTickMs;

    private EngagementMonitor(GameRuntime runtime, CombatDiagnostics? diag, CancellationToken ct)
    {
        _runtime = runtime;
        _diag = diag;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>当前战斗的监视器，没有时为 null</summary>
    public static EngagementMonitor? Current => Volatile.Read(ref _current);

    /// <summary>最近一帧的判断结果，还没识别出第一帧时为 null</summary>
    public EngagementState? LastState => Volatile.Read(ref _lastState);

    /// <summary>当前时间（秒，本场时钟），和 <see cref="EngagementState.Time"/> 可以直接相减</summary>
    public double Now => _clock.Elapsed.TotalSeconds;

    /// <summary>接敌判断的参数（远近阈值等）</summary>
    public EngagementTrackerOptions TrackerOptions => _tracker.Options;

    /// <summary>
    /// 打开接敌辅助、或者诊断开关文件存在时开始监视，否则返回 null
    /// </summary>
    /// <param name="runtime">截图所用的运行环境</param>
    /// <param name="executor">执行器（txt 或 json）</param>
    /// <param name="detail">开始记录的其他内容（策略、队伍等）</param>
    /// <param name="assistEnabled">本场是否打开了接敌辅助</param>
    /// <param name="ct">战斗的取消令牌</param>
    public static EngagementMonitor? TryStart(GameRuntime runtime, string executor, object detail, bool assistEnabled, CancellationToken ct)
    {
        var diag = CombatDiagnostics.TryStart(new { executor, assistEnabled, detail });
        if (diag == null && !assistEnabled)
        {
            return null;
        }

        var monitor = new EngagementMonitor(runtime, diag, ct);
        Volatile.Write(ref _current, monitor);
        if (diag != null)
        {
            Logger.LogInformation("[接敌诊断] 已开启：每秒约 4 次识别，记录在 {Directory}", CombatDiagnostics.OutputDirectory);
        }

        return monitor;
    }

    /// <summary>
    /// 检查点：记下当前判断和"会怎么做"。"会怎么做"不是继续时，同时写一行普通日志
    /// </summary>
    /// <param name="avatar">接下来出手的角色</param>
    /// <param name="reason">检查点类型（换人前、check 等）</param>
    public void Checkpoint(string avatar, string reason)
    {
        var state = Volatile.Read(ref _lastState);
        var decision = state == null ? null : EngagementDecision.Decide(state);
        if (_diag == null)
        {
            // 只开了接敌辅助、没开诊断：不写记录，也不写"会怎么做"的日志
            return;
        }

        _diag.Write("checkpoint", new { avatar, reason, state = Summarize(state), decision = decision == null ? null : new { action = decision.Action.ToString(), bearing = Round(decision.Bearing), decision.Reason } });
        if (decision is { Action: not (EngagementAction.Continue or EngagementAction.NoEnemy) })
        {
            Interlocked.Increment(ref _wouldAct);
            Logger.LogInformation("[接敌诊断] {Avatar} {Reason}：{Decision}（只记录，不执行）", avatar, reason, decision.Reason);
        }
    }

    /// <summary>记录一条命令开始</summary>
    /// <param name="avatar">角色</param>
    /// <param name="command">命令内容</param>
    public void CommandStart(string avatar, string command) => _diag?.Write("cmd", new { avatar, command, phase = "start" });

    /// <summary>记录一条命令结束</summary>
    /// <param name="avatar">角色</param>
    /// <param name="command">命令内容</param>
    public void CommandEnd(string avatar, string command) => _diag?.Write("cmd", new { avatar, command, phase = "end" });

    /// <summary>记录一次战斗结束检测的结果</summary>
    /// <param name="ended">是否判定战斗结束</param>
    public void FinishCheck(bool ended) => _diag?.Write("finishCheck", new { ended });

    /// <summary>记录其他事件（例如 approach 命令的结果、接敌辅助的动作）</summary>
    /// <param name="ev">事件类型</param>
    /// <param name="detail">内容</param>
    public void Event(string ev, object detail) => _diag?.Write(ev, detail);

    /// <summary>
    /// 结束监视：停止循环、写结束记录（超时、帧数、平均耗时、"会动作"次数）
    /// </summary>
    /// <param name="timeout">本场是否超时</param>
    public async Task StopAsync(bool timeout)
    {
        await _cts.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            // 监视循环意外退出：只记录，不能让它把战斗任务的结束变成失败
            Logger.LogWarning("[接敌诊断] 监视循环异常结束：{Message}", e.Message);
        }

        Interlocked.CompareExchange(ref _current, null, this);
        var frames = Volatile.Read(ref _frames);
        if (_diag == null)
        {
            return;
        }

        await _diag.FinishAsync(new
        {
            timeout,
            frames,
            errors = Volatile.Read(ref _errors),
            wouldAct = Volatile.Read(ref _wouldAct),
            avgTickMs = frames == 0 ? 0 : Math.Round(_totalTickMs / frames, 1),
        });
        Logger.LogInformation("[接敌诊断] 本场结束：识别 {Frames} 帧，平均每帧 {Ms:F0} 毫秒，检查点上会动作 {Count} 次",
            frames, frames == 0 ? 0 : _totalTickMs / frames, Volatile.Read(ref _wouldAct));
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            await StopAsync(false);
        }

        _cts.Dispose();
    }

    /// <summary>
    /// 监视循环：按间隔识别，单帧出错只记数，不影响战斗。
    /// 识别器建不起来（例如开了 YOLO 使用 ncnn 却没装模型，或加载模型时显存不够）时本场不做监视：
    /// 只记一条警告，LastState 一直为空，接敌辅助因此不动作，战斗照常进行
    /// </summary>
    private async Task LoopAsync()
    {
        BgiYoloPredictor? predictor = null;
        MiniMapPreprocessor? miniMap = null;
        DamageNumberVerifier verifier;
        try
        {
            predictor = App.ServiceProvider.GetRequiredService<BgiOnnxFactory>().CreateYoloPredictor(BgiOnnxModel.BgiWorld);
            miniMap = new MiniMapPreprocessor();
            verifier = new DamageNumberVerifier(OcrFactory.Paddle);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            predictor?.Dispose();
            miniMap?.Dispose();
            Logger.LogWarning("[接敌诊断] 识别器创建失败，本场不做接敌监视，接敌辅助也不会动作：{Message}", e.Message);
            _diag?.Write("monitorUnavailable", new { error = e.Message });
            return;
        }

        using var predictorScope = predictor;
        using var miniMapScope = miniMap;
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                Tick(predictor, miniMap, verifier);
            }
            catch (NormalEndException)
            {
                break;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (Interlocked.Increment(ref _errors) == 1)
                {
                    Logger.LogWarning("[接敌诊断] 识别出错（只记录第一次）：{Message}", e.Message);
                }
            }

            var spent = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            await Task.Delay(Math.Max(10, PeriodMs - (int)spent), token);
        }
    }

    /// <summary>识别一帧、更新判断、写记录</summary>
    private void Tick(BgiYoloPredictor predictor, MiniMapPreprocessor miniMap, DamageNumberVerifier verifier)
    {
        var started = Stopwatch.GetTimestamp();
        using var region = _runtime.CaptureToRectArea();
        var bgr = region.SrcMat;
        var captureMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        // 1. 小地图朝向（含置信度）
        float yawConfidence;
        using (var mini = new Mat(bgr, MapAssets.Get(bgr.Width, bgr.Height).MimiMapRect))
        {
            (_, yawConfidence) = miniMap.PredictRotationWithConfidence(mini);
        }

        var yaw = CameraOrientation.Compute(bgr);

        // 2. YOLO：直接调预测器，不经过 DetectBoxes，避免在遮罩窗口上画框
        var yoloStarted = Stopwatch.GetTimestamp();
        var yolo = predictor.Predictor.Detect(region.CacheImage)
            .Select(b => (Name: b.Name.Name, Confidence: b.Confidence, Rect: new Rect(b.Bounds.X, b.Bounds.Y, b.Bounds.Width, b.Bounds.Height)))
            .ToList();
        var yoloMs = Stopwatch.GetElapsedTime(yoloStarted).TotalMilliseconds;

        // 3. 首领血条和伤害数字（OCR 复核）。游戏内 OCR 跑在 CPU 上，每帧只复核面积最大的 MaxOcrLines 行，其余不算命中
        var boss = _tracker.FindBossBarWidth(CombatColorRecognition.FindBloodBars(bgr, new Rect(0, 0, bgr.Width, bgr.Height)));
        var ocrStarted = Stopwatch.GetTimestamp();
        var lines = CombatColorRecognition.MergeDamageNumberLines(
                CombatColorRecognition.FindDamageNumberBlobs(bgr, new Rect(450, 240, 1150, 660), 20))
            .OrderByDescending(line => line.Width * line.Height)
            .Select((line, index) => (Rect: line, Result: index < MaxOcrLines ? verifier.Verify(bgr, line) : (IsDamage: false, Text: "(未复核)")))
            .ToList();
        var ocrMs = Stopwatch.GetElapsedTime(ocrStarted).TotalMilliseconds;

        // 4. 接敌判断
        var t = Now;
        var state = _tracker.Update(new EngagementObservation(
            t,
            yawConfidence >= MinYawConfidence ? yaw : null,
            yolo.Where(b => b.Name == "health bar").Select(b => new EngagementBox(b.Rect, b.Confidence)).ToList(),
            yolo.Where(b => b.Name == "enemy identify").Select(b => new EngagementBox(b.Rect, b.Confidence)).ToList(),
            boss,
            lines.Where(l => l.Result.IsDamage).Select(l => l.Rect).ToList()));
        Volatile.Write(ref _lastState, state);
        var decision = EngagementDecision.Decide(state);

        // 5. 记录（截图按 0.5 秒间隔排队保存）；没开诊断时只统计帧数和耗时
        var tickMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Interlocked.Increment(ref _frames);
        _totalTickMs += tickMs;
        if (_diag == null)
        {
            return;
        }

        var image = _diag.TryQueueImage(bgr);
        _diag.Write("frame", new
        {
            image,
            ui = Bv.IsInMainUi(region) ? "main" : Bv.IsInDomain(region) ? "domain" : "other",
            yaw = Math.Round(yaw, 1),
            yawConf = Math.Round(yawConfidence, 3),
            yolo = yolo.Select(b => new object[] { b.Name, Math.Round(b.Confidence, 3), b.Rect.X, b.Rect.Y, b.Rect.Width, b.Rect.Height }),
            boss,
            dmg = lines.Select(l => new object[] { l.Rect.X, l.Rect.Y, l.Rect.Width, l.Rect.Height, l.Result.Text, l.Result.IsDamage }),
            state = Summarize(state),
            decision = decision.Action.ToString(),
            ms = new { capture = Math.Round(captureMs, 1), yolo = Math.Round(yoloMs, 1), ocr = Math.Round(ocrMs, 1), total = Math.Round(tickMs, 1) },
        });
    }

    /// <summary>判断结果写进记录时的精简形式</summary>
    private static object? Summarize(EngagementState? s) => s == null
        ? null
        : new
        {
            src = s.Source.ToString(),
            bearing = Round(s.Bearing),
            world = Round(s.WorldBearing),
            signal = s.EnemySignal,
            bossFight = s.BossFight,
            hasHit = s.HasHit,
            noProgress = Round(s.SecondsWithoutProgress),
            elevated = s.Elevated,
            bossMedian = s.BossBarMedian,
            quiet = Round(s.QuietSeconds),
            target = s.Target == null ? null : new { len = s.Target.Length, thick = s.Target.Thickness, elite = s.Target.Elite, reach = s.Target.InReach, world = Round(s.Target.WorldBearing), age = Math.Round(s.Time - s.Target.SeenTime, 2) },
            outOfReach = Round(s.OutOfReachSeconds),
            rotating = s.Rotating,
            indicatorWorld = Round(s.IndicatorWorldBearing),
        };

    /// <summary>保留一位小数</summary>
    private static double? Round(double? v) => v is { } x ? Math.Round(x, 1) : null;
}
