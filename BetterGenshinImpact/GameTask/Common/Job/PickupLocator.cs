using System;
using System.Diagnostics;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 掉落物地图用的人物定位：和寻路同一套小地图匹配，换成游戏坐标（1 单位约 1 米）。
/// 地图名来自寻路当前的路径点；不是从寻路进的战斗没有地图名，不创建定位器，拾取照旧不用地图。
/// 用自己的一份匹配状态（<see cref="NavigationInstance"/>），不碰寻路共用的"上一个位置"：原来直接调 <see cref="Navigation.GetPosition"/>，
/// 战斗中结束检测打开编队界面挡住了小地图，匹配到 500 多米外，寻路的上一个位置跟着被改掉；捡完东西回到路线时一直在错的地方附近找，
/// 放弃了整条路线（2026-11-29 21:54 桌面分身，秋分山西侧）。第一次定位从寻路的上一个位置附近匹配（只读一次寻路的位置，不写回；
/// 寻路还没定位过时做全图匹配），之后在自己上一次接受的位置附近局部匹配
/// </summary>
/// <param name="mapName">地图名（寻路路径点的 MapName）</param>
/// <param name="mapMatchMethod">匹配方法（寻路路径点的 MapMatchMethod）</param>
public sealed class PickupLocator(string mapName, string mapMatchMethod)
{
    /// <summary>两次定位之间人物最快能走多远（米/秒），超出的当作匹配错了</summary>
    private const double MaxSpeed = 15;

    /// <summary>跳变判断的余量（米），容下定位本身的抖动</summary>
    private const double JumpSlack = 3;

    /// <summary>连续这么多次都"跳变"，说明是之前那个位置错了，接受新的</summary>
    private const int MaxRejects = 3;

    /// <summary>本定位器自己的小地图匹配状态（上一个位置），和寻路的互不影响</summary>
    private readonly NavigationInstance _navigation = new();

    /// <summary>上一次接受的位置（游戏坐标）</summary>
    private MapPoint? _last;

    /// <summary>上一次接受的位置（地图图像坐标），跳变被拒时把匹配状态退回这里</summary>
    private Point2f _lastImage;

    /// <summary>上一次接受位置的时间戳</summary>
    private long _lastTimestamp;

    /// <summary>连续被当作跳变拒绝的次数</summary>
    private int _rejects;

    /// <summary>从寻路位置附近开始找、还一次都没定位成功时，主界面下连续失败这么多次就改回全图匹配（约 2 秒）</summary>
    private const int MaxSeedFailures = 8;

    /// <summary>第一次定位是否从寻路的上一个位置附近找（还没成功过）</summary>
    private bool _seeded;

    /// <summary>从寻路位置附近找时，主界面下连续失败的次数</summary>
    private int _seedFailures;

    /// <summary>地图名</summary>
    public string MapName => mapName;

    /// <summary>
    /// 有地图名时创建定位器，否则返回 null。匹配方法为空时原样传下去，和寻路一样由地图管理器取配置里的默认方法
    /// （2026-11-29 实测：1079 条路线的 map_match_method 是空字符串，原来要求非空，地图一次都没建起来）
    /// </summary>
    /// <param name="mapName">地图名</param>
    /// <param name="mapMatchMethod">匹配方法，可为空</param>
    public static PickupLocator? TryCreate(string? mapName, string? mapMatchMethod)
    {
        if (string.IsNullOrWhiteSpace(mapName))
        {
            return null;
        }

        var locator = new PickupLocator(mapName, mapMatchMethod ?? "");

        // 寻路刚走到这里：第一次定位从寻路的上一个位置附近找，不做全图匹配。全图匹配在至冬要 10 秒左右（别的地区约 2 秒），
        // 这期间接敌监视一帧都出不来，开打阶段什么都看不见（2026-12-08 至冬第 2～8 场开打后 10～12 秒才出第一帧）
        if (Navigation.PrevPosition is { } prev)
        {
            locator._navigation.SetPrevPosition(prev.X, prev.Y);
            locator._seeded = true;
        }

        return locator;
    }

    /// <summary>
    /// 定位一帧。不在主界面（编队界面、菜单、大招动画挡住小地图）、匹配失败或位置跳变时返回 null
    /// </summary>
    /// <param name="region">整张截图</param>
    public MapPoint? Locate(ImageRegion region)
    {
        try
        {
            // 1. 小地图看不到时匹配不可信，不定位，也不让错误结果进匹配状态
            if (!Bv.IsInMainUi(region))
            {
                return null;
            }

            // 2. 在自己上一次的位置附近匹配（第一次全图匹配），换成游戏坐标
            var image = _navigation.GetPosition(region, mapName, mapMatchMethod);
            if (image == default ||
                MapManager.GetMap(mapName, mapMatchMethod).ConvertImageCoordinatesToGenshinMapCoordinates(image) is not { } game)
            {
                // 从寻路位置附近一直找不到（起点不对）：改回全图匹配
                if (_seeded && _last == null && ++_seedFailures >= MaxSeedFailures)
                {
                    _seeded = false;
                    _navigation.Reset();
                    Logger.LogDebug("掉落物地图：从寻路位置附近连续 {Count} 次定位失败，改为全图匹配", MaxSeedFailures);
                }

                return null;
            }

            // 3. 跳得比人物能走的还远：当作匹配错了，匹配状态退回上一次接受的位置；连续几次都这样才接受新的
            var p = new MapPoint(game.X, game.Y);
            var now = Stopwatch.GetTimestamp();
            if (_last is { } last && _rejects < MaxRejects &&
                p.DistanceTo(last) > MaxSpeed * Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds + JumpSlack)
            {
                _rejects++;
                _navigation.SetPrevPosition(_lastImage.X, _lastImage.Y);
                return null;
            }

            _rejects = 0;
            _last = p;
            _lastImage = image;
            _lastTimestamp = now;
            return p;
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "掉落物地图定位失败");
            return null;
        }
    }
}
