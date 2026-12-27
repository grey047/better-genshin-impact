namespace BetterGenshinImpact.GameTask.ResinPlan;

/// <summary>开始前就能确定跳过一个步骤时的原因。</summary>
/// <param name="Code">原因码，见 <see cref="ResinPlanReasons"/>。</param>
/// <param name="Message">写进日志和执行记录的说明。</param>
public sealed record ResinPlanSkip(string Code, string Message);
