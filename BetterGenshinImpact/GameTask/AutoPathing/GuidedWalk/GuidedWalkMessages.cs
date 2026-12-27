using System.Collections.Generic;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;

/// <summary>
/// 发给带路服务的一次提问：现在在哪、镜头朝哪、要去哪、画面是什么样。
/// 位置单位是米，x 向东、y 向南；方向是度，0 为正东、顺时针增加，和小地图读出来的镜头朝向同一种算法
/// </summary>
public sealed class GuidedWalkRequest
{
    /// <summary>这一趟的名字，服务按它分开记忆</summary>
    [JsonProperty("run")] public required string Run { get; init; }

    /// <summary>为什么请服务接手：practice 练习，lost 认不出位置，stuck 卡住了</summary>
    [JsonProperty("why")] public required string Reason { get; init; }

    /// <summary>走法，原样来自路线参数</summary>
    [JsonProperty("mode")] public required string Mode { get; init; }

    /// <summary>这一趟里第几次提问，从 1 起</summary>
    [JsonProperty("step")] public required int Step { get; init; }

    /// <summary>截图时离出发多少秒</summary>
    [JsonProperty("t")] public required double Time { get; init; }

    /// <summary>人物位置；从来没认出来过时为 null</summary>
    [JsonProperty("pos")] public required double[]? Position { get; init; }

    /// <summary>位置是推出来的，不是小地图认出来的：越走越不准，不能拿它判断有没有走动</summary>
    [JsonProperty("pos_estimated")] public required bool PositionEstimated { get; init; }

    /// <summary>录好的线接下来的几个点，第一个就是目标。这条线有人走过，往崖下跳也可能是本来就要走的路。没有录好的线时是空的</summary>
    [JsonProperty("route")] public required IReadOnlyList<GuidedWalkRoutePoint> Route { get; init; }

    /// <summary>目标位置</summary>
    [JsonProperty("goal")] public required double[] Goal { get; init; }

    /// <summary>镜头朝向</summary>
    [JsonProperty("cam")] public required double Camera { get; init; }

    /// <summary>上次提问到现在按着前进键多少秒：按着却没走动，服务就知道前面不通</summary>
    [JsonProperty("held")] public required double HeldSeconds { get; init; }

    /// <summary>上次提问到现在撞上墙、误爬上去又退下来的方向</summary>
    [JsonProperty("bumps")] public required IReadOnlyList<double> Bumps { get; init; }

    /// <summary>场上角色的血量，0～1；读不到为 null</summary>
    [JsonProperty("hp")] public required double? Health { get; init; }

    /// <summary>这一趟已经打了几场。变了就是中间打过：人挪了地方，之前的画面都过时了</summary>
    [JsonProperty("fights")] public required int Fights { get; init; }

    /// <summary>截图时人不在地上：往下掉、滑翔、攀爬，跳一下、冲刺也会短暂算进来。这时经过的地方不能当成走得通的路</summary>
    [JsonProperty("air")] public required bool InAir { get; init; }

    /// <summary>这张画面里认出来的怪。认图在后台，认完再填</summary>
    [JsonProperty("boxes")] public IReadOnlyList<GuidedWalkBox> Boxes { get; set; } = [];

    /// <summary>画面，960×540 的 JPEG</summary>
    [JsonProperty("jpeg")] public required byte[] Jpeg { get; init; }
}

/// <summary>录好的线上的一个点</summary>
/// <param name="X">位置，米，向东</param>
/// <param name="Y">位置，米，向南</param>
/// <param name="Move">怎么走过去，路线文件里的 move_mode：walk、dash、fly、jump、climb……</param>
/// <param name="Action">到了做什么，路线文件里的 action；没有为 null</param>
public sealed record GuidedWalkRoutePoint(
    [property: JsonProperty("x")] double X,
    [property: JsonProperty("y")] double Y,
    [property: JsonProperty("move")] string Move,
    [property: JsonProperty("action")] string? Action);

/// <summary>画面里和怪有关的一个框，坐标是发出去的那张画面的像素</summary>
/// <param name="Name">enemy 是怪的身体，health bar 是血条，enemy identify 是怪发现了人的红箭头</param>
/// <param name="Confidence">把握</param>
/// <param name="X">左边</param>
/// <param name="Y">上边</param>
/// <param name="Width">宽</param>
/// <param name="Height">高</param>
public sealed record GuidedWalkBox(
    [property: JsonProperty("name")] string Name,
    [property: JsonProperty("conf")] double Confidence,
    [property: JsonProperty("x")] int X,
    [property: JsonProperty("y")] int Y,
    [property: JsonProperty("w")] int Width,
    [property: JsonProperty("h")] int Height);

/// <summary>带路服务的回答</summary>
public sealed class GuidedWalkAnswer
{
    /// <summary>往哪边走；null 表示先站住</summary>
    [JsonProperty("heading")] public double? Heading { get; init; }

    /// <summary>只转过去看一眼，先不迈步：那个方向还没看过，可能是崖边</summary>
    [JsonProperty("look")] public bool Look { get; init; }

    /// <summary>跳一下（低坎）</summary>
    [JsonProperty("jump")] public bool Jump { get; init; }

    /// <summary>停下来先打：怪冲着人来了。打完从当时的位置接着问</summary>
    [JsonProperty("fight")] public bool Fight { get; init; }

    /// <summary>服务认为走不到了，不用再试</summary>
    [JsonProperty("give_up")] public bool GiveUp { get; init; }

    /// <summary>给人看的一句说明，只写日志</summary>
    [JsonProperty("note")] public string? Note { get; init; }
}

/// <summary>一趟带路的结果</summary>
/// <param name="Arrived">走到了没有</param>
/// <param name="Reason">走到，或者没走到的原因</param>
/// <param name="Seconds">用了多少秒</param>
/// <param name="Remaining">结束时离目标还有多远（米）；位置认不出来时为 null</param>
/// <param name="Steps">问了多少次</param>
/// <param name="Bumps">撞墙多少次</param>
/// <param name="Fights">路上打了多少场，打的时间不算进用时</param>
/// <param name="Estimated">结束时的位置是推出来的，没有真的认出来</param>
public sealed record GuidedWalkResult(
    [property: JsonProperty("arrived")] bool Arrived,
    [property: JsonProperty("reason")] string Reason,
    [property: JsonProperty("seconds")] double Seconds,
    [property: JsonProperty("remaining")] double? Remaining,
    [property: JsonProperty("steps")] int Steps,
    [property: JsonProperty("bumps")] int Bumps,
    [property: JsonProperty("fights")] int Fights,
    [property: JsonProperty("estimated")] bool Estimated);
