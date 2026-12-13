using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 一次闭环转向的结果
/// </summary>
/// <param name="YawKnown">开始时读得出视野朝向；读不出时没有转</param>
/// <param name="StartYaw">开始时的视野朝向（度）</param>
/// <param name="EndYaw">最后一次读到的视野朝向（度），读不出时为 null</param>
/// <param name="Moves">转了几次</param>
/// <param name="Settled">最后一次转动后等到了朝向停下（下一帧可以当稳定帧用）</param>
/// <param name="Aborted">调用方不让转（例如战斗里别的操作正独占键鼠），中途停下</param>
public readonly record struct CameraTurnResult(bool YawKnown, double? StartYaw, double? EndYaw, int Moves, bool Settled, bool Aborted)
{
    /// <summary>停下时离目标还差多少度（绝对值），读不出朝向时为 null</summary>
    public double? Error(double targetYaw) => EndYaw is { } end ? Math.Abs(CameraTurn.Wrap180(targetYaw - end)) : null;
}

/// <summary>
/// 水平转镜头的共用部分（拾取、战斗都用）：每度多少鼠标单位只有这一个来源，按闭环转完的实际转角在线修正；
/// 闭环转向是"差多少转多少、每次都等朝向停下再量"。
/// </summary>
/// <remarks>
/// 来历：原来有三套常数，互相差 15～30%（2026-12-11 战斗逻辑梳理）：
/// <list type="bullet">
/// <item>拾取：每度 20 单位（2026-11-29 实测：-619 单位转 30.5°、487 单位转 23.5°），按转完的实际转角修正；</item>
/// <item>战斗：每度 11.3×DPI（DPI 1.5 时约 17），开环；闭环转向按固定比例补误差的 9～35%，180° 要十几步；</item>
/// <item>更早的拾取：15.38。</item>
/// </list>
/// 现在统一用拾取那套（实测值 + 在线修正，进程内共用），战斗的转向、找怪的固定步长都换算成"度 × 每度单位"。
/// 鼠标单位就是 <c>MoveMouseBy</c> 的参数，已经包含了 DPI 的影响，不再乘 DPI。
/// 第一版闭环每步只等 70 毫秒就读，画面没跟上就接着加，来回振荡，所以每次转完都要等朝向停下。
/// </remarks>
public static class CameraTurn
{
    /// <summary>每度鼠标单位的初值（2026-11-29 拾取实测）</summary>
    public const double InitialUnitsPerDegree = 20;

    /// <summary>默认到位误差（度）</summary>
    public const double DefaultToleranceDegrees = 6;

    /// <summary>默认最多转几次（每次转完都等朝向停下再量，再补转）</summary>
    public const int DefaultMaxMoves = 4;

    /// <summary>等朝向停下：相邻两次读数差在这以内（度）算停了</summary>
    private const double SettleDegrees = 1.5;

    /// <summary>转完一次先等多久再开始读朝向（毫秒）：游戏响应 30～60 毫秒，截图和小地图朝向还要再慢一点</summary>
    private const int FirstReadDelayMs = 80;

    /// <summary>等朝向停下时每次读数的间隔（毫秒，另加一次截图约 35 毫秒）</summary>
    private const int PollDelayMs = 40;

    /// <summary>转完以后读数一直没变，等这么久（毫秒）也当作停了：输入可能被吞了，按没转处理、下一次补转</summary>
    private const int NoChangeMs = 300;

    /// <summary>等朝向停下最多等多久（毫秒）</summary>
    private const int MaxWaitMs = 600;

    /// <summary>单次最多转多少度（约 150°），再大就分两次</summary>
    private const double MaxStepDegrees = 150;

    /// <summary>边走边转时一次只补误差的这么多：不等朝向停下，补满容易转过头</summary>
    private const double NudgeGain = 0.7;

    /// <summary>保护 <see cref="_calibration"/> 的读写</summary>
    private static readonly object _lock = new();

    /// <summary>每度鼠标单位的标定（进程内共用，取最近几次转动的中位数，规则见 <see cref="CameraTurnCalibration"/>）</summary>
    private static readonly CameraTurnCalibration _calibration = new(InitialUnitsPerDegree);

    /// <summary>上次写日志时的每度单位，变化超过 5% 才再写</summary>
    private static double _loggedUnitsPerDegree = InitialUnitsPerDegree;

    /// <summary>当前的每度鼠标单位</summary>
    public static double UnitsPerDegree
    {
        get
        {
            lock (_lock)
            {
                return _calibration.UnitsPerDegree;
            }
        }
    }

    /// <summary>转这么多度要多少鼠标单位（右为正），按当前标定换算</summary>
    /// <param name="degrees">角度（度），右为正</param>
    public static int Units(double degrees) => (int)Math.Round(degrees * UnitsPerDegree);

    /// <summary>
    /// 用一次实际转动修正每度单位：取最近几次的中位数，转得太少、太多、方向不对或算出来离谱的不收（见 <see cref="CameraTurnCalibration"/>）。
    /// 原来和旧值各占一半，一次坏读数就把标定拉偏一半
    /// </summary>
    /// <param name="units">发出的鼠标单位</param>
    /// <param name="turnedDegrees">实际转过的角度（度，停下后读数之差）</param>
    public static void Learn(int units, double turnedDegrees)
    {
        double updated;
        var log = false;
        lock (_lock)
        {
            if (!_calibration.Learn(units, turnedDegrees))
            {
                return;
            }

            updated = _calibration.UnitsPerDegree;
            if (Math.Abs(updated - _loggedUnitsPerDegree) > _loggedUnitsPerDegree * 0.05)
            {
                _loggedUnitsPerDegree = updated;
                log = true;
            }
        }

        if (log)
        {
            Logger.LogInformation("[镜头标定] 每度鼠标单位修正为 {Units:F1}（{Sent} 单位转了 {Turned:F1}°）", updated, units, turnedDegrees);
        }
    }

    /// <summary>
    /// 边走边转（不等朝向停下）：按当前误差的一部分算出这一下要转多少鼠标单位，调用方发出。差很小时返回 0
    /// </summary>
    /// <param name="errorDegrees">目标减当前朝向（度），右为正</param>
    public static int NudgeUnits(double errorDegrees) =>
        Math.Abs(errorDegrees) < 1 ? 0 : Units(Math.Clamp(errorDegrees * NudgeGain, -MaxStepDegrees, MaxStepDegrees));

    /// <summary>
    /// 闭环转到 <paramref name="targetYaw"/>：读小地图视野朝向，差多少转多少；每转一次都等朝向停下来再量，没到位再补转。
    /// 每次转完按实际转角修正每度单位（<paramref name="learn"/> 为 false 时不修正）。
    /// </summary>
    /// <param name="runtime">运行环境（延时）</param>
    /// <param name="targetYaw">目标视野朝向（度）</param>
    /// <param name="readYaw">截一帧读视野朝向，读不出（或画面不对，例如不在主界面）时返回 null</param>
    /// <param name="move">发出一次水平转动（鼠标单位，右为正）；返回 false 表示现在不能转（中途停下）</param>
    /// <param name="ct">取消令牌</param>
    /// <param name="tolerance">差这么多度以内算到位</param>
    /// <param name="maxMoves">最多转几次</param>
    /// <param name="learn">
    /// 要不要用这次的转角修正标定。战斗里持续索敌边放技能边转，技能会把镜头带着转，量到的转角不准，传 false；
    /// 拾取、接敌辅助独占键鼠原地转时传 true
    /// </param>
    public static async Task<CameraTurnResult> TurnToAsync(GameRuntime runtime, double targetYaw, Func<double?> readYaw, Func<int, bool> move,
        CancellationToken ct, double tolerance = DefaultToleranceDegrees, int maxMoves = DefaultMaxMoves, bool learn = true)
    {
        if (readYaw() is not { } yaw)
        {
            return new CameraTurnResult(false, null, null, 0, false, false);
        }

        var start = yaw;
        var moves = 0;
        var settled = false;
        while (Math.Abs(Wrap180(targetYaw - yaw)) > tolerance && moves < maxMoves)
        {
            // 视野朝向变大对应鼠标往右
            var error = Wrap180(targetYaw - yaw);
            var units = Units(Math.Clamp(error, -MaxStepDegrees, MaxStepDegrees));
            if (!move(units))
            {
                return new CameraTurnResult(true, start, yaw, moves, settled, true);
            }

            moves++;
            if (await WaitYawSettledAsync(runtime, readYaw, yaw, ct) is not { } after)
            {
                // 转过了但读不出朝向（例如进了大招动画）：停下，交给调用方
                return new CameraTurnResult(true, start, null, moves, false, false);
            }

            if (learn)
            {
                Learn(units, Wrap180(after - yaw));
            }

            yaw = after;
            settled = true;
        }

        return new CameraTurnResult(true, start, yaw, moves, settled, false);
    }

    /// <summary>
    /// 转动以后等视野朝向停下来：先等游戏和截图跟上，再连续读，相邻两次差不多并且已经转动过（或者等了够久一直没变）就算停了
    /// </summary>
    /// <param name="runtime">运行环境（延时）</param>
    /// <param name="readYaw">截一帧读视野朝向</param>
    /// <param name="before">转动前的朝向（度）</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>停下来以后的朝向；一直读不出时为 null</returns>
    public static async Task<double?> WaitYawSettledAsync(GameRuntime runtime, Func<double?> readYaw, double before, CancellationToken ct)
    {
        await runtime.Delay(FirstReadDelayMs, ct);
        var clock = Stopwatch.StartNew();
        double? previous = null;
        while (true)
        {
            var now = readYaw();
            if (now is { } y)
            {
                var still = previous is { } p && Math.Abs(Wrap180(y - p)) <= SettleDegrees;
                var changed = Math.Abs(Wrap180(y - before)) > SettleDegrees;
                if (still && (changed || clock.ElapsedMilliseconds >= NoChangeMs))
                {
                    return y;
                }

                previous = y;
            }

            if (clock.ElapsedMilliseconds >= MaxWaitMs)
            {
                return now ?? previous;
            }

            await runtime.Delay(PollDelayMs, ct);
        }
    }

    /// <summary>截一帧读小地图视野朝向（度），读不出为 null</summary>
    /// <param name="runtime">运行环境</param>
    public static double? ReadYaw(GameRuntime runtime)
    {
        try
        {
            using var ra = runtime.CaptureToRectArea();
            return Math.Round(CameraOrientation.Compute(ra.SrcMat), 1);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Logger.LogDebug(e, "读视野朝向失败");
            return null;
        }
    }

    /// <summary>直接发出一次水平转动（调用方已经独占键鼠时用）</summary>
    /// <param name="units">鼠标单位，右为正</param>
    public static bool MoveNow(int units)
    {
        InputHub.Foreground.Mouse.MoveMouseBy(units, 0);
        return true;
    }

    /// <summary>角度归一到 (-180, 180]</summary>
    public static double Wrap180(double degrees)
    {
        var d = ((degrees + 180) % 360 + 360) % 360 - 180;
        return d == -180 ? 180 : d;
    }
}
