using System;
namespace BetterGenshinImpact.Core.Script.Group;

/// <summary>配置组要求失败即停；调用者不得记录后继续执行后续资源任务。</summary>
public sealed class ScriptGroupExecutionException(string groupName, Exception inner)
    : InvalidOperationException($"配置组 {groupName} 执行失败，已停止后续任务。", inner);
