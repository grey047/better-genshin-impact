using BetterGenshinImpact.GameTask.Common.Job;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoOpenChest;

/// <summary>走向宝箱时，每一步要做的动作</summary>
public enum ChestStep
{
    /// <summary>图标这一眼没看到：停一下再看</summary>
    Wait,

    /// <summary>箱子不在正前方：转镜头</summary>
    Turn,

    /// <summary>箱子在正前方、还远：按住前进</summary>
    Forward,

    /// <summary>箱子就在跟前：点按前进，一步一停看有没有宝箱提示</summary>
    Creep,

    /// <summary>走了一阵没变近：跳一下</summary>
    Jump,

    /// <summary>不去了</summary>
    GiveUp,
}

/// <summary>一步的决定</summary>
/// <param name="Step">动作</param>
/// <param name="TurnDegrees">要转多少度，右为正；只有 <see cref="ChestStep.Turn"/> 用</param>
/// <param name="Reason">不去的原因；只有 <see cref="ChestStep.GiveUp"/> 有</param>
public readonly record struct ChestDecision(ChestStep Step, double TurnDegrees = 0, string Reason = "");

/// <summary>
/// 走向一个宝箱的走位判定，纯计算，便于单元测试。依据是游戏打在宝箱上的图标：图标在画面上的位置决定往哪转，
/// 下面写的距离决定快走、慢走还是不去。「到了」只由宝箱的 F 提示决定，这里只管没到时怎么走。一个箱子用一个实例。
/// </summary>
public sealed class ChestApproach
{
    /// <summary>超过这么远（米）的箱子不去：不值得离开路线</summary>
    public const int MaxDistanceMeters = 15;

    /// <summary>这么近（米）就改成一步一停</summary>
    private const int CreepDistanceMeters = 3;

    /// <summary>站到跟前（米）：再近也不会更近了，没有提示就是开不了</summary>
    private const int AtChestMeters = 1;

    /// <summary>在跟前点按几步还没有提示就放弃：多半上了锁</summary>
    private const int MaxStepsAtChest = 4;

    /// <summary>这么多秒距离没变小就算走不动</summary>
    private const double StuckSeconds = 2.5;

    /// <summary>连着几眼看不到图标就放弃</summary>
    private const int MaxMissing = 4;

    /// <summary>连着几眼图标都贴在画面正上方就放弃：视角已经放平了还看不到箱子，是在高处</summary>
    private const int MaxAbove = 4;

    /// <summary>连着几眼都读到太远才算：偶尔会把 9 米读成 59 米</summary>
    private const int FarLooks = 2;

    /// <summary>最多转几次，避免原地打转</summary>
    private const int MaxTurns = 10;

    /// <summary>还远时，偏离正前方这么多度以内算对准</summary>
    private const double AlignDegrees = 5;

    /// <summary>就在跟前时，偏离这么多度以内算对准：几步之内的方向本身就不准</summary>
    private const double NearAlignDegrees = 15;

    /// <summary>贴在屏幕边缘的图标只指个大概方向，偏离正上方这么多度以内算在前方</summary>
    private const double EdgeAlignDegrees = 15;

    /// <summary>上一次读到的距离（米）。一次都没读到时按就在跟前算：读不出来的都是 1～3 米的，数字被人物、特效挡住</summary>
    private int _last = CreepDistanceMeters;

    /// <summary>离箱子最近的一次（米）</summary>
    private int _best = int.MaxValue;

    /// <summary>最近一次变近的时刻（秒）</summary>
    private double _bestAt;

    /// <summary>连着几眼没看到图标</summary>
    private int _missing;

    /// <summary>连着几眼图标贴在画面正上方</summary>
    private int _above;

    /// <summary>连着几眼读到太远</summary>
    private int _far;

    /// <summary>转了几次</summary>
    private int _turns;

    /// <summary>在跟前点按了几步</summary>
    private int _stepsAtChest;

    /// <summary>已经跳过一次</summary>
    private bool _jumped;

    /// <summary>决定这一步怎么走。调用前已确认没有宝箱的 F 提示</summary>
    /// <param name="markers">这一眼看到的全部宝箱图标</param>
    /// <param name="seconds">从出发算起过了多少秒</param>
    public ChestDecision Decide(IReadOnlyCollection<ChestMarker> markers, double seconds)
    {
        if (Pick(markers) is not { } chest)
        {
            return ++_missing >= MaxMissing ? GiveUp("图标不见了") : new ChestDecision(ChestStep.Wait);
        }

        _missing = 0;

        // 1. 箱子在画面外：按图标在画面中心的哪个方向转过去
        if (chest.IsEdgeArrow)
        {
            var edge = EdgeDegrees(chest);
            if (Math.Abs(edge) > EdgeAlignDegrees)
            {
                return Turn(edge, seconds);
            }

            return ++_above >= MaxAbove ? GiveUp("在高处") : new ChestDecision(ChestStep.Wait);
        }

        _above = 0;
        var distance = chest.DistanceMeters ?? _last;
        if (distance > MaxDistanceMeters)
        {
            return ++_far >= FarLooks ? GiveUp($"有 {distance} 米，太远") : new ChestDecision(ChestStep.Wait);
        }

        _far = 0;
        _last = distance;

        // 2. 记下有没有变近
        if (distance < _best)
        {
            _best = distance;
            _bestAt = seconds;
        }

        // 3. 先对准再走
        var offset = (chest.X - 960) * ScanPickTracker.DegreesPerPixel1080;
        if (Math.Abs(offset) > (distance <= CreepDistanceMeters ? NearAlignDegrees : AlignDegrees))
        {
            return Turn(offset, seconds);
        }

        if (distance <= AtChestMeters)
        {
            return ++_stepsAtChest > MaxStepsAtChest ? GiveUp("到跟前了也没有宝箱提示，可能上了锁") : new ChestDecision(ChestStep.Creep);
        }

        // 4. 走不动：先跳一下，还不行就不去了
        if (seconds - _bestAt > StuckSeconds)
        {
            if (_jumped)
            {
                return GiveUp($"走不过去，停在 {distance} 米");
            }

            _jumped = true;
            _bestAt = seconds;
            return new ChestDecision(ChestStep.Jump);
        }

        return new ChestDecision(distance <= CreepDistanceMeters ? ChestStep.Creep : ChestStep.Forward);
    }

    /// <summary>附近不止一个箱子时去最近的；都在画面外时去最靠前方的</summary>
    /// <param name="markers">这一眼看到的全部宝箱图标</param>
    private ChestMarker? Pick(IReadOnlyCollection<ChestMarker> markers) => markers.Count == 0
        ? null
        : markers.OrderBy(m => m.IsEdgeArrow ? int.MaxValue : m.DistanceMeters ?? _last).ThenBy(m => Math.Abs(EdgeDegrees(m))).First();

    /// <summary>图标在画面中心的哪个方向（度）：正上方为 0（前方），右为正，正下方为 180（背后）</summary>
    /// <param name="marker">宝箱图标</param>
    private static double EdgeDegrees(ChestMarker marker) => Math.Atan2(marker.X - 960, ChestMarker.CenterY - marker.Y) * 180 / Math.PI;

    /// <summary>转镜头；转的时候没在走，不算走不动</summary>
    /// <param name="degrees">转多少度，右为正</param>
    /// <param name="seconds">从出发算起过了多少秒</param>
    private ChestDecision Turn(double degrees, double seconds)
    {
        _bestAt = seconds;
        return ++_turns > MaxTurns ? GiveUp("一直对不准") : new ChestDecision(ChestStep.Turn, degrees);
    }

    /// <summary>不去了</summary>
    /// <param name="reason">原因</param>
    private static ChestDecision GiveUp(string reason) => new(ChestStep.GiveUp, Reason: reason);
}
