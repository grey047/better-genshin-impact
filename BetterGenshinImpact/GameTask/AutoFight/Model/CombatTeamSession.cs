namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>由连续挑战调用方持有的队伍缓存；仅同一个运行环境内有效，选队时显式清空。</summary>
internal sealed class CombatTeamSession
{
    /// <summary>发布快照的运行环境，以引用身份限制复用。</summary>
    private object? _owner;
    /// <summary>最后一次成功识别的不可变队伍。</summary>
    private CombatTeamSnapshot? _snapshot;

    /// <summary>运行环境改变时立即失效，不跨窗口、账号任务或新会话借用队伍。</summary>
    internal bool TryGet(object owner, out CombatTeamSnapshot? snapshot)
    {
        if (!ReferenceEquals(_owner, owner)) Invalidate();
        snapshot = _snapshot;
        return snapshot != null;
    }

    /// <summary>只由成功识别的初始化路径发布不可变快照。</summary>
    internal void Remember(object owner, CombatTeamSnapshot snapshot)
    {
        _owner = owner;
        _snapshot = snapshot;
    }

    /// <summary>返回选队、换队或任务结束时丢弃已确认的队伍。</summary>
    internal void Invalidate()
    {
        _owner = null;
        _snapshot = null;
    }
}
