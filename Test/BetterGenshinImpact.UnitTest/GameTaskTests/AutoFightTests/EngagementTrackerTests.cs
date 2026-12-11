using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 接敌判断（EngagementTracker）、颜色识别纯函数和伤害数字复核的规则测试。
/// 坐标和阈值来自 2026-11-27 人工录制，见 Docs/design/auto-fight-engagement.md 第 4、5 节。
/// </summary>
public class EngagementTrackerTests
{
    /// <summary>椭圆环上某个方位角处的指示标框（约 34×28，和录像里一致）</summary>
    private static EngagementBox Indicator(double bearing, float confidence = 0.9f)
    {
        var o = new EngagementTrackerOptions();
        var rad = bearing * Math.PI / 180;
        var cx = o.RingCenterX + o.RingRadiusX * Math.Sin(rad);
        var cy = o.RingCenterY - o.RingRadiusY * Math.Cos(rad);
        return new EngagementBox(new Rect((int)(cx - 17), (int)(cy - 14), 34, 28), confidence);
    }

    /// <summary>普通血条框</summary>
    private static EngagementBox Bar(int cx, int cy, float confidence = 0.9f) => new(new Rect(cx - 50, cy - 4, 100, 8), confidence);

    /// <summary>构造一帧观测</summary>
    private static EngagementObservation Frame(double t, double? yaw = null, EngagementBox[]? bars = null,
        EngagementBox[]? indicators = null, int? boss = null, Rect[]? damage = null,
        EngagementBox[]? enemies = null, EngagementBox[]? players = null)
        => new(t, yaw, bars ?? [], indicators ?? [], boss, damage ?? [], enemies, players);

    /// <summary>怪物模型的身体框（中心在 cx, cy）</summary>
    private static EngagementBox Body(int cx, int cy, int width = 200, int height = 300, float confidence = 0.8f)
        => new(new Rect(cx - width / 2, cy - height / 2, width, height), confidence);

    [Fact]
    public void EnemyBody_TurnsTowardTheModelOnlyWhenNothingElseIsVisible()
    {
        // 精英怪靠近时血条在画面顶部（中心 Y < 120）被当作首领血条区滤掉，也没有箭头，只有模型看到怪：按模型的框转向
        var tracker = new EngagementTracker();
        var state = tracker.Update(Frame(0, yaw: 100, bars: [Bar(1300, 100)], enemies: [Body(1300, 400)]));
        Assert.Equal(EngagementDirectionSource.EnemyBody, state.Source);
        Assert.True(state.Bearing > 15);
        Assert.Equal(EngagementTracker.Wrap360(100 + state.Bearing!.Value), state.WorldBearing!.Value, 3);

        // 模型框分不出远近：不算敌人迹象（不影响安静时长和结束判断），也不当冲刺目标
        Assert.False(state.EnemySignal);
        Assert.Null(state.QuietSeconds);
        Assert.Null(state.Target);

        // 有可用血条时用血条，有箭头时用箭头（顶部的箭头照旧算怪在高处）
        Assert.Equal(EngagementDirectionSource.HealthBar, tracker.Update(Frame(0.25, bars: [Bar(700, 300)], enemies: [Body(1300, 400)])).Source);
        var arrow = tracker.Update(Frame(0.5, indicators: [Indicator(0)], enemies: [Body(1300, 400)]));
        Assert.Equal(EngagementDirectionSource.Indicator, arrow.Source);
        Assert.True(arrow.Elevated);

        // 没开模型（Enemies 为 null）时什么都没有
        Assert.Equal(EngagementDirectionSource.None, tracker.Update(Frame(0.75)).Source);
    }

    [Fact]
    public void EnemyBody_IgnoresLowConfidenceAndBoxesOnThePlayer()
    {
        var tracker = new EngagementTracker();

        // 置信度不够
        Assert.Equal(EngagementDirectionSource.None, tracker.Update(Frame(0, enemies: [Body(1300, 400, confidence: 0.4f)])).Source);

        // 压在角色身上的怪物框（v7 会把怪血条下面的角色也框成怪）不算
        Assert.Equal(EngagementDirectionSource.None,
            tracker.Update(Frame(0.25, enemies: [Body(960, 620)], players: [Body(965, 625)])).Source);

        // 置信度低的玩家框不用来去掉怪物框
        Assert.Equal(EngagementDirectionSource.EnemyBody,
            tracker.Update(Frame(0.5, enemies: [Body(960, 620)], players: [Body(965, 625, confidence: 0.3f)])).Source);
    }

    [Fact]
    public void Indicator_BearingFollowsRingPositionAndOffRingIsIgnored()
    {
        var tracker = new EngagementTracker();
        Assert.Equal(90, tracker.Update(Frame(0, indicators: [Indicator(90)])).Bearing!.Value, 1);
        Assert.Equal(180, Math.Abs(tracker.Update(Frame(0.25, indicators: [Indicator(180)])).Bearing!.Value), 1);
        Assert.Equal(-90, tracker.Update(Frame(0.5, indicators: [Indicator(-90)])).Bearing!.Value, 1);

        // 环外的框（例如画面中央的红色特效）不算指示标
        var offRing = new EngagementBox(new Rect(950, 500, 30, 30), 0.95f);
        var state = tracker.Update(Frame(0.75, indicators: [offRing]));
        Assert.Equal(EngagementDirectionSource.None, state.Source);
        Assert.False(state.EnemySignal);

        // 多个指示标时选转得最少的
        Assert.Equal(-60, tracker.Update(Frame(1, indicators: [Indicator(150), Indicator(-60)])).Bearing!.Value, 1);
    }

    [Fact]
    public void HealthBar_TakesPriorityAndBehindLineFlipsBearing()
    {
        var tracker = new EngagementTracker();

        // 有普通血条时优先用血条，忽略指示标
        var front = tracker.Update(Frame(0, yaw: 100, bars: [Bar(1200, 300)], indicators: [Indicator(170)]));
        Assert.Equal(EngagementDirectionSource.HealthBar, front.Source);
        Assert.True(front.Bearing > 0);
        Assert.Equal(EngagementTracker.Wrap360(100 + front.Bearing!.Value), front.WorldBearing!.Value, 3);

        // 画面中下方、靠近中间的血条：怪在镜头和角色之间，方位翻到身后
        var behind = tracker.Update(Frame(0.25, bars: [Bar(1000, 700)]));
        Assert.Equal(EngagementDirectionSource.HealthBarBehind, behind.Source);
        Assert.True(Math.Abs(behind.Bearing!.Value) > 160);

        // 顶部首领血条和低置信度的框不算普通血条
        var ignored = tracker.Update(Frame(0.5, bars: [Bar(960, 87), Bar(900, 300, 0.3f)]));
        Assert.Equal(EngagementDirectionSource.None, ignored.Source);
    }

    [Fact]
    public void Progress_CountsFromLastHitOrFromFirstSighting()
    {
        var tracker = new EngagementTracker();
        Assert.Null(tracker.Update(Frame(0)).SecondsWithoutProgress);

        // 看到敌人但还没打中：从首次看到算起（开场接近）
        tracker.Update(Frame(1, bars: [Bar(960, 300)]));
        var opening = tracker.Update(Frame(4, bars: [Bar(960, 300)]));
        Assert.False(opening.HasHit);
        Assert.Equal(3, opening.SecondsWithoutProgress!.Value, 3);

        // 有伤害数字以后从最后一次命中算起
        tracker.Update(Frame(5, bars: [Bar(960, 300)], damage: [new Rect(900, 300, 80, 40)]));
        var later = tracker.Update(Frame(11, bars: [Bar(960, 300)]));
        Assert.True(later.HasHit);
        Assert.Equal(6, later.SecondsWithoutProgress!.Value, 3);
    }

    [Fact]
    public void Boss_MedianTrendIgnoresNoiseAndDetectsStall()
    {
        var tracker = new EngagementTracker();
        EngagementState state = null!;

        // 0~8 秒稳定掉血，中间夹着被特效拉低的离群值（第 2 秒那帧）
        for (var k = 0; k <= 32; k++)
        {
            var t = k * 0.25;
            var width = 476 - (int)(t * 5);
            if (k == 8) width = 300;
            state = tracker.Update(Frame(t, boss: width, damage: [new Rect(900, 300, 80, 40)]));
        }

        Assert.True(state.BossFight);
        Assert.True(state.SecondsWithoutProgress < 1);

        // 8~16 秒血条不动，但伤害数字照常出现（打在小怪身上）：首领战只看首领血条，应判为停滞
        for (var k = 33; k <= 64; k++)
        {
            state = tracker.Update(Frame(k * 0.25, boss: 436, damage: [new Rect(900, 300, 80, 40)]));
        }

        Assert.True(state.SecondsWithoutProgress >= 6);
    }

    [Fact]
    public void Boss_BarIsFoundByLeftAnchorEvenWhenShort()
    {
        var tracker = new EngagementTracker();
        Assert.Equal(80, tracker.FindBossBarWidth([new Rect(722, 83, 80, 8), new Rect(500, 400, 100, 6)]));
        Assert.Null(tracker.FindBossBarWidth([new Rect(793, 83, 60, 8)]));
    }

    [Fact]
    public void Elevated_TopIndicatorMeansAbove()
    {
        // 环顶部表示上方（怪在高处），不是正前方（2026-11-29 用户纠正）；不再要求镜头转过一定角度后仍在顶部
        var tracker = new EngagementTracker();
        Assert.True(tracker.Update(Frame(0, yaw: 100, indicators: [Indicator(0)])).Elevated);
        Assert.True(tracker.Update(Frame(0.25, yaw: 100, indicators: [Indicator(-25)])).Elevated);

        // 同时有左右的箭头时往那边转，不算高处；顶部以外的箭头也不算
        var side = tracker.Update(Frame(0.5, yaw: 100, indicators: [Indicator(0), Indicator(60)]));
        Assert.False(side.Elevated);
        Assert.Equal(60, side.Bearing!.Value, 0);
        Assert.False(tracker.Update(Frame(0.75, yaw: 100, indicators: [Indicator(60)])).Elevated);
    }

    [Fact]
    public void DamageCluster_OnlyUsedInBossFight()
    {
        var tracker = new EngagementTracker();
        var normal = tracker.Update(Frame(0, damage: [new Rect(1300, 400, 80, 40)]));
        Assert.Equal(EngagementDirectionSource.None, normal.Source);

        var boss = tracker.Update(Frame(0.25, boss: 400, damage: [new Rect(1300, 400, 80, 40)]));
        Assert.Equal(EngagementDirectionSource.DamageCluster, boss.Source);
        Assert.True(boss.Bearing > 10);

        // 首领战中有伤害数字时，伤害数字聚集位置优先于小怪带来的指示标
        var withAdds = tracker.Update(Frame(0.5, boss: 400, indicators: [Indicator(130)], damage: [new Rect(900, 400, 80, 40)]));
        Assert.Equal(EngagementDirectionSource.DamageCluster, withAdds.Source);

        // 首领战中没有伤害数字时（首领传送走了），才用指示标找方向
        var teleported = tracker.Update(Frame(0.75, boss: 400, indicators: [Indicator(90)]));
        Assert.Equal(EngagementDirectionSource.Indicator, teleported.Source);
    }

    [Fact]
    public void RecentEnemyBearings_ClusterLastSeenDirections()
    {
        var tracker = new EngagementTracker();
        tracker.Update(Frame(0, yaw: 10, bars: [Bar(960, 300)]));
        tracker.Update(Frame(1, yaw: 15, bars: [Bar(960, 300)]));

        // 和上一帧隔 2 秒（超过判断"镜头在快速转动"的帧间隔），朝向差再大也照常记录
        tracker.Update(Frame(3, yaw: 200, bars: [Bar(960, 300)]));
        var bearings = tracker.RecentEnemyWorldBearings(3, 5);
        Assert.Equal(2, bearings.Count);
        Assert.Equal(200, bearings[0], 1);
        Assert.Equal(15, bearings[1], 1);
    }

    [Fact]
    public void ColorRecognition_FindsBarsAndMergesDigitBlobsIntoLines()
    {
        using var img = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));

        // 血条：RGB(255,90,90) → BGR(90,90,255)
        img.Rectangle(new Rect(1600, 300, 120, 8), new Scalar(90, 90, 255), -1);
        var bars = CombatColorRecognition.FindBloodBars(img, new Rect(0, 0, 1920, 1080));
        Assert.Contains(bars, r => r == new Rect(1600, 300, 120, 8));
        Assert.Empty(CombatColorRecognition.FindBloodBars(img, new Rect(0, 0, 1500, 900)));

        // 三个冰色"字"排成一行：RGB(153,255,255) → BGR(255,255,153)
        foreach (var x in new[] { 800, 830, 860 })
        {
            img.Rectangle(new Rect(x, 500, 22, 36), new Scalar(255, 255, 153), -1);
        }

        var blobs = CombatColorRecognition.FindDamageNumberBlobs(img, new Rect(450, 240, 1150, 660), 20);
        Assert.Equal(3, blobs.Count);
        var lines = CombatColorRecognition.MergeDamageNumberLines(blobs);
        Assert.Single(lines);
        Assert.Equal(new Rect(800, 500, 82, 36), lines[0]);
    }

    [Theory]
    [InlineData("12345", true)]
    [InlineData("193", true)]
    [InlineData("扩散", true)]
    [InlineData("冻", true)]
    [InlineData("东", true)]
    [InlineData("潮湿", false)]
    [InlineData("潮", false)]
    [InlineData("朝", false)]
    [InlineData("+1984", false)]
    [InlineData("", false)]
    public void Verifier_AcceptsDamageAndReactionsOnly(string text, bool expected)
    {
        Assert.Equal(expected, DamageNumberVerifier.IsDamageText(text));
    }

    [Fact]
    public void Verifier_UsesOcrOnPaddedCrop()
    {
        var ocr = new FakeOcr("潮湿");
        var verifier = new DamageNumberVerifier(ocr);
        using var img = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        var (isDamage, text) = verifier.Verify(img, new Rect(900, 440, 60, 40));
        Assert.False(isDamage);
        Assert.Equal("潮湿", text);
        Assert.Equal(new Size(84, 64), ocr.LastSize);
    }

    /// <summary>固定返回一段文字的 OCR，记录最后一次输入图像的尺寸</summary>
    private sealed class FakeOcr(string text) : IOcrService
    {
        /// <summary>最后一次输入图像的尺寸</summary>
        public Size LastSize { get; private set; }

        public string Ocr(Mat mat) => text;

        public string OcrWithoutDetector(Mat mat)
        {
            LastSize = mat.Size();
            return text;
        }

        public OcrRecognizerResult OcrResultWithoutDetector(Mat mat) => throw new NotSupportedException();

        public OcrRecognizerResult[] OcrResultLinesWithoutDetector(Mat[] lines) => throw new NotSupportedException();

        public OcrResult OcrResult(Mat mat) => throw new NotSupportedException();
    }
}
