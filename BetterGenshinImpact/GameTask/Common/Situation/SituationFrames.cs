using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>
/// 最近几秒的画面（已缩成发给 4b 的 JPEG），提问时挑出约 2 秒前、1 秒前、现在三张。纯计算，便于单元测试；
/// 后台截图和提问在不同线程上，所以加锁
/// </summary>
public sealed class SituationFrames
{
    /// <summary>留多久的画面（秒）：最老要用 2 秒前的，多留一点余量</summary>
    private const double KeepSeconds = 3.5;

    /// <summary>平常挑图允许差多少秒，和出题时一样（slices.py 的 TOL）</summary>
    public const double Tolerance = 0.45;

    /// <summary>截图时刻（秒）和 JPEG，按时间先后</summary>
    private readonly List<(double Time, byte[] Jpeg)> _frames = [];

    /// <summary>放进一张，顺手丢掉太老的</summary>
    /// <param name="time">截图时刻（秒）</param>
    /// <param name="jpeg">缩好的 JPEG</param>
    public void Add(double time, byte[] jpeg)
    {
        lock (_frames)
        {
            _frames.Add((time, jpeg));
            _frames.RemoveAll(f => f.Time < time - KeepSeconds);
        }
    }

    /// <summary>
    /// 挑出约 2 秒前、1 秒前、现在三张（旧的在前）。最新一张要在 <paramref name="tolerance"/> 以内，
    /// 每张都要离目标时刻不超过 <paramref name="tolerance"/>，三张不能重复；凑不齐返回 null，这一次不问
    /// </summary>
    /// <param name="now">现在（秒）</param>
    /// <param name="tolerance">允许差多少秒</param>
    public IReadOnlyList<byte[]>? Pick(double now, double tolerance = Tolerance)
    {
        lock (_frames)
        {
            var picked = new List<(double Time, byte[] Jpeg)>();
            foreach (var target in new[] { now - 2, now - 1, now })
            {
                var best = _frames.Where(f => !picked.Contains(f)).OrderBy(f => Math.Abs(f.Time - target)).FirstOrDefault();
                if (best.Jpeg == null || Math.Abs(best.Time - target) > tolerance)
                {
                    return null;
                }

                picked.Add(best);
            }

            return picked[0].Time < picked[1].Time && picked[1].Time < picked[2].Time ? picked.Select(f => f.Jpeg).ToList() : null;
        }
    }

    /// <summary>清空：暂停、切出窗口以后旧画面作废</summary>
    public void Clear()
    {
        lock (_frames)
        {
            _frames.Clear();
        }
    }
}
