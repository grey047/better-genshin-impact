using System;
using System.IO;
using System.Text;
using BetterGenshinImpact.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>
/// 4b 一直看的记录：每一问、每次接手一行，放在日志目录下 situation\{日期}.jsonl。
/// 每天复盘用：4b 说了什么、BGI 照做了没有、接手的结果。画面不在这里存，接手时整段存进出事存图
/// </summary>
public static class SituationLog
{
    /// <summary>后台提问和走路、战斗线程都会写，所以加锁</summary>
    private static readonly object Gate = new();

    /// <summary>写一行；写不进去只提醒，不影响跑路线</summary>
    /// <param name="line">要记的内容</param>
    public static void Write(object line)
    {
        try
        {
            var directory = AppPaths.LogPath("situation");
            Directory.CreateDirectory(directory);
            var text = JsonConvert.SerializeObject(line) + Environment.NewLine;
            lock (Gate)
            {
                File.AppendAllText(Path.Combine(directory, $"{DateTime.Now:yyyyMMdd}.jsonl"), text, new UTF8Encoding(false));
            }
        }
        catch (IOException e)
        {
            TaskControl.Logger.LogWarning("[4b] 记录写不进去：{Message}", e.Message);
        }
    }
}
