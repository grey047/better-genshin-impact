using OpenCvSharp;
using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 接敌判断给出的方向来源
/// </summary>
public enum EngagementDirectionSource
{
    /// <summary>没有任何方向依据</summary>
    None,

    /// <summary>画面里的普通血条，怪在前方</summary>
    HealthBar,

    /// <summary>画面中下方的普通血条，怪多半站在镜头和角色之间，也就是角色背后（分界线待实机校准）</summary>
    HealthBarBehind,

    /// <summary>环上的红色指示标，怪在画面外</summary>
    Indicator,

    /// <summary>首领战里伤害数字聚集的位置，首领头上没有普通血条时用它近似首领方向</summary>
    DamageCluster,

    /// <summary>
    /// 怪物/玩家模型看到的怪身体，画面里既没有可用普通血条、也没有环上指示标时才用：精英怪靠得近时血条在画面顶部被当作首领血条区滤掉
    /// （中心 Y 小于 <see cref="EngagementTrackerOptions.HealthBarMinCenterY"/>），或者血条没识别出来（2026-12-08 影子记录：没有可用血条时模型看到怪 103 帧，
    /// 其中 28 帧顶部有被滤掉的血条）。只用来转向：模型框分不出远近（和头顶血条配对 963 组，够得着和够不着的框下沿中位 702 / 664，大量重叠），
    /// 所以不冲过去、不算敌人迹象、也不拦"已结束"（用户 2026-12-08 担心看到远处的怪就不收手）
    /// </summary>
    EnemyBody,
}

/// <summary>
/// 一个带置信度的检测框（1080P 画面坐标）
/// </summary>
/// <param name="Rect">外接框</param>
/// <param name="Confidence">置信度</param>
public readonly record struct EngagementBox(Rect Rect, float Confidence);

/// <summary>
/// 接敌判断每一帧的输入。坐标统一为 1080P 画面坐标，由调用方负责把识别结果换算好。
/// </summary>
/// <param name="Time">时间（秒），同一场战斗内单调递增</param>
/// <param name="CameraYaw">小地图读出的镜头朝向（度），读数不可靠时为 null</param>
/// <param name="HealthBars">YOLO health bar 检测框</param>
/// <param name="Indicators">YOLO enemy identify 检测框</param>
/// <param name="BossBarWidth">顶部首领血条的红色宽度（像素），没有首领血条时为 null</param>
/// <param name="DamageNumbers">已确认的伤害数字行（排除了状态字等误报）</param>
/// <param name="Enemies">怪物/玩家模型的 enemy 框；没开"怪物模型参与接敌判断"或用的是自带模型（认不出怪物）时为 null</param>
/// <param name="Players">怪物/玩家模型的 player 框，用来去掉压在角色身上的怪物框；没有时为 null</param>
/// <param name="CloseUpBar">特写血条（怪贴脸或很高大，血条放大后钉在画面顶部，颜色识别），没有时为 null。只有敌人表用</param>
public sealed record EngagementObservation(
    double Time,
    double? CameraYaw,
    IReadOnlyList<EngagementBox> HealthBars,
    IReadOnlyList<EngagementBox> Indicators,
    int? BossBarWidth,
    IReadOnlyList<Rect> DamageNumbers,
    IReadOnlyList<EngagementBox>? Enemies = null,
    IReadOnlyList<EngagementBox>? Players = null,
    Rect? CloseUpBar = null);

/// <summary>
/// 接敌判断每一帧的输出
/// </summary>
/// <param name="Time">对应观测的时间（秒）</param>
/// <param name="Source">方向来源</param>
/// <param name="Bearing">相对镜头的方位角（度）：0 为正前方，顺时针为正，右 +90，后 ±180，左 -90</param>
/// <param name="WorldBearing">世界方位（度，0～360）：镜头朝向 + 方位角，没有朝向时为 null</param>
/// <param name="EnemySignal">本帧有没有敌人的迹象（普通血条、环上指示标或首领血条；怪物模型看到的怪不算，它分不出远近）</param>
/// <param name="BossFight">是否为首领战（最近几秒看到过首领血条）</param>
/// <param name="HasHit">本场是否已经有过进展（命中或首领掉血）</param>
/// <param name="LastProgressTime">最近一次进展的时间：普通怪看伤害数字，首领看首领血条中位数下降</param>
/// <param name="SecondsWithoutProgress">距最近一次进展的秒数；还没有进展时从首次看到敌人算起；从没看到敌人时为 null</param>
/// <param name="Elevated">
/// 怪在高处：本帧没有普通血条，环上的指示标都在顶部（<see cref="EngagementTrackerOptions.IndicatorAboveDegrees"/> 以内）。
/// 环顶部表示"上方"，不是"正前方"（2026-11-29 用户纠正：没有遮挡时面前的怪一定看得到，箭头指的是看不到的怪）
/// </param>
/// <param name="BossBarMedian">首领血条最近一段时间的红色宽度中位数，没有首领血条时为 null</param>
/// <param name="QuietSeconds">距最近一次"有敌人迹象或有伤害数字"的秒数；本场还没有过时为 null。用来判断怪是不是已经打完了</param>
/// <param name="Target">最近一个可以冲过去的目标（画面里的普通血条），可能是记忆里的；本场还没看到过时为 null</param>
/// <param name="OutOfReachSeconds">目标连续够不着的秒数（被挡住不超过容忍时长不算断）；够得着或目标丢了时为 null</param>
/// <param name="Rotating">镜头正在快速转动（和上一帧朝向差太多）：这一帧不更新目标、不记方位</param>
/// <param name="LastSighting">
/// 最后一次看到怪的世界方位（血条、怪物模型、左右或下方的箭头都算，顶部的箭头不算），可能是很久以前的；本场还没看到过时为 null。
/// 怪看不见以后先朝这里找（2026-12-08 至冬第 7 场：怪最后在 225–240° 方向，镜头被横梁挡住后没人去找）
/// </param>
/// <param name="Player">本帧怪物/玩家模型的玩家框（取最高的一个，1080P），模型没跑或没框到角色时为 null。镜头远近和俯仰的标尺</param>
/// <param name="BodyRan">本帧是否跑了怪物/玩家模型（没跑时 <see cref="Player"/> 为 null 不代表看不到角色）</param>
/// <param name="CaptureTime">本帧截图的时刻（监视器时钟）；<see cref="Time"/> 是识别完的时刻，两者差一帧的识别耗时。没有时为 null</param>
/// <param name="MainUi">本帧是否在主界面（含秘境）；大招动画、菜单等画面为 false，这时画面里的角色是动画镜头拍的</param>
public sealed record EngagementState(
    double Time,
    EngagementDirectionSource Source,
    double? Bearing,
    double? WorldBearing,
    bool EnemySignal,
    bool BossFight,
    bool HasHit,
    double? LastProgressTime,
    double? SecondsWithoutProgress,
    bool Elevated,
    int? BossBarMedian,
    double? QuietSeconds = null,
    EngagementTarget? Target = null,
    double? OutOfReachSeconds = null,
    bool Rotating = false,
    EngagementSighting? LastSighting = null,
    Rect? Player = null,
    bool BodyRan = false,
    double? CaptureTime = null,
    bool MainUi = true);

/// <summary>
/// 一次看到怪的记录
/// </summary>
/// <param name="Time">看到的时间（秒，和 <see cref="EngagementState.Time"/> 同一时钟）</param>
/// <param name="WorldBearing">世界方位（度，0～360）</param>
/// <param name="Source">从什么看到的</param>
public sealed record EngagementSighting(double Time, double WorldBearing, EngagementDirectionSource Source);

/// <summary>
/// 冲刺接近的目标：画面里的一个普通血条。血条高度只和距离有关，长度还和怪的大小有关：
/// 同样距离下精英怪（丘丘暴徒、深渊兽等）的血条约是普通小怪的 1.7～1.8 倍，所以按"长 ÷ 高"分小怪和大怪，分别用不同的长度判断够不够得着
/// （2026-11-28 薇斯纳打中时的血条统计，见 Docs/design/auto-fight-engagement.md 步骤 2"远近的标尺"）。
/// </summary>
/// <param name="SeenTime">最近一次在画面里看到它的时间（秒，和 <see cref="EngagementState.Time"/> 同一时钟）</param>
/// <param name="Bearing">看到时相对镜头的方位角（度）</param>
/// <param name="WorldBearing">看到时的世界方位（度，0～360）：镜头朝向 + 方位角，没有朝向时为 null</param>
/// <param name="Length">血条长度（YOLO 框宽，包括已掉空的部分，不随掉血变短）</param>
/// <param name="Thickness">血条高度（YOLO 框高）</param>
/// <param name="Elite">是否为大怪（长 ÷ 高达到阈值）</param>
/// <param name="InReach">是否已经够得着（长度达到对应类别的阈值）</param>
public sealed record EngagementTarget(
    double SeenTime,
    double Bearing,
    double? WorldBearing,
    int Length,
    int Thickness,
    bool Elite,
    bool InReach);

/// <summary>
/// 接敌判断的参数。默认值来自 2026-11-27 两批人工录制（见 Docs/design/auto-fight-engagement.md 第 4 节）
/// </summary>
public sealed record EngagementTrackerOptions
{
    /// <summary>指示标所在椭圆环的中心 X（1080P）</summary>
    public double RingCenterX { get; init; } = 966;

    /// <summary>指示标所在椭圆环的中心 Y（1080P）</summary>
    public double RingCenterY { get; init; } = 519;

    /// <summary>椭圆环水平半轴</summary>
    public double RingRadiusX { get; init; } = 506;

    /// <summary>椭圆环竖直半轴</summary>
    public double RingRadiusY { get; init; } = 421;

    /// <summary>指示标中心到环的归一化距离允许偏差（r 在 1±此值之内才算在环上）</summary>
    public double RingTolerance { get; init; } = 0.1;

    /// <summary>指示标最低置信度</summary>
    public float IndicatorMinConfidence { get; init; } = 0.5f;

    /// <summary>
    /// 普通血条最低置信度。2026-12-13 在没训过的战斗截图上核对合并模型：0.5 时丢 69/1754 条，0.4 时丢 43 条，
    /// 多认出来的看过都像真血条；849 张捡东西的画面里只多 1 个假血条
    /// </summary>
    public float HealthBarMinConfidence { get; init; } = 0.4f;

    /// <summary>普通血条中心 Y 低于此值的忽略（顶部首领血条和界面）</summary>
    public double HealthBarMinCenterY { get; init; } = 120;

    /// <summary>选普通血条时的瞄准点 X（画面中心）</summary>
    public double AimX { get; init; } = 960;

    /// <summary>选普通血条时的瞄准点 Y（和持续索敌一致）</summary>
    public double AimY { get; init; } = 480;

    /// <summary>血条中心 Y 不低于此值、且水平靠近画面中心时，判为怪在角色背后（待实机校准）</summary>
    public double BehindLineY { get; init; } = 620;

    /// <summary>判为背后时，血条中心离画面中心的最大水平距离</summary>
    public double BehindHalfWidth { get; init; } = 300;

    /// <summary>
    /// 画面水平偏移换算角度用的焦距（像素），方位 = atan(偏移 ÷ 焦距)。只作近似，转向要闭环。
    /// 2026-12-11 由 960 改为 700：在用户录像上按"镜头转动 vs 怪框横移"实测，被跟踪的怪中位 0.082°/px（静止物体 0.103），
    /// 960 只有约 0.06°/px，转向怪时少转约三成。差别来自镜头绕着角色转、怪离转动中心近（视差），要转到怪的方向，转角按角色看怪的角度算
    /// （见 E:\DevCaches\BetterGI\combat\analysis-20261211\human\human-play.md 6.4 第 5 条）
    /// </summary>
    public double FocalPixels { get; init; } = 700;

    /// <summary>首领血条中位数的时间窗（秒）</summary>
    public double BossMedianWindow { get; init; } = 4;

    /// <summary>首领血条中位数比此前最低值至少再小这么多像素，才算一次进展</summary>
    public int BossMinDrop { get; init; } = 2;

    /// <summary>最近这么多秒内看到过首领血条，就算首领战</summary>
    public double BossFightHold { get; init; } = 3;

    /// <summary>
    /// 指示标在环上相对顶部不超过此角度（度），算"在上方"：怪在高处，水平转镜头看不到它，也不往那边走。
    /// 其余位置左右就是左右、下方是身后，往箭头那边转。原来要求"镜头转过 25° 后仍在顶部"才算高处，
    /// 之前把顶部当成正前方、朝它走了两次（2026-11-29 22:46 那场）
    /// </summary>
    public double IndicatorAboveDegrees { get; init; } = 30;

    /// <summary>记录敌人世界方位的保留时长（秒），供战后拾取查"怪死在哪"</summary>
    public double EnemyBearingHistory { get; init; } = 10;

    /// <summary>顶部首领血条红色部分的左端 X（1080P，录像里固定为 722）</summary>
    public int BossBarLeft { get; init; } = 722;

    /// <summary>顶部首领血条的顶端 Y（1080P，录像里固定为 83）</summary>
    public int BossBarTop { get; init; } = 83;

    /// <summary>认首领血条时，左端和顶端允许的偏差（像素）</summary>
    public int BossBarTolerance { get; init; } = 3;

    /// <summary>血条"长 ÷ 高"不小于此值算大怪（小怪约 8～11，大怪约 13～22）</summary>
    public double EliteLengthRatio { get; init; } = 13;

    /// <summary>
    /// 小怪血条长度不小于此值算够得着。按最小的怪定下限（2026-11-29 用户决定）：蕈兽贴着角色、正在出伤害时血条只有 62～68；
    /// 特辖队（人形怪）打中时 p10 为 90，所以对人形怪会偏松，换来不把贴脸的小怪当成"够不着"
    /// </summary>
    public int NormalReachLength { get; init; } = 60;

    /// <summary>大怪血条长度不小于此值算够得着。按最小的大怪定下限：浮空大蕈兽在角色正上方时 129～143（特辖队大怪打中时 p10 为 143）</summary>
    public int EliteReachLength { get; init; } = 125;

    /// <summary>冲刺接近时，小怪血条长到此值就停（打中时的中位约 112，留一点余量站进攻击范围）</summary>
    public int NormalStopLength { get; init; } = 100;

    /// <summary>冲刺接近时，大怪血条长到此值就停（打中时的中位约 222）</summary>
    public int EliteStopLength { get; init; } = 170;

    /// <summary>选目标时只看相对镜头不超过此角度的血条（度），更偏的交给转向</summary>
    public double TargetMaxBearing { get; init; } = 60;

    /// <summary>目标被特效挡住不超过此时长（秒）时，仍按记住的方位算同一个目标，"够不着"的计时不断</summary>
    public double TargetOcclusionTolerance { get; init; } = 1.5;

    /// <summary>
    /// 和上一帧的镜头朝向差超过此角度（度）算"镜头在快速转动"。监视器每秒约 4 帧，正常转身一帧十几度；
    /// 持续索敌转圈时相邻帧中位差 28°，画面拖影、小地图朝向滞后，算出的世界方位不可信（2026-11-29 第 9 场）
    /// </summary>
    public double RotatingYawDelta { get; init; } = 15;

    /// <summary>和上一帧间隔超过此时长（秒）时不判断是否在转动（中间漏了帧，差值没有意义）</summary>
    public double RotatingMaxFrameGap { get; init; } = 1.0;

    /// <summary>怪物模型的 enemy 框置信度不低于此值才算看到怪（影子记录按 0.5 统计，v7 验证集上误报少）</summary>
    public float EnemyBodyMinConfidence { get; init; } = 0.5f;

    /// <summary>
    /// enemy 框和 player 框（置信度不低于 <see cref="EnemyBodyMinConfidence"/>）的交并比达到此值时不算看到怪：
    /// v7 会把站在怪血条下面的角色也框成怪（2026-12-08 影子记录 24 帧压在玩家框上，其中没有血条的 8 帧多半是误报）
    /// </summary>
    public double EnemyBodyPlayerIoU { get; init; } = 0.3;

    // 原来"只看得到指示标"时取最近 3 秒世界方位的圆周平均（IndicatorMemorySeconds/IndicatorMinSamples/IndicatorMinConsistency），
    // 怪在移动时平均值落后好几秒（2026-11-29 22:46 那场怪绕到身后，晚了约 5 秒才转），已去掉：转向用当帧的箭头，转完再看、跟着箭头走
}
