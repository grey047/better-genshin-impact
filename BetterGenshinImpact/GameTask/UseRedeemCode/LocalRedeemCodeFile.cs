using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.GameTask.UseRedeemCode;

/// <summary>
/// 本地兑换码表（默认是小号兑换脚本 LocalAutoCode 的 codes.txt）的读写。
/// 文件格式与该脚本一致：每行 CODE 或 CODE,带时区的 ISO 8601 截止时间；空行和 # 开头的行忽略。
/// 取码任务只往里追加新码，兑换脚本和原生兑换对话框从这里读取。
/// </summary>
public static partial class LocalRedeemCodeFile
{
    /// <summary>
    /// 默认码表位置：User\JsScript\LocalAutoCode\codes.txt
    /// </summary>
    public static string DefaultPath => Path.Combine(Global.ScriptPath(), "LocalAutoCode", "codes.txt");

    /// <summary>
    /// 合法兑换码：只含字母和数字（国服的中文口令码不收），长度与兑换脚本的校验范围一致。
    /// </summary>
    [GeneratedRegex("^[A-Za-z0-9]{4,64}$")]
    private static partial Regex CodePattern();

    /// <summary>
    /// 判断文本是否为可写入码表的兑换码
    /// </summary>
    /// <param name="code">候选文本</param>
    public static bool IsValidCode(string? code) => !string.IsNullOrWhiteSpace(code) && CodePattern().IsMatch(code.Trim());

    /// <summary>
    /// 解析码表文本，返回去重后的条目（码、截止时间）。格式不对的行跳过，不中断读取。
    /// </summary>
    /// <param name="text">码表全文</param>
    public static List<(string Code, DateTimeOffset? ExpiresAt)> Parse(string text)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(string Code, DateTimeOffset? ExpiresAt)>();
        foreach (var raw in text.TrimStart('﻿').Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var fields = line.Split(',');
            var code = fields[0].Trim();
            if (fields.Length > 2 || !IsValidCode(code) || !seen.Add(code))
            {
                continue;
            }

            DateTimeOffset? expiresAt = null;
            if (fields.Length == 2 && DateTimeOffset.TryParse(fields[1].Trim(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsed))
            {
                expiresAt = parsed;
            }

            entries.Add((code, expiresAt));
        }

        return entries;
    }

    /// <summary>
    /// 读取码表中尚未过截止时间的兑换码；文件不存在时返回空列表。
    /// </summary>
    /// <param name="path">码表路径</param>
    /// <param name="now">当前时间</param>
    public static List<string> ReadActiveCodes(string path, DateTimeOffset now)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        return Parse(File.ReadAllText(path, Encoding.UTF8))
            .Where(entry => entry.ExpiresAt is null || entry.ExpiresAt > now)
            .Select(entry => entry.Code)
            .ToList();
    }

    /// <summary>
    /// 把码表里还没有的兑换码追加到末尾（忽略大小写比较，保留原拼写），旧内容一律不改。
    /// 先写同目录临时文件再替换，UTF-8 无 BOM，沿用原文件的换行符。
    /// </summary>
    /// <param name="path">码表路径；文件不存在时新建</param>
    /// <param name="candidates">候选兑换码</param>
    /// <returns>实际新增的兑换码</returns>
    public static List<string> AppendNewCodes(string path, IEnumerable<string> candidates)
    {
        var text = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).TrimStart('﻿') : string.Empty;
        var known = new HashSet<string>(Parse(text).Select(entry => entry.Code), StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        foreach (var candidate in candidates)
        {
            var code = candidate.Trim();
            if (IsValidCode(code) && known.Add(code))
            {
                added.Add(code);
            }
        }

        if (added.Count == 0)
        {
            return added;
        }

        // 沿用原文件换行符；末尾没有换行时先补一个，避免新码接在最后一行后面
        var newLine = text.Contains("\r\n") ? "\r\n" : "\n";
        var builder = new StringBuilder(text);
        if (builder.Length > 0 && !text.EndsWith('\n'))
        {
            builder.Append(newLine);
        }

        foreach (var code in added)
        {
            builder.Append(code).Append(newLine);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, builder.ToString(), new UTF8Encoding(false));
        File.Move(tempPath, path, true);
        return added;
    }
}
