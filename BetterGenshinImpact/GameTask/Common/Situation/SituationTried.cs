using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>
/// 一次接手里已经照做过的 4b 原话（第二轮补的"连着几步换思路"，用户 2026-12-20「照草稿定」）：
/// 连着一样的合成一条，记做了几秒；发给 4b 的是最近 <see cref="Keep"/> 条，旧的在前，再加接手了几秒。
/// 只记真照做了的话，continue 不算一条。纯计算，便于单元测试
/// </summary>
/// <param name="started">接手从什么时候开始（秒）</param>
public sealed class SituationTried(double started)
{
    /// <summary>发最近几条</summary>
    public const int Keep = 3;

    /// <summary>照做过的话和开始照做的时刻（秒），连着一样的只留第一次</summary>
    private readonly List<(string Say, double From)> _steps = [];

    /// <summary>开始照做一句；和上一句一样就接着算在上一条里</summary>
    /// <param name="say">4b 的原话</param>
    /// <param name="now">现在（秒）</param>
    public void Begin(string say, double now)
    {
        if (_steps.Count == 0 || _steps[^1].Say != say)
        {
            _steps.Add((say, now));
        }
    }

    /// <summary>到现在为止做过的，最近 <see cref="Keep"/> 条，旧的在前；每条做了几秒按整秒算，不到 1 秒算 1 秒</summary>
    /// <param name="now">现在（秒）</param>
    public IReadOnlyList<SituationTriedStep> Steps(double now)
    {
        var steps = new List<SituationTriedStep>();
        for (var i = 0; i < _steps.Count; i++)
        {
            var to = i + 1 < _steps.Count ? _steps[i + 1].From : now;
            steps.Add(new SituationTriedStep(_steps[i].Say, Math.Max(1, (int)Math.Round(to - _steps[i].From))));
        }

        return steps.Skip(Math.Max(0, steps.Count - Keep)).ToList();
    }

    /// <summary>接手了几秒（整秒）</summary>
    /// <param name="now">现在（秒）</param>
    public int TakenSeconds(double now) => (int)Math.Round(now - started);
}

/// <summary>照做过的一条：4b 的原话、做了几秒</summary>
/// <param name="Say">4b 的原话</param>
/// <param name="Seconds">做了几秒</param>
public sealed record SituationTriedStep(
    [property: JsonProperty("say")] string Say,
    [property: JsonProperty("s")] int Seconds);
