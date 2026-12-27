using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.Common.Situation;

/// <summary>
/// 4b 的一句回话拆开以后：处境、按键、动作、方向。没事（continue）不会有这个对象
/// </summary>
/// <param name="Answer">原话</param>
/// <param name="Situation">处境，例如 stuck、water；只用来记录和复盘，怎么动看后面几项</param>
/// <param name="Keys">要按的键，例如 w、jump；w+jump 拆成两个</param>
/// <param name="Action">BGI 现成的动作，现在只有 fight；没有为空</param>
/// <param name="Lane">方向的原写法（刻度号或 back）；没给为空</param>
/// <param name="Angle">方向换成相对镜头正前的角度（度，左负右正）；没给为空</param>
/// <param name="Tilt">镜头抬起 / 压低几步，往上为正；没说为 0</param>
public sealed record SituationOrder(string Answer, string Situation, IReadOnlyList<string> Keys, string? Action, string? Lane, double? Angle, int Tilt = 0)
{
    /// <summary>只给方向或者抬头低头、不给按键和动作：看一眼</summary>
    public bool LookOnly => Keys.Count == 0 && Action == null;
}

/// <summary>
/// 4b 回话的写法（第三轮的定义，Docs/design/bgi-4b-protocol.md）。只有一份：服务端用它限定 4b 只能这么回，考试照它检查，
/// BGI 从服务的 GET /grammar 读来照它解析，代码里不写死刻度表和按键表。
/// </summary>
public sealed class SituationGrammar
{
    /// <summary>整句的写法，从头到尾都要匹配上</summary>
    private readonly Regex _sentence;

    /// <summary>没事时回的那个词</summary>
    private readonly string _continue;

    /// <summary>认得的处境</summary>
    private readonly HashSet<string> _situations;

    /// <summary>认得的按键组合，例如 w、w+jump</summary>
    private readonly HashSet<string> _keyGroups;

    /// <summary>认得的动作，例如 fight</summary>
    private readonly HashSet<string> _actions;

    /// <summary>刻度号 → 相对镜头正前的角度（度，左负右正）</summary>
    private readonly Dictionary<string, double> _lanes;

    /// <summary>抬头、低头的写法 → 镜头抬起几步，往上为正。只能单独用</summary>
    private readonly Dictionary<string, int> _tilts;

    /// <summary>"转身"的写法</summary>
    private const string BackWord = "back";

    /// <summary>转身是多少度</summary>
    private readonly double _back;

    /// <summary>写法的版本，记日志用</summary>
    public string Version { get; }

    private SituationGrammar(string version, string sentence, string @continue, IEnumerable<string> situations, IEnumerable<string> keyGroups,
        IEnumerable<string> actions, Dictionary<string, double> lanes, double back, Dictionary<string, int> tilts)
    {
        Version = version;
        _sentence = new Regex($"^(?:{sentence})$", RegexOptions.CultureInvariant);
        _continue = @continue;
        _situations = [.. situations];
        _keyGroups = [.. keyGroups];
        _actions = [.. actions];
        _lanes = lanes;
        _back = back;
        _tilts = tilts;
    }

    /// <summary>读服务给的 answer_grammar.json；缺了哪一项就抛异常（读不全就不接手）</summary>
    /// <param name="json">GET /grammar 的正文</param>
    public static SituationGrammar FromJson(string json)
    {
        var root = JObject.Parse(json);
        T Need<T>(string name) where T : JToken => root[name] as T ?? throw new FormatException($"回话写法里缺少 {name}");
        return new SituationGrammar(
            root["version"]?.ToString() ?? "?",
            Need<JValue>("regex").ToString(),
            Need<JValue>("continue").ToString(),
            Need<JObject>("situations").Properties().Select(p => p.Name),
            Need<JArray>("key_groups").Select(k => k.ToString()),
            Need<JObject>("actions").Properties().Select(p => p.Name),
            Need<JObject>("lanes").Properties().ToDictionary(p => p.Name, p => p.Value.Value<double>()),
            Need<JValue>("back").Value<double>(),
            Need<JObject>("tilts").Properties().ToDictionary(p => p.Name, p => p.Value.Value<int>()));
    }

    /// <summary>
    /// 解析一句回话：没事返回 null；写法不对抛 <see cref="FormatException"/>（算故障，松开所有键、交还 BGI）
    /// </summary>
    /// <param name="answer">4b 的原话</param>
    public SituationOrder? Parse(string answer)
    {
        var text = answer.Trim();
        if (!_sentence.IsMatch(text))
        {
            throw new FormatException($"4b 的回话不合写法：{answer}");
        }

        if (text == _continue)
        {
            return null;
        }

        // 先处境，后面最多两段，顺序固定：先按键（或动作），再方向；抬头低头单独一段
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!_situations.Contains(parts[0]))
        {
            throw new FormatException($"不认识的处境：{parts[0]}");
        }

        IReadOnlyList<string> keys = [];
        string? action = null, lane = null;
        double? angle = null;
        var tilt = 0;
        foreach (var part in parts.Skip(1))
        {
            if (_keyGroups.Contains(part))
            {
                keys = part.Split('+');
            }
            else if (_actions.Contains(part))
            {
                action = part;
            }
            else if (part == BackWord)
            {
                (lane, angle) = (part, _back);
            }
            else if (_lanes.TryGetValue(part, out var degrees))
            {
                (lane, angle) = (part, degrees);
            }
            else if (_tilts.TryGetValue(part, out var steps))
            {
                tilt = steps;
            }
            else
            {
                throw new FormatException($"不认识的一段：{part}");
            }
        }

        return new SituationOrder(text, parts[0], keys, action, lane, angle, tilt);
    }
}
