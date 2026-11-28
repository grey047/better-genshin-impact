using System;
using System.IO;
using BetterGenshinImpact.Core.Config;
using Newtonsoft.Json;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 养成需求读取的诊断文件：每张截图和最终结果存到 log\cultivation\&lt;时间&gt;-&lt;角色&gt;\，便于和游戏画面逐行核对。
/// </summary>
public sealed class CultivationDiagnostics
{
    /// <summary>已保存的截图数量，用作文件名序号。</summary>
    private int _count;

    /// <summary>
    /// 创建本次运行的诊断目录。
    /// </summary>
    /// <param name="character">角色名。</param>
    public CultivationDiagnostics(string character)
    {
        DirectoryPath = Global.Absolute(Path.Combine("log", "cultivation", $"{DateTime.Now:yyyyMMdd-HHmmss}-{character}"));
        Directory.CreateDirectory(DirectoryPath);
    }

    /// <summary>诊断目录的完整路径。</summary>
    public string DirectoryPath { get; }

    /// <summary>
    /// 保存一张截图。
    /// </summary>
    /// <param name="frame">截图。</param>
    /// <param name="label">文件名里的说明。</param>
    public void Save(Mat frame, string label)
    {
        var path = Path.Combine(DirectoryPath, $"{_count++:D2}-{label}.png");
        Cv2.ImWrite(path, frame);
    }

    /// <summary>
    /// 保存最终结果。
    /// </summary>
    /// <param name="data">读取结果。</param>
    public void SaveResult(CultivationNeedsData data)
    {
        File.WriteAllText(Path.Combine(DirectoryPath, "needs.json"), JsonConvert.SerializeObject(data, Formatting.Indented));
    }
}
