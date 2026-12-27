using System;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 走路途中出了事就留下前后几秒的画面，怎么留见 <see cref="IncidentRecorder"/>；
/// 录像模式开着时，把走到哪、到点做什么动作也记进去，见 <see cref="RunRecorder"/>
/// </summary>
public partial class PathExecutor
{
    /// <summary>掉了这么多血（占满血的比例）才算，血条读数本身有一两个百分点的抖动</summary>
    private const double HurtDrop = 0.05;

    /// <summary>录像时两次记位置至少隔多久（秒），和画面差不多密就够了</summary>
    private const double PositionNoteInterval = 0.25;

    /// <summary>上一次往录像里记位置的时刻（秒）</summary>
    private double _positionNotedAt = double.NegativeInfinity;

    /// <summary>走向这个点以来场上角色血最多的时候；还没读到过为空</summary>
    private double? _walkHealth;

    /// <summary>留下前后几秒的画面，并记下正走向哪个点</summary>
    /// <param name="reason">出了什么事</param>
    /// <param name="waypoint">正走向的点</param>
    private void RecordIncident(string reason, WaypointForTrack waypoint) =>
        App.GetService<IncidentRecorder>()?.Save(reason, _routeName, new
        {
            segment = CurWaypoints.Item1, point = CurWaypoint.Item1, map = waypoint.MapName,
            x = waypoint.GameX, y = waypoint.GameY, move = waypoint.MoveMode, action = waypoint.Action,
        });

    /// <summary>录像时记下人在哪、镜头朝哪、在走还是在爬或在飞、要去哪个点；没在录就什么都不做。只记真认出来的位置</summary>
    /// <param name="screen">认位置用的那张画面</param>
    /// <param name="waypoint">正走向的点</param>
    /// <param name="position">位置（地图图像坐标）</param>
    private void NotePosition(ImageRegion screen, WaypointForTrack waypoint, Point2f position)
    {
        if (App.GetService<RunRecorder>() is not { IsRecording: true } recorder || DropMap.Clock - _positionNotedAt < PositionNoteInterval ||
            MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod).ConvertImageCoordinatesToGenshinMapCoordinates(position) is not { } game)
        {
            return;
        }

        _positionNotedAt = DropMap.Clock;
        recorder.Note("pos", new
        {
            p = new[] { Math.Round(game.X, 2), Math.Round(game.Y, 2) },
            cam = Math.Round(CameraOrientation.Compute(screen.SrcMat), 1), motion = MotionName(Bv.GetMotionStatus(screen)),
            to = new[] { waypoint.GameX, waypoint.GameY }, map = waypoint.MapName,
            segment = CurWaypoints.Item1, point = CurWaypoint.Item1, move = waypoint.MoveMode, action = waypoint.Action,
        });
    }

    /// <summary>录像时记下到点的动作（打怪、采集）什么时候开始、什么时候做完</summary>
    /// <param name="waypoint">走到的点</param>
    /// <param name="state">start 或 end</param>
    private static void NoteAction(WaypointForTrack waypoint, string state) =>
        App.GetService<RunRecorder>()?.Note("action", new { action = waypoint.Action, state, x = waypoint.GameX, y = waypoint.GameY });

    /// <summary>人在干什么的写法，和撞东西录像脚本一致</summary>
    private static string MotionName(MotionStatus motion) => motion switch
    {
        MotionStatus.Climb => "climb",
        MotionStatus.Fly => "fly",
        _ => "walk",
    };

    /// <summary>走路时场上角色掉了血就留画面：挨打、摔伤都算，是哪一种看画面才知道</summary>
    /// <param name="screen">整个游戏画面</param>
    /// <param name="waypoint">正走向的点</param>
    private void RecordIfHurt(ImageRegion screen, WaypointForTrack waypoint)
    {
        if (PartyHealthRecognition.ReadActive(screen.SrcMat) is not { } now)
        {
            return;
        }

        if (_walkHealth - now >= HurtDrop)
        {
            RecordIncident("掉血", waypoint);
            _walkHealth = now;
        }
        else if (_walkHealth is not { } best || now > best)
        {
            _walkHealth = now;
        }
    }
}
