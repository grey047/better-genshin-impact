using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 读完一个页签：从顶部的第一张截图开始，每滚一步读一张，按滚动距离换算成整页坐标去重，滚不动或读到武器参考就停。
/// 滚动和截图由调用方通过 <c>next</c> 提供，所以既能在游戏里跑，也能用保存的截图离线测试。
/// </summary>
public static class CultivationTabScan
{
    /// <summary>移动不超过这么多像素就认为滚到底了。</summary>
    private const int EndThreshold = 3;

    /// <summary>两行整页坐标相差不超过这么多像素算同一行。</summary>
    private const int SameRowTolerance = 20;

    /// <summary>
    /// 读完一个页签。
    /// </summary>
    /// <param name="tab">页签。</param>
    /// <param name="reader">单张截图读取器。</param>
    /// <param name="first">已滚到顶部的第一张截图，所有权交给本方法。</param>
    /// <param name="next">滚动一步并返回新截图；返回空表示没有更多截图。新截图的所有权交给本方法。</param>
    /// <param name="maxSteps">最多滚动的步数。</param>
    /// <param name="logger">日志，可为空。</param>
    /// <returns>这一页签的材料行，整页坐标，从上到下。</returns>
    public static async Task<List<CultivationNeedRow>> ReadAsync(CultivationTab tab, CultivationPageReader reader, Mat first,
        Func<Task<Mat?>> next, int maxSteps = 20, ILogger? logger = null)
    {
        var rows = new List<CultivationNeedRow>();
        var sections = new List<CultivationSection>();
        int? cutoff = null;
        var offset = 0;
        var current = first;
        try
        {
            for (var step = 0; ; step++)
            {
                // 1. 读当前截图，换算成整页坐标后合并
                var page = reader.Read(current, tab);
                if (page.NothingToImprove && page.Rows.Count == 0)
                {
                    logger?.LogInformation("[CULTIVATION] {Tab}：暂无可提升事项", tab);
                    break;
                }

                AddPage(rows, sections, page, offset);
                if (page.WeaponReferenceY is { } referenceY)
                {
                    cutoff = referenceY + offset;
                    break;
                }

                if (step >= maxSteps)
                {
                    logger?.LogWarning("[CULTIVATION] {Tab}：滚动 {Steps} 步仍未到底，停止", tab, maxSteps);
                    break;
                }

                // 2. 滚一步，测量移动距离；不动了就是到底
                var following = await next();
                if (following == null) break;
                var moved = CultivationScrollTracker.MeasureOffset(current, following);
                if (moved == null)
                {
                    logger?.LogWarning("[CULTIVATION] {Tab}：第 {Step} 步滚动距离测不准，按 {Expected} 像素估算", tab, step + 1,
                        CultivationScrollTracker.ExpectedStep);
                    moved = CultivationScrollTracker.ExpectedStep;
                }

                if (moved.Value <= EndThreshold)
                {
                    following.Dispose();
                    break;
                }

                offset += moved.Value;
                current.Dispose();
                current = following;
            }
        }
        finally
        {
            current.Dispose();
        }

        // 3. 小节归属：每行属于它上方最近的小节标题；武器参考下面的行丢弃
        var ordered = rows.Where(row => cutoff == null || row.ListY < cutoff).OrderBy(row => row.ListY).ToList();
        foreach (var row in ordered)
        {
            row.Section = sections.Where(section => section.Y < row.ListY).OrderByDescending(section => section.Y).FirstOrDefault()?.Name;
        }

        return ordered;
    }

    /// <summary>
    /// 把一张截图的行和小节标题按整页坐标合并进来：同一位置已有完整读数时保留旧的，旧的不完整而新的完整时替换。
    /// </summary>
    /// <param name="rows">整页材料行。</param>
    /// <param name="sections">整页小节标题。</param>
    /// <param name="page">这一张截图的读取结果。</param>
    /// <param name="offset">这张截图相对第一张向下滚动的像素数。</param>
    private static void AddPage(List<CultivationNeedRow> rows, List<CultivationSection> sections, CultivationPageReading page, int offset)
    {
        foreach (var row in page.Rows)
        {
            row.ListY += offset;
            var index = rows.FindIndex(existing => Math.Abs(existing.ListY - row.ListY) <= SameRowTolerance);
            if (index < 0)
            {
                rows.Add(row);
            }
            else if (!rows[index].IsComplete && row.IsComplete)
            {
                rows[index] = row;
            }
        }

        foreach (var section in page.Sections)
        {
            var y = section.Y + offset;
            if (sections.All(existing => Math.Abs(existing.Y - y) > SameRowTolerance))
            {
                sections.Add(section with { Y = y });
            }
        }
    }
}
