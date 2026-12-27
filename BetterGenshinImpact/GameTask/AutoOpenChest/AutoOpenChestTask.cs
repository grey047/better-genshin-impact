using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPick;
using BetterGenshinImpact.GameTask.AutoPick.Assets;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoOpenChest;

/// <summary>
/// 识别宝箱图标，走向宝箱并开启：转镜头对准图标，走过去，看到宝箱的 F 提示就开，再等自动拾取捡完掉出来的东西。
/// 只去 <see cref="ChestApproach.MaxDistanceMeters"/> 米以内的，最多 <see cref="TimeLimitSeconds"/> 秒，走不到就不开。
/// 走位判定见 <see cref="ChestApproach"/>。隔着水、在高处的箱子认不出来，靠走不近和时限放弃。
/// </summary>
public class AutoOpenChestTask : ISoloTask<NoParam, NoData>
{
    /// <summary>走向一个宝箱最多用多少秒</summary>
    private const double TimeLimitSeconds = 15;

    /// <summary>看到宝箱提示以后，最多等多少秒让它开</summary>
    private const double OpenLimitSeconds = 3;

    /// <summary>箱子开了以后，最多等多少秒让自动拾取捡完</summary>
    private const double CollectLimitSeconds = 4;

    /// <summary>这么久（毫秒）没再捡到东西，就算捡完了</summary>
    private const int CollectQuietMs = 1200;

    /// <summary>镜头偏得不多时边走边转，偏了这么多度以上就停下来转</summary>
    private const double TurnWhileWalkingDegrees = 20;

    /// <summary>同一个箱子前后两次算出来的位置最多差这么多米</summary>
    private const double SameChestMeters = 6;

    /// <summary>
    /// 本次运行使用的运行环境
    /// </summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 配置根（拾取键）
    /// </summary>
    private readonly AllConfig _config;

    /// <summary>人物定位，用来算箱子在地图上的位置；为空时不记位置</summary>
    public PickupLocator? Locator { get; init; }

    /// <summary>去过但没开成的箱子，不再去</summary>
    public IReadOnlyCollection<MapPoint> Skip { get; init; } = [];

    /// <summary>这次去的箱子在地图上的位置，没算出来为空</summary>
    public MapPoint? Chest { get; private set; }

    /// <summary>
    /// 创建开宝箱任务
    /// </summary>
    /// <param name="runtime">本次运行使用的运行环境</param>
    /// <param name="config">配置根</param>
    public AutoOpenChestTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime;
        _config = config;
    }

    /// <summary>画面上有没有宝箱图标（在画面外的箱子，图标会贴在屏幕边上）</summary>
    /// <param name="screen">整个游戏画面</param>
    public static bool SeesChest(ImageRegion screen)
    {
        using var icon = screen.Find(RecognitionAssets.Get("AutoOpenChest", "ChestIcon", screen));
        return !icon.IsEmpty();
    }

    /// <summary>
    /// 识别宝箱图标并走过去开启。画面中没有宝箱图标时跳过；没走到、没开成返回失败和原因。取消时抛出异常
    /// </summary>
    /// <param name="param">空参数</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>任务结果</returns>
    public async Task<SoloTaskResult<NoData>> RunAsync(NoParam param, CancellationToken ct)
    {
        using (var first = _runtime.CaptureToRectArea())
        {
            if (!SeesChest(first))
            {
                return SoloTaskResult.Skipped("chest_not_found", "未识别到宝箱");
            }
        }

        // 战后拾取把镜头压低了，先回正，箱子才在画面里
        InputHub.Foreground.Mouse.MiddleButtonClick();
        await _runtime.Delay(500, ct);

        try
        {
            if (await WalkToChestAsync(ct) is { } reason)
            {
                return SoloTaskResult.Failed("chest_not_reached", reason);
            }
        }
        finally
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        }

        if (!await OpenAsync(ct))
        {
            return SoloTaskResult.Failed("chest_not_opened", "看到了宝箱提示，但没开成");
        }

        await CollectAsync(ct);
        return SoloTaskResult.Success("宝箱已开启");
    }

    /// <summary>
    /// 走到出现宝箱的 F 提示为止
    /// </summary>
    /// <returns>走到了为空；没走到返回原因</returns>
    private async Task<string?> WalkToChestAsync(CancellationToken ct)
    {
        var approach = new ChestApproach();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < TimeLimitSeconds)
        {
            using var screen = _runtime.CaptureToRectArea();
            if (HasChestPrompt(screen))
            {
                return null;
            }

            if (Bv.GetMotionStatus(screen) != MotionStatus.Normal)
            {
                // 爬上了墙或者掉下去了：松手下来，不去了
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                InputHub.Foreground.SimulateAction(GIActions.Drop);
                return "路上要爬或者飞";
            }

            // 去过、没开成的箱子不算数，别的照去
            var here = Locator?.Locate(screen);
            var yaw = CameraOrientation.Compute(screen.SrcMat);
            var markers = ChestMarkerReader.FindAll(screen)
                .Select(marker => (Marker: marker, Spot: SpotOf(marker, here, yaw)))
                .Where(c => c.Spot is not { } spot || Skip.All(tried => tried.DistanceTo(spot) > SameChestMeters))
                .ToList();
            var nearest = markers.Where(c => c.Spot != null).OrderBy(c => c.Marker.DistanceMeters).FirstOrDefault();
            Chest = nearest.Spot ?? Chest;

            var decision = approach.Decide(markers.Select(c => c.Marker).ToList(), clock.Elapsed.TotalSeconds);
            if (decision.Step == ChestStep.GiveUp)
            {
                return decision.Reason;
            }

            await ExecuteAsync(decision, ct);
        }

        return $"{TimeLimitSeconds:F0} 秒内没走到";
    }

    /// <summary>做一步动作</summary>
    /// <param name="decision">这一步的决定</param>
    /// <param name="ct">取消令牌</param>
    private async Task ExecuteAsync(ChestDecision decision, CancellationToken ct)
    {
        switch (decision.Step)
        {
            case ChestStep.Forward:
                // 一直按着，下一眼再看要不要转
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                await _runtime.Delay(150, ct);
                break;
            case ChestStep.Turn when Math.Abs(decision.TurnDegrees) <= TurnWhileWalkingDegrees:
                CameraTurn.MoveNow(CameraTurn.Units(decision.TurnDegrees));
                await _runtime.Delay(150, ct);
                break;
            case ChestStep.Turn:
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                await _runtime.Delay(100, ct);
                if (CameraTurn.ReadYaw(_runtime) is { } yaw)
                {
                    await CameraTurn.TurnToAsync(_runtime, yaw + decision.TurnDegrees, () => CameraTurn.ReadYaw(_runtime), CameraTurn.MoveNow, ct);
                }

                break;
            case ChestStep.Creep:
            case ChestStep.Jump:
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                await _runtime.Delay(80, ct);
                if (decision.Step == ChestStep.Jump)
                {
                    InputHub.Foreground.SimulateAction(GIActions.Jump);
                    await _runtime.Delay(400, ct);
                }

                await _runtime.Delay(70, ct);
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                await _runtime.Delay(250, ct);
                break;
            default:
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                await _runtime.Delay(250, ct);
                break;
        }
    }

    /// <summary>
    /// 开箱：自动拾取认得宝箱的会自己按；没按的这里按。F 停在别的行上时先滚过去。提示没了才算开了
    /// </summary>
    /// <returns>开了为 true</returns>
    private async Task<bool> OpenAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var gone = 0;
        while (clock.Elapsed.TotalSeconds < OpenLimitSeconds)
        {
            // 先等自动拾取
            await _runtime.Delay(300, ct);
            using var screen = _runtime.CaptureToRectArea();
            using var prompt = screen.Find(RecognitionAssets.Get("AutoOpenChest", "ChestFIcon", screen));
            if (prompt.IsEmpty())
            {
                // 连着两眼都没有才算，避免列表滚动、闪一下看漏
                if (++gone >= 2)
                {
                    return true;
                }

                continue;
            }

            gone = 0;
            var assets = AutoPickAssets.Get(screen, _config.AutoPickConfig.PickKey);
            using var key = screen.Find(assets.PickRo);
            if (key.IsEmpty() || AutoPickTrigger.MillisecondsSinceLastInteraction < 300)
            {
                continue;
            }

            var rowOffset = key.Y + key.Height / 2.0 - (prompt.Y + prompt.Height / 2.0);
            if (Math.Abs(rowOffset) <= key.Height)
            {
                InputHub.Foreground.Keyboard.KeyPress(assets.PickVk);
            }
            else
            {
                // 宝箱在 F 的上面就往上滚一格，在下面就往下滚
                InputHub.Foreground.Mouse.VerticalScroll(Math.Sign(rowOffset));
            }
        }

        return false;
    }

    /// <summary>站着等自动拾取把箱子里掉出来的东西捡完</summary>
    private async Task CollectAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < CollectLimitSeconds
               && (clock.ElapsedMilliseconds < CollectQuietMs || AutoPickTrigger.MillisecondsSinceLastInteraction < CollectQuietMs))
        {
            await _runtime.Delay(200, ct);
        }
    }

    /// <summary>F 列表里有没有宝箱。上了锁的箱子没有这个提示</summary>
    private static bool HasChestPrompt(ImageRegion screen)
    {
        using var prompt = screen.Find(RecognitionAssets.Get("AutoOpenChest", "ChestFIcon", screen));
        return !prompt.IsEmpty();
    }

    /// <summary>由人物位置、视野朝向和图标的方向、距离算出箱子在地图上的位置；定位或距离读不出来为空</summary>
    /// <param name="marker">宝箱图标</param>
    /// <param name="here">人物位置</param>
    /// <param name="yaw">视野朝向（度）</param>
    private static MapPoint? SpotOf(ChestMarker marker, MapPoint? here, double yaw)
    {
        if (here is not { } position || marker.DistanceMeters is not { } distance)
        {
            return null;
        }

        var (dx, dy) = DropMap.Direction(yaw + (marker.X - 960) * ScanPickTracker.DegreesPerPixel1080);
        return new MapPoint(position.X + dx * distance, position.Y + dy * distance);
    }
}
