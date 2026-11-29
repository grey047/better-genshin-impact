using BetterGenshinImpact.Core.Recognition.OCR;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 伤害数字复核：颜色模式会把角色身上的状态字（如水色的"潮湿"）也当成伤害数字，
/// 这里把候选行裁出来做一次 OCR，只认含数字的伤害或元素反应文字，排除状态字和治疗数字。
/// </summary>
/// <param name="ocr">OCR 服务（游戏内用 OcrFactory.Paddle，离线探针自己创建）</param>
public sealed class DamageNumberVerifier(IOcrService ocr)
{
    /// <summary>元素反应文字，出现在敌人身上，和伤害数字一样算命中（与 OCR 模式伤害数字识别一致）</summary>
    private static readonly string[] ReactionKeywords =
        ["免疫", "蒸发", "感电", "结晶", "扩散", "绽放", "冻结", "超载", "融化", "燃烧", "超导", "激化"];

    /// <summary>
    /// 反应文字里出现过的字。颜色色块常常只框住反应文字的第一个字（例如只有"冻""扩"），
    /// 所以含其中任一字就算反应文字。"东"是"冻"的常见误读（2026-11-28 录像回放中出现）。
    /// 状态字"潮湿"的字不在其中。
    /// </summary>
    private static readonly HashSet<char> ReactionChars = [.. string.Concat(ReactionKeywords), '东'];

    /// <summary>
    /// 复核一行候选：裁出（上下左右各留 0.3 倍行高）后只跑识别模型，返回识别文字和判断结果
    /// </summary>
    /// <param name="bgr">BGR 整图</param>
    /// <param name="line">候选行外接框（整图坐标）</param>
    public (bool IsDamage, string Text) Verify(Mat bgr, Rect line)
    {
        var pad = (int)Math.Ceiling(line.Height * 0.3);
        var crop = new Rect(line.X - pad, line.Y - pad, line.Width + 2 * pad, line.Height + 2 * pad)
            .Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
        if (crop.Width <= 0 || crop.Height <= 0)
        {
            return (false, "");
        }

        using var roi = new Mat(bgr, crop);
        var text = ocr.OcrWithoutDetector(roi) ?? "";
        return (IsDamageText(text), text);
    }

    /// <summary>
    /// 文字是否算命中证据：含元素反应文字里的字；或者含数字且不是以"+"开头的治疗数字
    /// </summary>
    /// <param name="text">OCR 文字</param>
    public static bool IsDamageText(string text)
    {
        var t = text.Trim();
        if (t.Length == 0)
        {
            return false;
        }

        if (t.Any(ReactionChars.Contains))
        {
            return true;
        }

        return t[0] != '+' && t.Any(char.IsDigit);
    }
}
