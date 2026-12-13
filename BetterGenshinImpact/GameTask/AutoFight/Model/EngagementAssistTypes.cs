using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 接敌辅助在命令前决定的动作
/// </summary>
public enum EngagementAssistAction
{
    /// <summary>不动，照原来的命令继续</summary>
    None,

    /// <summary>怪多半已经打完了：提前做一次战斗结束检测</summary>
    CheckFinish,

    /// <summary>目标够不着：转向目标并冲刺过去</summary>
    Sprint,

    /// <summary>
    /// 打不到：连续一段时间没有进展、画面里也没有可冲的血条（例如弓箭手在哨塔顶上、怪藏在草里不过来），
    /// 结束本场、继续走路线，不必等到超时（2026-11-29 第二轮锄地实测第 2、8 场）
    /// </summary>
    GiveUp,

    /// <summary>
    /// 贴身：策略里的 stick 指令触发，朝怪的方向走近（不冲刺、不占冲刺时间）。技能放完后站场普攻的角色先走到怪身边再打，
    /// 不在原地对着空气打（2026-12-08 用户要求：技能都放完以后钟离尽量往怪物或血条方向走）
    /// </summary>
    Walk,

    /// <summary>
    /// 找怪：游戏说还在战斗、画面里却看不到怪，或者要放弃本场之前，原地转向盯住的怪（一次一只、世界方位），看不到再转向下一只；
    /// 敌人表里没有可盯的怪时转向最后一次看到怪的方向。不跑：2026-12-11 起去掉了"朝最后看到怪的方向冲 3 秒"，
    /// 方向是旧的或误认的箭头时会冲下悬崖（16:10 降诸魔山神像那场），当天 5 次只有 1 次找到。
    /// 2026-12-08 至冬第 7 场：人被挤到木架子底下，横梁挡住了远处的怪，游戏 6 次检测都说还在战斗，没人去找，21 秒后被收工
    /// </summary>
    Search,

    /// <summary>
    /// 原地转一圈找怪：游戏说还在战斗、画面里看不到怪，也不知道（或已经去过）最后看到怪的方向时做，看到血条就走过去
    /// </summary>
    LookAround,

    // 原来还有 ApproachIndicator（只看得到环顶部的指示标时朝它走过去），2026-11-29 删掉：
    // 环顶部表示怪在高处，不是正前方，走过去只会把人带离战场（22:46 那场）
}

/// <summary>
/// 接敌辅助的一次决定
/// </summary>
/// <param name="Action">动作</param>
/// <param name="Reason">原因，写日志用</param>
/// <param name="Target">
/// 冲刺目标（画面里现在看得见的血条）：<see cref="EngagementAssistAction.Sprint"/> 时一定有值（2026-11-29 起不再按指示标盲冲）；
/// <see cref="EngagementAssistAction.Walk"/> 看得见血条时有值，只按箭头、怪物模型或记住的方向走时为 null；
/// <see cref="EngagementAssistAction.Search"/>、<see cref="EngagementAssistAction.LookAround"/> 时为 null（怪已经看不见了）
/// </param>
/// <param name="MaxSeconds">本次冲刺或走近的最长时长（秒），冲刺时已扣掉本场用掉的冲刺时间</param>
/// <param name="WorldBearing">冲刺或走近的方向（世界方位，度），<see cref="EngagementAssistAction.Sprint"/>、<see cref="EngagementAssistAction.Walk"/>、
/// <see cref="EngagementAssistAction.Search"/> 时有值</param>
public sealed record EngagementAssistDecision(
    EngagementAssistAction Action,
    string Reason,
    EngagementTarget? Target = null,
    double MaxSeconds = 0,
    double? WorldBearing = null);

/// <summary>
/// 一个"走不过去"的方位记录：冲了一段时间血条没变大（地形挡住或怪在高处），冷却时间内不再往这个方位冲
/// </summary>
/// <param name="Time">记下的时间（秒，监视器时钟）</param>
/// <param name="WorldBearing">世界方位（度）</param>
public readonly record struct EngagementUnreachableMark(double Time, double WorldBearing);

/// <summary>
/// 接敌辅助做决定时，除了接敌判断以外需要知道的本场情况
/// </summary>
/// <param name="Now">当前时间（秒，监视器时钟，和 <see cref="EngagementState.Time"/> 同一时钟）</param>
/// <param name="Forced">是否由策略里的 approach 指令触发：触发时不要求"够不着"持续一段时间</param>
/// <param name="SprintUsedSeconds">本场已用掉的冲刺时间（秒）</param>
/// <param name="SecondsSinceFinishCheck">距最近一次战斗结束检测的秒数（含执行器自己做的检测）；没有做过时为 null</param>
/// <param name="FinishCheckCooldown">两次提前结束检测之间至少隔多少秒（连续判"没结束"时由调用方加长）</param>
/// <param name="Unreachable">本场记下的"走不过去"的方位</param>
/// <param name="SprintAllowed">这次能不能冲刺：角色在"冲刺接近的角色"里，并且已经在场上（切人前不冲，冲的会是上一个角色）</param>
/// <param name="Opening">是否为本场第一次判断（开打前）：怪够不着就直接冲过去，不要求"够不着"持续一段时间，贴着怪开打</param>
/// <param name="SearchStage">
/// 这一段"看不到怪"里已经找到哪一步：0 还没找，1 已经原地转向盯住的怪找过，2 已经原地转过一圈。又看到怪或打中时由调用方清零
/// </param>
/// <param name="GameVerdict">最近一次战斗结束检测的结果（游戏自己的判断），还没检测过时为 null</param>
/// <param name="EarlyFinishCheck">要不要做"命中过以后安静一阵就提前检查结束"；本场由战斗状态判断（<see cref="CombatStateArbiter"/>）决定什么时候按 L 时为 false</param>
/// <param name="SearchFoundTime">
/// 最近一次找怪（原地转向、转一圈）找到怪的时间（秒，监视器时钟），没找到过时为 null；
/// 之后 <see cref="EngagementAssistOptions.SearchFoundGraceSeconds"/> 秒内不收工，先让持续索敌转过去打
/// </param>
public sealed record EngagementAssistContext(
    double Now,
    bool Forced,
    double SprintUsedSeconds,
    double? SecondsSinceFinishCheck,
    double FinishCheckCooldown,
    IReadOnlyList<EngagementUnreachableMark> Unreachable,
    bool SprintAllowed = true,
    bool Opening = false,
    int SearchStage = 0,
    EngagementGameVerdict? GameVerdict = null,
    bool EarlyFinishCheck = true,
    double? SearchFoundTime = null);

/// <summary>
/// 一次战斗结束检测的结果，也就是游戏自己对"是否在战斗中"的判断
/// </summary>
/// <param name="Time">检测完的时间（秒，监视器时钟）</param>
/// <param name="Ended">是否判定结束（按 L 能打开编队界面）；false 表示游戏还在战斗中</param>
public sealed record EngagementGameVerdict(double Time, bool Ended);

/// <summary>
/// 持续索敌转视角前，接敌辅助给出的建议
/// </summary>
/// <param name="Known">接敌辅助是否有新鲜的识别结果；没有时持续索敌照旧按固定步长转</param>
/// <param name="WorldBearing">应该转向的世界方位（度）；<see cref="Known"/> 为 true 而这里为 null 时表示原地不转</param>
/// <param name="Reason">原因，写日志用</param>
public readonly record struct EngagementSeekAdvice(bool Known, double? WorldBearing, string Reason);

/// <summary>
/// 战斗结束检测判"已结束"时，要不要因为画面里还有血条拦下（不收工、接着打）
/// </summary>
/// <param name="Veto">是否拦下</param>
/// <param name="Reason">原因，写日志用；画面里没有血条（不归这条规则管）时为 null</param>
public readonly record struct EngagementEndVeto(bool Veto, string? Reason);

/// <summary>
/// 接敌辅助的参数。初值来自步骤 2 的实机数据和人工录像，见 Docs/design/auto-fight-engagement.md 步骤 3"数值"
/// </summary>
public sealed record EngagementAssistOptions
{
    /// <summary>不是攻击类命令时，两次判断至少隔多少秒（攻击类命令前每次都判断）</summary>
    public double EvaluateInterval { get; init; } = 1.0;

    /// <summary>识别结果比当前时间旧这么多秒以上就不用（监视器每秒约 4 帧）</summary>
    public double MaxStateAge { get; init; } = 1.0;

    /// <summary>命中过以后，连续这么多秒既没有敌人迹象也没有伤害数字，就提前做一次结束检测</summary>
    public double QuietSeconds { get; init; } = 3;

    /// <summary>两次提前结束检测之间的基础间隔（秒），连续判"没结束"时翻倍，最多到 4 倍</summary>
    public double FinishCheckCooldown { get; init; } = 3;

    /// <summary>目标连续够不着这么多秒以上才冲刺（approach 指令触发时不要求）</summary>
    public double OutOfReachTriggerSeconds { get; init; } = 1;

    /// <summary>
    /// 冲刺中多久没再看到目标就停（秒），从开始冲刺或最近一次看到时算起。
    /// 原来允许用 1.5 秒前的记忆，转完身目标往往已经不在了，7 次"目标丢失"白跑 6.4 秒（2026-11-29）
    /// </summary>
    public double TargetLostSeconds { get; init; } = 1.0;

    /// <summary>冲刺中已经够得着、而且血条这么多秒没再变长，就算到位（贴着蕈兽这类小怪时血条到不了停止长度）</summary>
    public double ReachStallSeconds { get; init; } = 0.6;

    /// <summary>冲刺中比较长度时取最近几次看到的中位数（同一只怪相邻帧长度会在 59～72 之间跳）</summary>
    public int LengthMedianSamples { get; init; } = 3;

    /// <summary>
    /// 连续这么多秒没有进展（普通怪看伤害数字；还没打中过时从开打算起），而且画面里也没有可冲的血条，就放弃本场（秒）。
    /// 首领战不放弃，照旧等结束检测或超时。初值待实测调整
    /// </summary>
    public double GiveUpSeconds { get; init; } = 20;

    /// <summary>放弃本场还要求最近这么多秒画面里没有看到过普通血条（秒）</summary>
    public double GiveUpNoBarSeconds { get; init; } = 3;

    /// <summary>
    /// 找怪只朝这么多秒以内看到过怪的方向去（秒）。至冬第 7 场收工时，最后一次看到怪是 21 秒前，
    /// 远程怪站着没动，方向仍然对
    /// </summary>
    public double SearchMemorySeconds { get; init; } = 30;

    /// <summary>
    /// 找怪（原地转向盯住的怪、一只接一只）最多花多久（秒）。原来是朝最后看到怪的方向最多冲（走）多久，2026-12-11 改成原地转、不跑
    /// </summary>
    public double SearchMaxSeconds { get; init; } = 6;

    /// <summary>找怪时最多转向几个方位（几只怪），之后下一次判断再原地转一圈</summary>
    public int SearchMaxTargets { get; init; } = 3;

    /// <summary>
    /// 找怪时转到一个方位后最多停下看多久（秒）。监视器朝着它 1.5 秒还看不到会换下一只（<see cref="EnemyFocusOptions.ConfirmSeconds"/>），
    /// 换了就不再等
    /// </summary>
    public double SearchLookSeconds { get; init; } = 2;

    /// <summary>
    /// 找怪找到怪以后多久内不收工（秒）：先让持续索敌转过去打。不从头再找（找怪阶段不清零），打不中还是会收工，
    /// 不会因为一直看得到够不着的怪的箭头而永远找下去
    /// </summary>
    public double SearchFoundGraceSeconds { get; init; } = 8;

    /// <summary>
    /// 贴身（stick 指令）看不见血条、也没有箭头和模型框时，只朝这么多秒以内看到过的血条方向走（秒）。
    /// 至冬第 7 场钟离站场时，最后一次看到血条是 8～17 秒前
    /// </summary>
    public double StickMemorySeconds { get; init; } = 20;

    /// <summary>开打前第一次判断最多等监视器出第一帧多久（秒）；监视器启动后约 0.4～0.5 秒出第一帧，首场加载模型约 1.1 秒</summary>
    public double OpeningWaitSeconds { get; init; } = 0.8;

    /// <summary>战斗结束检测判结束、但本场没见过怪时，原地转一圈找：每步转多少度</summary>
    public int LookAroundStepDegrees { get; init; } = 45;

    /// <summary>转一圈找怪时每步停多久再看（毫秒）；监视器约每 0.25 秒一帧</summary>
    public int LookAroundDwellMs { get; init; } = 400;

    /// <summary>
    /// 结束检测判"已结束"时，最近这么多秒画面里看到过普通血条就不收工（秒）。
    /// 按 L 到判完约 0.3～0.5 秒（2026-11-29 18:12 两场判结束时血条是 0～0.3 秒前看到的）
    /// </summary>
    public double EndVetoBarSeconds { get; init; } = 1.0;

    /// <summary>每场最多因为"画面里还有血条"拦下几次"已结束"</summary>
    public int EndVetoMaxCount { get; init; } = 4;

    /// <summary>从第一次拦下算起，这么多秒以后不再拦：还打不死就当作打不到、照常结束（用户 2026-11-29："30 秒打不到就走"）</summary>
    public double EndVetoWindowSeconds { get; init; } = 30;

    /// <summary>拦下以后、回到主界面后最多等多久重新看到血条（秒）；没再看到就不走过去，接着按战斗脚本打</summary>
    public double EndVetoReacquireSeconds { get; init; } = 0.8;

    /// <summary>结束检测关编队界面后，最多等多久回到主界面（毫秒）；实测判结束后 0.9 秒内都还是编队界面</summary>
    public int MainUiWaitMs { get; init; } = 2000;

    // 原来"朝指示标走过去"和"看不见的怪"的参数（IndicatorFacingBearing、IndicatorApproach*、InvisibleBearingWindow）
    // 随规则一起删掉（2026-11-29 用户纠正：环顶部是高处，不是正前方）

    /// <summary>已经朝着怪的大概方向（差值不超过此角度，度）时持续索敌不再转</summary>
    public double SeekHoldDegrees { get; init; } = 30;

    /// <summary>单次冲刺最长多少秒</summary>
    public double SprintMaxSeconds { get; init; } = 3;

    /// <summary>每场冲刺累计上限（秒）</summary>
    public double FightSprintBudgetSeconds { get; init; } = 12;

    /// <summary>首领战冲刺累计上限（秒），避免被会传送的首领带远</summary>
    public double BossSprintBudgetSeconds { get; init; } = 6;

    /// <summary>冲了这么多秒以后检查血条有没有变大，没变大就算走不过去</summary>
    public double UnreachableProbeSeconds { get; init; } = 1.5;

    /// <summary>血条长度至少要变大这个比例，才算"在接近"</summary>
    public double UnreachableMinGrowth { get; init; } = 0.1;

    /// <summary>判定走不过去以后，这个方位多少秒内不再冲</summary>
    public double UnreachableCooldownSeconds { get; init; } = 10;

    /// <summary>和"走不过去"的方位相差不超过此角度（度）的目标也不冲</summary>
    public double UnreachableBearingWindow { get; init; } = 20;

    /// <summary>冲刺中隔多少毫秒看一次识别结果</summary>
    public int SprintPollMs { get; init; } = 100;

    /// <summary>目标看到的时间比当前早不超过此秒数才算"现在看得见"：决定冲刺时必须看得见，冲刺中看不见时按记住的方位继续</summary>
    public double FreshTargetSeconds { get; init; } = 0.5;

    /// <summary>冲刺中目标偏离正前方超过此角度（度）就修一次方向</summary>
    public double SteerThreshold { get; init; } = 15;

    /// <summary>冲刺前转向的允许误差（度）</summary>
    public int TurnTolerance { get; init; } = 8;

    // 原来的 TurnMaxSteps（冲刺前转向最多 12 次、每次约 50 毫秒）已去掉：2026-12-11 改用和拾取共用的闭环转向，
    // 每次转完等朝向停下再量，最多 CameraTurn.DefaultMaxMoves 次
}
