using OpenCvSharp;
using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 敌人表里一只怪的状态
/// </summary>
public enum EnemyTrackState
{
    /// <summary>最近还看得到（画面里的血条或身体框、环上的箭头）</summary>
    Live,

    /// <summary>镜头转开了或被挡住，暂时看不到；最后的世界方位还有参考价值（见 <see cref="EnemyTableOptions.LostExpireSeconds"/>）</summary>
    Lost,

    /// <summary>已仇恨的怪在镜头还对着它的时候血条和身体都不见了、之后也没有命中：当作死了，记下死亡方位</summary>
    Dead,
}

/// <summary>
/// 敌人表的一帧输入：除了 <see cref="EngagementObservation"/> 的内容，还要知道本帧是不是在主界面、镜头是不是在快速转动
/// </summary>
/// <param name="Observation">本帧观测（血条、箭头、首领血条、伤害数字、模型的怪框和玩家框，1080P）</param>
/// <param name="MainUi">本帧是否在主界面（含秘境）；不在时（大招动画、编队界面）画面里的东西不可信，只推进时钟不判死活</param>
/// <param name="Rotating">镜头正在快速转动：世界方位不可信，关联放宽、不判死亡</param>
public sealed record EnemyTableInput(EngagementObservation Observation, bool MainUi, bool Rotating);

/// <summary>
/// 敌人表里一只怪的对外视图（写诊断记录、给战斗状态判断用）
/// </summary>
/// <param name="Id">编号（本场内递增）</param>
/// <param name="State">状态</param>
/// <param name="Engaged">是否已仇恨：看到过它的血条、箭头，或者打中过它。只有模型看到的怪不算（可能是远处还没发现角色的怪）</param>
/// <param name="WorldBearing">最近的世界方位（度，0～360），读不出镜头朝向时为 null</param>
/// <param name="Body">本帧看到的身体框（1080P），本帧没看到时为 null</param>
/// <param name="Bar">本帧看到的血条框（1080P），本帧没看到时为 null</param>
/// <param name="TopBar">本帧的血条在画面顶部（中心 Y 小于 120）、下面有它的身体框，或者是特写血条：离得很近的高个子怪，不是首领</param>
/// <param name="Elevated">最近一次看到的箭头在环顶部：怪在高处</param>
/// <param name="LastSeenAge">距最近一次看到（血条、身体框或箭头）的秒数</param>
/// <param name="LastHitAge">距最近一次落在它身上的伤害数字的秒数，没有过时为 null</param>
/// <param name="DeathTime">判为死亡的时间（最后一次看到的时间），没死时为 null</param>
public sealed record EnemyTrackView(
    int Id,
    EnemyTrackState State,
    bool Engaged,
    double? WorldBearing,
    Rect? Body,
    Rect? Bar,
    bool TopBar,
    bool Elevated,
    double LastSeenAge,
    double? LastHitAge,
    double? DeathTime);

/// <summary>
/// 敌人表一帧的结果
/// </summary>
/// <param name="Time">时间（秒，监视器时钟）</param>
/// <param name="Tracks">每只怪一条（不含已过期的）</param>
/// <param name="Bars">本帧置信度够的血条数（含顶部的）</param>
/// <param name="BarsWithBody">其中关联上了模型身体框的</param>
/// <param name="TopBars">本帧顶部（中心 Y 小于 120）的血条数</param>
/// <param name="TopBarsWithBody">其中下面有身体框的（离得很近的高个子怪；原来一律当首领血条区滤掉）</param>
/// <param name="BossVisible">本帧看得到首领血条（颜色识别，固定位置）</param>
/// <param name="BodyRan">本帧跑了怪物/玩家模型</param>
/// <param name="LastAliveTime">最近一次"还有已仇恨的怪"的证据时间（血条、已仇恨怪的身体框、箭头、首领血条、伤害数字），本场还没有过时为 null</param>
/// <param name="LastHitTime">最近一次伤害数字的时间（不分前台后台），没有过时为 null</param>
public sealed record EnemyTableSnapshot(
    double Time,
    IReadOnlyList<EnemyTrackView> Tracks,
    int Bars,
    int BarsWithBody,
    int TopBars,
    int TopBarsWithBody,
    bool BossVisible,
    bool BodyRan,
    double? LastAliveTime,
    double? LastHitTime);

/// <summary>
/// 敌人表的参数
/// </summary>
public sealed record EnemyTableOptions
{
    /// <summary>血条最低置信度（和接敌判断一致，依据见 <see cref="EngagementTrackerOptions.HealthBarMinConfidence"/>）</summary>
    public float BarMinConfidence { get; init; } = 0.4f;

    /// <summary>模型怪框最低置信度（和接敌判断一致）</summary>
    public float BodyMinConfidence { get; init; } = 0.5f;

    /// <summary>
    /// 有血条压在上面的身体框的最低置信度：血条和框互相印证，放低门槛。
    /// 2026-12-11 回放 7 天的战斗记录：门槛 0.5 时血条只有 56% 配得上框（大多是技能特效里模型给的分低），0.25 时 69%
    /// </summary>
    public float PairedBodyMinConfidence { get; init; } = 0.25f;

    /// <summary>怪框和玩家框交并比达到此值时不算怪（模型会把站在怪血条下面的角色也框成怪）</summary>
    public double BodyPlayerIoU { get; init; } = 0.3;

    /// <summary>血条中心 Y 小于此值算"顶部血条"：要么是首领血条，要么是离得很近的高个子怪的血条</summary>
    public double TopBarCenterY { get; init; } = 120;

    /// <summary>血条配身体框时，血条中心可以超出框左右边缘多少（按框宽的比例）</summary>
    public double BarBodySideSlack { get; init; } = 0.25;

    /// <summary>血条配身体框时，血条底边最多在框顶上方多远（按框高的比例，至少 <see cref="BarBodyAboveMinPixels"/> 像素）</summary>
    public double BarBodyAboveRatio { get; init; } = 0.8;

    /// <summary>血条底边在框顶上方的最小允许距离（像素）</summary>
    public double BarBodyAboveMinPixels { get; init; } = 60;

    /// <summary>血条底边最多压进框顶下方多少（按框高的比例）：怪很大或镜头很近时血条叠在头上</summary>
    public double BarBodyBelowRatio { get; init; } = 0.3;

    /// <summary>同一只怪相邻两帧世界方位最多差多少（度）；刚看到过的用这个，丢了一阵的放宽到 <see cref="LostMatchDegrees"/></summary>
    public double MatchDegrees { get; init; } = 10;

    /// <summary>丢了一阵（超过 <see cref="RecentSeconds"/>）的怪重新出现时，世界方位最多差多少（度）</summary>
    public double LostMatchDegrees { get; init; } = 20;

    /// <summary>镜头在快速转动时世界方位不可信，关联放宽到多少度</summary>
    public double RotatingMatchDegrees { get; init; } = 25;

    /// <summary>"刚看到过"的时长（秒）</summary>
    public double RecentSeconds { get; init; } = 0.6;

    /// <summary>箭头并入画面外的怪时，世界方位最多差多少（度）：箭头只给大致方向</summary>
    public double ArrowMatchDegrees { get; init; } = 25;

    /// <summary>环上箭头相对顶部不超过此角度（度）算"在上方"：怪在高处（和接敌判断一致）</summary>
    public double ArrowAboveDegrees { get; init; } = 30;

    /// <summary>伤害数字中心离怪的框（身体框或血条下方推出的区域）多远以内（像素）算打在它身上</summary>
    public double HitRadiusPixels { get; init; } = 150;

    /// <summary>
    /// 已仇恨的怪在镜头还对着它时连续这么久（秒，只算主界面时间）没看到、也没有命中，就当作死了。
    /// 大招特效会把血条挡 1～2 秒，所以不能太短（v5 设计 5.1："血条消失 + 不再有命中 = 那只怪死了"）
    /// </summary>
    public double DeathSeconds { get; init; } = 1.5;

    /// <summary>判死亡时要求镜头朝向和怪最后的世界方位差在这以内（度），否则只是镜头转开了（记为 Lost）</summary>
    public double DeathViewDegrees { get; init; } = 30;

    /// <summary>死了的怪在这么久内（秒）同一方位又看到，当作被挡住了，复活</summary>
    public double ReviveSeconds { get; init; } = 3;

    /// <summary>只有模型看到、没仇恨的怪多久没看到就删掉（秒）</summary>
    public double BodyOnlyExpireSeconds { get; init; } = 1.5;

    /// <summary>
    /// 看不到的怪多久以后删掉（秒）。离开画面后最后方位的误差：1～2 秒中位 10°，2～4 秒 18°，4～8 秒 29°，再久就没有参考价值（v5 设计 5.6）
    /// </summary>
    public double LostExpireSeconds { get; init; } = 8;

    /// <summary>死了的怪保留多久（秒），供拾取查"怪死在哪"</summary>
    public double DeadKeepSeconds { get; init; } = 60;
}

/// <summary>
/// 盯住的怪是哪一类（决定换目标的先后，见 <see cref="EnemyFocus"/>）
/// </summary>
public enum EnemyFocusKind
{
    /// <summary>画面里现在看得见、已仇恨的怪（血条或身体框）</summary>
    OnScreen,

    /// <summary>在画面外、环上现在还有指向它的箭头（或刚看到过）的已仇恨怪</summary>
    Arrow,

    /// <summary>画面里只有怪物模型看到、还没仇恨的怪（可能是远处还没发现角色的怪）</summary>
    BodyOnly,

    /// <summary>刚丢的已仇恨怪：只剩最后看到时记下的世界方位</summary>
    Remembered,
}

/// <summary>
/// 现在盯住的那只怪
/// </summary>
/// <param name="TrackId">敌人表里的编号</param>
/// <param name="WorldBearing">它的世界方位（度，0～360，小地图朝向 + 画面偏移，箭头也换算成世界方位）</param>
/// <param name="Kind">哪一类</param>
/// <param name="Searched">这一阵已经"找过了没找到"的记录有几条（写日志用）</param>
public sealed record EnemyFocusTarget(int TrackId, double WorldBearing, EnemyFocusKind Kind, int Searched);

/// <summary>
/// 盯怪的参数
/// </summary>
public sealed record EnemyFocusOptions
{
    /// <summary>镜头朝向和盯住的怪的世界方位差在这以内（度）算"已经朝着它"</summary>
    public double FacingDegrees { get; init; } = 20;

    /// <summary>
    /// 已经朝着它、在主界面里累计这么久（秒）画面里还是没看到它，就当作"找过了没找到"（被挡住、在高处、箭头是误认），换下一只。
    /// 监视器约每秒 4 帧，留 6 帧左右
    /// </summary>
    public double ConfirmSeconds { get; init; } = 1.5;

    /// <summary>"找过了没找到"记多久（秒），过了以后可以再找；期间它又出现在画面里就马上取消</summary>
    public double SearchedForgetSeconds { get; init; } = 10;

    /// <summary>
    /// 找过的方位附近（度）的别的记录也当作找过了：画面外的怪丢了又被箭头看到时，敌人表可能给它新建一条记录。
    /// 和敌人表箭头并入的门限一致
    /// </summary>
    public double SearchedBearingDegrees { get; init; } = 25;
}
