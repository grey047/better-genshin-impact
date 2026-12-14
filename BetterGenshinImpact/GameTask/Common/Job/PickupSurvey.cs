using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 看一圈的结果
/// </summary>
/// <param name="Views">每个方向看到的，带着那一眼的视野朝向和人物位置，按看的先后排列；读不出朝向或位置时为空</param>
/// <param name="Stop">调用方叫停的原因（例如又看到敌人），没有叫停时为 null</param>
/// <param name="Turned">实际一共转了多少度，读不出时为 null</param>
/// <param name="Reliable">转的角度和应该转的差不多；差太多时中间几眼的朝向不准，只能当粗看用</param>
/// <param name="SettleMs">每次转完等了多少毫秒画面才停</param>
/// <param name="TotalMs">一共用了多少毫秒</param>
public sealed record PickupSurveyResult(IReadOnlyList<ScanPickObservation> Views, string? Stop, double? Turned, bool Reliable, IReadOnlyList<int> SettleMs,
    int TotalMs)
{
    /// <summary>看成了：每个方向都有朝向和位置，可以记进掉落物地图</summary>
    public bool Ok => Views.Count > 0;
}

/// <summary>
/// 看一圈要用的镜头操作
/// </summary>
/// <param name="Capture">截一张图，由看一圈释放</param>
/// <param name="ReadYaw">截一张图读小地图视野朝向（度），读不出为 null</param>
/// <param name="Move">发出一次水平转动（鼠标单位，右为正）</param>
/// <param name="Delay">等待（毫秒），取消时抛异常</param>
public sealed record PickupSurveyCamera(Func<ImageRegion> Capture, Func<double?> ReadYaw, Action<int> Move, Func<int, CancellationToken, Task> Delay);

/// <summary>
/// 战后站定快速看一圈（约 1.5 秒），把看到的掉落物全记下来，再按远近去捡（2026-12-13 用户："看到光柱停一停，记一下大概方位"）。
/// 快在三处：
/// <list type="number">
/// <item>每次转 60°，转 5 次看满一圈（画面左右约 80°，相邻两眼重叠约 20°）；原来每次 50°、看 8 次；</item>
/// <item>转完只等画面停下（约 0.15～0.2 秒，见 <see cref="PictureMotion"/>），不等小地图的视野朝向跟上（约 0.45 秒）；</item>
/// <item>识别放到后台，边转边认，不占转的时间。</item>
/// </list>
/// 朝向只在开头和结尾各读一次（都等停稳），中间按每次转动量平分：五次发的鼠标量相同，转的角度也相同。
/// 人站着不动，位置只定位一次。独占键鼠时才能用（战斗已经结束）
/// </summary>
/// <param name="camera">镜头操作</param>
/// <param name="detect">认一张截图（后台线程调用，一张接一张，不会同时调用）</param>
/// <param name="locate">从一张截图定位人物（后台线程调用，只调用一次）</param>
/// <param name="stopCheck">每认完一张问一次调用方要不要停，为 null 时不问</param>
public sealed class PickupSurvey(PickupSurveyCamera camera, Func<ImageRegion, ScanPickObservation> detect, Func<ImageRegion, MapPoint?> locate,
    Func<ScanPickObservation, string?>? stopCheck)
{
    /// <summary>转几次、每次多少度：5 次 60° 正好看满一圈</summary>
    public const int Turns = 5;

    public const double StepDegrees = 60;

    /// <summary>发出转动以后先等多久再看画面（毫秒）：游戏响应 30～60 毫秒，再早看到的还是转之前的画面</summary>
    private const int FirstLookDelayMs = 70;

    /// <summary>看画面停没停的间隔（毫秒，另加一次截图约 15 毫秒）：太密会截到同一帧</summary>
    private const int LookIntervalMs = 25;

    /// <summary>画面一直不停（大片水面、特效）时最多等多久（毫秒）：用户录像里转完 0.2 秒离最终画面已不到 1°</summary>
    private const int MaxSettleMs = 350;

    /// <summary>这么久（毫秒）画面还和转之前一样，就看小地图朝向：也没动说明这次输入被吞了，重发一次</summary>
    private const int ResendAfterMs = 300;

    /// <summary>小地图朝向离转之前还在这么多度以内，算没转（朝向比画面慢，但 0.3 秒时早就转过一大半了）</summary>
    private const double NotTurnedDegrees = 15;

    /// <summary>最后一次转动到读小地图朝向至少隔多久（毫秒）：朝向比画面慢</summary>
    private const int YawLagMs = 450;

    /// <summary>读朝向时相邻两次差在这以内（度）算停稳，最多读这么久（毫秒）</summary>
    private const double SteadyYawDegrees = 1.5;

    private const int MaxYawWaitMs = 600;

    /// <summary>读朝向的间隔（毫秒）</summary>
    private const int YawIntervalMs = 40;

    /// <summary>一圈实际转的和应该转的差这么多度以内才算可靠（也才用来修正每度鼠标单位），差太多说明有输入没生效</summary>
    private const double ToleranceDegrees = 45;

    /// <summary>看一圈</summary>
    /// <param name="ct">取消令牌</param>
    public async Task<PickupSurveyResult> RunAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var settle = new List<int>();

        // 1. 开头的朝向：等停稳再读（刚回正镜头，画面可能还在转）
        if (await ReadSteadyYawAsync(ct) is not { } startYaw)
        {
            return new PickupSurveyResult([], null, null, false, settle, (int)clock.ElapsedMilliseconds);
        }

        using var motion = new PictureMotion();
        var views = new List<Task<ScanPickObservation>>();
        var here = Task.FromResult<MapPoint?>(null);
        var checkedViews = 0;
        string? stop = null;
        long turnedAt = 0;
        var units = CameraTurn.Units(StepDegrees);
        try
        {
            // 2. 看一眼、转 60°、等画面停，一共六眼。截图交给后台认，这边接着转
            for (var i = 0; ; i++)
            {
                var view = camera.Capture();
                using var strip = PictureMotion.Strip(view.SrcMat);
                var previous = views.LastOrDefault();
                if (i == 0)
                {
                    // 第一张顺便定位：人站着不动，一次就够。和识别共用这张截图，所以排在同一个后台任务里，先定位
                    var located = new TaskCompletionSource<MapPoint?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    here = located.Task;
                    views.Add(Task.Run(() => DetectView(view, null, located), CancellationToken.None));
                }
                else
                {
                    views.Add(Task.Run(() => DetectView(view, previous, null), CancellationToken.None));
                }

                // 认完的逐张问要不要停：一圈只有一秒多，不等没认完的
                for (; checkedViews < views.Count && views[checkedViews].IsCompletedSuccessfully; checkedViews++)
                {
                    stop ??= stopCheck?.Invoke(views[checkedViews].Result);
                }

                if (stop != null || i == Turns)
                {
                    break;
                }

                camera.Move(units);
                turnedAt = Stopwatch.GetTimestamp();
                settle.Add(await WaitPictureStillAsync(motion, strip, startYaw + i * StepDegrees, units, ct));
            }

            // 3. 结尾的朝向：等小地图跟上来再读
            double? endYaw = null;
            if (stop == null)
            {
                var lag = YawLagMs - (int)Stopwatch.GetElapsedTime(turnedAt).TotalMilliseconds;
                if (lag > 0)
                {
                    await camera.Delay(lag, ct);
                }

                endYaw = await ReadSteadyYawAsync(ct);
            }

            var seen = await Task.WhenAll(views);
            for (; stop == null && checkedViews < seen.Length; checkedViews++)
            {
                stop = stopCheck?.Invoke(seen[checkedViews]);
            }

            var position = await here;
            if (stop != null || endYaw is not { } end || position == null)
            {
                return new PickupSurveyResult([], stop, null, false, settle, (int)clock.ElapsedMilliseconds);
            }

            // 4. 每一眼的朝向：实际一共转的角度按次数平分
            var turned = Turns * StepDegrees + CameraTurn.Wrap180(end - startYaw - Turns * StepDegrees);
            var reliable = Math.Abs(turned - Turns * StepDegrees) <= ToleranceDegrees;
            if (reliable)
            {
                CameraTurn.Learn(units, turned / Turns);
            }
            else
            {
                Logger.LogWarning("[PICKUP] 看一圈应该转 {Want:F0}°，实际转了 {Turned:F0}°，这一圈记的方位可能不准", Turns * StepDegrees, turned);
            }

            return new PickupSurveyResult(Arrange(seen, startYaw, turned, position.Value), null, turned, reliable, settle,
                (int)clock.ElapsedMilliseconds);
        }
        finally
        {
            // 中途取消、出错时等后台认完（它还拿着截图和模型），异常不盖过原来的
            try
            {
                await Task.WhenAll(views);
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "看一圈时识别出错");
            }
        }
    }

    /// <summary>给每一眼填上朝向（一共转的角度按次数平分）和人物位置</summary>
    /// <param name="views">每一眼看到的，按先后排列</param>
    /// <param name="startYaw">第一眼的朝向（度）</param>
    /// <param name="turned">从第一眼到最后一眼一共转了多少度</param>
    /// <param name="position">人物位置</param>
    public static IReadOnlyList<ScanPickObservation> Arrange(IReadOnlyList<ScanPickObservation> views, double startYaw, double turned, MapPoint position) =>
        views.Select((view, i) => view with
        {
            CameraDeg = ((startYaw + turned * i / Math.Max(1, views.Count - 1)) % 360 + 360) % 360,
            Position = position,
        }).ToList();

    /// <summary>后台认一张：等前一张认完（模型一次只认一张），第一张先定位</summary>
    /// <param name="view">截图，认完释放</param>
    /// <param name="previous">前一张的任务</param>
    /// <param name="located">第一张用：定位结果放这里</param>
    private async Task<ScanPickObservation> DetectView(ImageRegion view, Task<ScanPickObservation>? previous, TaskCompletionSource<MapPoint?>? located)
    {
        using (view)
        {
            located?.SetResult(locate(view));
            if (previous != null)
            {
                await previous;
            }

            return detect(view);
        }
    }

    /// <summary>
    /// 转完等画面停下：连续两帧几乎一样就算停了。画面一直和转之前一样时再看小地图朝向（朝着海面、天空时转过去也差不多一个样），
    /// 朝向也没动才是输入被吞了，重发一次
    /// </summary>
    /// <param name="motion">画面比较</param>
    /// <param name="before">转之前那一帧</param>
    /// <param name="yawBefore">转之前大约的朝向（度）</param>
    /// <param name="units">这次转动的鼠标量，重发用</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>等了多少毫秒</returns>
    private async Task<int> WaitPictureStillAsync(PictureMotion motion, Mat before, double yawBefore, int units, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var resent = false;
        Mat? last = null;
        try
        {
            await camera.Delay(FirstLookDelayMs, ct);
            while (true)
            {
                Mat now;
                using (var view = camera.Capture())
                {
                    now = PictureMotion.Strip(view.SrcMat);
                }

                var still = last != null && motion.Compare(last, now).Still;
                var notMoved = motion.Compare(before, now) is { } moved && (moved.Identical || moved.Still);
                last?.Dispose();
                last = now;
                if (notMoved && !resent && clock.ElapsedMilliseconds >= ResendAfterMs)
                {
                    if (camera.ReadYaw() is not { } yaw || Math.Abs(CameraTurn.Wrap180(yaw - yawBefore)) > NotTurnedDegrees)
                    {
                        return (int)clock.ElapsedMilliseconds;
                    }

                    resent = true;
                    Logger.LogDebug("[PICKUP] 看一圈：转镜头没有生效，重发一次");
                    camera.Move(units);
                    clock.Restart();
                    await camera.Delay(FirstLookDelayMs, ct);
                    continue;
                }

                if ((still && !notMoved) || clock.ElapsedMilliseconds >= MaxSettleMs)
                {
                    return (int)clock.ElapsedMilliseconds;
                }

                await camera.Delay(LookIntervalMs, ct);
            }
        }
        finally
        {
            last?.Dispose();
        }
    }

    /// <summary>读停稳的视野朝向：相邻两次差不多就算停了，一直不停时取最后一次读到的；读不出为 null</summary>
    /// <param name="ct">取消令牌</param>
    private async Task<double?> ReadSteadyYawAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        double? previous = null;
        while (true)
        {
            var now = camera.ReadYaw();
            if (now is { } y && previous is { } p && Math.Abs(CameraTurn.Wrap180(y - p)) <= SteadyYawDegrees)
            {
                return y;
            }

            previous = now ?? previous;
            if (clock.ElapsedMilliseconds >= MaxYawWaitMs)
            {
                return previous;
            }

            await camera.Delay(YawIntervalMs, ct);
        }
    }
}
