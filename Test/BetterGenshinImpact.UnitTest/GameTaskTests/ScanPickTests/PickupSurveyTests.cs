using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;
using System.Diagnostics;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ScanPickTests;

/// <summary>
/// 站定看一圈的朝向分配和画面停稳判断，以及走路途中看路边掉落物的触发条件
/// </summary>
public class PickupSurveyTests
{
    private static ScanPickObservation Obs(MapPoint position, double yaw, params BgiYoloDetection[] boxes) =>
        new(new ScanPickTargetFilter(includeOre: false).Update(boxes, 1920, 1080), 1920, 1080, false, yaw, 0, position);

    /// <summary>画面正中偏 <paramref name="dx"/> 像素的一根光柱</summary>
    private static BgiYoloDetection Pillar(int dx, int height, float confidence = 0.8f) => new("drops", confidence, new Rect(960 + dx - height / 10, 500 - height, height / 5, height));

    [Fact]
    public void Arrange_SpreadsTheActualTurnEvenlyOverTheViews()
    {
        // 五次各 60° 的鼠标量，实际一共转了 290°：每一眼差 58°
        var here = new MapPoint(1, 2);
        var views = PickupSurvey.Arrange(Enumerable.Range(0, 6).Select(_ => Obs(default, 0)).ToList(), 350, 290, here);
        Assert.Equal([350, 48, 106, 164, 222, 280], views.Select(v => Math.Round(v.CameraDeg!.Value)));
        Assert.All(views, v => Assert.Equal(here, v.Position));
    }

    /// <summary>
    /// 假镜头：一圈风景拼成一条长图，转动后画面约 150 毫秒转到位，小地图朝向慢半拍（约 400 毫秒）；可以让某一次转动不生效
    /// </summary>
    private sealed class FakeCamera : IDisposable
    {
        private const double PixelsPerDegree = 1 / ScanPickTracker.DegreesPerPixel1080;
        private readonly Mat _panorama = new((int)(1080 * 0.5), (int)(360 * PixelsPerDegree), MatType.CV_8UC3);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<(double At, double From, double To)> _turns = [(-9999, 100, 100)];
        private readonly int _swallow;
        private int _moves;

        /// <param name="swallow">第几次转动不生效（从 1 数），0 表示都生效</param>
        public FakeCamera(int swallow = 0)
        {
            _swallow = swallow;
            Cv2.Randu(_panorama, Scalar.All(0), Scalar.All(255));
            Cv2.GaussianBlur(_panorama, _panorama, new Size(61, 61), 0);
            Cv2.Normalize(_panorama, _panorama, 0, 255, NormTypes.MinMax);
        }

        /// <summary>发了几次转动</summary>
        public int Moves => _moves;

        /// <summary>现在真正的朝向；<paramref name="slow"/> 为 true 时按小地图的快慢</summary>
        private double Yaw(bool slow = false)
        {
            var (at, from, to) = _turns[^1];
            var t = _clock.Elapsed.TotalMilliseconds - at - 40;
            return from + (to - from) * Math.Clamp(t / (slow ? 400 : 110), 0, 1);
        }

        public PickupSurveyCamera Camera => new(Capture, () => (Yaw(slow: true) % 360 + 360) % 360, Move, Task.Delay);

        /// <summary>每一眼拍的时候真正朝着哪（度）</summary>
        public List<double> Shots { get; } = [];

        private ImageRegion Capture()
        {
            var yaw = Yaw();
            var x = (int)((yaw % 360 + 360) % 360 * PixelsPerDegree);
            var full = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
            var first = Math.Min(1920, _panorama.Width - x);
            _panorama[new Rect(x, 0, first, _panorama.Height)].CopyTo(full[new Rect(0, 0, first, _panorama.Height)]);
            if (first < 1920)
            {
                _panorama[new Rect(0, 0, 1920 - first, _panorama.Height)].CopyTo(full[new Rect(first, 0, 1920 - first, _panorama.Height)]);
            }

            // 画面每帧总有一点变化；左上角记下真正的朝向，给假识别用
            full.Set(1079, (int)(_clock.ElapsedTicks % 1920), new Vec3b(9, 9, 9));
            Cv2.Randu(full[new Rect(400, 100, 8, 8)], Scalar.All(0), Scalar.All(255));
            full.Set(0, 0, (int)Math.Round((yaw % 360 + 360) % 360 * 100));
            return new ImageRegion(full, 0, 0);
        }

        private void Move(int units)
        {
            if (++_moves != _swallow)
            {
                var now = Yaw();
                _turns.Add((_clock.Elapsed.TotalMilliseconds, now, _turns[^1].To + units / CameraTurn.UnitsPerDegree));
            }
        }

        public ScanPickObservation Detect(ImageRegion view)
        {
            lock (Shots)
            {
                Shots.Add(view.SrcMat.At<int>(0, 0) / 100.0);
            }

            return Obs(default, 0);
        }

        public void Dispose() => _panorama.Dispose();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Survey_SeesTheWholeCircle_EvenWhenOneTurnIsSwallowed(int swallow)
    {
        using var fake = new FakeCamera(swallow);
        var here = new MapPoint(3, 4);
        var result = await new PickupSurvey(fake.Camera, fake.Detect, _ => here, null).RunAsync(CancellationToken.None);

        Assert.True(result.Ok);
        Assert.True(result.Reliable);
        Assert.Equal(6, result.Views.Count);
        Assert.Equal(swallow == 0 ? 5 : 6, fake.Moves);
        Assert.InRange(result.Turned!.Value, 295, 305);

        // 记下的朝向和拍的时候真正的朝向对得上：每一眼都等画面停了才拍
        for (var i = 0; i < 6; i++)
        {
            Assert.True(Math.Abs(CameraTurn.Wrap180(result.Views[i].CameraDeg!.Value - fake.Shots[i])) < 3,
                $"第 {i} 眼记成 {result.Views[i].CameraDeg:F1}°，实际 {fake.Shots[i]:F1}°（每次等了 {string.Join("、", result.SettleMs)} 毫秒）");
        }

        Assert.True(result.TotalMs < (swallow == 0 ? 2200 : 2800), $"用了 {result.TotalMs} 毫秒");
    }

    [Fact]
    public async Task Survey_StopsWhenTheCallerSaysSo()
    {
        using var fake = new FakeCamera();
        var looks = 0;
        var result = await new PickupSurvey(fake.Camera, fake.Detect, _ => new MapPoint(0, 0), _ => ++looks >= 3 ? "又看到敌人" : null)
            .RunAsync(CancellationToken.None);
        Assert.Equal("又看到敌人", result.Stop);
        Assert.False(result.Ok);
        Assert.True(fake.Moves < 5);
    }

    [Fact]
    public void PictureMotion_TellsStillFromTurning()
    {
        // 一张随机纹理当作风景，左移 24 像素（约 1°）、200 像素（约 8°）
        using var scene = new Mat(1080, 2400, MatType.CV_8UC3);
        Cv2.Randu(scene, Scalar.All(0), Scalar.All(255));
        Cv2.GaussianBlur(scene, scene, new Size(31, 31), 0);
        Cv2.Normalize(scene, scene, 0, 255, NormTypes.MinMax);
        using var a = PictureMotion.Strip(scene[new Rect(0, 0, 1920, 1080)]);
        using var small = PictureMotion.Strip(scene[new Rect(12, 0, 1920, 1080)]);
        using var big = PictureMotion.Strip(scene[new Rect(200, 0, 1920, 1080)]);
        using var motion = new PictureMotion();

        // 一模一样的两帧：截图来源还没更新，不能当作停了
        Assert.False(motion.Compare(a, a).Still);
        Assert.True(motion.Compare(a, small).Still);
        var turned = motion.Compare(a, big);
        Assert.False(turned.Still);
        Assert.Equal(200 * ScanPickTracker.DegreesPerPixel1080, turned.Degrees, 0);
    }

    [Fact]
    public void Roadside_NeedsTwoLooksInARow_AndANearDrop()
    {
        var watch = new RoadsideDropWatch();
        var map = new DropMap();
        var here = new MapPoint(0, 0);

        // 高 160 像素约 5 米：第一眼只记下，接着又看到才去
        Assert.Null(watch.Judge(map, Obs(here, 0, Pillar(150, 160)), 0));
        var spot = watch.Judge(map, Obs(here, 0, Pillar(155, 162)), 0.35);
        Assert.NotNull(spot);

        // 去过没捡到：再看到也不去
        spot.State = DropSpotState.Abandoned;
        Assert.Null(watch.Judge(map, Obs(here, 0, Pillar(155, 162)), 0.7));

        // 远处的（高 60 像素约 20 米）不去；隔太久才又看到的不算连着
        var far = new RoadsideDropWatch();
        Assert.Null(far.Judge(new DropMap(), Obs(here, 0, Pillar(0, 60)), 0));
        Assert.Null(far.Judge(new DropMap(), Obs(here, 0, Pillar(0, 60)), 0.35));
        var slow = new RoadsideDropWatch();
        var slowMap = new DropMap();
        Assert.Null(slow.Judge(slowMap, Obs(here, 0, Pillar(0, 160)), 0));
        Assert.Null(slow.Judge(slowMap, Obs(here, 0, Pillar(0, 160)), 3));

        // 分数不够高的（野花的小星星）不停，也不记进地图
        var flower = new RoadsideDropWatch();
        var flowerMap = new DropMap();
        Assert.Null(flower.Judge(flowerMap, Obs(here, 0, Pillar(150, 160, 0.4f)), 0));
        Assert.Null(flower.Judge(flowerMap, Obs(here, 0, Pillar(150, 160, 0.4f)), 0.35));
        Assert.Empty(flowerMap.Spots);
    }

    [Fact]
    public void Roadside_DoesNotStopWhileEnemiesAreInView()
    {
        var watch = new RoadsideDropWatch();
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var bar = new BgiYoloDetection("health bar", 0.9f, new Rect(900, 400, 100, 10));
        Assert.Null(watch.Judge(map, Obs(here, 0, Pillar(150, 160), bar), 0));
        Assert.Null(watch.Judge(map, Obs(here, 0, Pillar(150, 160), bar), 0.35));
        Assert.NotNull(watch.Judge(map, Obs(here, 0, Pillar(150, 160)), 0.7));
    }

    [Fact]
    public void DistanceToSegment_MeasuresHowFarOffTheRouteWeEndedUp()
    {
        var a = new Point2f(0, 0);
        var b = new Point2f(10, 0);
        Assert.Equal(3, PathExecutor.DistanceToSegment(new Point2f(4, 3), a, b), 3);
        Assert.Equal(5, PathExecutor.DistanceToSegment(new Point2f(-3, 4), a, b), 3);
        Assert.Equal(2, PathExecutor.DistanceToSegment(new Point2f(0, 2), a, a), 3);
    }
}
