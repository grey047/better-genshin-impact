using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 把各页签、各天赋读到的材料行合并成每种材料一条需求。
/// 规则（2026-11-26 用户确认）：斜杠左边的已有是共享的背包数量，各处相同，只取一次；
/// 斜杠右边的需要是各天赋、各页签各自的需求，全部加总。
/// </summary>
public static class CultivationNeedMerger
{
    /// <summary>
    /// 合并材料行。
    /// </summary>
    /// <param name="rows">读到的全部材料行。</param>
    /// <returns>每种材料一条需求，保持第一次出现的顺序。</returns>
    public static List<CultivationNeed> Merge(IEnumerable<CultivationNeedRow> rows)
    {
        var needs = new List<CultivationNeed>();
        var groups = new Dictionary<string, List<CultivationNeedRow>>();
        var order = new List<string>();
        var unknownIndex = 0;

        // 1. 分组：有材料名的按材料名；地脉花按类型；其余读不到名字的各自成组
        foreach (var row in rows)
        {
            var key = row.Material
                      ?? (row.Source.Kind is CultivationSourceKind.LeyLineExp or CultivationSourceKind.LeyLineMora
                          ? "leyline:" + row.Source.Kind
                          : "unknown:" + unknownIndex++);
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
                order.Add(key);
            }

            list.Add(row);
        }

        // 2. 每组：已有取出现最多的值，需要加总；任一行读不到数字就整组待确认
        foreach (var key in order)
        {
            var list = groups[key];
            var first = list[0];
            var need = new CultivationNeed
            {
                Material = first.Material,
                MaterialGuess = first.MaterialGuess,
                Source = first.Source,
                Places = list.Select(DescribePlace).Distinct().ToList()
            };

            var isLeyLine = first.Source.Kind is CultivationSourceKind.LeyLineExp or CultivationSourceKind.LeyLineMora;
            if (isLeyLine)
            {
                // 地脉花行没有数字，只记录来源
                needs.Add(need);
                continue;
            }

            if (first.Material == null || list.Any(row => row.Held == null || row.Needed == null))
            {
                need.Status = CultivationNeedStatus.NeedUnknown;
                var readable = list.Where(row => row.Held != null && row.Needed != null).ToList();
                need.Held = readable.Select(row => row.Held).FirstOrDefault();
                need.Needed = readable.Count > 0 ? readable.Sum(row => row.Needed!.Value) : null;
                needs.Add(need);
                continue;
            }

            var heldValues = list.Select(row => row.Held!.Value).ToList();
            need.Held = heldValues.GroupBy(value => value).OrderByDescending(group => group.Count()).First().Key;
            need.Needed = list.Sum(row => row.Needed!.Value);
            if (heldValues.Distinct().Count() > 1)
            {
                need.Status = CultivationNeedStatus.HeldMismatch;
            }

            needs.Add(need);
        }

        return needs;
    }

    /// <summary>
    /// 描述一行出现的位置，例如「角色天赋·备忘·绝境生存指南」。
    /// </summary>
    /// <param name="row">材料行。</param>
    /// <returns>位置描述。</returns>
    private static string DescribePlace(CultivationNeedRow row)
    {
        var tab = row.Tab switch
        {
            CultivationTab.Level => "角色等级",
            CultivationTab.Weapon => "武器",
            _ => "角色天赋"
        };
        return string.IsNullOrEmpty(row.Section) ? tab : tab + "·" + row.Section;
    }
}
