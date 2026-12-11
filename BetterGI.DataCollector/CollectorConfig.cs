using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using Fischless.GameCapture;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace BetterGI.DataCollector;

/// <summary>
/// 采集配置，默认是程序目录的 collector.json，也可以用 --config 指定别的文件（例如战斗分析用的 PNG 配置）；
/// 文件不存在时按默认值生成，方便手动修改
/// </summary>
public sealed class CollectorConfig
{
    /// <summary>默认配置文件名</summary>
    public const string FileName = "collector.json";

    /// <summary>录制方式：images（逐帧存图片，默认，和旧版一致）或 video（整段录成视频，通用、体积小，需要 ffmpeg）</summary>
    public string RecordMode { get; set; } = "images";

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

    /// <summary>video 模式用的 ffmpeg.exe，相对路径按程序目录解析</summary>
    public string FfmpegPath { get; set; } = "";

    /// <summary>视频平均码率（kbps），决定每小时的体积：4000 约 1.8 GB/小时</summary>
    public int VideoBitrateKbps { get; set; } = 4000;

    /// <summary>视频最高码率（kbps），画面剧烈变化时不超过它</summary>
    public int VideoMaxBitrateKbps { get; set; } = 6000;

    /// <summary>
    /// 传给 ffmpeg 的编码参数。占位符：{BitrateKbps}、{MaxBitrateKbps}、{BufferKbps}（最高码率的 2 倍）、{Gop}（2 秒的帧数）。
    /// 默认用显卡的 HEVC 硬件编码（NVENC），不占游戏的 CPU
    /// </summary>
    public string VideoEncoderArgs { get; set; } = "-c:v hevc_nvenc -preset p4 -rc vbr -b:v {BitrateKbps}k -maxrate {MaxBitrateKbps}k -bufsize {BufferKbps}k -g {Gop}";

    /// <summary>视频写入队列最多缓存的帧数；编码跟不上时丢帧，不阻塞截图</summary>
    public int VideoQueueFrames { get; set; } = 15;

    /// <summary>截图或编码持续跟不上时自动降到的帧率，负载回落后自动升回 FramesPerSecond；0 表示不降</summary>
    public double MinFramesPerSecond { get; set; }

    /// <summary>多少秒没有真人键鼠输入就暂停保存画面，有输入立刻恢复；0 表示不暂停</summary>
    public int IdlePauseSeconds { get; set; }

    public List<string> GameProcessNames { get; set; } = ["YuanShen", "GenshinImpact", "Genshin Impact Cloud Game", "Genshin Impact Cloud"];

    /// <summary>录制条件备注（游戏内鼠标灵敏度、分辨率、队伍等），原样写进每次会话的 meta.json</summary>
    public string Notes { get; set; } = "";

    [JsonIgnore]
    public int ToggleVirtualKey { get; private set; }

    [JsonIgnore]
    public int DiscardVirtualKey { get; private set; }

    [JsonIgnore]
    public string OutputRoot { get; private set; } = "";

    /// <summary>是否录成视频</summary>
    [JsonIgnore]
    public bool IsVideo => string.Equals(RecordMode, "video", StringComparison.OrdinalIgnoreCase);

    /// <summary>实际读取的配置文件（完整路径）</summary>
    [JsonIgnore]
    public string ConfigFile { get; private set; } = "";

    /// <summary>ffmpeg.exe 的完整路径；images 模式下为空</summary>
    [JsonIgnore]
    public string FfmpegFullPath { get; private set; } = "";

    /// <summary>
    /// 把编码参数模板里的占位符换成具体数值
    /// </summary>
    /// <param name="framesPerSecond">这一段视频的帧率</param>
    public string BuildVideoEncoderArgs(double framesPerSecond) => VideoEncoderArgs
        .Replace("{BitrateKbps}", VideoBitrateKbps.ToString(CultureInfo.InvariantCulture))
        .Replace("{MaxBitrateKbps}", VideoMaxBitrateKbps.ToString(CultureInfo.InvariantCulture))
        .Replace("{BufferKbps}", (VideoMaxBitrateKbps * 2).ToString(CultureInfo.InvariantCulture))
        .Replace("{Gop}", Math.Max(1, (int)Math.Round(framesPerSecond * 2)).ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// 读取配置；文件不存在时按默认值生成
    /// </summary>
    /// <param name="baseDirectory">程序目录，相对路径都按它解析</param>
    /// <param name="fileName">配置文件，为空时用 collector.json</param>
    public static CollectorConfig LoadOrCreate(string baseDirectory, string? fileName = null)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? FileName : fileName;
        var path = Path.GetFullPath(Path.IsPathRooted(name) ? name : Path.Combine(baseDirectory, name));
        CollectorConfig config;
        if (File.Exists(path))
        {
            config = JsonConvert.DeserializeObject<CollectorConfig>(File.ReadAllText(path))
                     ?? throw new InvalidDataException($"{Path.GetFileName(path)} 内容为空");
        }
        else
        {
            config = new CollectorConfig();
            File.WriteAllText(path, JsonConvert.SerializeObject(config, Formatting.Indented));
        }

        config.ConfigFile = path;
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

        if (!IsVideo && !string.Equals(RecordMode, "images", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"RecordMode 只能是 images 或 video：{RecordMode}");
        }

        if (MinFramesPerSecond < 0 || MinFramesPerSecond > FramesPerSecond)
        {
            throw new InvalidDataException("MinFramesPerSecond 需要在 [0, FramesPerSecond] 之间，0 表示不自动降帧率");
        }

        IdlePauseSeconds = Math.Max(0, IdlePauseSeconds);

        if (IsVideo)
        {
            // 视频编码要求宽高是偶数
            if (OutputWidth % 2 != 0 || OutputHeight % 2 != 0)
            {
                throw new InvalidDataException("video 模式下 OutputWidth/OutputHeight 需要是偶数");
            }

            if (VideoBitrateKbps <= 0 || VideoMaxBitrateKbps < VideoBitrateKbps)
            {
                throw new InvalidDataException("VideoBitrateKbps 需要大于 0，VideoMaxBitrateKbps 不能小于它");
            }

            if (string.IsNullOrWhiteSpace(FfmpegPath))
            {
                throw new InvalidDataException("video 模式需要在配置里填 FfmpegPath（ffmpeg.exe 的路径）");
            }

            FfmpegFullPath = Path.GetFullPath(Path.IsPathRooted(FfmpegPath) ? FfmpegPath : Path.Combine(baseDirectory, FfmpegPath));
            if (!File.Exists(FfmpegFullPath))
            {
                throw new InvalidDataException($"找不到 ffmpeg：{FfmpegFullPath}");
            }

            VideoQueueFrames = Math.Clamp(VideoQueueFrames, 2, 120);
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
