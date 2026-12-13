namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 移动规则每一帧需要的、监视器自己不知道的情况：在场角色能不能走近、能不能冲刺，角色这时是不是真的在走。
/// 由 <see cref="CombatMover"/> 在命令线程上更新，监视器每帧读最新的一份
/// </summary>
/// <param name="Melee">在场角色是不是近战（单手剑、双手剑、长柄）；法器、弓为 false（先不走近）；不知道在场是谁时为 null</param>
/// <param name="SprintAllowed">在场角色是用户选定的冲刺角色</param>
/// <param name="Walking">角色这时是不是真的按着前进在走（开关关着只记录时一直为 false，不做"走了没变近"的判断）</param>
public sealed record CombatMoveContext(bool? Melee, bool SprintAllowed, bool Walking);

/// <summary>
/// 移动规则一帧的判断（v5 设计 5.3，第 3 步）：走不走、要不要冲一下。转镜头不在这里，仍由持续索敌负责
/// </summary>
/// <param name="Time">判断的时间（监视器时钟）</param>
/// <param name="Walk">要不要按住前进</param>
/// <param name="Reason">原因（写日志用）</param>
/// <param name="TargetId">朝哪只怪走（敌人表编号），不走时也可能有（例如等镜头转过去）</param>
/// <param name="Closeness">
/// 目标的远近，按"够得着"的比例：1 表示刚够得着。有身体框和玩家框时按框高比算，否则按血条长度算；不知道时为 null
/// </param>
/// <param name="DashSeq">本场第几次要冲一下：比上一次看到的大时，执行器在按住前进的同时点一下冲刺键</param>
public sealed record CombatMoveDecision(double Time, bool Walk, string Reason, int? TargetId, double? Closeness, int DashSeq);

/// <summary>
/// 移动规则的参数。距离的默认值来自人的录像（v5 设计 5.5，`analysis-20261211\human\human-play.md`），之后按角色从自己的命中学
/// </summary>
public sealed record CombatMoveOptions
{
    /// <summary>画面里的目标离画面中心不超过这个角度（度）才往前走，偏得多先等持续索敌转过去（人命中时怪离中心中位约 18°）</summary>
    public double FrontDegrees { get; init; } = 25;

    /// <summary>画面外的目标（箭头、记住的方位）：镜头朝向和它的世界方位差这个角度（度）以内才往前走</summary>
    public double FacingDegrees { get; init; } = 20;

    /// <summary>
    /// 近战够得着：怪框高 / 玩家框高 不小于此值（人的录像里最好的单一判据，AUC 0.78）。
    /// 和 <see cref="ReachMinDy"/> 一起能覆盖人 80% 的命中
    /// </summary>
    public double ReachHeightRatio { get; init; } = 0.6;

    /// <summary>
    /// 近战够得着：(怪框底 − 玩家框底) / 玩家框高 不小于此值（越往上越远）。
    /// 原来 -1.3（人的录像里能覆盖 80% 命中的最远值），站得太远：2026-12-12 统计 6 次运行，近战命令后 1.2 秒内打中的比例，
    /// 脚底差 -0.2 以内 94%，-0.6～-0.4 为 71%，-0.8～-0.6 为 62%，-1.3～-0.8 只有 44%。收到 -0.8，远一点的继续走近，边走边打不耽误出手
    /// </summary>
    public double ReachMinDy { get; init; } = -0.8;

    /// <summary>
    /// 明显很远（按够得着的比例）：低于它才冲一下。框高比 0.35 / 0.6 ≈ 0.6，人的命中帧里框高比 2.5% 分位是 0.36，再远人从来没打中过
    /// </summary>
    public double FarCloseness { get; init; } = 0.6;

    /// <summary>两次冲一下之间至少隔多久（秒）：冲一下、看一眼</summary>
    public double DashCooldownSeconds { get; init; } = 1.5;

    /// <summary>每场最多冲几下（体力有限，冲刺是选定角色的能力，按次数冲）</summary>
    public int DashBudget { get; init; } = 6;

    /// <summary>冲一下之前至少已经走了多久（秒）：先按住前进定好方向</summary>
    public double DashAfterWalkSeconds { get; init; } = 0.3;

    /// <summary>朝画面里的目标走了这么久（秒，只算真的在走的时间）还没明显变近，就当这个方向走不通</summary>
    public double StuckSeconds { get; init; } = 2;

    /// <summary>"明显变近"：远近比之前最近的一次大这么多（比例）</summary>
    public double StuckMinGrowth { get; init; } = 0.1;

    /// <summary>
    /// 要不要朝画面外的目标（箭头、刚丢的怪）走过去。第一版关着：箭头还在、镜头也朝着它却看不到，说明怪在墙后、坡下或悬崖下，
    /// 这时往前走最容易掉崖（须弥的地形最明显，12-11 须弥 26 场里"想朝看不见的怪走"占 9%，比朝看得见的还多）；
    /// 看不见的怪由找怪原地转向去找。等第 6 步记住每个战斗点哪里会掉下去再打开（2026-12-11 用户同意）
    /// </summary>
    public bool OffscreenWalk { get; init; } = false;

    /// <summary>朝画面外的目标走最多多久（秒）：还没在画面里看到它，就当这个方向走不通</summary>
    public double OffscreenWalkSeconds { get; init; } = 3;

    /// <summary>走不通的方向记多久（秒）</summary>
    public double BlockedSeconds { get; init; } = 10;

    /// <summary>目标的世界方位离走不通的方向这么近（度）也不走</summary>
    public double BlockedDegrees { get; init; } = 30;

    /// <summary>刚丢的怪最后的方位多久以内可以直接走过去（秒，v5 设计 5.6：离开画面 1～2 秒方位差中位 10°，2～4 秒 18°）</summary>
    public double RememberedTrustSeconds { get; init; } = 3;

    /// <summary>箭头指的怪：最近这么久（秒）以内还看到箭头才走过去</summary>
    public double ArrowFreshSeconds { get; init; } = 0.5;

    /// <summary>朝画面外的目标走之前，要先盯住它这么久（秒）：只出现一两帧的箭头不走（12-11 朝一帧的箭头冲下了悬崖）</summary>
    public double FocusSettleSeconds { get; init; } = 0.5;

    /// <summary>这一帧没框到角色时，最近一次的玩家框还能用多久（秒）</summary>
    public double PlayerMemorySeconds { get; init; } = 3;
}

/// <summary>
/// 在场角色的近战/远程：按内置角色资料的武器类型（游戏内部编号）判断
/// </summary>
public static class CombatMoveWeapon
{
    /// <summary>
    /// 武器类型是不是近战：1 单手剑、11 双手剑、13 长柄武器为 true；10 法器、12 弓为 false；不认识时为 null
    /// </summary>
    /// <param name="weapon">内置角色资料里的武器类型</param>
    public static bool? IsMelee(string? weapon) => weapon switch
    {
        "1" or "11" or "13" => true,
        "10" or "12" => false,
        _ => null,
    };
}
