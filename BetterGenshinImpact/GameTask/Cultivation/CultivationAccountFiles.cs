using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 账户养成目录里的两类小文件：当天的需求快照（&lt;角色&gt;.json），首领自动追加的次数（&lt;角色&gt;-boss.json）。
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

    /// <summary>
    /// 读取首领自动追加的次数。清空标记不同（重新编排或清空了累计）时视为 0。
    /// </summary>
    /// <param name="directory">账户养成目录。</param>
    /// <param name="character">角色名。</param>
    /// <param name="resetId">当前的首领累计清空标记。</param>
    /// <returns>追加次数。</returns>
    public static int GetBossExtra(string directory, string character, string resetId)
    {
        var path = BossExtraPath(directory, character);
        if (!File.Exists(path)) return 0;
        var record = JsonConvert.DeserializeObject<BossExtraRecord>(File.ReadAllText(path, Encoding.UTF8));
        return record != null && record.ResetId == resetId ? record.Extra : 0;
    }

    /// <summary>
    /// 保存首领自动追加的次数。
    /// </summary>
    /// <param name="directory">账户养成目录。</param>
    /// <param name="character">角色名。</param>
    /// <param name="resetId">当前的首领累计清空标记。</param>
    /// <param name="extra">追加次数（累计值）。</param>
    public static void SetBossExtra(string directory, string character, string resetId, int extra)
    {
        WriteAtomically(BossExtraPath(directory, character),
            JsonConvert.SerializeObject(new BossExtraRecord { ResetId = resetId, Extra = extra }, Formatting.Indented));
    }

    /// <summary>首领追加次数文件路径。</summary>
    private static string BossExtraPath(string directory, string character) => Path.Combine(directory, SafeName(character) + "-boss.json");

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

    /// <summary>首领追加次数的文件内容。</summary>
    private sealed class BossExtraRecord
    {
        /// <summary>追加时的首领累计清空标记。</summary>
        [JsonProperty("reset_id")]
        public string ResetId { get; set; } = string.Empty;

        /// <summary>追加的次数（累计）。</summary>
        [JsonProperty("extra")]
        public int Extra { get; set; }
    }
}
