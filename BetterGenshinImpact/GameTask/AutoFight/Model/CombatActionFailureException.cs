using System;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>动作执行前提失效；上层必须停止本次战斗，不能记为动作成功后继续轮转。</summary>
public sealed class CombatActionFailureException(string message) : Exception(message);
