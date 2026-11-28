using System;
using System.IO;
using System.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Common;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>只有明确匹配才确认形态；未找到白芙不等于黑芙。</summary>
internal enum FurinaForm { Unknown, Black, White }

/// <summary>策略主动请求的芙宁娜形态切换；不传送、不自动改变其他队伍。</summary>
internal static class FurinaFormControl
{
    /// <summary>规范化1080p技能图标区域，与已有锄地模板区域一致。</summary>
    private static readonly Rect SkillRegion = new(1634, 953, 116, 117);

    /// <summary>两个形态均需正向模板证据，接近的匹配分数按未知处理。</summary>
    internal static FurinaForm Recognize(Mat frame, Mat black, Mat white)
    {
        if (frame.Empty() || frame.Width * 9 != frame.Height * 16) return FurinaForm.Unknown;
        using var normalized = new Mat();
        Cv2.Resize(frame, normalized, new Size(1920, 1080), 0, 0, InterpolationFlags.Area);
        using var crop = new Mat(normalized, SkillRegion);
        using var grey = new Mat();
        Cv2.CvtColor(crop, grey, ColorConversionCodes.BGR2GRAY);
        var blackScore = Score(grey, black);
        var whiteScore = Score(grey, white);
        if (blackScore >= .88 && blackScore - whiteScore >= .06) return FurinaForm.Black;
        if (whiteScore >= .88 && whiteScore - blackScore >= .06) return FurinaForm.White;
        return FurinaForm.Unknown;
    }

    /// <summary>忽略图标中间的冷却数字；使用上下图案的联合匹配，不依赖是否处于CD。</summary>
    private static double Score(Mat region, Mat template)
    {
        if (template.Empty() || template.Width > region.Width || template.Height > region.Height) return 0;
        using var grey = new Mat();
        if (template.Channels() == 1) template.CopyTo(grey);
        else Cv2.CvtColor(template, grey, ColorConversionCodes.BGR2GRAY);
        using var mask = new Mat(grey.Size(), MatType.CV_8UC1, Scalar.All(255));
        // 中间半段可能被白色冷却数字覆盖，上下四分之一仍保留形态特征。
        Cv2.Rectangle(mask, new Rect(0, grey.Height / 4, grey.Width, grey.Height / 2), Scalar.All(0), -1);
        using var result = new Mat();
        Cv2.MatchTemplate(region, grey, result, TemplateMatchModes.CCoeffNormed, mask);
        Cv2.MinMaxLoc(result, out double _, out double maximum);
        return double.IsFinite(maximum) ? maximum : 0;
    }

    /// <summary>两次一致才使用观测；一次调用至多重击一次，未确认切换不能更新策略状态。</summary>
    internal static void Ensure(FurinaForm target, Func<FurinaForm> observe, Action toggle,
        Action<int> delay, CancellationToken ct)
    {
        if (target == FurinaForm.Unknown) throw new ArgumentException("目标形态不能为未知。");
        FurinaForm ReadStable()
        {
            var previous = FurinaForm.Unknown;
            for (var i = 0; i < 15; i++)
            {
                ct.ThrowIfCancellationRequested();
                var current = observe();
                if (current != FurinaForm.Unknown && current == previous) return current;
                previous = current;
                delay(200);
            }
            return FurinaForm.Unknown;
        }
        var before = ReadStable();
        if (before == FurinaForm.Unknown)
            throw new CombatActionFailureException("[FURINA_FORM] 无法确认芙宁娜当前形态，未发送重击。");
        if (before == target) return;
        ct.ThrowIfCancellationRequested();
        toggle();
        delay(800);
        if (ReadStable() != target)
            throw new CombatActionFailureException("[FURINA_FORM] 重击后未确认目标形态，停止且不重复切换。");
    }

    /// <summary>从指定战斗策略目录加载图标并在当前芙宁娜上执行；所有按键都有finally释放。</summary>
    internal static void Execute(Avatar avatar, string mode, string templateSet)
    {
        if (avatar.Name != "芙宁娜") throw new CombatActionFailureException("furina命令只能由芙宁娜执行。");
        var ct = avatar.Ct;
        var runtime = avatar.Runtime;
        try
        {
            var root = Path.GetFullPath(Global.Absolute("User/AutoFight")) + Path.DirectorySeparatorChar;
            var folder = Path.GetFullPath(Path.Combine(root, templateSet));
            if (!folder.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new CombatActionFailureException("形态模板目录必须位于User/AutoFight内。");
            using var black = Cv2.ImRead(Path.Combine(folder, "furina-black.png"));
            using var white = Cv2.ImRead(Path.Combine(folder, "furina-white.png"));
            if (black.Empty() || white.Empty()) throw new CombatActionFailureException("芙宁娜形态模板缺失。");
            using var exclusive = AvatarRecognition.BeginExclusiveOperation();
            var target = mode == "white" ? FurinaForm.White : FurinaForm.Black;
            Ensure(target, () =>
            {
                using var frame = runtime.CaptureToRectArea();
                return avatar.IsActive(frame) ? Recognize(frame.SrcMat, black, white) : FurinaForm.Unknown;
            }, () =>
            {
                Logger.LogInformation("[FURINA_FORM] 当前形态与{Target}不同，重击切换一次", target);
                try
                {
                    InputHub.Foreground.SimulateAction(GIActions.NormalAttack, KeyType.KeyDown);
                    runtime.Sleep(650, ct);
                }
                finally { InputHub.Foreground.SimulateAction(GIActions.NormalAttack, KeyType.KeyUp); }
            }, ms => runtime.Sleep(ms, ct), ct);
            Logger.LogInformation("[FURINA_FORM] 已确认目标形态：{Target}", target);
        }
        catch (CombatActionFailureException) { throw; }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception e) { throw new CombatActionFailureException("[FURINA_FORM] 形态控制失败：" + e.Message); }
    }
}
