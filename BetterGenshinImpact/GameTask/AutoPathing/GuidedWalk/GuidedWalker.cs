using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;

/// <summary>
/// 由外面的带路服务一步一步告诉往哪走（设计见 Docs/design/bgi-4b-protocol.md）。什么时候用见 <see cref="GuidedWalkReason"/>：
/// 认不出位置时沿着线接着走，认回来就还给普通走路；卡住时绕到要去的点再还；练习时整段由它带。
/// 分工：服务看画面、记住哪里撞过墙、决定方向；这里只管手和脚——截图报位置、转镜头、按前进、撞墙退开。
/// <list type="bullet">
/// <item>边走边问，同一时刻只有一个问题在路上，等回答时照上一个方向接着走；</item>
/// <item>回答过期就先松开前进键站住，不猜着往前走；</item>
/// <item>位置认不出来时，从上次认出来的地方推着走（<see cref="WalkEstimator"/>），看路的是服务；从来没认出来过才站住；</item>
/// <item>撞上墙误爬上去，就松手退下来，把这个方向报给服务。现在只走不爬，以后真要爬再加；</item>
/// <item>怪冲着人来就停下来打，打完从当时的位置接着走。打不打由服务说了算，画面里的怪随提问一起报上去；
/// 已经在挨打了就不等它开口（<see cref="UnderAttackWatch"/>）。怎么打由外面传进来，和走到战斗点是同一套。</item>
/// </list>
/// </summary>
/// <param name="runtime">本次运行使用的运行环境</param>
/// <param name="rotateTask">转镜头</param>
/// <param name="scale">1 米是多少地图图像坐标</param>
/// <param name="openGliderIfFalling">掉下去就开风之翼，和普通走路用同一套判断</param>
/// <param name="vision">认怪用的模型</param>
/// <param name="fight">就地打一场，打完返回</param>
/// <param name="heal">让队里的奶补血，放出来了返回 true</param>
/// <param name="ct">取消令牌</param>
public sealed class GuidedWalker(GameRuntime runtime, CameraRotateTask rotateTask, double scale,
    Action<ImageRegion, WaypointForTrack> openGliderIfFalling, WorldVision vision, Func<WaypointForTrack, Task> fight,
    Func<Task<bool>> heal, CancellationToken ct)
{
    /// <summary>两次提问至少隔多久（秒）</summary>
    private const double AskInterval = 0.25;

    /// <summary>一个回答最多用多久（秒），过期就站住等下一个</summary>
    private const double AnswerLife = 1.5;

    /// <summary>镜头和要走的方向差这么多度以内才往前走，差得多先原地转</summary>
    private const double WalkWithin = 45;

    /// <summary>从来没认出过位置，站住认了这么久还认不出就算了（秒）</summary>
    private const double LostBeforeGiveUp = 12;

    /// <summary>这么久还没在上次的位置附近认出来，就改在整张地图上找（秒）</summary>
    private const double LostBeforeWide = 1;

    /// <summary>服务连续几次没应答就算了</summary>
    private const int MaxFailures = 5;

    /// <summary>血太低、队里的奶也补不上来时的结果说明：路线那一层看到它就回神像，再从传送点重走</summary>
    public const string LowHealthReason = "血太低，补不上来";

    /// <summary>认不出位置时来带路、现在认出来了的结果说明：接下来由普通走路接着走</summary>
    public const string LocatedReason = "认出位置了";

    /// <summary>看有没有人倒下、血低不低的间隔（秒）</summary>
    private const double HealthInterval = 1;

    /// <summary>奶放了技能以后等这么久，血还低才算补不上来（秒）：边走边回的技能大多持续十几秒</summary>
    private const double HealSeconds = 15;

    /// <summary>同一处最多打几场，和一个战斗点最多打几轮一样：够不着的怪不能把人一直拖在原地，再往后只管走。换了地方重新数</summary>
    private const int MaxFightsHere = 3;

    /// <summary>离上次打完的地方这么远以内算同一处（米）</summary>
    private const double SamePlace = 10;

    /// <summary>每轮末尾的等待用了这么久，就是按过暂停或切出了窗口（秒）。平常只有 0.05 秒，暂停一次至少 1.3 秒</summary>
    private const double PauseGap = 1;

    /// <summary>主循环每轮间隔（毫秒）</summary>
    private const int LoopDelay = 50;

    /// <summary>发给服务的画面大小</summary>
    private static readonly Size FrameSize = new(960, 540);

    /// <summary>发给服务的画面的 JPEG 质量</summary>
    private const int FrameQuality = 85;

    /// <summary>离出发多少秒</summary>
    private readonly Stopwatch _clock = new();

    /// <summary>位置丢没丢，和普通走路用同一套判断</summary>
    private WalkPositionGuard _guard = new(scale);

    /// <summary>认不出位置时推人在哪</summary>
    private readonly WalkEstimator _estimator = new();

    /// <summary>是不是正在挨打</summary>
    private readonly UnderAttackWatch _attack = new();

    /// <summary>一共打了多少场</summary>
    private int _fights;

    /// <summary>在这一处打了多少场</summary>
    private int _fightsHere;

    /// <summary>上一场打完的地方；没打过，或者打完还没认出位置时为空</summary>
    private MapPoint? _foughtAt;

    /// <summary>从什么时候开始认不出位置（秒）；没丢为空</summary>
    private double? _lostSince;

    /// <summary>还没报给服务的撞墙方向</summary>
    private readonly List<double> _bumps = [];

    /// <summary>一共撞墙多少次</summary>
    private int _bumpCount;

    /// <summary>上次提问以后按着前进键多少秒</summary>
    private double _held;

    /// <summary>前进键是不是按着</summary>
    private bool _walking;

    /// <summary>上一轮的时间（秒），用来累计按键时长</summary>
    private double _lastLoop;

    /// <summary>一共停了多少秒（暂停、打怪），不算进走路的时间</summary>
    private double _paused;

    /// <summary>离出发多少秒，去掉停下来的时间</summary>
    private double Now => _clock.Elapsed.TotalSeconds - _paused;

    /// <summary>结束时人在哪（地图图像坐标），认不出来时是推出来的；从来没认出来过为空</summary>
    public Point2f? Position => _estimator.Position is { } p ? new Point2f((float)(p.X * scale), (float)(p.Y * scale)) : null;

    /// <summary>走向目标，直到走到、到时间或走不下去</summary>
    /// <param name="goal">目标点</param>
    /// <param name="options">参数</param>
    /// <param name="run">这一趟的名字</param>
    /// <param name="task">为什么要带、从哪里开始</param>
    public async Task<GuidedWalkResult> WalkAsync(WaypointForTrack goal, GuidedWalkOptions options, string run,
        GuidedWalkTask task)
    {
        if (task.From is { } from)
        {
            _guard.Accept(from, goal, 0);
            _estimator.Set(new MapPoint(from.X / scale, from.Y / scale));
        }

        if (task.BlockedHeading is { } blocked)
        {
            _bumps.Add(blocked);
        }

        var client = GuidedWalkClient.Create(options.Server);
        using var recorder = new GuidedWalkRecorder(run);
        // 和服务说话用米：地图图像坐标除以比例，方向不变
        var target = new MapPoint(goal.X / scale, goal.Y / scale);
        Task<GuidedWalkAnswer>? pending = null;
        GuidedWalkAnswer? answer = null;
        double answerTime = 0, askTime = -AskInterval, healthTime = 0, healedAt = double.NegativeInfinity;
        int step = 0, failures = 0;
        MapPoint? last = null;

        // 1. 先把镜头摆正：朝上、朝下太多时画面里看不到路
        InputHub.Foreground.Mouse.MiddleButtonClick();
        await runtime.Delay(800, ct);
        _clock.Start();

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using var screen = runtime.CaptureToRectArea();
                var now = Now;
                var walked = _walking ? now - _lastLoop : 0;
                _held += walked;
                _lastLoop = now;
                var camera = CameraOrientation.Compute(screen.SrcMat);

                // 2. 掉下去了先开风之翼，再看自己在哪
                openGliderIfFalling(screen, goal);
                var position = Locate(screen, goal, now, camera, walked);
                last = position ?? last;
                var canFight = CanFight(position);
                if (task.Reason == GuidedWalkReason.Lost && !_estimator.IsEstimated)
                {
                    return Finish(false, LocatedReason);
                }

                // 来绕路的，位置丢了就不归它管：交还走路那一层，按认不出位置的办法来
                if (task.Reason == GuidedWalkReason.Stuck && _lostSince != null)
                {
                    return Finish(false, "位置认不出来");
                }

                if (position is { } here && here.DistanceTo(target) <= options.ArriveMeters)
                {
                    return Finish(true, _estimator.IsEstimated ? "推算走到了" : "走到了");
                }

                if (now > options.Seconds)
                {
                    return Finish(false, "到时间了");
                }

                // 3. 从来没认出过位置，没有地方可以推，先站住（第 8 步松开前进键），一直认不出就算了
                if (position == null && now - _lostSince > LostBeforeGiveUp)
                {
                    return Finish(false, "位置认不出来");
                }

                // 4. 在挨打就先打，不等服务开口
                var health = PartyHealthRecognition.ReadActive(screen.SrcMat);
                if (_attack.Observe(health, now) && canFight)
                {
                    await FightAsync("在掉血，旁边有怪");
                    continue;
                }

                // 有人倒下就不走了，复活交给路线那一层。血低先让奶补，补不上来也交给路线那一层回神像；
                // 旁边有怪、还能打时先不管，马上会开打，战斗策略自己会救人
                if (now - healthTime > HealthInterval)
                {
                    healthTime = now;
                    if (Bv.IsInRevivePrompt(screen))
                    {
                        return Finish(false, "有人倒下");
                    }

                    if (Bv.CurrentAvatarIsLowHp(screen) && now - healedAt > HealSeconds && !(canFight && _attack.EnemyNear(now)))
                    {
                        SetWalking(false);
                        if (!await heal())
                        {
                            return Finish(false, LowHealthReason);
                        }

                        await RestartAsync(now);
                        healedAt = Now;
                        continue;
                    }
                }

                // 5. 收回答
                if (pending is { IsCompleted: true })
                {
                    try
                    {
                        answer = await pending;
                        answerTime = now;
                        failures = 0;
                        recorder.Answer(step, now, answer);
                        if (answer.GiveUp)
                        {
                            return Finish(false, "服务说走不到：" + answer.Note);
                        }

                        // 在半空按跳会打开或收起风之翼，只有站在地上才跳
                        if (answer.Jump && FootingReader.Read(screen) == FootingState.OnGround)
                        {
                            InputHub.Foreground.SimulateAction(GIActions.Jump);
                        }
                    }
                    catch (Exception e) when (e is HttpRequestException or TimeoutException or Newtonsoft.Json.JsonException)
                    {
                        TaskControl.Logger.LogWarning("[带路] 这次没问到：{Message}", e.Message);
                        // 录好的线上还有原来的办法，一次没应答就不等了
                        if (++failures >= MaxFailures || task.Reason != GuidedWalkReason.Practice)
                        {
                            return Finish(false, "服务没有应答");
                        }
                    }

                    pending = null;
                    if (answer is { Fight: true } && canFight)
                    {
                        await FightAsync("带路服务要求打。" + answer.Note);
                        continue;
                    }
                }

                // 6. 误爬上墙：退下来，记住这个方向。退的这一下花了时间，画面过时了，下一轮重新截
                if (Bv.GetMotionStatus(screen) == MotionStatus.Climb)
                {
                    _bumps.Add(camera);
                    _bumpCount++;
                    await BackOffAsync();
                    continue;
                }

                // 7. 问下一次
                if (pending == null && now - askTime >= AskInterval)
                {
                    askTime = now;
                    var request = BuildRequest(screen, run, options.Mode, ++step, now, position, target, task, camera, health);
                    pending = AskAsync(client, recorder, request, new ImageRegion(screen.SrcMat.Clone(), 0, 0));
                }

                // 8. 照着走：回答过期、不知道在哪、方向差太多、服务只想先看一眼，都先松开前进键
                var fresh = answer?.Heading != null && now - answerTime <= AnswerLife && position != null;
                var diff = fresh ? rotateTask.RotateToApproach((float)answer!.Heading!.Value, screen) : 180;
                SetWalking(fresh && !answer!.Look && Math.Abs(diff) <= WalkWithin);
                var waitFrom = Now;
                await runtime.Delay(LoopDelay, ct);

                // 9. 暂停会松开所有按键：这段时间不算，之前的方向和问到一半的都作废，重新截图再走
                if (Now - waitFrom > PauseGap)
                {
                    await RestartAsync(waitFrom);
                }
            }
        }
        finally
        {
            SetWalking(false);
            await DrainAsync(pending);
        }

        // 停过一阵以后重新开始：这段时间不算，之前的方向和问到一半的都作废
        async Task RestartAsync(double from)
        {
            SetWalking(false);
            answer = null;
            await DrainAsync(pending);
            pending = null;
            _held = 0;
            _paused += Now - from;
            _lastLoop = Now;
        }

        // 停下来打一场。打的时候人会走动、镜头会转、血会变，所以摆正镜头，位置和血量都从头看起
        async Task FightAsync(string reason)
        {
            var from = Now;
            SetWalking(false);
            _fights++;
            _fightsHere++;
            _foughtAt = null;
            TaskControl.Logger.LogInformation("[带路] 先打一场（第 {Count} 场）：{Reason}", _fights, reason);
            await DrainAsync(pending);
            pending = null;
            await fight(goal);
            InputHub.Foreground.Mouse.MiddleButtonClick();
            await runtime.Delay(800, ct);
            recorder.Fight(Math.Round(from, 1), reason, Math.Round(Now - from, 1));
            _guard = new WalkPositionGuard(scale);
            _lostSince = null;
            _attack.Reset();
            await RestartAsync(from);
        }

        // 收尾：记下结果并告诉服务
        GuidedWalkResult Finish(bool arrived, string reason)
        {
            SetWalking(false);
            var result = new GuidedWalkResult(arrived, reason, Math.Round(Now, 1),
                last is { } p ? Math.Round(p.DistanceTo(target), 1) : null, step, _bumpCount, _fights,
                _estimator.IsEstimated);
            recorder.End(result);
            _ = TellEndAsync(client, run, result);
            return result;
        }
    }

    /// <summary>还能不能再打。每轮都看一眼：打完第一次认出来的位置就是上一场的地方，走出那一处就重新数</summary>
    /// <param name="position">人物位置（米），认不出来为空</param>
    private bool CanFight(MapPoint? position)
    {
        if (_fightsHere > 0 && position is { } here)
        {
            _foughtAt ??= here;
            if (_foughtAt is { } place && here.DistanceTo(place) > SamePlace)
            {
                _fightsHere = 0;
            }
        }

        return _fightsHere < MaxFightsHere;
    }

    /// <summary>认一次位置，换算成米；这一眼没认出来就从上次的地方往前推，从来没认出来过返回 null</summary>
    /// <param name="screen">画面</param>
    /// <param name="goal">目标点，用它的地图</param>
    /// <param name="now">截图时间（秒）</param>
    /// <param name="camera">镜头朝向（度）</param>
    /// <param name="walked">上一眼到现在按着前进键多少秒</param>
    private MapPoint? Locate(ImageRegion screen, WaypointForTrack goal, double now, double camera, double walked)
    {
        var found = now - _lostSince > LostBeforeWide
            ? Navigation.GetPositionStable(screen, goal.MapName, goal.MapMatchMethod)
            : Navigation.GetPosition(screen, goal.MapName, goal.MapMatchMethod);
        var state = _guard.Observe(found == default ? null : found, goal, now);
        _lostSince = state == WalkPositionState.Lost ? _lostSince ?? now : null;

        if (state == WalkPositionState.Known && _guard.LastKnown is { } here)
        {
            _estimator.Set(new MapPoint(here.X / scale, here.Y / scale));
            return _estimator.Position;
        }

        // 认错的结果不能当下一眼的起点，从推出来的地方附近接着认
        _estimator.Advance(camera, walked);
        if (Position is { } near)
        {
            Navigation.SetPrevPosition(near.X, near.Y);
        }

        return _estimator.Position;
    }

    /// <summary>在后台认出画面里的怪，填进提问再发出去，不拖慢走路循环</summary>
    /// <param name="client">带路服务</param>
    /// <param name="recorder">记录</param>
    /// <param name="request">拼好的提问，还没有怪的框</param>
    /// <param name="view">提问的那张画面，这里用完释放</param>
    private Task<GuidedWalkAnswer> AskAsync(GuidedWalkClient client, GuidedWalkRecorder recorder, GuidedWalkRequest request, ImageRegion view) =>
        Task.Run(async () =>
        {
            using (view)
            {
                try
                {
                    var found = vision.Detect(view.CacheImage);
                    var (width, height) = (view.SrcMat.Width, view.SrcMat.Height);
                    if (PickupEnemyWatch.SeesEnemy(found, width, height))
                    {
                        _attack.SawEnemy(request.Time);
                    }

                    request.Boxes = ToBoxes(found, width, height);
                }
                catch (Exception e)
                {
                    // 认不了怪也照样问路，和走路顺手捡一样只记日志
                    TaskControl.Logger.LogDebug(e, "[带路] 认怪时出错");
                }
            }

            recorder.Ask(request);
            return await client.AskAsync(request, ct);
        }, ct);

    /// <summary>挑出和怪有关的框，换算到发出去的画面的大小</summary>
    /// <param name="found">一张图的全部检测框</param>
    /// <param name="width">图宽</param>
    /// <param name="height">图高</param>
    internal static IReadOnlyList<GuidedWalkBox> ToBoxes(IEnumerable<BgiYoloDetection> found, int width, int height)
    {
        double sx = (double)FrameSize.Width / width, sy = (double)FrameSize.Height / height;
        return found
            .Where(b => b.Name is WorldVision.Enemy or "health bar" or "enemy identify")
            .Select(b => new GuidedWalkBox(b.Name, Math.Round(b.Confidence, 2), (int)(b.Rect.X * sx), (int)(b.Rect.Y * sy),
                (int)(b.Rect.Width * sx), (int)(b.Rect.Height * sy)))
            .ToList();
    }

    /// <summary>拼一次提问，同时把撞墙记录和按键时长清零重新累计</summary>
    private GuidedWalkRequest BuildRequest(ImageRegion screen, string run, string mode, int step, double now, MapPoint? position,
        MapPoint target, GuidedWalkTask task, double camera, double? health)
    {
        using var small = new Mat();
        Cv2.Resize(screen.SrcMat, small, FrameSize, 0, 0, InterpolationFlags.Area);
        Cv2.ImEncode(".jpg", small, out var jpeg, [(int)ImwriteFlags.JpegQuality, FrameQuality]);
        var request = new GuidedWalkRequest
        {
            Run = run,
            Reason = task.Reason.ToString().ToLowerInvariant(),
            Mode = mode,
            Step = step,
            Time = Math.Round(now, 3),
            Position = position is { } p ? [Math.Round(p.X, 2), Math.Round(p.Y, 2)] : null,
            PositionEstimated = _estimator.IsEstimated,
            Goal = [Math.Round(target.X, 2), Math.Round(target.Y, 2)],
            Route = task.Route,
            Camera = Math.Round(camera, 1),
            HeldSeconds = Math.Round(_held, 2),
            Bumps = [.. _bumps],
            Health = health is { } hp ? Math.Round(hp, 2) : null,
            Fights = _fights,
            InAir = FootingReader.Read(screen) is FootingState.Unsupported or FootingState.GliderOrClimb,
            Jpeg = jpeg,
        };
        _bumps.Clear();
        _held = 0;
        return request;
    }

    /// <summary>从墙上松手，往后退一小段</summary>
    private async Task BackOffAsync()
    {
        SetWalking(false);
        InputHub.Foreground.SimulateAction(GIActions.Drop);
        await runtime.Delay(75, ct);
        InputHub.Foreground.SimulateAction(GIActions.MoveBackward, KeyType.KeyDown);
        try
        {
            await runtime.Delay(500, ct);
        }
        finally
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveBackward, KeyType.KeyUp);
        }

        _lastLoop = Now;
    }

    /// <summary>按下或松开前进键，状态没变就不重复发</summary>
    /// <param name="on">要不要往前走</param>
    private void SetWalking(bool on)
    {
        if (on == _walking)
        {
            return;
        }

        _walking = on;
        InputHub.Foreground.SimulateAction(GIActions.MoveForward, on ? KeyType.KeyDown : KeyType.KeyUp);
    }

    /// <summary>把还在路上的提问等完，结果不要了</summary>
    private static async Task DrainAsync(Task? pending)
    {
        if (pending == null)
        {
            return;
        }

        try
        {
            await pending;
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or Newtonsoft.Json.JsonException or OperationCanceledException)
        {
            // 已经不走了，问没问到都无所谓
        }
    }

    /// <summary>把结果告诉服务，失败只提醒</summary>
    private async Task TellEndAsync(GuidedWalkClient client, string run, GuidedWalkResult result)
    {
        try
        {
            await client.EndAsync(run, result, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or OperationCanceledException)
        {
            TaskControl.Logger.LogDebug("[带路] 结果没告诉服务：{Message}", e.Message);
        }
    }
}
