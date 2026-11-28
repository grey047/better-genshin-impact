using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>按账号和路线内容隔离的持久断点；只提交完整完成的点，成功CD落盘后才确认消费。</summary>
public sealed class RouteCheckpointStore
{
    /// <summary>最小断点合同，不保存游戏库存或推测的击杀数。</summary>
    public sealed record State(int Version, string Identity, int Segment, int Point, bool Completed, bool Acknowledged);
    /// <summary>当前断点文件。</summary>
    public string FilePath { get; }
    /// <summary>已经持久化的断点。</summary>
    public State Current { get; private set; }
    /// <summary>路线内容和路径的指纹，修改路线后不能跳过新内容。</summary>
    private readonly string _identity;

    /// <summary>建立或读取断点；损坏文件明确报错，不静默清空进度。</summary>
    public RouteCheckpointStore(string root, string routePath, string json, string scope)
    {
        if (!Regex.IsMatch(scope, "^[A-Za-z0-9_-]{1,64}$")) throw new ArgumentException("断点账号范围格式无效。");
        _identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(routePath + "\n" + json)));
        FilePath = Path.Combine(root, "records", "checkpoints", scope, _identity + ".json");
        Current = new(1, _identity, 0, 0, false, false);
        if (!File.Exists(FilePath)) return;
        var saved = JsonSerializer.Deserialize<State>(File.ReadAllText(FilePath))
                    ?? throw new InvalidDataException("断点内容为空。");
        if (saved.Version != 1 || saved.Identity != _identity || saved.Segment < 0 || saved.Point < 0 || saved.Acknowledged && !saved.Completed)
            throw new InvalidDataException("断点格式或路线指纹不匹配。");
        Current = saved;
    }

    /// <summary>上层CD允许开始新一轮时，重置已经确认消费的旧断点；读取/确认操作本身不重置。</summary>
    public void BeginRun()
    {
        if (Current.Acknowledged) Save(new(1, _identity, 0, 0, false, false));
    }

    /// <summary>保存下一待执行点；回接传送点和已完成行走点不能倒退进度。</summary>
    public void Advance(int segment, int point)
    {
        if (segment < 0 || point < 0) throw new ArgumentOutOfRangeException(nameof(point));
        if (Current.Completed || segment < Current.Segment || segment == Current.Segment && point <= Current.Point) return;
        Save(Current with { Segment = segment, Point = point });
    }

    /// <summary>整条路线已经成功，重启发生在JS写CD前时直接补提交，不再重复战斗。</summary>
    public void Complete() => Save(Current with { Completed = true });

    /// <summary>仅在上层路线CD成功保存后确认，保留可审计的完成记录。</summary>
    public void Acknowledge()
    {
        if (Current.Acknowledged) return;
        if (!Current.Completed) throw new InvalidOperationException("不能确认尚未完成的路线断点。");
        Save(Current with { Acknowledged = true });
    }

    /// <summary>同目录原子替换，进程中断时保留上一份完整JSON。</summary>
    private void Save(State state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(state), new UTF8Encoding(false));
            File.Move(temporary, FilePath, true);
            Current = state;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
