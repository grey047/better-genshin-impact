using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>已识别队伍的不可变快照；不保存角色技能状态、图像或取消令牌。</summary>
internal sealed class CombatTeamSnapshot
{
    /// <summary>按角色槽位排序的已确认名字。</summary>
    internal ReadOnlyCollection<string> Names { get; }
    /// <summary>归一化画面中的槽位位置，各轮仅作为可刷新初值。</summary>
    internal ReadOnlyCollection<Rect> IndexRects { get; }
    /// <summary>首次识别时的联机状态。</summary>
    internal bool IsInMultiGame { get; }
    /// <summary>首次识别时是否为房主。</summary>
    internal bool IsHost { get; }
    /// <summary>首次识别时的联机人数。</summary>
    internal int PlayerCount { get; }

    /// <summary>复制输入并验证有效角色，防止外部数组修改已经确认的队伍。</summary>
    internal CombatTeamSnapshot(IEnumerable<string> names, IEnumerable<Rect> indexRects,
        bool isInMultiGame, bool isHost, int playerCount)
    {
        var copiedNames = names.ToArray();
        var copiedRects = indexRects.ToArray();
        if (!CombatStartupPolicy.HasRecognizedTeam(copiedNames, copiedRects.Length))
            throw new ArgumentException("不能缓存缺失或未知的队伍。");
        Names = Array.AsReadOnly(copiedNames);
        IndexRects = Array.AsReadOnly(copiedRects);
        IsInMultiGame = isInMultiGame;
        IsHost = isHost;
        PlayerCount = playerCount;
    }
}
