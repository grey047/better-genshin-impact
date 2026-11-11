using BetterGenshinImpact.GameTask.Runtime;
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
    /// <summary>本次合成所属运行环境。</summary>
    private readonly GameRuntime _runtime;
    private readonly string? _diagnosticDirectory;
    private int _frameNumber;

    public LimitedResinCraftTask(GameRuntime runtime, string? diagnosticDirectory = null)
    {
        _runtime = runtime;
        _diagnosticDirectory = diagnosticDirectory;
        if (diagnosticDirectory != null) System.IO.Directory.CreateDirectory(diagnosticDirectory);
    }

    public async Task Probe(CancellationToken ct)
    {
        Logger.LogInformation("[RESIN_PROBE] 开始，只测加减，不合成。截图目录：{Directory}", _diagnosticDirectory);
        var initial = await ReadQuantity(ct);
        Logger.LogInformation("[RESIN_PROBE] 初始数量 {Count}", initial);
        await ResinCraftLimit.ExecuteAsync(2, ReadQuantity, Reduce,
            (count, token) => { Logger.LogInformation("[RESIN_PROBE] 上限检查通过：{Count}，跳过合成提交", count); return Task.CompletedTask; }, ct);
        var before = await ReadQuantity(ct);
        if (before > 1)
        {
            await Reduce(ct);
            var reduced = await ReadQuantity(ct);
            if (reduced != before - 1) throw new InvalidOperationException("减号点击后数量未按预期减少");
            await Add(ct);
            var restored = await ReadQuantity(ct);
            if (restored != before) throw new InvalidOperationException("加号点击后数量未按预期恢复");
            Logger.LogInformation("[RESIN_PROBE] 加减验证通过：{Before} → {Reduced} → {Restored}，未合成", before, reduced, restored);
        }
        else
        {
            await Add(ct);
            var increased = await ReadQuantity(ct);
            if (increased != 2) throw new InvalidOperationException("加号未变为2，可能材料不足或按钮未生效");
            await Reduce(ct);
            if (await ReadQuantity(ct) != 1) throw new InvalidOperationException("减号未恢复为1");
            await Add(ct);
            if (await ReadQuantity(ct) != 2) throw new InvalidOperationException("最终数量未变为2");
            Logger.LogInformation("[RESIN_PROBE] 加减验证通过：1 → 2 → 1 → 2，未合成");
        }
    }

    private async Task Add(CancellationToken ct)
    {
        await _runtime.Delay(1500, ct);
        using var frame = _runtime.CaptureToRectArea();
        if (!Bv.ClickAddButton(frame)) throw new InvalidOperationException("未找到加号，停止试跑");
        Logger.LogInformation("[RESIN_PROBE] 点击加号");
        await _runtime.Delay(1500, ct);
    }

    public async Task Start(int limit, CancellationToken ct)
    {
        await ResinCraftLimit.ExecuteAsync(limit, ReadQuantity, Reduce, Submit, ct);
        await _runtime.Delay(1300, ct);
    }

    private async Task<int> ReadQuantity(CancellationToken ct)
    {
        await _runtime.Delay(500, ct);
        using var frame = _runtime.CaptureToRectArea();
        var frameId = ++_frameNumber;
        if (_diagnosticDirectory != null)
            OpenCvSharp.Cv2.ImWrite(System.IO.Path.Combine(_diagnosticDirectory, $"{frameId:D2}-frame.png"), frame.SrcMat);
        using var minus = frame.Find(ElementRecognition.Get("Keyreduce", frame));
        using var plus = frame.Find(ElementRecognition.Get("Keyincrease", frame));
        Logger.LogInformation("[RESIN_QUANTITY] 帧 {Frame}，画面 {Width}x{Height}，减号 {Minus}，加号 {Plus}", frameId, frame.Width, frame.Height, minus.ToRect(), plus.ToRect());
        // 合成次数在滑条上方；两个按钮之间还包含最小/最大值，不能整条做 OCR。
        // 与原生 CraftMaterialTask.ReadCurrentCraftQuantity 使用同一 1080p 参考区域。
        var scale = frame.Width / 1920d;
        var x = (int)(1248 * scale);
        var y = (int)(615 * scale);
        var width = (int)(221 * scale);
        var height = (int)(34 * scale);
        using var quantity = frame.DeriveCrop(x, y, width, height);
        if (_diagnosticDirectory != null)
            OpenCvSharp.Cv2.ImWrite(System.IO.Path.Combine(_diagnosticDirectory, $"{frameId:D2}-quantity.png"), quantity.SrcMat);
        var raw = OcrFactory.Paddle.OcrWithoutDetector(quantity.SrcMat);
        Logger.LogInformation("[RESIN_QUANTITY] ROI ({X},{Y},{W},{H})，原始OCR：{Raw}", x, y, width, height, raw);
        var count = ResinCraftLimit.ParseQuantity(raw.Replace("合成次数", ""));
        Logger.LogInformation("[RESIN_QUANTITY] 识别数量：{Count}", count);
        return count;
    }

    private async Task Reduce(CancellationToken ct)
    {
        using var frame = _runtime.CaptureToRectArea();
        if (!Bv.ClickReduceButton(frame))
            throw new InvalidOperationException("未找到减少合成数量按钮，未提交合成");
        Logger.LogInformation("[RESIN_QUANTITY] 点击减号");
        await _runtime.Delay(1500, ct);
    }

    private async Task Submit(int count, CancellationToken ct)
    {
        using var frame = _runtime.CaptureToRectArea();
        using var recipe = frame.Find(ElementRecognition.Get("CraftCondensedResin", frame));
        if (!recipe.IsExist())
            throw new InvalidOperationException("浓缩树脂配方已离开，未提交合成");
        Logger.LogInformation("限量合成：确认本次数量 {Count}", count);
        if (!Bv.ClickWhiteConfirmButton(frame))
            throw new InvalidOperationException("未找到合成确认按钮");
        await _runtime.Delay(800, ct);
        using var confirm = _runtime.CaptureToRectArea();
        Bv.ClickBlackConfirmButton(confirm);
        Logger.LogInformation("限量合成：已提交 {Count} 个浓缩树脂，不自动重试", count);
    }
}
