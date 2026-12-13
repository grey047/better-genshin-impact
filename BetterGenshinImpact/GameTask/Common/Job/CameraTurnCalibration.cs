using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 每度鼠标单位的在线标定：取最近几次转动的中位数。
/// 原来每转完一次就和旧值各占一半，2026-12-11 须弥那组在 13～30 之间来回跳：技能把镜头带着转、角色边打边动时量到的转角不准，
/// 一次坏读数就把标定拉偏一半。中位数不受个别坏读数影响。
/// </summary>
/// <remarks>
/// 只收这样的样本：实际转过的角度在 <see cref="MinLearnDegrees"/>～<see cref="MaxLearnDegrees"/> 之间、方向和发出的一致、
/// 算出来的每度单位在 <see cref="MinUnitsPerDegree"/>～<see cref="MaxUnitsPerDegree"/> 之间（超出的直接丢掉，不再截到边界上）。
/// 大角度转身时镜头只跟到 75%～85%（见 <see cref="CameraTurn"/>），按它算会偏大，所以大角度不收。不加锁，由调用方保护。
/// </remarks>
public sealed class CameraTurnCalibration
{
    /// <summary>最多保留几次样本</summary>
    public const int MaxSamples = 9;

    /// <summary>每度单位的下限：再小就是读数出错了</summary>
    public const double MinUnitsPerDegree = 10;

    /// <summary>每度单位的上限</summary>
    public const double MaxUnitsPerDegree = 40;

    /// <summary>转得够多才收（度），小角度受读数误差影响太大</summary>
    public const double MinLearnDegrees = 10;

    /// <summary>转得太多不收（度）：大角度转身镜头跟不满</summary>
    public const double MaxLearnDegrees = 100;

    /// <summary>最近的样本（每度单位），最早的在前；初值算作第一个样本</summary>
    private readonly List<double> _samples;

    /// <summary>
    /// 创建标定
    /// </summary>
    /// <param name="initial">每度单位的初值</param>
    public CameraTurnCalibration(double initial)
    {
        _samples = [initial];
        UnitsPerDegree = initial;
    }

    /// <summary>当前的每度鼠标单位（最近样本的中位数）</summary>
    public double UnitsPerDegree { get; private set; }

    /// <summary>
    /// 用一次实际转动更新标定
    /// </summary>
    /// <param name="units">发出的鼠标单位</param>
    /// <param name="turnedDegrees">实际转过的角度（度，停下后读数之差）</param>
    /// <returns>这次样本有没有收下</returns>
    public bool Learn(int units, double turnedDegrees)
    {
        var turned = Math.Abs(turnedDegrees);
        if (turned < MinLearnDegrees || turned > MaxLearnDegrees || Math.Sign(turnedDegrees) != Math.Sign(units))
        {
            return false;
        }

        var sample = units / turnedDegrees;
        if (sample < MinUnitsPerDegree || sample > MaxUnitsPerDegree)
        {
            return false;
        }

        _samples.Add(sample);
        if (_samples.Count > MaxSamples)
        {
            _samples.RemoveAt(0);
        }

        // 中位数（偶数个时取中间两个的平均）
        var sorted = _samples.OrderBy(v => v).ToList();
        var mid = sorted.Count / 2;
        UnitsPerDegree = sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        return true;
    }
}
