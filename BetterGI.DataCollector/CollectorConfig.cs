using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;
using Fischless.GameCapture;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace BetterGI.DataCollector;

/// <summary>
/// 采集配置，保存在程序目录的 collector.json；文件不存在时按默认值生成，方便手动修改
/// </summary>
public sealed class CollectorConfig
{
    public const string FileName = "collector.json";

    /// <summary>数据目录，相对路径按程序目录解析</summary>
    public string OutputDirectory { get; set; } = "TrainingData";

    /// <summary>截图频率，GameScaling 训练用 5 Hz</summary>
    public double FramesPerSecond { get; set; } = 5;

    /// <summary>保存尺寸，GameScaling 训练用 854×480</summary>
    public int OutputWidth { get; set; } = 854;

    public int OutputHeight { get; set; } = 480;

    public int JpegQuality { get; set; } = 90;

    /// <summary>图片格式：jpg（默认，体积小）或 png（无损，识别算法要求颜色完全相等时用，例如战斗血条和伤害数字分析）</summary>
    public string ImageFormat { get; set; } = "jpg";

    /// <summary>图片扩展名（含点），由 <see cref="ImageFormat"/> 决定</summary>
    [JsonIgnore]
    public string ImageExtension => IsPng ? ".png" : ".jpg";

    /// <summary>是否保存为无损 PNG</summary>
    [JsonIgnore]
    public bool IsPng => string.Equals(ImageFormat, "png", StringComparison.OrdinalIgnoreCase);

    /// <summary>截图方式；WindowsGraphicsCaptureV2 不依赖 UI 线程的消息泵，适合控制台程序</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public CaptureModes CaptureMode { get; set; } = CaptureModes.WindowsGraphicsCaptureV2;

    /// <summary>仅 BitBlt 生效：Win11 下修改 DirectX 用户设置以避免黑屏（会写注册表）</summary>
    public bool AutoFixWin11BitBlt { get; set; }

    /// <summary>找到游戏窗口后自动开始录制；关闭则需要在游戏里按开关热键</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>开始/暂停录制，只在游戏窗口处于前台时生效，不会传给游戏</summary>
    public string ToggleHotkey { get; set; } = "F9";

    /// <summary>标记丢弃最近一段数据，只在游戏窗口处于前台时生效，不会传给游戏</summary>
    public string DiscardHotkey { get; set; } = "F10";

    public int DiscardSeconds { get; set; } = 30;

    /// <summary>RawInput 鼠标位移按这个时长累加后写盘，转换时再按 33 ms 分组</summary>
    public int MouseBucketMs { get; set; } = 8;

    /// <summary>每个图片子目录最多保存的分钟数，避免单个目录文件过多</summary>
    public int SegmentMinutes { get; set; } = 5;

    /// <summary>剩余空间低于这个值时停止录制</summary>
    public double MinFreeDiskGb { get; set; } = 10;

    public List<string> GameProcessNames { get; set; } = ["YuanShen", "GenshinImpact", "Genshin Impact Cloud Game", "Genshin Impact Cloud"];

    /// <summary>录制条件备注（游戏内鼠标灵敏度、分辨率、队伍等），原样写进每次会话的 meta.json</summary>
    public string Notes { get; set; } = "";

    [JsonIgnore]
    public int ToggleVirtualKey { get; private set; }

    [JsonIgnore]
    public int DiscardVirtualKey { get; private set; }

    [JsonIgnore]
    public string OutputRoot { get; private set; } = "";

    public static CollectorConfig LoadOrCreate(string baseDirectory)
    {
        var path = Path.Combine(baseDirectory, FileName);
        CollectorConfig config;
        if (File.Exists(path))
        {
            config = JsonConvert.DeserializeObject<CollectorConfig>(File.ReadAllText(path))
                     ?? throw new InvalidDataException($"{FileName} 内容为空");
        }
        else
        {
            config = new CollectorConfig();
            File.WriteAllText(path, JsonConvert.SerializeObject(config, Formatting.Indented));
        }

        config.Validate(baseDirectory);
        return config;
    }

    private void Validate(string baseDirectory)
    {
        if (FramesPerSecond is <= 0 or > 30)
        {
            throw new InvalidDataException("FramesPerSecond 需要在 (0, 30] 之间");
        }

        if (OutputWidth <= 0 || OutputHeight <= 0)
        {
            throw new InvalidDataException("OutputWidth/OutputHeight 需要大于 0");
        }

        if (!string.Equals(ImageFormat, "jpg", StringComparison.OrdinalIgnoreCase) && !IsPng)
        {
            throw new InvalidDataException($"ImageFormat 只能是 jpg 或 png：{ImageFormat}");
        }

        JpegQuality = Math.Clamp(JpegQuality, 1, 100);
        MouseBucketMs = Math.Clamp(MouseBucketMs, 1, 33);
        SegmentMinutes = Math.Max(1, SegmentMinutes);
        DiscardSeconds = Math.Max(1, DiscardSeconds);

        ToggleVirtualKey = ParseKey(ToggleHotkey, nameof(ToggleHotkey));
        DiscardVirtualKey = ParseKey(DiscardHotkey, nameof(DiscardHotkey));
        if (ToggleVirtualKey == DiscardVirtualKey)
        {
            throw new InvalidDataException("ToggleHotkey 和 DiscardHotkey 不能相同");
        }

        OutputRoot = Path.GetFullPath(Path.IsPathRooted(OutputDirectory)
            ? OutputDirectory
            : Path.Combine(baseDirectory, OutputDirectory));
    }

    private static int ParseKey(string name, string field)
    {
        if (!Enum.TryParse<Keys>(name, true, out var key) || key == Keys.None || (int)key > 0xFF)
        {
            throw new InvalidDataException($"{field} 不是有效的按键名：{name}（例如 F9、Pause、Scroll）");
        }

        return (int)key;
    }
}
