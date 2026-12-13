using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.Core.Recognition.ONNX;
using OpenCvSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 掉落物光柱的"切块再看一遍"：整张画面缩到模型输入大小后，远处的光柱只剩几十像素高，模型看不见；
/// 切成小块按原尺寸或放大再识别就能看见。只配合自定义掉落物模型用（自带模型切块后假目标很多）。
/// 切法是离线比出来的（2026-12-12，纳塔、稻妻 112 张整图没目标的画面）：四块原尺寸加中间一块放大，
/// 找到光柱的画面 35 张，九块 960×540 是 34 张，而识别次数少将近一半。
/// </summary>
public static class PickupZoom
{
    /// <summary>1080p 下的切块：四块 1280×720 盖住整个画面，再加正中一块 960×540（远处的一堆掉落物多在这里）</summary>
    private static readonly Rect[] Tiles1080 =
    [
        new(0, 0, 1280, 720),
        new(640, 0, 1280, 720),
        new(0, 360, 1280, 720),
        new(640, 360, 1280, 720),
        new(480, 270, 960, 540),
    ];

    /// <summary>离切块内侧边缘这么多像素以内的框多半被切断了，不要：旁边那块会看到完整的</summary>
    private const int CutMargin = 3;

    /// <summary>重叠面积占较小框的比例超过这个数就当成同一根光柱（同一根在不同块里常常长短不一，不用普通交并比）</summary>
    private const double SameOverlap = 0.6;

    /// <summary>按画面大小换算的切块位置</summary>
    /// <param name="width">画面宽</param>
    /// <param name="height">画面高</param>
    public static IReadOnlyList<Rect> Tiles(int width, int height) => Tiles1080
        .Select(t => new Rect(t.X * width / 1920, t.Y * height / 1080, t.Width * width / 1920, t.Height * height / 1080))
        .ToList();

    /// <summary>逐块识别，框换回整张画面的坐标并去重</summary>
    /// <param name="predictor">掉落物模型</param>
    /// <param name="image">整张画面</param>
    public static List<BgiYoloDetection> Detect(BgiYoloPredictor predictor, Image<Rgb24> image)
    {
        var found = new List<BgiYoloDetection>();
        foreach (var tile in Tiles(image.Width, image.Height))
        {
            using var part = image.Clone(c => c.Crop(new Rectangle(tile.X, tile.Y, tile.Width, tile.Height)));
            var boxes = predictor.Detect(part)
                .Select(b => new BgiYoloDetection(b.Name.Name, b.Confidence, new Rect(b.Bounds.X, b.Bounds.Y, b.Bounds.Width, b.Bounds.Height)));
            found.AddRange(ToFullImage(boxes, tile, image.Width, image.Height));
        }

        return Merge(found);
    }

    /// <summary>把一块里的框换回整张画面的坐标，贴着内侧边缘、被切断的不要</summary>
    /// <param name="boxes">这一块里的框（块内坐标）</param>
    /// <param name="tile">这一块在画面里的位置</param>
    /// <param name="width">画面宽</param>
    /// <param name="height">画面高</param>
    public static IEnumerable<BgiYoloDetection> ToFullImage(IEnumerable<BgiYoloDetection> boxes, Rect tile, int width, int height) =>
        boxes.Where(b => !((b.Rect.Left < CutMargin && tile.Left > 0)
                           || (b.Rect.Top < CutMargin && tile.Top > 0)
                           || (b.Rect.Right > tile.Width - CutMargin && tile.Right < width)
                           || (b.Rect.Bottom > tile.Height - CutMargin && tile.Bottom < height)))
            .Select(b => b with { Rect = new Rect(b.Rect.X + tile.X, b.Rect.Y + tile.Y, b.Rect.Width, b.Rect.Height) });

    /// <summary>去重：同类、重叠超过六成的只留把握最大的一个</summary>
    /// <param name="boxes">各块的框（整张画面的坐标）</param>
    public static List<BgiYoloDetection> Merge(IEnumerable<BgiYoloDetection> boxes)
    {
        var kept = new List<BgiYoloDetection>();
        foreach (var box in boxes.OrderByDescending(b => b.Confidence))
        {
            if (!kept.Any(k => k.Name == box.Name && Overlap(k.Rect, box.Rect) > SameOverlap))
            {
                kept.Add(box);
            }
        }

        return kept;
    }

    /// <summary>重叠面积占较小框的比例</summary>
    private static double Overlap(Rect a, Rect b)
    {
        var common = a.Intersect(b);
        var smaller = Math.Min(a.Width * a.Height, b.Width * b.Height);
        return smaller <= 0 ? 0 : (double)(common.Width * common.Height) / smaller;
    }
}
