using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.Common.Job;

public enum SereniteaStockState { Unknown, Available, SoldOut }

/// <summary>以本周游戏库存为权威，不把点击或上周记录当成本周已购。</summary>
public static class SereniteaPurchasePriority
{
    public static readonly string[] Order = ["须臾树脂", "摩拉", "大英雄的经验"];

    public static string[] BuildOrder(IEnumerable<string> selected)
    {
        var items = selected.Distinct().ToArray();
        if (!items.Contains(Order[0]) || items.Any(item => !Order.Contains(item)))
            throw new InvalidOperationException("严格采购仅支持须臾树脂、摩拉、大英雄的经验，且必须包含须臾树脂");
        return Order.Where(items.Contains).ToArray();
    }

    public static SereniteaStockState ParseStock(string item, string panel)
    {
        var text = Regex.Replace(panel, @"\s+", "");
        if (!text.Contains(item)) return SereniteaStockState.Unknown;
        if (text.Contains("已售罄") || text.Contains("已售完")
            || Regex.IsMatch(text, @"(?:本周剩余购买次数|剩余购买次数|本周可购买数量)[:：]?0(?:[^0-9]|$)"))
            return SereniteaStockState.SoldOut;
        return SereniteaStockState.Available;
    }

    public static async Task<string?> RunAsync(IEnumerable<string> selected,
        Func<string, CancellationToken, Task<SereniteaStockState>> buyAndVerify,
        CancellationToken ct)
    {
        foreach (var item in BuildOrder(selected))
        {
            ct.ThrowIfCancellationRequested();
            if (await buyAndVerify(item, ct) != SereniteaStockState.SoldOut)
                return item;
        }
        return null;
    }
}
