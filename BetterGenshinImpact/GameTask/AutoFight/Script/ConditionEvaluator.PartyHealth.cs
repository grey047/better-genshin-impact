using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Script;

/// <summary>条件策略共享队伍血量观测；原有无参 low-hp 仍保留场上红血语义。</summary>
public partial class ConditionEvaluator
{
    private IReadOnlyList<PartyMemberHealth>? _partyHealthCache;
    private readonly PartyDefeatConfirmation _defeatConfirmation = new();
    private string _lastHealthState = "";

    /// <summary>
    /// 读到低血量后隔多久再截一张图核对（毫秒）。2026-12-08 至冬第 3 场：一帧把神子读成 6%，下一轮就回到 100%，
    /// 七七按"有人低血量"白放了大招
    /// </summary>
    private const int LowHpConfirmDelayMs = 300;

    /// <summary>本轮核对低血量用的第二次读数，只有第一次读到低血量时才截图；每轮清空</summary>
    private IReadOnlyList<PartyMemberHealth>? _partyHealthRecheck;

    /// <summary>本轮核对低血量用的第三次读数：前两次一低一不低时才截图，三次里两次低就算低；每轮清空</summary>
    private IReadOnlyList<PartyMemberHealth>? _partyHealthThirdRead;

    /// <summary>
    /// 已经两次读数确认低血量的成员：位置 → 确认时的阈值（同一成员取最低的）。之后第一次读数仍低于这个阈值就直接算低，
    /// 不再每轮多截图等 0.3 秒（七七低血量大招的条件每轮都先求值，有人真的残血、Q 还没好时会一直触发核对）；读到不低就清掉
    /// </summary>
    private readonly Dictionary<int, double> _confirmedLow = new();

    /// <summary>每轮复用同一截图，未知 HUD 不构造存活或死亡结论。</summary>
    private IReadOnlyList<PartyMemberHealth> GetPartyHealth()
    {
        if (_partyHealthCache != null) return _partyHealthCache;
        if (_combatScenes.GetAvatars().Count != 4) return _partyHealthCache = [];
        var frame = GetCapture();
        try
        {
            var active = _combatScenes.GetActiveAvatarIndex(frame, _avatarActiveCheckContext);
            _partyHealthCache = PartyHealthRecognition.Read(frame.SrcMat, active);
            var state = string.Join(",", _partyHealthCache.Select(m =>
                $"{m.Index}:{(m.Defeated ? "defeated-candidate" : m.Ratio == null ? "unknown" : m.IsLow() ? "low" : "alive")}"));
            if (state != _lastHealthState)
            {
                (_loggerOverride ?? Logger).LogInformation("[PARTY_HEALTH] {State}; ratios={Ratios}", state,
                    string.Join(",", _partyHealthCache.Select(m => m.Ratio?.ToString("F2") ?? "?")));
                _lastHealthState = state;
            }
            return _partyHealthCache;
        }
        finally { if (_cachedCapture == null) frame.Dispose(); }
    }

    /// <summary>low-hp(角色名,可选阈值) 默认低于35%；未知返回false，显式阈值用于持续回血。两次读数都低才算，见 <see cref="IsLowConfirmed"/></summary>
    private bool EvalPartyLowHp(List<AstNode> args)
    {
        if (args[0] is not FuncCallNode { Args.Count: 0 } name) return false;
        var avatar = _combatScenes.SelectAvatar(name.Name);
        var threshold = args.Count > 1 ? EvalNumber(args[1], 0) : .35;
        return threshold is > 0 and <= 1 && avatar != null &&
               GetPartyHealth().Any(m => m.Index == avatar.Index && IsLowConfirmed(m, threshold));
    }

    /// <summary>any-low-hp：有人低于 35%。两次读数都低才算，见 <see cref="IsLowConfirmed"/></summary>
    private bool EvalAnyLowHp() => GetPartyHealth().Any(m => IsLowConfirmed(m, .35));

    /// <summary>
    /// 第一次读数里这个成员低于阈值时，隔 <see cref="LowHpConfirmDelayMs"/> 毫秒再截一张图核对，两次都低才算低血量。
    /// 只有读到低血量时才多截一张图，平时不多花时间；第二次读数本轮共用。确认过的成员记在 <see cref="_confirmedLow"/>，
    /// 一直低着就不再核对
    /// </summary>
    /// <param name="first">第一次读数里的成员</param>
    /// <param name="threshold">低血量阈值</param>
    private bool IsLowConfirmed(PartyMemberHealth first, double threshold)
    {
        var known = _confirmedLow.TryGetValue(first.Index, out var confirmed);
        if (!first.IsLow(threshold))
        {
            // 血量不低于这个阈值，也就不低于更低的确认阈值：确认作废
            if (known && confirmed <= threshold) _confirmedLow.Remove(first.Index);
            return false;
        }

        // 已经确认低于更低（或相同）的阈值，也就低于这个阈值
        if (known && confirmed <= threshold)
        {
            return true;
        }

        var again = GetPartyHealthRecheck().FirstOrDefault(m => m.Index == first.Index);
        if (again != null && again.IsLow(threshold))
        {
            _confirmedLow[first.Index] = known ? Math.Min(confirmed, threshold) : threshold;
            return true;
        }

        // 第二次读数不低：再读第三次，三次里两次低就算低。2026-12-11 15452-023：一号位读到 0.07，0.3 秒后读成 1.00，
        // 当作误读放过了，29 秒后被击败——第二次读数也会错，只看第二次会把真的残血放过去
        var third = GetPartyHealthThirdRead().FirstOrDefault(m => m.Index == first.Index);
        if (third != null && third.IsLow(threshold))
        {
            (_loggerOverride ?? Logger).LogInformation("[PARTY_HEALTH] {Index}号位三次读数 {First} / {Again} / {Third}，两次低，算低血量",
                first.Index, first.Ratio?.ToString("F2"), again?.Ratio?.ToString("F2") ?? "?", third.Ratio?.ToString("F2"));
            _confirmedLow[first.Index] = known ? Math.Min(confirmed, threshold) : threshold;
            return true;
        }

        (_loggerOverride ?? Logger).LogInformation("[PARTY_HEALTH] {Index}号位读到血量 {First}，之后两次是 {Again} / {Third}，不算低血量",
            first.Index, first.Ratio?.ToString("F2"), again?.Ratio?.ToString("F2") ?? "?", third?.Ratio?.ToString("F2") ?? "?");
        return false;
    }

    /// <summary>核对低血量用的第二次读数：等一会儿重新截图读一次，本轮共用</summary>
    private IReadOnlyList<PartyMemberHealth> GetPartyHealthRecheck()
    {
        if (_partyHealthRecheck != null) return _partyHealthRecheck;
        Thread.Sleep(LowHpConfirmDelayMs);
        using var frame = _captureFunc();
        var active = _combatScenes.GetActiveAvatarIndex(frame, _avatarActiveCheckContext);
        return _partyHealthRecheck = PartyHealthRecognition.Read(frame.SrcMat, active);
    }

    /// <summary>核对低血量用的第三次读数：再等一会儿截图读一次，本轮共用</summary>
    private IReadOnlyList<PartyMemberHealth> GetPartyHealthThirdRead()
    {
        if (_partyHealthThirdRead != null) return _partyHealthThirdRead;
        Thread.Sleep(LowHpConfirmDelayMs);
        using var frame = _captureFunc();
        var active = _combatScenes.GetActiveAvatarIndex(frame, _avatarActiveCheckContext);
        return _partyHealthThirdRead = PartyHealthRecognition.Read(frame.SrcMat, active);
    }

    /// <summary>只有完整四人的已知存活血量都达到阈值才算恢复；未知不能触发恢复输出。</summary>
    private bool EvalPartyHealthy(List<AstNode> args)
    {
        var threshold = args.Count > 0 ? EvalNumber(args[0], 0) : .60;
        return PartyRecovered(GetPartyHealth(), threshold);
    }

    /// <summary>策略恢复门槛的纯判断，供真实血条识别结果与离线回归共享。</summary>
    internal static bool PartyRecovered(IReadOnlyList<PartyMemberHealth> health, double threshold)
        => threshold is > 0 and <= 1 && health.Count == 4 &&
           health.All(m => !m.Defeated && m.Ratio is { } ratio && ratio >= threshold);

    /// <summary>跨帧确认倒下后中断动作调度；非六命七七不承担复活。</summary>
    public void ThrowIfPartyDefeated()
    {
        var index = _defeatConfirmation.Observe(GetPartyHealth(), DateTimeOffset.UtcNow);
        if (index == null) return;
        var name = _combatScenes.GetAvatars().FirstOrDefault(a => a.Index == index)?.Name ?? $"{index}号位";
        throw new CombatActionFailureException($"[PARTY_HEALTH] 已确认{name}倒下，停止本轮战斗，不反复切换倒下角色。");
    }
}
