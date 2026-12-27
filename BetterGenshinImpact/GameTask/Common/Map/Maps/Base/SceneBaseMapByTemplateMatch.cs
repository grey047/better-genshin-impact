using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BetterGenshinImpact.Core.Recognition.OpenCv.TemplateMatch;
using OpenCvSharp;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.Helpers;
using Microsoft.Extensions.Logging;
using Application = System.Windows.Application;

namespace BetterGenshinImpact.GameTask.Common.Map.Maps.Base;

using static MiniMapMatchConfig;

public abstract class SceneBaseMapByTemplateMatch : SceneBaseMap
{
    private readonly MiniMapPreprocessor _miniMapPreprocessor = new();
    
    private List<BaseMapLayerByTemplateMatch> _layers = [];
    private readonly object _layersLock = new();
    public new List<BaseMapLayerByTemplateMatch> Layers
    {
        get
        {
            if (_layers.Count == 0)
            {
                lock (_layersLock)
                {
                    if (_layers.Count == 0)
                    {
                        // 纯图像匹配可以脱离 WPF 运行，加载素材时不要为日志启动应用宿主。
                        // 只有提瓦特主世界加载耗时明显，其他地图不输出加载提示。
                        var logger = Type == MapTypes.Teyvat && Application.Current is App ? TaskControl.Logger : null;
                        logger?.LogInformation("[TemplateMatch]提瓦特大陆地图模板加载中，可能耗时较久，请耐心等待...");
                        Layers = BaseMapLayerByTemplateMatch.LoadLayers(this);
                        logger?.LogInformation("地图特征点加载完成！");
                    }
                }
            }
            return _layers;
        }
        set => _layers = value ?? [];
    }
    
    public MatchResult PrevSuccessResult;
    
    public struct MatchResult
    {
        public BaseMapLayerByTemplateMatch? Layer = null; // 地图信息
        public Point2f MapPos = new Point2f(0, 0);        // 匹配位置
        public double Confidence = 0;

        /// <summary>颜色对不上，是靠形状在上一次位置旁边认出来的（<see cref="ShapeMatchNearby"/>）；形状过线就算数，不再看颜色的把握</summary>
        public bool ByShape = false;

        public readonly bool IsSuccess(int rank)
        {
            if (ByShape)
            {
                return true;
            }

            var index = Math.Clamp(rank, 0, ConfidenceThresholds.Length - 1);
            return Confidence <= 1 && Confidence >= ConfidenceThresholds[index];
        }
        public MatchResult() {}
    }
    
    protected SceneBaseMapByTemplateMatch(
        MapTypes type, 
        Size mapSize, 
        Point2f mapOriginInImageCoordinate, 
        int mapImageBlockWidth, 
        int splitRow, 
        int splitCol)
        : base(type, mapSize, mapOriginInImageCoordinate, mapImageBlockWidth, splitRow, splitCol)
    {
    }
    
    public override void WarmUp()
    {
        Console.WriteLine("提前加载地图，层数：" + Layers.Count);
    }
    
    public override Point2f GetMiniMapPosition(Mat colorMiniMapMat)
    {
        return GetMiniMapPosition(colorMiniMapMat, out _);
    }

    /// <summary>全图匹配，同时返回命中的层。</summary>
    private Point2f GetMiniMapPosition(Mat colorMiniMapMat, out BaseMapLayerByTemplateMatch? layer)
    {
        var result = new MatchResult();
        var (miniMap, mask) = _miniMapPreprocessor.GetMiniMapAndMask(colorMiniMapMat);
        using (miniMap)
        using (mask)
        {
            GlobalMatch(miniMap, mask, ref result);
            return UpdateResult(result, 2, out layer);
        }
    }

    /// <summary>
    /// 小地图局部匹配，失败不进行全局匹配，若需要全局请用全局匹配
    /// </summary>
    /// <param name="colorMiniMapMat"></param>
    /// <param name="prevX"></param>
    /// <param name="prevY"></param>
    /// <returns></returns>
    public override Point2f GetMiniMapPosition(Mat colorMiniMapMat, float prevX, float prevY)
    {
        return GetMiniMapPosition(colorMiniMapMat, prevX, prevY, 2);
    }

    public Point2f GetMiniMapPosition(Mat colorMiniMapMat, float prevX, float prevY, int rank)
    {
        return GetMiniMapPosition(colorMiniMapMat, prevX, prevY, rank, out _);
    }

    /// <summary>返回同一次小地图匹配的坐标和命中的层，失败时层为 null。</summary>
    internal Point2f GetMiniMapPosition(Mat colorMiniMapMat, float prevX, float prevY, int rank, out BaseMapLayerByTemplateMatch? layer)
    {
        if (prevX <= 0 || prevY <= 0)
        {
            return GetMiniMapPosition(colorMiniMapMat, out layer);
        }
        var curResult = new MatchResult();
        var (miniMap, mask) = _miniMapPreprocessor.GetMiniMapAndMask(colorMiniMapMat);
        using (miniMap)
        using (mask)
        {
            LocalMatch(miniMap, mask, ConvertImageCoordinatesToGenshinMapCoordinates(new Point2f(prevX, prevY))!.Value, ref curResult);
            return UpdateResult(curResult, rank, out layer);
        }
    }
    
    private Point2f UpdateResult(in MatchResult result, int rank, out BaseMapLayerByTemplateMatch? layer)
    {
        if (!result.IsSuccess(rank))
        {
            layer = null;
            return default;
        }

        // 坐标和层都取自本次匹配，避免回读可变的上一次成功状态。
        PrevSuccessResult = result;
        layer = result.Layer;
        return ConvertGenshinMapCoordinatesToImageCoordinates(result.MapPos);
    }
    
    [Conditional("DEBUG")]
    private static void LogMatchResult(string stage, in MatchResult result)
    {
        Debug.WriteLine($"{stage}: 坐标 ({result.MapPos.X:F4}, {result.MapPos.Y:F4}), 置信度 {result.Confidence:F4}");
    }

    #region 模板匹配
    
    public void GlobalMatch(Mat miniMap, Mat mask, ref MatchResult result)
    {
        SpeedTimer speedTimer = new SpeedTimer("全局匹配");
        using var context = new MatchContext(miniMap, mask);
        RoughMatchGlobal(context, ref result);
        speedTimer.Record("全局粗匹配"); 
        ExactMatch(context, ref result);
        speedTimer.Record("精确匹配");
        speedTimer.DebugPrint();
    }

    /// <summary>离上一次位置这么近（米）算「就在旁边」：两次认位置之间，走、掉、滑翔都到不了更远</summary>
    private const double NearPreviousDistance = 30;

    /// <summary>就在旁边时，粗匹配至少要这么像，才值得再精确匹配一次</summary>
    private const double NearPreviousRoughConfidence = 0.93;

    /// <summary>
    /// 形状至少要这么像才算认出来。2026-12-23 的录像：真位置 0.53 以上（小地图缺一大块时最低），
    /// 拿不相干的地方去比，1273 次里最高 0.29
    /// </summary>
    private const double ShapeConfidence = 0.45;

    /// <summary>
    /// 小地图上至少要有这么多地方能比，才比形状。放大招的特写里没有小地图，能比的不到 1%，碰巧就很像；真的小地图最少有 40%
    /// </summary>
    private const double ShapeMinCoverage = 0.25;

    // 局部匹配：在上一次匹配位置附近进行搜索
    public void LocalMatch(Mat miniMap, Mat mask, Point2f pos, ref MatchResult result)
    {
        SpeedTimer speedTimer = new SpeedTimer("局部匹配");
        using var context = new MatchContext(miniMap, mask);
        RoughMatchLocal(context, pos, ref result);
        speedTimer.Record("局部粗匹配");
        // 有的地方游戏里的小地图和自带地图画得不一样（层岩巨渊的矿坑一半是蓝的），粗匹配总差一点不过线。
        // 这时最像的地方如果就在上一次位置旁边，交给精确匹配定；离得远的还按原来的线，免得认到别处去。
        var nearPrevious = result.Confidence >= NearPreviousRoughConfidence && result.MapPos.DistanceTo(pos) <= NearPreviousDistance;
        ExactMatch(context, ref result, nearPrevious);
        speedTimer.Record("精确匹配");
        // 颜色差得更多的地方：整张发红，空着一块，或者蒙着雾。按颜色比不是认不出来，就是认到远处去，
        // 所以这两种情况再到上一次位置旁边比形状，形状对得上就用。
        if (!result.IsSuccess(2) || result.MapPos.DistanceTo(pos) > NearPreviousDistance)
        {
            ShapeMatchNearby(context, pos, ref result);
            speedTimer.Record("旁边认形状");
        }
        speedTimer.DebugPrint();
    }
    
    public void RoughMatchGlobal(MatchContext context, ref MatchResult result)
    {
        foreach (var layer in Layers)
        {
            var (tempPos, tempVal) = layer.RoughMatch(context.MaskedMiniMapRoughs, context.MaskRoughF);
            if (!context.NormalizerRough.Update(tempVal + context.TplSumSq)) continue;
            result.Layer = layer;
            result.MapPos = tempPos;
        }
        result.Confidence = context.NormalizerRough.Confidence();
        LogMatchResult("全局粗匹配", result);
    }
    
    public void RoughMatchLocal(MatchContext context, Point2f pos, ref MatchResult result)
    {
        result.MapPos = pos;
        if (PrevSuccessResult.MapPos.Equals(pos))
        {
            result.Layer = PrevSuccessResult.Layer;
        }
        if (result.Layer != null)
        {
            var (tempPos, tempVal) = result.Layer.RoughMatch(context.MaskedMiniMapRoughs, context.MaskRoughF, pos);
            if (tempPos != default && context.NormalizerRough.Update(tempVal + context.TplSumSq))
            {
                result.MapPos = tempPos;
                result.Confidence = context.NormalizerRough.Confidence();
            }
        }

        if (result.IsSuccess(0))
        {
            LogMatchResult("局部粗匹配", result);
            return;
        }
        
        var flag = false;
        foreach (var layer in (result.Layer == null)? Layers : Layers.Where(layer => layer != PrevSuccessResult.Layer))
        {
            var (tempPos, tempVal) = layer.RoughMatch(context.MaskedMiniMapRoughs, context.MaskRoughF, pos);
            if (tempPos == default || !context.NormalizerRough.Update(tempVal + context.TplSumSq)) continue;
            result.Layer = layer;
            result.MapPos = tempPos;
            flag = true;
        }
        if (flag) result.Confidence = context.NormalizerRough.Confidence();
        LogMatchResult("局部粗匹配", result);
        //if (CurResult.IsSuccess) return;
        //RoughMatchLocalChan(context, pos);
        //if (CurResult.IsSuccess) return;
        //RoughMatchGlobal(context);
    }

    /// <summary>
    /// 指定通道匹配，用于边缘位置匹配，暂时不用，等后续优化
    /// </summary>
    /// <param name="context"></param>
    /// <param name="pos"></param>
    /// <param name="result"></param>
    public void RoughMatchLocalChan(MatchContext context, Point2f pos, ref MatchResult result)
    {
        result = default;
        var flag = false;
        foreach (var layer in Layers)
        {
            var (tempPos, tempVal) = layer.RoughMatch(context.MaskedMiniMapRoughs, context.MaskRoughF, pos, context.Channels);
            if (!context.NormalizerRoughChan.Update(tempVal + context.TplSumSqChan)) continue;
            result.Layer = layer;
            result.MapPos = tempPos;
            flag = true;
        }
        if (flag) result.Confidence = context.NormalizerRough.Confidence();
    }
    
    /// <summary>只比形状，在上一次位置旁边找；形状过线才改 <paramref name="result"/>，不过线原样不动</summary>
    /// <param name="context">要匹配的小地图</param>
    /// <param name="pos">上一次的位置（游戏坐标）</param>
    /// <param name="result">按颜色匹配的结果</param>
    private void ShapeMatchNearby(MatchContext context, Point2f pos, ref MatchResult result)
    {
        if (Cv2.CountNonZero(context.MaskExact) < ShapeMinCoverage * context.MaskExact.Total())
        {
            return;
        }

        using var edges = BaseMapLayerByTemplateMatch.Edges(context.MiniMapExact);
        using var mask = new Mat();
        context.MaskExact.ConvertTo(mask, MatType.CV_32F, 1 / 255.0);
        var best = ShapeConfidence;
        foreach (var layer in Layers)
        {
            var (tempPos, tempVal) = layer.ShapeMatch(edges, mask, pos, NearPreviousDistance);
            if (tempVal < best) continue;
            best = tempVal;
            result = new MatchResult { Layer = layer, MapPos = tempPos, Confidence = tempVal, ByShape = true };
        }
        LogMatchResult("旁边认形状", result);
    }

    /// <summary>在粗匹配找到的地方附近精确匹配，结果和把握写回 <paramref name="result"/></summary>
    /// <param name="context">要匹配的小地图</param>
    /// <param name="result">粗匹配的结果</param>
    /// <param name="skipRoughThreshold">粗匹配没过线也接着做，只看精确匹配的把握</param>
    public void ExactMatch(MatchContext context, ref MatchResult result, bool skipRoughThreshold = false)
    {
        if (result.Layer == null || (!skipRoughThreshold && !result.IsSuccess(2))) return;
        var (tempPos, tempVal) = result.Layer.ExactMatch(context.MiniMapExact, context.MaskExact, result.MapPos);
        if (tempPos != default && context.NormalizerExact.Update(tempVal))
        {
            result.MapPos = tempPos;
            result.Confidence = context.NormalizerExact.Confidence();
        }
        else
        {
            result.Confidence = 0;
        }
        LogMatchResult("精确匹配", result);
    }
    #endregion
    
}
