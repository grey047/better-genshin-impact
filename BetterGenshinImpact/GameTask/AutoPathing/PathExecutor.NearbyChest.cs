using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoOpenChest;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.SoloTask;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 打完一个战斗点、捡完掉落物以后，画面上有宝箱图标就去开了再接着走（2026-12-16：四天里约 9 个带图标的宝箱没开）。
/// 怎么走过去、怎么开由 <see cref="AutoOpenChestTask"/> 管，这里只管什么时候去；开完和打怪、捡东西一起沿来时的路走回战斗点（原路退回）。
/// 只接在路线的战斗点后面：地脉花的奖励用的是同一个图标，由地脉花任务自己领。
/// </summary>
public partial class PathExecutor
{
    /// <summary>一个战斗点最多开几个宝箱</summary>
    private const int MaxChestsPerFight = 3;

    /// <summary>这条路线上去过但没开成的宝箱，不再去</summary>
    private readonly List<MapPoint> _unopenedChests = [];

    /// <summary>打完以后开旁边的宝箱。走回路线由打完以后的原路退回一起管</summary>
    /// <param name="waypoint">刚打完的战斗点</param>
    private async Task OpenNearbyChestsAsync(WaypointForTrack waypoint)
    {
        if (!FightConfigOfRoute.OpenChestAfterFightEnabled)
        {
            return;
        }

        // 1. 看一眼有没有，没有就不耽误
        using (var screen = _runtime.CaptureToRectArea())
        {
            if (!AutoOpenChestTask.SeesChest(screen) || Bv.GetMotionStatus(screen) != MotionStatus.Normal)
            {
                return;
            }
        }

        // 2. 一个一个开，有一个没开成就不再试别的
        for (var i = 0; i < MaxChestsPerFight; i++)
        {
            var task = new AutoOpenChestTask(_runtime, _config)
            {
                Locator = PickupLocator.TryCreate(waypoint.MapName, waypoint.MapMatchMethod),
                Skip = _unopenedChests,
            };
            var result = await task.RunAsync(NoParam.Instance, ct);
            if (result.Kind == SoloTaskResultKind.Skipped)
            {
                break;
            }

            if (result.Kind != SoloTaskResultKind.Succeeded)
            {
                Logger.LogInformation("[开宝箱] 没开：{Reason}", result.Message);
                if (task.Chest is { } chest)
                {
                    _unopenedChests.Add(chest);
                }

                break;
            }

            Logger.LogInformation("[开宝箱] 开了旁边的宝箱");
        }
    }
}
