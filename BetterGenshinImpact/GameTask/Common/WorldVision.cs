using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.ONNX;
using Compunet.YoloSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>
/// 大世界的"眼睛"：一张截图只认一次，血条、敌人箭头、掉落物、怪物、玩家都从这一次的结果里取。
/// 战斗中的接敌监视、战后拾取、走路时顺手捡都用它，同时只加载一份模型（2026-12-13 起代替原来各用各的三个模型）。
/// <list type="bullet">
/// <item>用配置的合并模型（<see cref="AllConfig.WorldModelPath"/>）；没配、文件不在或加载失败时用自带模型，那时没有怪物和玩家的框；</item>
/// <item>要追踪矿物时固定用自带模型：合并模型的矿物没有单独验证过，只有挖矿路线和开了"战后追踪矿物"的战斗会用到；</item>
/// <item>认哪些东西由模型自己的类别决定（<see cref="SeesBodies"/>），换模型只改配置、不改代码。</item>
/// </list>
/// 打开即借用，用完释放即归还。识别可以在任意线程上调用，同一个模型一次只认一张
/// </summary>
public sealed class WorldVision : IDisposable
{
    /// <summary>怪物身体框的类别名</summary>
    public const string Enemy = "enemy";

    /// <summary>玩家身体框的类别名</summary>
    public const string Player = "player";

    /// <summary>怪物和玩家框的最低分数：敌人表对压着血条的怪框只要 0.25 分，其余用法自己再卡更高的门槛</summary>
    private const float BodyMinConfidence = 0.25f;

    /// <summary>其余类别（血条、箭头、掉落物、矿物等）的最低分数，和自带模型一直用的 YoloSharp 默认值相同</summary>
    private const float MinConfidence = 0.3f;

    /// <summary>合并模型的识别参数：按最低的门槛认一次，再按类别筛</summary>
    private static readonly YoloConfiguration DetectConfig = new() { Confidence = BodyMinConfidence };

    /// <summary>没人用以后模型再留 60 秒：打完接着捡、捡完接着走，下一场又打，中间不用反复加载</summary>
    private static readonly SharedInstancePool<(string Path, ResolvedInferenceRuntime Runtime), LoadedModel> Pool = new(TimeSpan.FromSeconds(60));

    /// <summary>借到的模型</summary>
    private readonly SharedInstancePool<(string Path, ResolvedInferenceRuntime Runtime), LoadedModel>.Lease _lease;

    private WorldVision(SharedInstancePool<(string Path, ResolvedInferenceRuntime Runtime), LoadedModel>.Lease lease) => _lease = lease;

    /// <summary>用的是配置的合并模型，不是自带模型</summary>
    public bool IsConfigured => _lease.Value.IsConfigured;

    /// <summary>模型认不认怪物和玩家的身体；不认时结果里没有这两类，不代表画面里没有</summary>
    public bool SeesBodies => _lease.Value.SeesBodies;

    /// <summary>模型文件，写日志用</summary>
    public string ModelPath => _lease.Value.Path;

    /// <summary>
    /// 打开：第一次用时加载模型并先认一张空图（第一次识别约慢 0.2 秒），已经加载好的马上返回
    /// </summary>
    /// <param name="config">全部配置（合并模型的路径），为 null 时用自带模型</param>
    /// <param name="includeOre">要不要追踪矿物</param>
    public static WorldVision Open(AllConfig? config, bool includeOre = false) =>
        Open(App.ServiceProvider.GetRequiredService<BgiOnnxFactory>().ForCurrentRuntime(), config, includeOre);

    /// <summary>用指定的推理环境打开，说明见 <see cref="Open(AllConfig?, bool)"/></summary>
    /// <param name="sessions">推理环境（显卡或 CPU）</param>
    /// <param name="config">全部配置（合并模型的路径），为 null 时用自带模型</param>
    /// <param name="includeOre">要不要追踪矿物</param>
    internal static WorldVision Open(BgiOnnxSessionFactory sessions, AllConfig? config, bool includeOre)
    {
        if (!includeOre && FindConfigured(config) is { } configured)
        {
            try
            {
                return Open(sessions, configured, isConfigured: true);
            }
            catch (Exception e)
            {
                Logger.LogWarning("[识别模型] {Path} 加载失败，改用自带模型，这次看不到怪物和玩家：{Message}", configured.ModalPath, e.Message);
            }
        }

        return Open(sessions, BgiOnnxModel.BgiWorld, isConfigured: false);
    }

    /// <summary>配置里有没有可用的合并模型</summary>
    /// <param name="config">全部配置</param>
    public static bool HasConfiguredModel(AllConfig config) => FindConfigured(config) != null;

    /// <summary>这个框是不是怪物或玩家的身体</summary>
    /// <param name="box">检测框</param>
    public static bool IsBody(BgiYoloDetection box) => box.Name is Enemy or Player;

    /// <summary>分数够不够这一类的最低门槛</summary>
    /// <param name="box">检测框</param>
    public static bool IsConfident(BgiYoloDetection box) => box.Confidence >= (IsBody(box) ? BodyMinConfidence : MinConfidence);

    /// <summary>认一张图，返回全部类别的框；不在遮罩窗口上画框</summary>
    /// <param name="image">整张画面，或者从画面里切出来的一块</param>
    public List<BgiYoloDetection> Detect(Image<Rgb24> image) => _lease.Value.Detect(image);

    /// <summary>归还模型</summary>
    public void Dispose() => _lease.Dispose();

    /// <summary>借一份指定的模型</summary>
    /// <param name="sessions">推理环境（显卡或 CPU）</param>
    /// <param name="model">模型</param>
    /// <param name="isConfigured">是不是配置的合并模型</param>
    private static WorldVision Open(BgiOnnxSessionFactory sessions, BgiOnnxModel model, bool isConfigured) =>
        // 键里带上推理环境：中途换过（例如显卡出错退回 CPU）就按新的重新加载，旧的没人用了自己释放
        new(Pool.Acquire((model.ModalPath, sessions.Runtime), () => LoadedModel.Load(sessions, model, isConfigured)));

    /// <summary>配置的合并模型；没配时返回 null，配了但文件不在时写一条警告、返回 null</summary>
    /// <param name="config">全部配置</param>
    private static BgiOnnxModel? FindConfigured(AllConfig? config)
    {
        if (string.IsNullOrWhiteSpace(config?.WorldModelPath))
        {
            return null;
        }

        var path = Global.Absolute(config.WorldModelPath.Trim());
        if (File.Exists(path))
        {
            // 不是内置登记的模型，固定走 ONNX Runtime（与脚本自定义模型相同）
            return new BgiOnnxModel("WorldVision", path);
        }

        Logger.LogWarning("[识别模型] {Path} 不存在，改用自带模型，这次看不到怪物和玩家", path);
        return null;
    }

    /// <summary>加载好的一份模型</summary>
    private sealed class LoadedModel : IDisposable
    {
        /// <summary>识别一次一张：DirectML 的会话不能同时跑两次</summary>
        private readonly object _gate = new();

        /// <summary>检测器</summary>
        private readonly BgiYoloPredictor _predictor;

        private LoadedModel(BgiYoloPredictor predictor, string path, bool isConfigured)
        {
            _predictor = predictor;
            Path = path;
            IsConfigured = isConfigured;
            // 自带模型可能走 ncnn，不为了读类别名多建一份 ONNX 会话；它固定没有这一类
            SeesBodies = isConfigured && predictor.Predictor.Metadata.Names.Any(n => n.Name == Enemy);
        }

        /// <summary>模型文件</summary>
        public string Path { get; }

        /// <summary>是配置的合并模型，不是自带模型</summary>
        public bool IsConfigured { get; }

        /// <summary>认不认怪物和玩家的身体</summary>
        public bool SeesBodies { get; }

        /// <summary>加载模型，再认一张空图把第一次识别的准备做完</summary>
        /// <param name="sessions">推理环境（显卡或 CPU）</param>
        /// <param name="model">模型</param>
        /// <param name="isConfigured">是不是配置的合并模型</param>
        public static LoadedModel Load(BgiOnnxSessionFactory sessions, BgiOnnxModel model, bool isConfigured)
        {
            var predictor = sessions.CreateYoloPredictor(model);
            try
            {
                var loaded = new LoadedModel(predictor, model.ModalPath, isConfigured);
                using var blank = new Image<Rgb24>(1920, 1080);
                loaded.Detect(blank);
                Logger.LogInformation("[识别模型] 已加载 {Path}{Bodies}", loaded.Path, loaded.SeesBodies ? "（认怪物和玩家）" : "");
                return loaded;
            }
            catch
            {
                predictor.Dispose();
                throw;
            }
        }

        /// <summary>认一张图，按类别各自的门槛筛过</summary>
        /// <param name="image">画面</param>
        public List<BgiYoloDetection> Detect(Image<Rgb24> image)
        {
            lock (_gate)
            {
                var found = IsConfigured ? _predictor.Predictor.Detect(image, DetectConfig) : _predictor.Detect(image);
                return found
                    .Select(b => new BgiYoloDetection(b.Name.Name, b.Confidence, new Rect(b.Bounds.X, b.Bounds.Y, b.Bounds.Width, b.Bounds.Height)))
                    .Where(IsConfident)
                    .ToList();
            }
        }

        /// <summary>释放检测器，等正在认的那一张认完</summary>
        public void Dispose()
        {
            lock (_gate)
            {
                _predictor.Dispose();
            }
        }
    }
}
