using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.UseRedeemCode;

/// <summary>
/// 一个兑换码来源：名称、地址和把响应正文解析成候选码的方法
/// </summary>
/// <param name="Name">来源名称，用于日志</param>
/// <param name="Url">请求地址</param>
/// <param name="Parse">解析响应正文，返回候选兑换码</param>
public sealed record RedeemCodeSource(string Name, string Url, Func<string, DateTimeOffset, IEnumerable<string>> Parse);

/// <summary>
/// 国际服兑换码的公开结构化来源。这里只负责"尽量收全候选"：
/// 码是否有效由游戏判定，兑换脚本会把过期、无效、已领取的结果记下来，以后不再尝试。
/// </summary>
public static class RedeemCodeSources
{
    /// <summary>
    /// 全部来源；单个来源失败不影响其他来源
    /// </summary>
    public static IReadOnlyList<RedeemCodeSource> All { get; } =
    [
        new("hoyo-codes", "https://hoyo-codes.seria.moe/codes?game=genshin", (body, _) => ParseHoyoCodes(body)),
        new("ennead", "https://api.ennead.cc/mihoyo/genshin/codes", (body, _) => ParseEnnead(body)),
        new("bettergi", "https://cnb.cool/bettergi/genshin-redeem-code/-/git/raw/main/codes.json", ParseBetterGi)
    ];

    /// <summary>
    /// hoyo-codes：{"codes":[{"code":"...","status":"OK"}]}，只取状态为 OK 的码
    /// </summary>
    /// <param name="body">响应正文</param>
    public static IEnumerable<string> ParseHoyoCodes(string body)
        => (JObject.Parse(body)["codes"] as JArray ?? [])
            .Where(item => string.Equals((string?)item["status"], "OK", StringComparison.OrdinalIgnoreCase))
            .Select(item => (string?)item["code"])
            .Where(LocalRedeemCodeFile.IsValidCode)
            .Select(code => code!.Trim());

    /// <summary>
    /// ennead：{"active":[{"code":"..."}],"inactive":[...]}，只取 active
    /// </summary>
    /// <param name="body">响应正文</param>
    public static IEnumerable<string> ParseEnnead(string body)
        => (JObject.Parse(body)["active"] as JArray ?? [])
            .Select(item => (string?)item["code"])
            .Where(LocalRedeemCodeFile.IsValidCode)
            .Select(code => code!.Trim());

    /// <summary>
    /// BetterGI 码表：[{"title":"...","codes":[...],"valid":"yyyy-MM-dd"}]。
    /// 以国服码为主，只取标题含"国际服"、有效期（按 UTC+8 日期）未过的条目；中文口令码由格式校验排除。
    /// </summary>
    /// <param name="body">响应正文</param>
    /// <param name="now">当前时间</param>
    public static IEnumerable<string> ParseBetterGi(string body, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(8)).DateTime);
        foreach (var entry in JArray.Parse(body))
        {
            var title = (string?)entry["title"] ?? string.Empty;
            if (!title.Contains("国际服"))
            {
                continue;
            }

            // 有效期写不出日期时不据此排除，交给游戏判定
            if (DateOnly.TryParseExact((string?)entry["valid"], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var valid) && valid < today)
            {
                continue;
            }

            foreach (var code in entry["codes"] as JArray ?? [])
            {
                var text = (string?)code;
                if (LocalRedeemCodeFile.IsValidCode(text))
                {
                    yield return text!.Trim();
                }
            }
        }
    }
}
