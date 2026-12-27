using System.Collections.Generic;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;

/// <summary>为什么请带路服务接手</summary>
public enum GuidedWalkReason
{
    /// <summary>练习：没有录好的线，整段由它带</summary>
    Practice,

    /// <summary>走录好的线时小地图认不出位置了</summary>
    Lost,

    /// <summary>走录好的线时卡住了</summary>
    Stuck,
}

/// <summary>这一趟为什么要带、从哪里开始</summary>
/// <param name="Reason">为什么请它接手</param>
/// <param name="Route">录好的线接下来的几个点，第一个就是目标；没有录好的线时是空的</param>
/// <param name="From">出事前最后认出来的位置（地图图像坐标），认不出来就从这里推着走；练习时为空</param>
/// <param name="BlockedHeading">卡住时正往哪边走（度），第一次提问就当成撞过墙的方向报上去；其他情况为空</param>
public sealed record GuidedWalkTask(
    GuidedWalkReason Reason,
    IReadOnlyList<GuidedWalkRoutePoint> Route,
    Point2f? From = null,
    double? BlockedHeading = null);
