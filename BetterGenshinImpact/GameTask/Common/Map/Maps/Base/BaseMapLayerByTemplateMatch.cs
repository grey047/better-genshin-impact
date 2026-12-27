using System;
using System.Collections.Generic;
//using System.Diagnostics;
using System.IO;
//using System.Linq;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using OpenCvSharp;
using System.Text.Json.Serialization;
using BetterGenshinImpact.Core.Recognition.OpenCv.TemplateMatch;
using BetterGenshinImpact.GameTask.Common.BgiVision;

namespace BetterGenshinImpact.GameTask.Common.Map.Maps.Base;

using static MiniMapMatchConfig;
public class BaseMapLayerByTemplateMatch
{
    public string LayerGroupId { get; set; } = string.Empty;
    public string LayerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public float Scale { get; set; } = 1;
    public int Floor { get; set; } = 0;
    public float Top { get; set; } = 0;
    public float Left { get; set; } = 0;
    public bool IsOverSize  { get; set; } = false;
    [JsonIgnore]
    public required FastSqDiffMatcher CoarseColorMatcher; // 小尺寸彩图
    [JsonIgnore]
    public Mat FineGrayMap = new Mat(); // 大尺寸灰度图
    
    public void LoadLayer(string layerDir)
    {
        SpeedTimer speedTimer = new($"加载 {LayerId} 地图图片");
        var colorMapFileName = LayerId + "_color" + ".webp";
        var colorMapPath = Path.Combine(layerDir, colorMapFileName);
        var coarseColorMap = Bv.ImRead(colorMapPath)?? throw new Exception($"彩色分层地图 {LayerId} 读取失败");
        speedTimer.Record("精确匹配用彩图");
        CoarseColorMatcher = new FastSqDiffMatcher(coarseColorMap, new Size(52, 52));
        var grayMapFileName = LayerId + "_gray" + (IsOverSize ? ".png" : ".webp");
        var grayMapPath = Path.Combine(layerDir, grayMapFileName);
        FineGrayMap = Bv.ImRead(grayMapPath, ImreadModes.Grayscale)?? throw new Exception($"灰度分层地图 {LayerId} 读取失败");
        speedTimer.Record("粗匹配用灰度图");
        speedTimer.DebugPrint();
    }

    public static List<BaseMapLayerByTemplateMatch> LoadLayers(SceneBaseMapByTemplateMatch sceneBaseMap)
    {
        var layers = new List<BaseMapLayerByTemplateMatch>();
        var layerDir = Path.Combine(Global.Absolute(@"Assets\Map\"), sceneBaseMap.Type.ToString());
        if (!Directory.Exists(layerDir))
        {
            return layers;
        }
        // TemplateMatch 描述文件统一放在场景目录顶层；子目录可能包含 SIFT 等其他格式的 JSON 清单。
        var jsonFiles = Directory.GetFiles(layerDir, "*.json", SearchOption.TopDirectoryOnly);
        foreach (var jsonFile in jsonFiles)
        {
            var json = File.ReadAllText(jsonFile);
            var tempLayers = JsonSerializer.Deserialize<List<BaseMapLayerByTemplateMatch>>(json) ?? throw new Exception("Failed to deserialize JSON.");
            layers.AddRange(tempLayers);
        }
        foreach (var layer in layers)
        {
            layer.LoadLayer(layerDir);
        }
        return layers;
    }
    
    public (Point2f, double) RoughMatch(Mat[] maskedMiniMaps, Mat maskF)
    {
        var (pos, val) = CoarseColorMatcher.Match(maskedMiniMaps, maskF);
        return (MapToWorld(pos, RoughZoom, RoughSize), val);
    }

    public (Point2f, double) RoughMatch(Mat[] maskedMiniMaps, Mat maskF, Point2f preLoc, int[]? channels = null)
    {
        var roughPos = WorldToMap(preLoc, RoughZoom);
        var rect = GetRect(roughPos, (int)(RoughSearchRadius * Scale), RoughSize).Intersect(new Rect(0, 0, CoarseColorMatcher.Source[0].Width, CoarseColorMatcher.Source[0].Height));
        if (rect.Width < RoughSize || rect.Height < RoughSize)
        {
            return (default, -1);
        }
        var (pos, val) = CoarseColorMatcher.Match(maskedMiniMaps, maskF, rect, channels);
        return (MapToWorld(rect.TopLeft + pos, RoughZoom, RoughSize), val);
    }
    
    // 精确匹配直接返回世界坐标
    public (Point2f, double) ExactMatch(Mat miniMap, Mat mask, Point2f preLoc, TemplateMatchModes mode = TemplateMatchModes.SqDiff)
    {
        var exactPos = WorldToMap(preLoc, ExactZoom);
        var rect = GetRect(exactPos, ExactSearchRadius, ExactSize).Intersect(new Rect(0, 0, FineGrayMap.Width, FineGrayMap.Height));
        if (rect.Width < ExactSize || rect.Height < ExactSize)
        {
            return (default, -1);
        }
        var bigMap = FineGrayMap[rect];
        var (pos, val) = TemplateMatchHelper.MatchTemplateSubPix(bigMap, miniMap, mode, mask);
        return (MapToWorld( rect.TopLeft + pos, ExactZoom, ExactSize), val);
    }

    /// <summary>
    /// 只比形状（地形的边缘），不管颜色和明暗：小地图变色、缺一块、蒙着雾时用。只在 <paramref name="near"/> 旁边找
    /// </summary>
    /// <param name="miniMapEdges">小地图的边缘（<see cref="Edges"/>），精确匹配的尺寸</param>
    /// <param name="maskF">小地图上哪些地方可以比，0 到 1</param>
    /// <param name="near">在哪附近找（游戏坐标）</param>
    /// <param name="radius">最多离多远（米）</param>
    /// <returns>最像的位置（游戏坐标）和有多像（-1 到 1）；这一层没盖到那里时返回 -1</returns>
    public (Point2f, double) ShapeMatch(Mat miniMapEdges, Mat maskF, Point2f near, double radius)
    {
        var rect = GetRect(WorldToMap(near, ExactZoom), (int)(radius * Scale), ExactSize).Intersect(new Rect(0, 0, FineGrayMap.Width, FineGrayMap.Height));
        // 找最像的点还要看它周围一圈，所以每边至少多出 2 个像素
        if (rect.Width < ExactSize + 2 || rect.Height < ExactSize + 2)
        {
            return (default, -1);
        }

        using var area = FineGrayMap[rect];
        using var areaEdges = Edges(area);
        using var likeness = new Mat();
        Cv2.MatchTemplate(areaEdges, miniMapEdges, likeness, TemplateMatchModes.CCoeffNormed, maskF);

        // 自带地图上一片空白的地方没有边缘，算出来是除以 0，当成不像
        using var valid = new Mat();
        Cv2.InRange(likeness, new Scalar(-1.001), new Scalar(1.001), valid);
        using var invalid = new Mat();
        Cv2.BitwiseNot(valid, invalid);
        likeness.SetTo(-1, invalid);

        Cv2.MinMaxLoc(likeness, out _, out var value, out _, out var loc);
        return (MapToWorld(rect.TopLeft + SubPixMatch.Fit(likeness, loc), ExactZoom, ExactSize), value);
    }

    /// <summary>灰度图上每一点的边缘有多强；先抹掉细小的杂点</summary>
    /// <param name="gray">灰度图</param>
    public static Mat Edges(Mat gray)
    {
        using var smooth = new Mat();
        gray.ConvertTo(smooth, MatType.CV_32F);
        Cv2.GaussianBlur(smooth, smooth, new Size(), 1.2);
        using var dx = new Mat();
        using var dy = new Mat();
        Cv2.Sobel(smooth, dx, MatType.CV_32F, 1, 0);
        Cv2.Sobel(smooth, dy, MatType.CV_32F, 0, 1);
        var edges = new Mat();
        Cv2.Magnitude(dx, dy, edges);
        return edges;
    }

    private static Rect GetRect(Point loc, int halfSide, int miniMapSize)
    {
        return new Rect(loc.X - halfSide - miniMapSize / 2, loc.Y - halfSide - miniMapSize / 2, halfSide * 2 + miniMapSize, halfSide * 2 + miniMapSize);
    }

    private Point WorldToMap(Point2f pos, float zoom)
    {
        return new Point((int)Math.Round((Left - pos.X) * Scale / zoom), (int)Math.Round((Top - pos.Y) * Scale / zoom));
    }
    private Point2f MapToWorld(Point2f pos, float zoom, int miniMapSize)
    {
        return new Point2f(Left - (pos.X + miniMapSize / 2.0f) * zoom / Scale ,  Top - (pos.Y + miniMapSize / 2.0f ) * zoom / Scale);
    }
}
