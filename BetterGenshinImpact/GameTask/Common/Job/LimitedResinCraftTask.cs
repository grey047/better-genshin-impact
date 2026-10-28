using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>沿用原生合成界面，只调低本次合成数量；不读取或消耗补充树脂。</summary>
public class LimitedResinCraftTask
{
    public async Task Start(int limit, CancellationToken ct)
    {
        await ResinCraftLimit.ExecuteAsync(limit, ReadQuantity, Reduce, Submit, ct);
        await Delay(1300, ct);
    }

    private static async Task<int> ReadQuantity(CancellationToken ct)
    {
        await Delay(500, ct);
        using var frame = CaptureToRectArea();
        using var minus = frame.Find(ElementRecognition.Get("Keyreduce", frame));
        using var plus = frame.Find(ElementRecognition.Get("Keyincrease", frame));
        if (minus.IsEmpty() || plus.IsEmpty() || plus.X <= minus.X + minus.Width)
            throw new InvalidOperationException("未识别到合成数量控件，未提交合成");
        var x = minus.X + minus.Width;
        var y = Math.Max(0, Math.Min(minus.Y, plus.Y) - Math.Max(minus.Height, plus.Height));
        var bottom = Math.Min(frame.Height, Math.Max(minus.Y + minus.Height, plus.Y + plus.Height));
        using var quantity = frame.DeriveCrop(x, y, plus.X - x, bottom - y);
        return ResinCraftLimit.ParseQuantity(OcrFactory.Paddle.OcrWithoutDetector(quantity.SrcMat));
    }

    private static async Task Reduce(CancellationToken ct)
    {
        using var frame = CaptureToRectArea();
        if (!Bv.ClickReduceButton(frame))
            throw new InvalidOperationException("未找到减少合成数量按钮，未提交合成");
        await Delay(350, ct);
    }

    private static async Task Submit(int count, CancellationToken ct)
    {
        using var frame = CaptureToRectArea();
        using var recipe = frame.Find(ElementRecognition.Get("CraftCondensedResin", frame));
        if (!recipe.IsExist())
            throw new InvalidOperationException("浓缩树脂配方已离开，未提交合成");
        Logger.LogInformation("限量合成：确认本次数量 {Count}", count);
        if (!Bv.ClickWhiteConfirmButton(frame))
            throw new InvalidOperationException("未找到合成确认按钮");
        await Delay(800, ct);
        using var confirm = CaptureToRectArea();
        Bv.ClickBlackConfirmButton(confirm);
        Logger.LogInformation("限量合成：已提交 {Count} 个浓缩树脂，不自动重试", count);
    }
}
