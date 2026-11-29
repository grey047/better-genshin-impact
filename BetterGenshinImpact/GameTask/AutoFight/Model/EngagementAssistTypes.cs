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
}

/// <summary>
/// 接敌辅助的一次决定
/// </summary>
/// <param name="Action">动作</param>
/// <param name="Reason">原因，写日志用</param>
/// <param name="Target">冲刺目标（画面里的血条）；按指示标方向冲刺时为 null</param>
/// <param name="MaxSeconds">本次冲刺的最长时长（秒），已扣掉本场用掉的冲刺时间</param>
/// <param name="WorldBearing">冲刺方向（世界方位，度），只有 <see cref="EngagementAssistAction.Sprint"/> 时有值</param>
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
public sealed record EngagementAssistContext(
    double Now,
    bool Forced,
    double SprintUsedSeconds,
    double? SecondsSinceFinishCheck,
    double FinishCheckCooldown,
    IReadOnlyList<EngagementUnreachableMark> Unreachable,
    bool SprintAllowed = true);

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

    /// <summary>画面里多久没有可冲的血条，才按指示标方向冲刺（秒）</summary>
    public double IndicatorNoBarSeconds { get; init; } = 1.5;

    /// <summary>按指示标方向冲刺单次最长多少秒；看到血条就停，交给下一次判断</summary>
    public double IndicatorSprintMaxSeconds { get; init; } = 2;

    /// <summary>按指示标冲刺时，指示标偏到这个角度（度）以外就停：怪已经不在前面了</summary>
    public double IndicatorStopBearing { get; init; } = 90;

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

    /// <summary>冲刺前转向最多调整的次数（每次约 50 毫秒加一次截图）</summary>
    public int TurnMaxSteps { get; init; } = 12;
}
