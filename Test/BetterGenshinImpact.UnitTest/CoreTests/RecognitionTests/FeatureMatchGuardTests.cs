using BetterGenshinImpact.Core.Recognition.OpenCv.FeatureMatch;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace BetterGenshinImpact.UnitTest.CoreTests.RecognitionTests;

/// <summary>
/// 普通特征匹配在点太少时应返回"没找到"，不能抛异常。
/// 2026-11-30 地脉花打开大地图时，Match 只剩 1～3 对点就去算单应矩阵，OpenCV 抛 "at least 4 corresponding point sets"，整个节点失败。
/// </summary>
public class FeatureMatchGuardTests
{
    /// <summary>训练图：固定种子的随机灰度噪声，特征点足够多</summary>
    private static (KeyPoint[] KeyPoints, Mat Descriptors, SIFT Sift) Train()
    {
        var sift = SIFT.Create();
        using var train = new Mat(400, 400, MatType.CV_8UC1);
        Cv2.SetTheRNG(20261130);
        Cv2.Randu(train, 0, 255);
        using var blurred = new Mat();
        Cv2.GaussianBlur(train, blurred, new Size(5, 5), 0);
        var descriptors = new Mat();
        sift.DetectAndCompute(blurred, null, out var keyPoints, descriptors);
        return (keyPoints, descriptors, sift);
    }

    [Fact]
    public void Match_BlankQuery_ReturnsEmpty()
    {
        var (keyPoints, descriptors, sift) = Train();
        using (sift)
        using (descriptors)
        using (var blank = new Mat(120, 120, MatType.CV_8UC1, Scalar.All(128)))
        {
            // 纯色画面（黑屏、淡入）没有特征点
            Assert.Equal(new Point2f(), sift.Match(keyPoints, descriptors, blank));
        }
    }

    [Fact]
    public void Match_SparseQuery_DoesNotThrow()
    {
        var (keyPoints, descriptors, sift) = Train();
        using (sift)
        using (descriptors)
        using (var sparse = new Mat(120, 120, MatType.CV_8UC1, Scalar.All(0)))
        {
            // 只有两个小亮点：特征点很少，筛完通常不足 4 对
            Cv2.Circle(sparse, new Point(40, 60), 4, Scalar.All(255), -1);
            Cv2.Circle(sparse, new Point(80, 50), 3, Scalar.All(200), -1);
            Assert.Null(Record.Exception(() => sift.Match(keyPoints, descriptors, sparse)));
        }
    }
}
