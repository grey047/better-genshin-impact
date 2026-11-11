using BetterGenshinImpact.GameTask.Runtime;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>沿用原生商店的购买动作，每个商品最多尝试一次并读回本周售罄状态。</summary>
internal sealed class PrioritizedSereniteaShopTask(GameRuntime runtime)
{
    public async Task Start(IEnumerable<string> selected, Func<CancellationToken, Task> purchase, CancellationToken ct)
    {
        var blocked = await SereniteaPurchasePriority.RunAsync(selected, async (item, token) =>
        {
            Logger.LogInformation("[TEAPOT_PRIORITY] 检查高优先级商品：{Item}", item);
            var before = await SelectAndRead(item, token);
            if (before == SereniteaStockState.SoldOut)
            {
                Logger.LogInformation("[TEAPOT_PRIORITY] {Item} 本周已售罄，允许下一优先级", item);
                return before;
            }
            if (before == SereniteaStockState.Unknown) return before;
            Logger.LogInformation("[TEAPOT_PRIORITY] 尝试购买 {Item}；点击不作为成功证明", item);
            await purchase(token);
            await runtime.Delay(1000, token);
            var after = await SelectAndRead(item, token);
            Logger.LogInformation("[TEAPOT_PRIORITY] {Item} 购买后库存状态：{State}", item, after);
            return after;
        }, ct);
        if (blocked != null)
            Logger.LogWarning("[TEAPOT_PRIORITY] {Item} 尚未确认本周售罄，停止后续低优先级采购并保留宝钱；可能余额不足或识别失败", blocked);
        else
            Logger.LogInformation("[TEAPOT_PRIORITY] 配置的本周商品均确认售罄");
    }

    private async Task<SereniteaStockState> SelectAndRead(string item, CancellationToken ct)
    {
        var asset = item switch
        {
            "须臾树脂" => "AYuanresin",
            "摩拉" => "AYuanMOla",
            "大英雄的经验" => "SereniteapotExpBook",
            _ => throw new ArgumentOutOfRangeException(nameof(item))
        };
        using (var frame = runtime.CaptureToRectArea())
        {
            using var card = frame.Find(ElementRecognition.Get(asset, frame));
            if (!card.IsExist())
            {
                Logger.LogWarning("[TEAPOT_PRIORITY] 未找到 {Item} 商品图标，不能跳过它购买其他商品", item);
                return SereniteaStockState.Unknown;
            }
            card.Click();
        }
        await runtime.Delay(900, ct);
        using var capture = runtime.CaptureToRectArea();
        var text = capture.Find(RecognitionObject.Ocr(capture.Width * 0.67, capture.Height * 0.08,
            capture.Width * 0.32, capture.Height * 0.81)).Text ?? string.Empty;
        var state = SereniteaPurchasePriority.ParseStock(item, text);
        Logger.LogInformation("[TEAPOT_PRIORITY] {Item} 详情OCR：{Text}；状态：{State}", item, text, state);
        return state;
    }
}
