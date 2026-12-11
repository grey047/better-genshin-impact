using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 账户养成目录里的小文件：当天的需求快照（&lt;角色&gt;.json）。
/// 写入先写临时文件再替换，避免中途中断留下半个文件。
/// </summary>
public static class CultivationAccountFiles
{
    /// <summary>
    /// 保存需求快照。
    /// </summary>
    /// <param name="directory">账户养成目录。</param>
    /// <param name="snapshot">快照。</param>
    public static void SaveSnapshot(string directory, CultivationSnapshot snapshot)
    {
        WriteAtomically(Path.Combine(directory, SafeName(snapshot.Character) + ".json"), JsonConvert.SerializeObject(snapshot, Formatting.Indented));
    }

    /// <summary>
    /// 读取需求快照。
    /// </summary>
    /// <param name="directory">账户养成目录。</param>
    /// <param name="character">角色名。</param>
    /// <returns>快照；没有时为空。</returns>
    public static CultivationSnapshot? LoadSnapshot(string directory, string character)
    {
        var path = Path.Combine(directory, SafeName(character) + ".json");
        return File.Exists(path) ? JsonConvert.DeserializeObject<CultivationSnapshot>(File.ReadAllText(path, Encoding.UTF8)) : null;
    }

    /// <summary>去掉文件名里不允许的字符。</summary>
    private static string SafeName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    /// <summary>先写临时文件再替换目标文件。</summary>
    private static void WriteAtomically(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, path, true);
    }
}
