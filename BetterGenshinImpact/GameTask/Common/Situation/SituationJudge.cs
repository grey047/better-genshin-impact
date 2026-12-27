using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common.BgiVision;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>路线上现在在做什么（第二轮的"阶段"）</summary>
public enum SituationPhase
{
    /// <summary>赶路：走路线、捡东西、退回路线</summary>
    Travel,

    /// <summary>战斗：战斗策略在出招</summary>
    Fight,

    /// <summary>BGI 刚判打完的那一刻（只问一次）</summary>
    FightDone,
}

/// <summary>这条路线是做什么的（第二轮的"任务"）</summary>
public enum SituationTask
{
    /// <summary>锄地：路上不远的怪顺手打</summary>
    Farm,

    /// <summary>赶路：路上的怪不管</summary>
    Travel,

    /// <summary>采集。N3 没练过，现在不发（见 <see cref="SituationJudge.TaskFor"/>）</summary>
    Gather,
}

/// <summary>
/// BGI 发给 4b 的"阶段""任务""人的状态"。状态只算 BGI 确实认得出来的，纯计算，便于单元测试：
/// <list type="bullet">
/// <item>在游泳：右下角有游泳图标（<see cref="SwimIcon"/>）；</item>
/// <item>在爬墙、在滑翔：右下角的按键提示（<see cref="Bv.GetMotionStatus"/>），X 是松手、空格是跳或收起风之翼；</item>
/// <item>在下落：只在赶路时看，队伍栏变暗（<see cref="FootingReader"/>）连着 1.2 秒以上。落地马上清掉。
/// 战斗里放技能也会让队伍栏变暗，练习题里战斗阶段也没有"在下落"，所以战斗中不发。</item>
/// </list>
/// 第三轮（N4，用户 2026-12-20）把它和 BGI 的判定分开发：状态是事实，在爬不等于爬错了，对不对由 4b 看下一个点在哪自己判断；
/// 判定只剩"疑似卡死"（BGI 自己约 8 秒没挪），由走路那一层告诉 <see cref="SituationWatcher"/>
/// </summary>
public sealed class SituationJudge
{
    /// <summary>队伍栏连着暗多久（秒）才算在下落，和开风之翼同一个数：跳一次最多 1.1 秒，换人 1 秒</summary>
    private const double FallSeconds = 1.2;

    /// <summary>两次看画面隔这么久（秒）以上，中间做了别的事，下落重新计时</summary>
    private const double MaxGapSeconds = 1.0;

    /// <summary>从什么时候开始队伍栏一直暗着（秒）；没暗为空</summary>
    private double? _unsupportedSince;

    /// <summary>上一次看画面的时刻（秒）</summary>
    private double _lookedAt = double.NegativeInfinity;

    /// <summary>上一眼有没有游泳图标</summary>
    private bool _swimming;

    /// <summary>上一眼的按键提示说人在干什么</summary>
    private MotionStatus _motion = MotionStatus.Normal;

    /// <summary>看一眼画面</summary>
    /// <param name="time">截图时刻（秒）</param>
    /// <param name="footing">脚下有没有着落</param>
    /// <param name="swimIcon">右下角有没有游泳图标</param>
    /// <param name="motion">右下角的按键提示说人在干什么</param>
    public void Observe(double time, FootingState footing, bool swimIcon, MotionStatus motion)
    {
        if (footing != FootingState.Unsupported || time - _lookedAt > MaxGapSeconds)
        {
            _unsupportedSince = null;
        }

        if (footing == FootingState.Unsupported)
        {
            _unsupportedSince ??= time;
        }

        _lookedAt = time;
        _swimming = swimIcon;
        _motion = motion;
    }

    /// <summary>人现在的状态：swimming / climbing / gliding / falling，都不是为 null</summary>
    /// <param name="now">现在（秒）</param>
    /// <param name="phase">阶段</param>
    public string? State(double now, SituationPhase phase)
    {
        if (_swimming)
        {
            return "swimming";
        }

        return _motion switch
        {
            MotionStatus.Climb => "climbing",
            MotionStatus.Fly => "gliding",
            _ => phase == SituationPhase.Travel && _unsupportedSince is { } since && now - since >= FallSeconds ? "falling" : null,
        };
    }

    /// <summary>
    /// 路线的任务：有战斗点的是锄地，别的都按赶路发。路线文件里的类型几乎都写成"采集"，不能用；
    /// N3 只练过锄地和赶路（采集一道题都没有），采集路线对路上的怪也是不管，和赶路一样
    /// </summary>
    /// <param name="hasFight">路线里有没有战斗点</param>
    public static SituationTask TaskFor(bool hasFight) => hasFight ? SituationTask.Farm : SituationTask.Travel;

    /// <summary>发出去的写法</summary>
    public static string Wire(SituationPhase phase) => phase switch
    {
        SituationPhase.Fight => "fight",
        SituationPhase.FightDone => "fight_done",
        _ => "travel",
    };

    /// <summary>发出去的写法</summary>
    public static string Wire(SituationTask task) => task switch
    {
        SituationTask.Farm => "farm",
        SituationTask.Gather => "gather",
        _ => "travel",
    };
}
