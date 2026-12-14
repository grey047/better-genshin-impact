using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Script;

/// <summary>条件策略共享队伍血量观测；无参 low-hp 只看场上角色，用的是同一套读法。</summary>
public partial class ConditionEvaluator
{
    private IReadOnlyList<PartyMemberHealth>? _partyHealthCache;
    private readonly PartyDefeatConfirmation _defeatConfirmation = new();
    private string _lastHealthState = "";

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

    /// <summary>low-hp(角色名,可选阈值) 默认低于35%；未知返回false，显式阈值用于持续回血。</summary>
    private bool EvalPartyLowHp(List<AstNode> args)
    {
        if (args[0] is not FuncCallNode { Args.Count: 0 } name) return false;
        var avatar = _combatScenes.SelectAvatar(name.Name);
        var threshold = args.Count > 1 ? EvalNumber(args[1], 0) : .35;
        return threshold is > 0 and <= 1 && avatar != null &&
               GetPartyHealth().Any(m => m.Index == avatar.Index && m.IsLow(threshold));
    }

    /// <summary>any-low-hp：有人低于 35%</summary>
    private bool EvalAnyLowHp() => GetPartyHealth().Any(m => m.IsLow());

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

    /// <summary>跨帧确认有人倒下时返回他的名字，没有返回 null；由战斗任务决定去神像复活。非六命七七不承担复活。</summary>
    public string? FindDefeatedMember()
    {
        var index = _defeatConfirmation.Observe(GetPartyHealth(), DateTimeOffset.UtcNow);
        if (index == null) return null;
        return _combatScenes.GetAvatars().FirstOrDefault(a => a.Index == index)?.Name ?? $"{index}号位";
    }
}
