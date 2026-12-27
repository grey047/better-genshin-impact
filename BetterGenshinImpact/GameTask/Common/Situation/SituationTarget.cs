using System;
using BetterGenshinImpact.GameTask.Common.Job;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>正在走向的点（路线点，或者原路退回时要去的那个点）</summary>
/// <param name="Position">位置（游戏坐标，1 单位 1 米）</param>
/// <param name="MapName">地图名，接手时自己认位置用</param>
/// <param name="MapMatchMethod">小地图匹配方式，同上</param>
public sealed record SituationGoal(MapPoint Position, string MapName, string MapMatchMethod);

/// <summary>
/// 发给 4b 的"下一个点"（第三轮，用户 2026-12-20：4b 要能判断现在这么走到不到得了下一个点）。纯计算，便于单元测试
/// </summary>
/// <param name="Degrees">在镜头正前方的哪边（度）：左负右正，-180～180</param>
/// <param name="Meters">多远（米，也就是游戏坐标的单位）</param>
public sealed record SituationTarget(
    [property: JsonProperty("deg")] int Degrees,
    [property: JsonProperty("m")] int Meters)
{
    /// <summary>从人的位置、镜头朝向算下一个点在哪边、多远</summary>
    /// <param name="here">人的位置（游戏坐标）</param>
    /// <param name="camera">镜头朝向（度），<c>CameraOrientation</c> 读出来的那种：地图图像上从正右顺时针数</param>
    /// <param name="goal">下一个点的位置（游戏坐标）</param>
    public static SituationTarget From(MapPoint here, double camera, MapPoint goal)
    {
        // 游戏坐标和地图图像坐标两个轴都是反的，先换成图像上的方向，再减镜头朝向
        double dx = here.X - goal.X, dy = here.Y - goal.Y;
        var offset = Math.IEEERemainder(Math.Atan2(dy, dx) * 180 / Math.PI - camera, 360);
        return new SituationTarget((int)Math.Round(offset), (int)Math.Round(here.DistanceTo(goal)));
    }
}
