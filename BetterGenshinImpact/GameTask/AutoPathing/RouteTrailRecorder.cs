using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 离开路线期间在后台每秒记一次位置，记进 <see cref="RouteTrail"/>（原路退回用）。
/// 用自己的一份小地图匹配（<see cref="PickupLocator"/>，第一次从寻路的位置附近找），打架、捡东西时也照样记；
/// 小地图被挡住（大招动画、菜单）的那一秒跳过
/// </summary>
public sealed class RouteTrailRecorder : IAsyncDisposable
{
    /// <summary>两次记位置之间隔多久（毫秒）</summary>
    private const int IntervalMs = 1000;

    /// <summary>截图所用的运行环境</summary>
    private readonly GameRuntime _runtime;

    /// <summary>认位置用的小地图匹配</summary>
    private readonly PickupLocator _locator;

    /// <summary>停止后台记录</summary>
    private readonly CancellationTokenSource _stop;

    /// <summary>后台每秒记一次的循环</summary>
    private readonly Task _loop;

    /// <summary>已经停了：1 表示停了</summary>
    private int _stopped;

    /// <summary>开始在后台记</summary>
    /// <param name="runtime">运行环境</param>
    /// <param name="locator">认位置用的小地图匹配</param>
    /// <param name="anchor">离开的点（游戏坐标）</param>
    /// <param name="ct">路线的取消令牌</param>
    public RouteTrailRecorder(GameRuntime runtime, PickupLocator locator, MapPoint anchor, CancellationToken ct)
    {
        _runtime = runtime;
        _locator = locator;
        Trail = new RouteTrail(anchor);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>记下的路。停了以后才能读</summary>
    public RouteTrail Trail { get; }

    /// <summary>停下来，返回记下的路</summary>
    public async Task<RouteTrail> StopAsync()
    {
        await DisposeAsync();
        return Trail;
    }

    /// <summary>停止后台记录，可以重复调用</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        await _stop.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
    }

    /// <summary>后台循环：每秒记一次，直到停止</summary>
    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            RecordOne();
            await Task.Delay(IntervalMs, _stop.Token);
        }
    }

    /// <summary>截一张认位置，认出来就记下；失败只记调试日志</summary>
    private void RecordOne()
    {
        try
        {
            using var region = _runtime.CaptureToRectArea();
            if (_locator.Locate(region) is { } position)
            {
                Trail.Add(position);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Logger.LogDebug(e, "[原路退回] 记位置失败");
        }
    }
}
