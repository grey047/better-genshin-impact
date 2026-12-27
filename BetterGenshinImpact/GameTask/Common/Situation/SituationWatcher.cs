using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>
/// 4b 一直看（第三轮的定义，Docs/design/bgi-4b-protocol.md）：跑路线时连续地问 4b（一句回来马上问下一句），没事它回 continue，
/// 要接手时说出处境和指令，BGI 在下一个安全的时候照做，照做完马上再问，回 continue 就交还。
/// 用户 2026-12-20 定"连续的"，不按每秒一次：一问来回约 0.6 秒，多等只是让腿空着
/// <list type="bullet">
/// <item>后台每 0.2 秒截一张缩小的画面，只留游戏主界面的（菜单、地图、按 L 看队伍时的不给 4b），提问时挑约 2 秒前、1 秒前、现在三张：
/// 问得再快，三张图的间隔也是 1 秒，和练的时候一样；</item>
/// <item>BGI 只发它确实知道的：任务、阶段、人的状态（<see cref="SituationJudge"/>）、判定（疑似卡死）、下一个点在哪边（<see cref="SituationTarget"/>）、yolo 看到几只怪；</item>
/// <item>谁照做：走路循环每一轮、战斗中每条策略动作做完以后、捡东西每一步开头来取（<see cref="TakeOrder"/>），别的时候 4b 的话过期作废；</item>
/// <item>BGI 刚判打完时专门问一次（<see cref="StillFightingAsync"/>），4b 说还有怪就接着打；</item>
/// <item>故障（没回、超时、回话不合写法）就松开所有键、交还 BGI；一次接手最多 <see cref="SituationOptions.Seconds"/> 秒。</item>
/// </list>
/// 同一时刻只有一条路线在跑，所以用 <see cref="Active"/> 让战斗那一层找到它
/// </summary>
public sealed class SituationWatcher : IAsyncDisposable
{
    /// <summary>后台多久截一张（毫秒）。连续问时每一问都要有一张新的"现在"，"1 秒前、2 秒前"也要取得准；两问之间至少隔这么久</summary>
    private const int LookMs = 200;

    /// <summary>一句接手的话多久没人照做就作废（秒）：画面已经变了</summary>
    private const double OrderLife = 1.5;

    /// <summary>
    /// 照做以后等多久再截"现在"那张、问下一句（毫秒）：游戏响应约 30～60 毫秒，截图也有延迟，图上要看得到这一句的效果。
    /// 否则 4b 看到的还是转之前的样子，会再叫转一次（方向是相对现在的镜头说的），转过头
    /// </summary>
    private const int EffectMs = 150;

    /// <summary>松手下墙的写法</summary>
    private const string LetGoKey = "x";

    /// <summary>移动键按下以后隔多久再按跳、冲刺、F（毫秒），游戏要先认到移动</summary>
    private const int TapDelayMs = 80;

    /// <summary>冲刺键按多久（毫秒），和战斗策略的 dash 一样</summary>
    private const int DashMs = 200;

    /// <summary>转镜头差多少度以内算转到了</summary>
    private const int TurnWithin = 5;

    /// <summary>转镜头最多试几次（每次约 50 毫秒）</summary>
    private const int TurnTries = 20;

    /// <summary>抬头、低头一步多少度：画面上下约 65 度，一步挪三分之一。按左右转的比例换算，上下实际多少要实跑量</summary>
    private const double TiltStepDegrees = 20;

    /// <summary>抬头、低头以后等多久画面才停（毫秒）。小地图看不出上下，没法像左右那样等它停</summary>
    private const int TiltSettleMs = 300;

    /// <summary>回正镜头以后等多久（毫秒）：它会同时转到人的身后，转完才好再转到要去的方向</summary>
    private const int LevelMs = 500;

    /// <summary>走路那一层报的位置多久以内算现在的（秒）</summary>
    private const double PositionLife = 1.0;

    /// <summary>接手时画面凑不齐（不在主界面）最多再等几次</summary>
    private const int FrameRetries = 3;

    /// <summary>接手时画面凑不齐，隔多久再看（毫秒）</summary>
    private const int FrameRetryMs = 500;

    /// <summary>连着几次没问到就歇一会儿：服务多半没开</summary>
    private const int MaxFailures = 5;

    /// <summary>连着没问到以后歇多久（秒）</summary>
    private const double RestSeconds = 30;

    /// <summary>BGI 刚判打完时挑图允许差多少秒：按 L 看队伍的那一下画面不给 4b，中间会空出一段</summary>
    private const double FightDoneTolerance = 1.0;

    /// <summary>yolo 的怪框置信度不低于多少才数，和出题时一样</summary>
    private const float EnemyConfidence = 0.4f;

    /// <summary>发给 4b 的画面大小</summary>
    private static readonly Size FrameSize = new(960, 540);

    /// <summary>发给 4b 的画面的 JPEG 质量，和出题时一样</summary>
    private const int FrameQuality = 92;

    /// <summary>按住的键</summary>
    private static readonly Dictionary<string, GIActions> HoldKeys = new()
    {
        ["w"] = GIActions.MoveForward, ["s"] = GIActions.MoveBackward, ["a"] = GIActions.MoveLeft, ["d"] = GIActions.MoveRight,
    };

    /// <summary>点一下的键（冲刺按 <see cref="DashMs"/>）</summary>
    private static readonly Dictionary<string, GIActions> TapKeys = new()
    {
        ["jump"] = GIActions.Jump, ["dash"] = GIActions.SprintMouse, ["f"] = GIActions.PickUpOrInteract, [LetGoKey] = GIActions.Drop,
    };

    /// <summary>正在跑的路线上的那一个；没在跑、没配、读不到写法时为空</summary>
    public static SituationWatcher? Active { get; private set; }

    private readonly GameRuntime _runtime;
    private readonly SituationClient _client;
    private readonly SituationGrammar _grammar;
    private readonly SituationOptions _options;
    private readonly WorldVision _vision;
    private readonly CameraRotateTask _rotate;

    /// <summary>路线名，记录用</summary>
    private readonly string _route;

    /// <summary>这条路线的任务</summary>
    private readonly SituationTask _task;

    /// <summary>最近几秒的画面</summary>
    private readonly SituationFrames _frames = new();

    /// <summary>算判定</summary>
    private readonly SituationJudge _judge = new();

    /// <summary>从开始看起多少秒</summary>
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>同一时刻只问一句</summary>
    private readonly SemaphoreSlim _asking = new(1, 1);

    /// <summary>后台和接手都会截图，看画面、算判定时加锁；待照做的话也用它</summary>
    private readonly object _gate = new();

    /// <summary>停后台用</summary>
    private readonly CancellationTokenSource _cts;

    /// <summary>后台的两个循环：截图、提问</summary>
    private readonly Task _loop;

    /// <summary>最新一张主界面的原图，提问时让 yolo 数怪；没有为空</summary>
    private ImageRegion? _latest;

    /// <summary>4b 要接手、还没人照做的话</summary>
    private SituationOrder? _pending;

    /// <summary>那句话是什么时候说的（秒）</summary>
    private double _pendingAt;

    /// <summary>正在接手：后台不问</summary>
    private volatile bool _driving;

    /// <summary>
    /// BGI 在读地图、传送、等落地：不看、不问。一开始就是停着的，开始走路才看
    /// （用户 2026-12-20 定"传送完才开始问"：传送前人站着不动，4b 看着像卡住）
    /// </summary>
    private volatile bool _held = true;

    /// <summary>BGI 正判着疑似卡死</summary>
    private volatile bool _stuck;

    /// <summary>正在走向的点；不是在走向一个点（捡东西、战斗）时为空</summary>
    private SituationGoal? _goal;

    /// <summary>走路那一层最近一次认出来的位置（游戏坐标）和时刻（秒）</summary>
    private (MapPoint Position, double At)? _here;

    /// <summary>接手时走路那一层停着，自己认位置用；没接手为空</summary>
    private PickupLocator? _locator;

    /// <summary>镜头被 4b 抬起或压低过，还没回正</summary>
    private bool _tilted;

    /// <summary>最近一问发了什么（人的状态、判定、下一个点），接手存图时一起记</summary>
    private (string? State, string? Judgment, SituationTarget? Target) _asked;

    /// <summary>连着几次没问到</summary>
    private int _failures;

    /// <summary>歇到什么时候（秒）</summary>
    private double _restUntil;

    /// <summary>已经停过</summary>
    private int _disposed;

    /// <summary>现在的阶段，由走路、战斗那一层设置</summary>
    public SituationPhase Phase { get; set; } = SituationPhase.Travel;

    /// <summary>从开始看起多少秒</summary>
    private double Now => _clock.Elapsed.TotalSeconds;

    private SituationWatcher(GameRuntime runtime, SituationClient client, SituationGrammar grammar, SituationOptions options,
        WorldVision vision, string route, SituationTask task, CancellationToken ct)
    {
        _runtime = runtime;
        _client = client;
        _grammar = grammar;
        _options = options;
        _vision = vision;
        _route = route;
        _task = task;
        _rotate = new CameraRotateTask(runtime, ct);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.WhenAll(Task.Run(() => LookLoopAsync(_cts.Token)), Task.Run(() => AskLoopAsync(_cts.Token)));
    }

    /// <summary>
    /// 开始看一条路线。没配服务返回空；配了但读不到回话写法也返回空（定义：没有写法就不接手），只记日志
    /// </summary>
    /// <param name="runtime">运行环境</param>
    /// <param name="config">全部配置</param>
    /// <param name="route">路线名</param>
    /// <param name="task">路线的任务</param>
    /// <param name="ct">路线的取消令牌</param>
    public static async Task<SituationWatcher?> StartAsync(GameRuntime runtime, AllConfig config, string route, SituationTask task,
        CancellationToken ct)
    {
        SituationOptions? options;
        try
        {
            options = SituationOptions.Parse(config.PathingConditionConfig.SituationGuide);
        }
        catch (FormatException e)
        {
            Logger.LogWarning("[4b] 一直看的参数不对，这条路线不看：{Message}", e.Message);
            return null;
        }

        if (options == null)
        {
            return null;
        }

        var client = SituationClient.Create(options.Server);
        SituationGrammar grammar;
        try
        {
            grammar = await client.GetGrammarAsync(ct);
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException)
        {
            // 连不上：先让 BGI 把 4b 接上（见 SituationLink），接上了再读一次
            if (App.GetService<SituationLink>() is not { } link || !await link.EnsureAsync("路线开头读不到 4b", ct))
            {
                return Off(e);
            }

            try
            {
                grammar = await client.GetGrammarAsync(ct);
            }
            catch (Exception again) when (again is HttpRequestException or TimeoutException or FormatException or JsonException)
            {
                return Off(again);
            }
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return Off(e);
        }

        // 认怪的模型第一次打开要几秒
        var vision = await Task.Run(() => WorldVision.Open(config), ct);
        var watcher = new SituationWatcher(runtime, client, grammar, options, vision, route, task, ct);
        Active = watcher;
        Logger.LogInformation("[4b] 一直看：任务 {Task}，回话写法 {Version}", SituationJudge.Wire(task), grammar.Version);
        SituationLog.Write(new { kind = "start", at = Stamp(), route, task = SituationJudge.Wire(task), grammar = grammar.Version });
        return watcher;

        // 读不到回话写法：这条路线不看、不接手（定义：没有写法就不接手），只记日志
        SituationWatcher? Off(Exception e)
        {
            Logger.LogWarning("[4b] 读不到回话的写法（{Message}），这条路线不看、不接手", e.Message);
            SituationLog.Write(new { kind = "off", at = Stamp(), route, reason = e.Message });
            return null;
        }
    }

    /// <summary>BGI 判了疑似卡死、正在自己脱困（或交给卡住带路）时设为 true，脱困完设回 false</summary>
    /// <param name="stuck">是不是正判着</param>
    public void SetStuck(bool stuck) => _stuck = stuck;

    /// <summary>
    /// 开始走向一个点：从现在起告诉 4b 下一个点在哪边，返回的对象释放时换回原来那个（走向路线点的半路会去捡东西、原路退回）
    /// </summary>
    /// <param name="goal">走向哪个点；去做别的事（捡东西）传空，这时不发</param>
    public IDisposable Toward(SituationGoal? goal)
    {
        lock (_gate)
        {
            var scope = new GoalScope(this, _goal);
            _goal = goal;
            return scope;
        }
    }

    /// <summary>走路那一层认出了自己在哪：只报真认出来的，认不出、推算的不报</summary>
    /// <param name="position">位置（游戏坐标）</param>
    public void At(MapPoint position)
    {
        lock (_gate)
        {
            _here = (position, Now);
        }
    }

    /// <summary>传送前停下：不截图、不问，还没人照做的那句作废</summary>
    public void Hold()
    {
        if (_held)
        {
            return;
        }

        lock (_gate)
        {
            _held = true;
            _pending = null;
        }

        SituationLog.Write(new { kind = "hold", at = Stamp(), route = _route });
    }

    /// <summary>开始走路时接着看：传送前的旧画面清掉，三张图都从这里起算</summary>
    public void Go()
    {
        if (!_held)
        {
            return;
        }

        lock (_gate)
        {
            _frames.Clear();
            _pending = null;
            _here = null;
            _held = false;
        }

        SituationLog.Write(new { kind = "go", at = Stamp(), route = _route });
    }

    /// <summary>取 4b 要接手的话；没有、或者已经过期为空。取走就清掉</summary>
    public SituationOrder? TakeOrder()
    {
        lock (_gate)
        {
            var order = _pending;
            var fresh = order != null && Now - _pendingAt <= OrderLife;
            _pending = null;
            return fresh ? order : null;
        }
    }

    /// <summary>
    /// 照 4b 的话接手：有方向先转镜头（抬头、低头也在这里），再按键，等图上看得到效果就马上问下一句（键还按着），直到它回 continue、故障或到时间，再交还 BGI。
    /// 下一句的移动键和这一句一样就一直按着，不松了再按
    /// 4b 叫打（fight）时：赶路中由 <paramref name="fight"/> 打一场（打完原路退回），交还；战斗中本来就在打，转过去以后交还
    /// </summary>
    /// <param name="first">第一句</param>
    /// <param name="fight">赶路时叫打怎么打；战斗中为空</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>结果，记日志用</returns>
    public async Task<string> TakeOverAsync(SituationOrder first, Func<Task>? fight, CancellationToken ct)
    {
        // 1. 不让后台再问；后台正问着的那一句等它问完（结果作废）
        _driving = true;
        await _asking.WaitAsync(ct);
        _asking.Release();

        var phase = Phase;
        var started = Now;
        var answers = new List<string> { first.Answer };
        var outcome = "出错";
        Logger.LogInformation("[4b] 接手：{Answer}（{Phase}）", first.Answer, SituationJudge.Wire(phase));
        // 整段接手存进出事存图（之前 12 秒到之后 3 秒），每天复盘看 4b 接手对不对
        using var pictures = App.GetService<IncidentRecorder>()?.Hold("4b接手", _route, new
        {
            first = first.Answer, phase = SituationJudge.Wire(phase), state = _asked.State, judgment = _asked.Judgment, target = _asked.Target,
            x = _goal?.Position.X, y = _goal?.Position.Y, map = _goal?.MapName,
        });
        // BGI 按着的前进键等先松开，腿只听 4b 的
        InputHub.ReleaseAll();
        // 走路那一层停着，位置自己认：从它最后认出的地方附近找起
        _locator = PickupLocator.TryCreate(_goal?.MapName, _goal?.MapMatchMethod);
        try
        {
            var order = first;
            var held = new List<GIActions>();
            // 这次接手已经照做过什么，每一问都带上（连着几步换思路）
            var tried = new SituationTried(started);
            while (true)
            {
                if (Now - started > _options.Seconds)
                {
                    outcome = "到时间，交还 BGI";
                    break;
                }

                // 2. 从这里开始算照做这一句。要下墙的先松手：人在墙上时 W 只会接着往上爬，转哪边都一样
                tried.Begin(order.Answer, Now);
                var keys = order.Keys;
                if (keys.Contains(LetGoKey))
                {
                    held = await PressAsync(keys, held, ct);
                    keys = [.. keys.Where(k => k != LetGoKey)];
                    await _runtime.Delay(TapDelayMs, ct);
                }

                // 有方向先转镜头（正前方不用转），按着的移动键不松，边走边转
                if (order.Angle is { } angle && (_tilted || Math.Abs(angle) >= TurnWithin))
                {
                    await TurnAsync(angle, ct);
                }
                else if (order.Tilt != 0)
                {
                    await TiltAsync(order.Tilt, ct);
                }

                // 3. 叫打：交给 BGI 现成的战斗，腿上的键先松开
                if (order.Action != null)
                {
                    InputHub.ReleaseAll();
                    held.Clear();
                    if (fight != null)
                    {
                        await fight();
                        outcome = "叫 BGI 打了一场";
                    }
                    else
                    {
                        outcome = "本来就在打，转过去接着打";
                    }

                    break;
                }

                // 4. 按键：这一句的移动键按住（上一句也按着的不动），不要的松开；跳、冲刺、F 点一下
                held = await PressAsync(keys, held, ct);

                // 5. 等图上看得到效果，马上问下一句，问的时候键还按着
                await _runtime.Delay(EffectMs, ct);
                var next = await AskDuringTakeoverAsync(phase, tried, ct);
                if (next == null)
                {
                    outcome = "4b 回 continue，交还 BGI";
                    break;
                }

                answers.Add(next.Answer);
                order = next;
            }
        }
        catch (SituationFaultException e)
        {
            outcome = "故障，交还 BGI：" + e.Message;
        }
        finally
        {
            // 6. 不管怎样都松开所有键、回正镜头、交还 BGI；接手前后 4b 说的话都作废
            InputHub.ReleaseAll();
            LevelCamera();
            _locator = null;
            _driving = false;
            lock (_gate)
            {
                _pending = null;
            }

            var seconds = Math.Round(Now - started, 1);
            Logger.LogInformation("[4b] 交还：{Outcome}，{Steps} 句，{Seconds} 秒", outcome, answers.Count, seconds);
            SituationLog.Write(new
            {
                kind = "takeover", at = Stamp(), route = _route, task = SituationJudge.Wire(_task), phase = SituationJudge.Wire(phase),
                answers, seconds, outcome,
            });
        }

        return outcome;
    }

    /// <summary>
    /// BGI 刚判打完：问 4b 一次是不是真打完了。它说还有怪（fight）就转过去、返回 true，让战斗接着打；
    /// 说的是别的处境就留给赶路时照做；没事、问不到都返回 false，照 BGI 的判断结束
    /// </summary>
    /// <param name="ct">取消令牌</param>
    public async Task<bool> StillFightingAsync(CancellationToken ct)
    {
        await _asking.WaitAsync(ct);
        try
        {
            Look();
            var (asked, order) = await AskCoreAsync(SituationPhase.FightDone, FightDoneTolerance, "判打完", ct);
            if (!asked || order == null)
            {
                return false;
            }

            if (order.Action == null)
            {
                lock (_gate)
                {
                    (_pending, _pendingAt) = (order, Now);
                }

                return false;
            }

            Logger.LogInformation("[4b] BGI 判打完了，4b 说还有怪：{Answer}，接着打", order.Answer);
            if (order.Angle is { } angle)
            {
                await TurnAsync(angle, ct);
            }

            SituationLog.Write(new { kind = "keep_fighting", at = Stamp(), route = _route, answer = order.Answer });
            return true;
        }
        catch (SituationFaultException)
        {
            return false;
        }
        finally
        {
            _asking.Release();
        }
    }

    /// <summary>
    /// BGI 判了疑似卡死：马上问 4b 一次（调用前先 <see cref="SetStuck"/>(true)，判定发"疑似卡死"），它要接手就照做，
    /// 最多一次接手的时长。定义：卡住先交给 4b，最多 20 秒，不行再交还 BGI 自己的脱困
    /// </summary>
    /// <param name="fight">4b 叫打时怎么打</param>
    /// <param name="ct">取消</param>
    /// <returns>4b 接了手返回 true；回 continue、画面凑不齐、出故障返回 false</returns>
    public async Task<bool> TakeOverWhenStuckAsync(Func<Task>? fight, CancellationToken ct)
    {
        SituationOrder? order;
        await _asking.WaitAsync(ct);
        try
        {
            Look();
            (_, order) = await AskCoreAsync(SituationPhase.Travel, SituationFrames.Tolerance, "判卡死", ct);
        }
        catch (SituationFaultException)
        {
            return false;
        }
        finally
        {
            _asking.Release();
        }

        if (order == null)
        {
            Logger.LogInformation("[4b] BGI 判了卡死，4b 没接手，用原来的脱困");
            return false;
        }

        await TakeOverAsync(order, fight, ct);
        return true;
    }

    /// <summary>后台截图：每 <see cref="LookMs"/> 毫秒看一眼，和提问分开，问的时候也接着截</summary>
    private async Task LookLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 传送、等落地时不看（见 Hold）
                if (!_held)
                {
                    Look();
                }
            }
            catch (Exception e)
            {
                // 截图、认图出错不影响跑路线，下一轮接着看
                Logger.LogDebug(e, "[4b] 看画面时出错");
            }

            try
            {
                await Task.Delay(LookMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>后台提问：一句回来马上问下一句（两问至少隔 <see cref="LookMs"/>，保证有新的"现在"）；接手时、歇着时不问</summary>
    private async Task AskLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var began = Now;
                if (!_driving && !_held && began >= _restUntil)
                {
                    await AskInBackgroundAsync(ct);
                }

                var wait = LookMs - (int)((Now - began) * 1000);
                if (wait > 0)
                {
                    await Task.Delay(wait, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "[4b] 后台提问时出错");
                try
                {
                    await Task.Delay(LookMs, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>看一眼：只留主界面的画面，顺手更新判定</summary>
    private void Look()
    {
        using var screen = _runtime.CaptureToRectArea();
        lock (_gate)
        {
            var now = Now;
            // 菜单、地图、过场、按 L 看队伍时的画面不给 4b，练习题里没有这种
            if (!Bv.IsInMainUi(screen))
            {
                return;
            }

            _judge.Observe(now, FootingReader.Read(screen), SwimIcon.IsVisible(screen), Bv.GetMotionStatus(screen));
            using var small = new Mat();
            Cv2.Resize(screen.SrcMat, small, FrameSize, 0, 0, InterpolationFlags.Area);
            Cv2.ImEncode(".jpg", small, out var jpeg, [(int)ImwriteFlags.JpegQuality, FrameQuality]);
            _frames.Add(now, jpeg);
            _latest?.Dispose();
            _latest = new ImageRegion(screen.SrcMat.Clone(), 0, 0);
        }
    }

    /// <summary>后台问一次：4b 要接手就记下来，等走路或战斗那一层来取。最新一句说了算：回 continue 就清掉还没人照做的那句</summary>
    private async Task AskInBackgroundAsync(CancellationToken ct)
    {
        // 接手或判打完正在问，这一轮不问
        if (!await _asking.WaitAsync(0, ct))
        {
            return;
        }

        try
        {
            if (_driving)
            {
                return;
            }

            var phase = Phase;
            var (asked, order) = await AskCoreAsync(phase, SituationFrames.Tolerance, "看", ct);
            if (!asked)
            {
                return;
            }

            _failures = 0;
            lock (_gate)
            {
                // 问的这会儿开始接手或者开始传送了，这句不留
                if (_driving || _held)
                {
                    return;
                }

                (_pending, _pendingAt) = (order, Now);
            }

            if (order != null)
            {
                Logger.LogInformation("[4b] 要接手：{Answer}（{Phase}）", order.Answer, SituationJudge.Wire(phase));
            }
        }
        catch (SituationFaultException e)
        {
            if (++_failures >= MaxFailures)
            {
                _failures = 0;
                _restUntil = Now + RestSeconds;
                Logger.LogWarning("[4b] 连着 {Count} 次没问到（{Message}），歇 {Seconds} 秒再问", MaxFailures, e.Message, RestSeconds);
                // 歇着的时候在后台看看是不是连接断了，断了就接上（见 SituationLink）；不占提问锁，卡住接手照常；接不上也照样歇完再问
                App.GetService<SituationLink>()?.EnsureInBackground("连着问不到");
            }
        }
        finally
        {
            _asking.Release();
        }
    }

    /// <summary>接手时问下一句：先看一眼现在的画面；不在主界面就等一下再看，一直凑不齐算故障</summary>
    /// <param name="phase">阶段</param>
    /// <param name="tried">这次接手已经照做过什么</param>
    /// <param name="ct">取消令牌</param>
    private async Task<SituationOrder?> AskDuringTakeoverAsync(SituationPhase phase, SituationTried tried, CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            Look();
            var (asked, order) = await AskCoreAsync(phase, SituationFrames.Tolerance, "接手", ct, tried);
            if (asked)
            {
                return order;
            }

            if (i >= FrameRetries)
            {
                throw new SituationFaultException("画面凑不齐（不在游戏主界面）");
            }

            await _runtime.Delay(FrameRetryMs, ct);
        }
    }

    /// <summary>
    /// 问一句并解析。三张图凑不齐返回（false, null），这一次不问；没回、超时、回话不合写法抛 <see cref="SituationFaultException"/>
    /// </summary>
    /// <param name="phase">阶段</param>
    /// <param name="tolerance">挑图允许差多少秒</param>
    /// <param name="why">为什么问，记录用</param>
    /// <param name="ct">取消令牌</param>
    /// <param name="tried">接手时这次接手已经照做过什么；没接手为空，不发</param>
    private async Task<(bool Asked, SituationOrder? Order)> AskCoreAsync(SituationPhase phase, double tolerance, string why, CancellationToken ct,
        SituationTried? tried = null)
    {
        // 1. 取三张图和人的状态；"现在"那张的原图拿一份出来，数怪、算下一个点在哪边都看它
        string? state;
        IReadOnlyList<byte[]>? images;
        ImageRegion? latest;
        lock (_gate)
        {
            var now = Now;
            images = _frames.Pick(now, tolerance);
            state = _judge.State(now, phase);
            latest = images == null || _latest == null ? null : new ImageRegion(_latest.SrcMat.Clone(), 0, 0);
        }

        if (images == null)
        {
            return (false, null);
        }

        int? enemies;
        SituationTarget? target;
        using (latest)
        {
            enemies = CountEnemies(latest);
            target = phase == SituationPhase.Travel ? FindTarget(latest) : null;
        }

        // 2. 问
        var judgment = _stuck ? "stuck" : null;
        _asked = (state, judgment, target);
        var request = new SituationRequest
        {
            Task = SituationJudge.Wire(_task),
            Phase = SituationJudge.Wire(phase),
            State = state,
            Judgment = judgment,
            Target = target,
            YoloEnemies = enemies,
            Tried = tried?.Steps(Now),
            TakenSeconds = tried?.TakenSeconds(Now),
            Images = images.Select(Convert.ToBase64String).ToList(),
        };

        var started = Now;
        string answer;
        int ms;
        try
        {
            (answer, ms) = await _client.AskAsync(request, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or JsonException)
        {
            SituationLog.Write(new { kind = "fault", at = Stamp(), route = _route, why, phase = request.Phase, state, judgment, target, error = e.Message });
            throw new SituationFaultException(e.Message, e);
        }

        SituationLog.Write(new
        {
            kind = "ask", at = Stamp(), route = _route, why, task = request.Task, phase = request.Phase, state, judgment, target, yolo = enemies,
            tried = request.Tried, taken_s = request.TakenSeconds, answer, ms,
            wait = Math.Round(Now - started, 2),
        });
        try
        {
            return (true, _grammar.Parse(answer));
        }
        catch (FormatException e)
        {
            throw new SituationFaultException(e.Message, e);
        }
    }

    /// <summary>yolo 在这一张上看到几只怪；没有图、模型不认怪的身体、出错时为空（不发）</summary>
    /// <param name="view">"现在"那张的原图</param>
    private int? CountEnemies(ImageRegion? view)
    {
        if (view == null || !_vision.SeesBodies)
        {
            return null;
        }

        try
        {
            return _vision.Detect(view.CacheImage).Count(b => b.Name == WorldVision.Enemy && b.Confidence >= EnemyConfidence);
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "[4b] 数怪时出错");
            return null;
        }
    }

    /// <summary>
    /// 下一个点在镜头的哪边、多远。平时用走路那一层刚认出来的位置，不自己再认一遍；接手时那一层停着，才自己认
    /// </summary>
    /// <param name="view">"现在"那张的原图</param>
    /// <returns>不是在走向一个点、没认出自己在哪时为空（不发）</returns>
    private SituationTarget? FindTarget(ImageRegion? view)
    {
        SituationGoal? goal;
        MapPoint? here;
        lock (_gate)
        {
            goal = _goal;
            here = _here is { } seen && Now - seen.At <= PositionLife ? seen.Position : null;
        }

        if (view == null || goal == null)
        {
            return null;
        }

        try
        {
            if (_driving)
            {
                here = _locator?.Locate(view);
            }

            return here is { } position ? SituationTarget.From(position, CameraOrientation.Compute(view.SrcMat), goal.Position) : null;
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "[4b] 算下一个点在哪边时出错");
            return null;
        }
    }

    /// <summary>抬头、低头：镜头往上或往下挪几步，等画面停下</summary>
    /// <param name="steps">几步，往上为正</param>
    /// <param name="ct">取消令牌</param>
    private async Task TiltAsync(int steps, CancellationToken ct)
    {
        // 鼠标往下是低头，所以往上取负
        InputHub.Foreground.Mouse.MoveMouseBy(0, -CameraTurn.Units(steps * TiltStepDegrees));
        _tilted = true;
        await _runtime.Delay(TiltSettleMs, ct);
    }

    /// <summary>镜头抬起、压低过就回正（中键）</summary>
    private void LevelCamera()
    {
        if (_tilted)
        {
            InputHub.Foreground.Mouse.MiddleButtonClick();
            _tilted = false;
        }
    }

    /// <summary>转镜头：相对现在的正前方转多少度（左负右正）。抬过头、低过头的先回正</summary>
    private async Task TurnAsync(double angle, CancellationToken ct)
    {
        float camera;
        using (var screen = _runtime.CaptureToRectArea())
        {
            camera = CameraOrientation.Compute(screen.SrcMat);
        }

        // 方向是相对回正以前的镜头说的，所以先算好要转到哪，再回正
        var target = ((camera + angle) % 360 + 360) % 360;
        if (_tilted)
        {
            LevelCamera();
            await _runtime.Delay(LevelMs, ct);
        }

        await _rotate.WaitUntilRotatedTo((int)Math.Round(target), TurnWithin, TurnTries);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// 按下这一句的键：移动键按住（上一句已经按着的不动，这一句不要的松开），跳、冲刺、F 点一下。返回现在按着的键
    /// </summary>
    /// <param name="keys">这一句的键</param>
    /// <param name="held">上一句按着的移动键</param>
    /// <param name="ct">取消令牌</param>
    private async Task<List<GIActions>> PressAsync(IReadOnlyList<string> keys, List<GIActions> held, CancellationToken ct)
    {
        var unknown = keys.FirstOrDefault(k => !HoldKeys.ContainsKey(k) && !TapKeys.ContainsKey(k));
        if (unknown != null)
        {
            throw new SituationFaultException($"BGI 不会按 {unknown}");
        }

        var want = keys.Where(HoldKeys.ContainsKey).Select(k => HoldKeys[k]).ToList();
        foreach (var key in held.Except(want))
        {
            InputHub.Foreground.SimulateAction(key, KeyType.KeyUp);
        }

        var pressed = want.Except(held).ToList();
        foreach (var key in pressed)
        {
            InputHub.Foreground.SimulateAction(key, KeyType.KeyDown);
        }

        var taps = keys.Where(TapKeys.ContainsKey).Select(k => TapKeys[k]).ToList();
        if (taps.Count > 0 && pressed.Count > 0)
        {
            // 刚按下的移动键游戏要先认到，再跳、冲刺
            await _runtime.Delay(TapDelayMs, ct);
        }

        foreach (var key in taps)
        {
            if (key == GIActions.SprintMouse)
            {
                InputHub.Foreground.SimulateAction(key, KeyType.KeyDown);
                await _runtime.Delay(DashMs, ct);
                InputHub.Foreground.SimulateAction(key, KeyType.KeyUp);
            }
            else
            {
                InputHub.Foreground.SimulateAction(key);
            }
        }

        return want;
    }

    /// <summary>记录里的时刻</summary>
    private static string Stamp() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.f");

    /// <summary>停掉后台、放掉模型</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (Active == this)
        {
            Active = null;
        }

        await _cts.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
            // 停的时候正等着
        }

        _cts.Dispose();
        _vision.Dispose();
        lock (_gate)
        {
            _latest?.Dispose();
            _latest = null;
        }

        SituationLog.Write(new { kind = "end", at = Stamp(), route = _route });
    }

    /// <summary>走向一个点的这一段，释放时换回原来走向的点</summary>
    /// <param name="watcher">记着走向哪个点的那一个</param>
    /// <param name="before">原来走向的点</param>
    private sealed class GoalScope(SituationWatcher watcher, SituationGoal? before) : IDisposable
    {
        /// <summary>换回原来走向的点</summary>
        public void Dispose()
        {
            lock (watcher._gate)
            {
                watcher._goal = before;
            }
        }
    }
}

/// <summary>4b 那边出了故障：没回、超时、回话不合写法、画面凑不齐。照定义松开所有键、交还 BGI</summary>
/// <param name="message">原因</param>
/// <param name="inner">原来的异常</param>
public sealed class SituationFaultException(string message, Exception? inner = null) : Exception(message, inner);
