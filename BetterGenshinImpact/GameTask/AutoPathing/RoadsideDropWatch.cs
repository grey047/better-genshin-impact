using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPick;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 走路线时看路边有没有掉落物（顺手捡的"眼睛"）：每秒认约 3 次，认图放在后台，不拖慢走路循环。看到的都记进本段路线共用的掉落物地图；
/// 同一件连着两次看到、在 <see cref="TriggerDistance"/> 米以内，就告诉寻路可以过去捡。去不去、怎么回来由 <see cref="PathExecutor"/> 决定。
/// 只用配置好的掉落物模型（自带模型误报多，走路时每次误报都要停一下）。一条路线一个，模型第一次用时在后台加载，路线结束释放。
/// 除了后台认图，都在走路线程上调用
/// </summary>
internal sealed class RoadsideDropWatch : IDisposable
{
    /// <summary>离人物这么近（米）的才去捡：来回约 3～5 秒。走路时只能按框高估远近，估成 10 米以内的 96% 实际不超过 12 米</summary>
    public const double TriggerDistance = 10;

    /// <summary>
    /// 走路时模型分数到这么高才算看到，比站定拾取的门槛高：野花、蘑菇也有白色小星星，单眼常被认成掉落物。
    /// 2026-12-13 核对：真人走路 27 分钟，会停的 13 次里 3 次认错，用这个门槛全没了，10 次真的都还在；
    /// 我们自己捡到过的近处掉落物，认出来的 66 张里 63 张够这个分数
    /// </summary>
    private const double MinConfidence = 0.7;

    /// <summary>两次认图的间隔（毫秒）</summary>
    private const int IntervalMs = 300;

    /// <summary>两次看到隔得比这还久（秒）就不算连着看到：路边一闪而过的误报（雨丝、反光）大多只有 0.4 秒</summary>
    private const double MaxGapSeconds = 1.0;

    /// <summary>后台加载模型，还没开始时为 null；没配掉落物模型时结果为 null</summary>
    private Task<BgiYoloPredictor?>? _loading;

    /// <summary>后台正在认的那一张，没有时为 null</summary>
    private Task<ScanPickObservation?>? _looking;

    /// <summary>上一次认图开始的时间（秒，<see cref="DropMap.Clock"/>）</summary>
    private double _lookedAt = double.NegativeInfinity;

    /// <summary>上一次看到的那几件，以及是什么时候</summary>
    private IReadOnlyList<DropSpot> _lastSeen = [];

    private double _lastSeenAt = double.NegativeInfinity;

    /// <summary>已经释放，不再开始新的认图</summary>
    private bool _disposed;

    /// <summary>加载好的模型，顺手捡时接着用；还没好时为 null</summary>
    public BgiYoloPredictor? Predictor => _loading is { IsCompletedSuccessfully: true } ? _loading.Result : null;

    /// <summary>
    /// 看一眼：收上一张的结果，再把这一张交给后台。第一次调用时开始加载模型
    /// </summary>
    /// <param name="config">全部配置（掉落物模型路径）</param>
    /// <param name="screen">走路循环这一轮的截图，需要时复制一份，不占用它</param>
    /// <param name="position">人物位置（游戏坐标）</param>
    /// <param name="map">本段路线共用的掉落物地图</param>
    /// <returns>该去捡的那一件，没有时为 null</returns>
    public DropSpot? Look(AllConfig config, ImageRegion screen, MapPoint position, DropMap map)
    {
        if (_disposed)
        {
            return null;
        }

        _loading ??= Task.Run(() => Load(config));
        DropSpot? found = null;
        if (_looking is { IsCompleted: true } done)
        {
            _looking = null;
            if (done is { IsCompletedSuccessfully: true, Result: { } seen })
            {
                found = Judge(map, seen, _lookedAt);
            }
        }

        var now = DropMap.Clock;
        if (found == null && _looking == null && Predictor is { } predictor && now - _lookedAt >= IntervalMs / 1000.0)
        {
            _lookedAt = now;
            var copy = new ImageRegion(screen.SrcMat.Clone(), 0, 0);
            _looking = Task.Run(() => Detect(predictor, copy, position));
        }

        return found;
    }

    /// <summary>忘掉刚才看到的：离开过路线（顺手捡、打怪）以后，之前那一眼不再算"连着看到"</summary>
    public void Forget()
    {
        _lastSeen = [];
        _lastSeenAt = double.NegativeInfinity;
    }

    /// <summary>
    /// 一眼的结果记进地图，挑出该去捡的：连着两次都看到、还没捡、够近的里面最近的。画面里有敌人迹象（箭头、血条）时不停下来捡
    /// </summary>
    /// <param name="map">掉落物地图</param>
    /// <param name="seen">这一眼看到的，带朝向和位置</param>
    /// <param name="time">截图的时间（秒）</param>
    public DropSpot? Judge(DropMap map, ScanPickObservation seen, double time)
    {
        if (seen.Position is not { } position || seen.CameraDeg is not { } yaw)
        {
            return null;
        }

        map.OnInteractions(position, seen.PickInteractions, time);

        // 走路时镜头高低不一定（会自己慢慢回平），远近只按框高估；朝向也稍微滞后，所以算粗看，不覆盖站定看准的位置
        var sights = seen.Frame.Targets
            .Where(c => c.Detection.Confidence >= MinConfidence && c.Detection.Rect.Bottom * 1080.0 / seen.Height >= 100)
            .Select(c => DropMap.Sight(c.Detection.Rect, seen.Width, seen.Height, null))
            .ToList();
        var spots = map.Observe(position, yaw, sights, time, rough: true, looking: false);
        var before = time - _lastSeenAt <= MaxGapSeconds ? _lastSeen : [];
        _lastSeen = spots;
        _lastSeenAt = time;
        if (PickupEnemyWatch.SeesEnemy(seen))
        {
            return null;
        }

        return spots
            .Select((spot, i) => (Spot: spot, sights[i].Distance))
            .Where(s => s.Spot.State == DropSpotState.Open && s.Distance <= TriggerDistance && before.Contains(s.Spot))
            .OrderBy(s => s.Distance)
            .Select(s => s.Spot)
            .FirstOrDefault();
    }

    /// <summary>后台加载掉落物模型，并先认一张空图：第一次推理约要 0.2 秒</summary>
    private static BgiYoloPredictor? Load(AllConfig config)
    {
        if (ScanPickTask.FindDropModel(config, includeOre: false) is not { } model)
        {
            return null;
        }

        var predictor = ScanPickTask.CreatePredictor(model);
        using var blank = new ImageRegion(new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black), 0, 0);
        predictor.Detect(blank.CacheImage);
        return predictor;
    }

    /// <summary>后台认一张：掉落物和敌人迹象，加上视野朝向；出错只记日志，当作没看到</summary>
    private static ScanPickObservation? Detect(BgiYoloPredictor predictor, ImageRegion view, MapPoint position)
    {
        using (view)
        {
            try
            {
                var boxes = predictor.Detect(view.CacheImage)
                    .Select(b => new BgiYoloDetection(b.Name.Name, b.Confidence, new Rect(b.Bounds.X, b.Bounds.Y, b.Bounds.Width, b.Bounds.Height)));
                var frame = new ScanPickTargetFilter(includeOre: false).Update(boxes, view.SrcMat.Width, view.SrcMat.Height);
                return new ScanPickObservation(frame, view.SrcMat.Width, view.SrcMat.Height, false, CameraOrientation.Compute(view.SrcMat),
                    AutoPickTrigger.InteractionCount, position);
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "看路边掉落物时识别出错");
                return null;
            }
        }
    }

    /// <summary>等后台认完再释放模型，不让路线结束等它</summary>
    public void Dispose()
    {
        _disposed = true;
        if (_loading is not { } loading)
        {
            return;
        }

        _ = Task.WhenAll(loading, _looking ?? Task.CompletedTask)
            .ContinueWith(_ =>
            {
                if (loading.IsCompletedSuccessfully)
                {
                    loading.Result?.Dispose();
                }
            }, TaskScheduler.Default);
    }
}
