using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;

namespace BetterGenshinImpact.GameTask.AutoStygianOnslaught;

/// <summary>保存本轮结算证据并承接奖励大厅；大厅本身不能证明挑战胜利。</summary>
internal static class StygianBattleCompletion
{
    /// <summary>识别结算标题和返回按钮，避免把普通弹窗的返回按钮当成胜利。</summary>
    internal static StygianState RecognizeResult(ImageRegion frame, IOcrService ocr,
        RecognitionObject? cancelTemplate = null, RecognitionObject? confirmTemplate = null)
    {
        using var cancel = frame.Find(cancelTemplate ?? ElementRecognition.Get("BtnWhiteCancel", frame));
        using var confirm = frame.Find(confirmTemplate ?? ElementRecognition.Get("BtnWhiteConfirm", frame));
        if (!cancel.IsExist() && !confirm.IsExist()) return StygianState.Unknown;

        using var title = frame.DeriveCrop(frame.Width * 0.2, frame.Height * 0.15,
            frame.Width * 0.6, frame.Height * 0.45);
        var text = ocr.Ocr(title.SrcMat).Replace(" ", "");
        if (text.Contains("挑战失败") || text.Contains("重新挑战")) return StygianState.BattleResultLose;
        if (!cancel.IsExist() || !(text.Contains("挑战完成") || text.Contains("挑战成功")))
            return StygianState.Unknown;

        using var footer = frame.DeriveCrop(frame.Width * 0.3, frame.Height * 0.7,
            frame.Width * 0.4, frame.Height * 0.25);
        return ocr.Ocr(footer.SrcMat).Contains("返回") ? StygianState.BattleResultWin : StygianState.Unknown;
    }

    /// <summary>领奖前确认已返回幽境大厅；复用入口状态机的两项模板证据。</summary>
    internal static bool IsLobby(ImageRegion frame, RecognitionObject? disorderTemplate = null, RecognitionObject? inventoryTemplate = null)
    {
        using var disorder = frame.Find(disorderTemplate ?? ElementRecognition.Get("LeylineDisorderIcon", frame));
        using var inventory = frame.Find(inventoryTemplate ?? ElementRecognition.Get("Inventory", frame));
        return disorder.IsExist() && inventory.IsExist();
    }

    /// <summary>本轮已确认胜利后，允许结算页自行消失；未知或失败结果不能进入领奖。</summary>
    internal static async Task WaitForRewardLobbyAsync(StygianState confirmedResult,
        Func<StygianState> observe, Func<Task> dismissVictory,
        Func<CancellationToken, Task> waitForNextFrame, CancellationToken ct, int maxObservations = 60)
    {
        ct.ThrowIfCancellationRequested();
        if (confirmedResult != StygianState.BattleResultWin)
            throw new InvalidOperationException($"幽境本轮未确认胜利（{confirmedResult}），停止领奖。");

        var dismissed = false;
        for (var i = 0; i < maxObservations; i++)
        {
            ct.ThrowIfCancellationRequested();
            var state = observe();
            if (state == StygianState.DomainLobby) return;
            if (state == StygianState.BattleResultLose || state == StygianState.BossSelect)
                throw new InvalidOperationException("幽境结算状态与胜利证据不符，停止领奖。");
            if (state == StygianState.BattleResultWin && !dismissed)
            {
                await dismissVictory();
                dismissed = true;
            }
            if (i + 1 < maxObservations) await waitForNextFrame(ct);
        }
        throw new TimeoutException("幽境已确认胜利，但未确认返回奖励大厅；停止本次流程。");
    }
}
