using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPick;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service;
using Compunet.YoloSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
/// 配了怪物/玩家模型（<see cref="AutoFightConfig.EnemyBodyModelPath"/>）且开着诊断时，每帧多跑一次该模型，框写进记录（影子记录）；
/// 再打开 <see cref="AutoFightConfig.EnemyBodyAssistEnabled"/> 时（不要求诊断），框也喂给接敌判断：既没有可用血条也没有箭头时，按模型看到的怪转向；
/// 模型框分不出远近，不冲过去、也不拦"已结束"（2026-12-08 用户同意接入方向，在至冬实测）。
/// </summary>
public sealed class EngagementMonitor : IAsyncDisposable
{
    /// <summary>识别间隔（毫秒），约每秒 4 次</summary>
    private const int PeriodMs = 250;

    /// <summary>朝向置信度低于此值时，喂给接敌判断的朝向记为未知</summary>
    private const float MinYawConfidence = 0.5f;

    /// <summary>每帧最多用 OCR 复核的伤害数字行数（按面积从大到小）</summary>
    private const int MaxOcrLines = 3;

    /// <summary>相邻两帧（约 0.25 秒）视野朝向差在这以内（度）算稳定帧，掉落物地图只用稳定帧记线</summary>
    private const double SteadyYawDegrees = 5;

    /// <summary>当前战斗的监视器。同一时间只有一场战斗，接近命令、结束检测等没有监视器引用的地方通过它记录</summary>
    private static EngagementMonitor? _current;

    /// <summary>截图所用的运行环境</summary>
    private readonly GameRuntime _runtime;

    /// <summary>诊断记录；没有诊断开关文件时为 null，只识别不记录</summary>
    private readonly CombatDiagnostics? _diag;

    /// <summary>本场时钟，<see cref="EngagementState.Time"/> 和 <see cref="Now"/> 都用它</summary>
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>接敌判断（只在监视循环里调用）</summary>
    private readonly EngagementTracker _tracker;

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

    /// <summary>掉落物地图用的人物定位；不是从寻路进的战斗为 null，不建地图</summary>
    private readonly PickupLocator? _locator;

    /// <summary>上一帧的视野朝向（置信度够时），判断稳定帧用</summary>
    private double? _previousYaw;

    /// <summary>怪物/玩家模型的检测阈值：比 YoloSharp 默认的 0.3 略低，记录里带着置信度，离线分析时再按需要筛</summary>
    private static readonly YoloConfiguration BodyDetectConfig = new() { Confidence = 0.25f };

    /// <summary>怪物/玩家模型的后台加载；没开诊断也没开"怪物模型参与接敌判断"、或没配模型时为 null，加载失败时结果为 null</summary>
    private Task<BgiYoloPredictor?>? _bodyLoad;

    /// <summary>怪物/玩家模型识别出错的帧数</summary>
    private int _bodyErrors;

    /// <summary>本场怪物/玩家模型的框是否喂给接敌判断（开了"怪物模型参与接敌判断"、也配了模型路径）</summary>
    private readonly bool _bodyAssist;

    /// <summary>最近一次战斗结束检测的结果（游戏自己的判断），还没检测过时为 null</summary>
    private EngagementGameVerdict? _lastVerdict;

    /// <summary>敌人表（第 1 步：每只怪一条记录，只在监视循环里更新）</summary>
    private readonly EnemyTable _table;

    /// <summary>最近一帧的敌人表，还没识别出第一帧时为 null</summary>
    private EnemyTableSnapshot? _lastTable;

    /// <summary>盯怪：一次只盯一只，持续索敌和找怪按它转（只在监视循环里更新）</summary>
    private readonly EnemyFocus _focus = new();

    /// <summary>最近一帧盯住的怪，没有可盯的时为 null</summary>
    private EnemyFocusTarget? _lastFocus;

    /// <summary>移动规则（第 3 步）：每帧判断要不要按住前进、要不要冲一下；开关关着时只记录（只在监视循环里更新，走不通的方向可由执行器加）</summary>
    private readonly CombatMovePolicy _move;

    /// <summary>移动规则需要的在场角色情况，由 <see cref="CombatMover"/> 更新</summary>
    private CombatMoveContext _moveContext = new(null, false, false);

    /// <summary>最近一帧移动规则的判断，还没识别出第一帧时为 null</summary>
    private CombatMoveDecision? _lastMove;

    /// <summary>人物定位的后台循环（小地图特征匹配），不是从寻路进的战斗为 null</summary>
    private readonly Task? _locateLoop;

    /// <summary>后台定位最近一次的结果，没有时为 null</summary>
    private LocatorFix? _fix;

    /// <summary>后台定位出错的次数</summary>
    private int _locateErrors;

    /// <summary>每帧最多用 OCR 复核的白色（物理）伤害数字行数，只做影子记录</summary>
    private const int MaxPhysicalOcrLines = 1;

    /// <summary>掉落物地图用的定位结果最多比截图早多久（秒）还能用：战斗里人物每秒最多走 4～5 米，再旧位置就偏了</summary>
    private const double MaxFixAgeSeconds = 0.4;

    /// <summary>
    /// 后台定位的一次结果
    /// </summary>
    /// <param name="Time">截图时刻（本场时钟）</param>
    /// <param name="Position">人物位置（游戏坐标）</param>
    private sealed record LocatorFix(double Time, MapPoint Position);

    private EngagementMonitor(GameRuntime runtime, CombatDiagnostics? diag, PickupLocator? locator, DropMap? dropMap, bool bodyAssistEnabled,
        EngagementTrackerOptions trackerOptions, CancellationToken ct)
    {
        _runtime = runtime;
        _tracker = new EngagementTracker(trackerOptions);
        _diag = diag;
        _locator = locator;
        // 开关跟着本场任务参数（可按计划分组设置），模型路径是全局的
        _bodyAssist = bodyAssistEnabled && !string.IsNullOrWhiteSpace(ConfigService.Config?.AutoFightConfig.EnemyBodyModelPath);
        DropMap = locator == null ? null : dropMap ?? new DropMap();
        _table = new EnemyTable(trackerOptions);
        _move = new CombatMovePolicy(trackerOptions);
        Arbiter = new CombatStateArbiter(Now);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(LoopAsync);
        // 小地图定位单独一个循环：全图匹配在至冬要 10 秒左右，原来在监视循环里同步做，这期间接敌判断、镜头控制、找怪全部停摆
        _locateLoop = locator == null ? null : Task.Run(LocateLoopAsync);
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
    /// 战斗状态判断（第 2 步）：从敌人表看还有没有已仇恨的怪，决定什么时候按 L 确认。
    /// 一直在算（写进诊断记录）；本场开了"按战斗状态确认结束"时执行器按它决定什么时候按 L
    /// </summary>
    public CombatStateArbiter Arbiter { get; }

    /// <summary>最近一帧的敌人表，还没识别出第一帧时为 null</summary>
    public EnemyTableSnapshot? LastTable => Volatile.Read(ref _lastTable);

    /// <summary>
    /// 最近一帧盯住的怪（世界方位），没有可盯的时为 null。持续索敌和找怪都朝它转，规则见 <see cref="EnemyFocus"/>
    /// </summary>
    public EnemyFocusTarget? Focus => Volatile.Read(ref _lastFocus);

    /// <summary>最近一帧移动规则的判断（要不要按住前进、要不要冲一下），还没识别出第一帧时为 null，规则见 <see cref="CombatMovePolicy"/></summary>
    public CombatMoveDecision? Move => Volatile.Read(ref _lastMove);

    /// <summary>本场移动规则（读次数、记走不通的方向）</summary>
    public CombatMovePolicy MovePolicy => _move;

    /// <summary>更新移动规则需要的在场角色情况（执行器线程调用，下一帧生效）</summary>
    /// <param name="context">在场角色能不能走近、能不能冲刺，角色是不是真的在走</param>
    public void SetMoveContext(CombatMoveContext context) => Volatile.Write(ref _moveContext, context);

    /// <summary>
    /// 最近一次战斗结束检测的结果（按 L 打不开编队界面就是游戏还在战斗中），时间用本场时钟；还没检测过时为 null。
    /// 执行器自己的检测、check 指令和接敌辅助的提前检测都会更新它
    /// </summary>
    public EngagementGameVerdict? LastGameVerdict => Volatile.Read(ref _lastVerdict);

    /// <summary>战后扫描先看的方向：最后一次看到敌人之前几秒的世界方位（按 20° 聚簇，最近的在前）</summary>
    private const double FinalEnemyBearingWindow = 6;

    /// <summary>
    /// 本场最后几秒看到敌人的世界方位（度，最近的在前），即"怪大概死在哪"，供战后扫描先朝这些方向看。
    /// <see cref="StopAsync"/> 之后才有值，之前和没看到过敌人时为空
    /// </summary>
    public IReadOnlyList<double> FinalEnemyWorldBearings { get; private set; } = [];

    /// <summary>
    /// 战斗中边打边记的掉落物地图（只看不动键鼠，战后拾取接着用）。只在监视循环里写，<see cref="StopAsync"/> 之后才能读；
    /// 不是从寻路进的战斗（没有地图名）为 null
    /// </summary>
    public DropMap? DropMap { get; }

    /// <summary>
    /// 打开接敌辅助、或者诊断开关文件存在时开始监视，否则返回 null
    /// </summary>
    /// <param name="runtime">截图所用的运行环境</param>
    /// <param name="executor">执行器（txt 或 json）</param>
    /// <param name="detail">开始记录的其他内容（策略、队伍等）</param>
    /// <param name="assistEnabled">本场是否打开了接敌辅助</param>
    /// <param name="bodyAssistEnabled">本场是否打开了"怪物模型参与接敌判断"（还要配了怪物模型路径才生效）</param>
    /// <param name="ct">战斗的取消令牌</param>
    /// <param name="locator">掉落物地图用的人物定位，为 null 时不建地图</param>
    /// <param name="normalReachLength">小怪血条长到多少算够得着（像素，1080P），可按计划分组设置</param>
    /// <param name="dropMap">寻路这一段路线共用的掉落物地图，接着往里记；为 null 时本场新建一张</param>
    public static EngagementMonitor? TryStart(GameRuntime runtime, string executor, object detail, bool assistEnabled, bool bodyAssistEnabled,
        CancellationToken ct, PickupLocator? locator = null, int normalReachLength = 60, DropMap? dropMap = null)
    {
        var trackerOptions = new EngagementTrackerOptions { NormalReachLength = normalReachLength };
        var diag = CombatDiagnostics.TryStart(new { executor, assistEnabled, bodyAssistEnabled, normalReachLength, detail });
        if (diag == null && !assistEnabled)
        {
            return null;
        }

        var monitor = new EngagementMonitor(runtime, diag, locator, dropMap, bodyAssistEnabled, trackerOptions, ct);
        Volatile.Write(ref _current, monitor);
        if (diag != null)
        {
            Logger.LogInformation("[接敌诊断] 已开启：每秒约 4 次识别，记录在 {Directory}", CombatDiagnostics.OutputDirectory);
        }

        if (monitor._bodyAssist)
        {
            Logger.LogInformation("[接敌诊断] 怪物模型参与接敌判断：没有血条也没有箭头时，按模型看到的怪转向");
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
    /// <param name="gameJudged">
    /// 是不是游戏自己的判断（按 L 打开编队界面看了结果）。开战阻断期、敌人可见跳过、转圈找敌返回的"没结束"不是，
    /// 只写记录，不作为 <see cref="LastGameVerdict"/>
    /// </param>
    public void FinishCheck(bool ended, bool gameJudged = true)
    {
        if (gameJudged)
        {
            var now = Now;
            Volatile.Write(ref _lastVerdict, new EngagementGameVerdict(now, ended));
            Arbiter.OnVerdict(now, ended);
        }

        _diag?.Write("finishCheck", new { ended, gameJudged });
    }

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

        if (_locateLoop != null)
        {
            try
            {
                await _locateLoop;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "[接敌诊断] 定位循环异常结束");
            }
        }

        Interlocked.CompareExchange(ref _current, null, this);

        // 监视循环已经停了，这里读接敌判断不会和循环同时访问
        var deaths = _table.DeathBearings();
        if (deaths.Count > 0)
        {
            Logger.LogInformation("[敌人表] 判为死亡 {Count} 只，方位：{Bearings}", deaths.Count, string.Join("、", deaths.Select(b => $"{b:F0}°")));
        }

        FinalEnemyWorldBearings = _tracker.FinalEnemyWorldBearings(FinalEnemyBearingWindow);
        if (FinalEnemyWorldBearings.Count > 0)
        {
            Logger.LogInformation("[接敌诊断] 怪最后出现的方向：{Bearings}",
                string.Join("、", FinalEnemyWorldBearings.Select(b => $"{b:F0}°")));
        }

        if (DropMap != null)
        {
            Logger.LogInformation("[掉落物地图] 战斗中{Summary}", DropMap.Describe());
        }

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
            bodyErrors = Volatile.Read(ref _bodyErrors),
            locateErrors = Volatile.Read(ref _locateErrors),
            deaths = deaths.Select(b => Math.Round(b, 1)),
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
        _bodyLoad = _diag == null && !_bodyAssist ? null : StartBodyModelLoad();
        var token = _cts.Token;
        try
        {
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
        finally
        {
            // 不等后台加载结束：加载完后自己释放，免得很短的战斗在这里多等（加载不会抛异常，失败时结果为 null）
            _bodyLoad?.ContinueWith(t => t.Result?.Dispose(), TaskScheduler.Default);
        }
    }

    /// <summary>
    /// 人物定位循环：按监视的间隔截图、在小地图上定位，最近一次结果给监视帧建掉落物地图用。
    /// 全图匹配慢的时候只有这个循环停住，监视循环照常每秒 4 帧
    /// </summary>
    private async Task LocateLoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var t = Now;
                using var region = _runtime.CaptureToRectArea();
                if (_locator!.Locate(region) is { } position)
                {
                    Volatile.Write(ref _fix, new LocatorFix(t, position));
                }
            }
            catch (NormalEndException)
            {
                break;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (Interlocked.Increment(ref _locateErrors) == 1)
                {
                    Logger.LogDebug(e, "[接敌诊断] 人物定位出错（只记录第一次）");
                }
            }

            var spent = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            await Task.Delay(Math.Max(10, PeriodMs - (int)spent), token);
        }
    }

    /// <summary>
    /// 后台加载怪物/玩家模型（影子记录和"怪物模型参与接敌判断"用）。加载期间监视照常进行，加载好之前的帧没有身体框。
    /// 没配路径时返回 null；文件不存在或加载失败时记一条警告，结果为 null，不影响监视
    /// </summary>
    private Task<BgiYoloPredictor?>? StartBodyModelLoad()
    {
        var configured = ConfigService.Config?.AutoFightConfig.EnemyBodyModelPath;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        var path = Global.Absolute(configured.Trim());
        return Task.Run<BgiYoloPredictor?>(() =>
        {
            BgiYoloPredictor? predictor = null;
            try
            {
                if (!File.Exists(path))
                {
                    throw new FileNotFoundException("模型文件不存在", path);
                }

                // 不是内置登记的模型，固定走 ONNX Runtime（与脚本自定义模型相同）
                predictor = App.ServiceProvider.GetRequiredService<BgiOnnxFactory>().CreateYoloPredictor(new BgiOnnxModel("EnemyBody", path));
                // 在后台就把推理会话建好，不占监视循环的时间
                _ = predictor.Predictor;
                return predictor;
            }
            catch (Exception e)
            {
                predictor?.Dispose();
                Logger.LogWarning("[接敌诊断] 怪物/玩家模型 {Path} 加载失败，本场不用身体框：{Message}", path, e.Message);
                _diag?.Write("bodyModelUnavailable", new { path, error = e.Message });
                return null;
            }
        });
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
        var redBars = CombatColorRecognition.FindBloodBars(bgr, new Rect(0, 0, bgr.Width, bgr.Height));
        var boss = _tracker.FindBossBarWidth(redBars);
        var closeUp = CombatColorRecognition.FindCloseUpBar(redBars);
        var ocrStarted = Stopwatch.GetTimestamp();
        var lines = CombatColorRecognition.MergeDamageNumberLines(
                CombatColorRecognition.FindDamageNumberBlobs(bgr, new Rect(450, 240, 1150, 660), 20))
            .OrderByDescending(line => line.Width * line.Height)
            .Select((line, index) => (Rect: line, Result: index < MaxOcrLines ? verifier.Verify(bgr, line) : (IsDamage: false, Text: "(未复核)")))
            .ToList();
        // 3.5 伤害数字分前台后台的准备（影子记录）：每行记下主色；另找白色（物理）伤害数字——元素色里没有白色，
        //     普攻、重击的物理伤害一直没被当成命中（钟离站场普攻打出的全是白字），而后台召唤物的元素伤害一直算命中
        var lineColors = lines.Select(l => CombatColorRecognition.DominantDamageColor(bgr, l.Rect)).ToList();
        var physical = CombatColorRecognition.MergeDamageNumberLines(CombatColorRecognition.FindWhiteNumberBlobs(bgr, new Rect(450, 240, 1150, 660)))
            .Where(line => line.Width >= line.Height * 1.2)
            .OrderByDescending(line => line.Width * line.Height)
            .Select((line, index) => (Rect: line, Result: index < MaxPhysicalOcrLines ? verifier.Verify(bgr, line) : (IsDamage: false, Text: "(未复核)")))
            .ToList();
        var ocrMs = Stopwatch.GetElapsedTime(ocrStarted).TotalMilliseconds;

        // 4. 掉落物地图：稳定帧里看到的光柱一件一条记下来，自动拾取按过 F 就划掉身边最近的。战斗中俯仰不知道，远近只按框高估，算粗看。
        //    人物位置取后台定位循环最近的结果（截图时刻相差不超过 MaxFixAgeSeconds），不在这里同步定位
        var steady = yawConfidence >= MinYawConfidence && _previousYaw is { } before && Math.Abs(DropMap.Wrap180(yaw - before)) <= SteadyYawDegrees;
        _previousYaw = yawConfidence >= MinYawConfidence ? yaw : null;
        var captureTime = Now - Stopwatch.GetElapsedTime(started).TotalSeconds;
        MapPoint? position = Volatile.Read(ref _fix) is { } fix && Math.Abs(captureTime - fix.Time) <= MaxFixAgeSeconds ? fix.Position : null;
        var drops = 0;
        if (DropMap != null && position is { } here)
        {
            var time = DropMap.Clock;
            DropMap.OnInteractions(here, AutoPickTrigger.InteractionCount, time);
            if (steady)
            {
                var sights = yolo.Where(b => b.Name == "drops" && b.Rect.Bottom * 1080.0 / bgr.Height >= 100)
                    .Select(b => DropMap.Sight(b.Rect, bgr.Width, bgr.Height, null))
                    .ToList();
                drops = sights.Count;
                DropMap.Observe(here, yaw, sights, time, rough: true, looking: false);
            }
        }

        // 5. 怪物/玩家模型：开着诊断（影子记录）或开了"怪物模型参与接敌判断"、后台加载好以后才跑
        List<(string Name, float Confidence, Rect Rect)>? body = null;
        double? bodyMs = null;
        if (_bodyLoad is { IsCompletedSuccessfully: true, Result: { } bodyPredictor })
        {
            var bodyStarted = Stopwatch.GetTimestamp();
            try
            {
                body = bodyPredictor.Predictor.Detect(region.CacheImage, BodyDetectConfig)
                    .Select(b => (Name: b.Name.Name, Confidence: b.Confidence, Rect: new Rect(b.Bounds.X, b.Bounds.Y, b.Bounds.Width, b.Bounds.Height)))
                    .ToList();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (Interlocked.Increment(ref _bodyErrors) == 1)
                {
                    Logger.LogWarning("[接敌诊断] 怪物/玩家模型识别出错（只记录第一次）：{Message}", e.Message);
                }
            }

            bodyMs = Stopwatch.GetElapsedTime(bodyStarted).TotalMilliseconds;
        }

        // 6. 接敌判断：怪物框只有开了"怪物模型参与接敌判断"时才喂进去；玩家框模型跑了就喂，持续索敌按它管镜头俯仰。
        //    敌人表模型跑了就用怪物框（影子记录；只有模型看到的怪不算已仇恨，不影响收尾）
        var t = Now;
        var observation = new EngagementObservation(
            t,
            yawConfidence >= MinYawConfidence ? yaw : null,
            yolo.Where(b => b.Name == "health bar").Select(b => new EngagementBox(b.Rect, b.Confidence)).ToList(),
            yolo.Where(b => b.Name == "enemy identify").Select(b => new EngagementBox(b.Rect, b.Confidence)).ToList(),
            boss,
            lines.Where(l => l.Result.IsDamage).Select(l => l.Rect).ToList(),
            body?.Where(b => b.Name == "enemy").Select(b => new EngagementBox(b.Rect, b.Confidence)).ToList(),
            body?.Where(b => b.Name == "player").Select(b => new EngagementBox(b.Rect, b.Confidence)).ToList(),
            closeUp);
        var state = _tracker.Update(_bodyAssist ? observation : observation with { Enemies = null });
        // 截图时刻：识别要花时间，镜头控制按截图时刻判断"这一帧是不是动镜头之后截的"；
        // 是否在主界面：大招动画里角色被动画镜头放大、或者看不到，镜头控制要跳过这些帧
        var ui = Bv.IsInMainUi(region) ? "main" : Bv.IsInDomain(region) ? "domain" : "other";
        state = state with { CaptureTime = t - Stopwatch.GetElapsedTime(started).TotalSeconds, MainUi = ui != "other" };
        Volatile.Write(ref _lastState, state);
        var decision = EngagementDecision.Decide(state);

        // 6.5 敌人表和战斗状态（第 1、2 步）：每帧都算，写进记录；执行器开了"按战斗状态确认结束"时按它决定什么时候按 L
        var table = _table.Update(new EnemyTableInput(observation, state.MainUi, state.Rotating));
        Volatile.Write(ref _lastTable, table);
        Arbiter.Observe(table, state.MainUi);
        // 盯怪：按敌人表选定一只、找过了没找到才换下一只
        var focus = _focus.Update(table, observation.CameraYaw, state.MainUi);
        Volatile.Write(ref _lastFocus, focus);
        // 移动规则：朝盯住的怪走不走、冲不冲；开关关着时也算，只写进记录
        var move = _move.Update(table, focus, observation.CameraYaw, state.Player, state.MainUi, Volatile.Read(ref _moveContext));
        Volatile.Write(ref _lastMove, move);

        // 7. 记录（截图按 0.5 秒间隔排队保存）；没开诊断时只统计帧数和耗时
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
            ui,
            yaw = Math.Round(yaw, 1),
            yawConf = Math.Round(yawConfidence, 3),
            pos = position is { } p ? new[] { Math.Round(p.X, 1), Math.Round(p.Y, 1) } : null,
            steady,
            drops,
            dropSpots = DropMap?.Spots.Count,
            yolo = yolo.Select(b => new object[] { b.Name, Math.Round(b.Confidence, 3), b.Rect.X, b.Rect.Y, b.Rect.Width, b.Rect.Height }),
            // 怪物/玩家模型的框，格式同 yolo；没配模型或还没加载好时为 null
            body = body?.Select(b => new object[] { b.Name, Math.Round(b.Confidence, 3), b.Rect.X, b.Rect.Y, b.Rect.Width, b.Rect.Height }),
            boss,
            // 特写血条：x, y, 宽, 高；没有时为 null
            near = closeUp is { } n ? new[] { n.X, n.Y, n.Width, n.Height } : null,
            // 伤害数字：x, y, 宽, 高, OCR 文字, 是否算命中, 主色（雷冰水风火草岩，认不出为 null）
            dmg = lines.Select((l, i) => new object?[] { l.Rect.X, l.Rect.Y, l.Rect.Width, l.Rect.Height, l.Result.Text, l.Result.IsDamage, lineColors[i] }),
            // 白色（物理）伤害数字候选，只做影子记录：x, y, 宽, 高, OCR 文字, 是否像伤害数字
            phys = physical.Select(l => new object[] { l.Rect.X, l.Rect.Y, l.Rect.Width, l.Rect.Height, l.Result.Text, l.Result.IsDamage }),
            table = SummarizeTable(table),
            // 盯住的怪：编号, 世界方位, 类别, 找过了没找到的记录数；没有可盯的时为 null
            focus = focus == null ? null : new object[] { focus.TrackId, Math.Round(focus.WorldBearing, 1), focus.Kind.ToString(), focus.Searched },
            // 移动规则：走不走(1/0), 目标编号, 远近（按够得着的比例）, 本场第几次冲一下, 原因
            move = new object?[] { move.Walk ? 1 : 0, move.TargetId, move.Closeness, move.DashSeq, move.Reason },
            arb = new { phase = Arbiter.Phase.ToString(), quiet = Math.Round(Arbiter.QuietSeconds, 1) },
            state = Summarize(state),
            decision = decision.Action.ToString(),
            ms = new { capture = Math.Round(captureMs, 1), yolo = Math.Round(yoloMs, 1), ocr = Math.Round(ocrMs, 1), body = Round(bodyMs), total = Math.Round(tickMs, 1) },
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
            sighting = s.LastSighting == null ? null : new { world = Round(s.LastSighting.WorldBearing), src = s.LastSighting.Source.ToString(), age = Math.Round(s.Time - s.LastSighting.Time, 1) },
            playerH = s.Player?.Height,
        };

    /// <summary>敌人表写进记录时的精简形式：每只怪一行，再加本帧的关联统计</summary>
    private static object SummarizeTable(EnemyTableSnapshot table) => new
    {
        bars = table.Bars,
        barsBody = table.BarsWithBody,
        top = table.TopBars,
        topBody = table.TopBarsWithBody,
        alive = table.LastAliveTime is { } alive ? Math.Round(table.Time - alive, 2) : (double?)null,
        // 每只怪：编号, 状态, 已仇恨, 世界方位, 有身体框, 有血条, 顶部血条, 高处, 多久没看到, 多久没被打中
        tracks = table.Tracks.Select(k => new object?[]
        {
            k.Id, k.State.ToString()[0].ToString(), k.Engaged ? 1 : 0, k.WorldBearing, k.Body != null ? 1 : 0, k.Bar != null ? 1 : 0,
            k.TopBar ? 1 : 0, k.Elevated ? 1 : 0, k.LastSeenAge, k.LastHitAge,
        }),
    };

    /// <summary>保留一位小数</summary>
    private static double? Round(double? v) => v is { } x ? Math.Round(x, 1) : null;
}
