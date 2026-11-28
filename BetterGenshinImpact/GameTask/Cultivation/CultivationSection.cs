namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 列表里的小节标题：天赋页的天赋名，武器页的武器名。
/// </summary>
/// <param name="Y">纵坐标（截图内或整页，取决于所在的集合）。</param>
/// <param name="Name">标题文字。</param>
public sealed record CultivationSection(int Y, string Name);
