using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.Common.Job;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using Xunit.Abstractions;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ScanPickTests;

public class ScanPickTargetFilterTests(ITestOutputHelper output)
{
    // trial5 0087：右下 Q 技能图标被识别为 ore（置信度 0.66）
    private static readonly BgiYoloDetection QSkillIcon = new("ore", 0.66f, new Rect(1764, 941, 112, 119));

    // trial5 0002：紧贴队伍栏的真实光柱
    private static readonly BgiYoloDetection PillarNearPartyList = new("drops", 0.82f, new Rect(1642, 477, 40, 161));

    [Fact]
    public void Update_WhenOreExcluded_ShouldRejectOreByCategory()
    {
        var frame = new ScanPickTargetFilter(includeOre: false).Update([QSkillIcon, PillarNearPartyList], 1920, 1080);

        Assert.Equal(PickupRejectReason.Category, frame.Candidates[0].Reject);
        Assert.Equal(PillarNearPartyList, Assert.Single(frame.Targets).Detection);
    }

    [Fact]
    public void Update_ShouldRejectBoxesOnSkillIcons_ButKeepPillarsNearPartyList()
    {
        var frame = new ScanPickTargetFilter(includeOre: true).Update([QSkillIcon, PillarNearPartyList], 1920, 1080);

        Assert.Equal(PickupRejectReason.HudMask, frame.Candidates[0].Reject);
        Assert.True(frame.Candidates[1].Accepted);
    }

    [Fact]
    public void Update_ShouldScaleHudMaskWithCaptureSize()
    {
        var scaled = QSkillIcon with { Rect = new Rect(1176, 627, 75, 79) };

        var frame = new ScanPickTargetFilter(includeOre: true).Update([scaled], 1280, 720);

        Assert.Equal(PickupRejectReason.HudMask, frame.Candidates[0].Reject);
    }

    [Fact]
    public void Update_ShouldRejectSquatDrops_ButNotBlockyOre()
    {
        var squatDrops = new BgiYoloDetection("drops", 0.5f, new Rect(700, 600, 40, 40));
        var blockyOre = new BgiYoloDetection("ore", 0.5f, new Rect(900, 600, 40, 40));

        var frame = new ScanPickTargetFilter(includeOre: true).Update([squatDrops, blockyOre], 1920, 1080);

        Assert.Equal(PickupRejectReason.Shape, frame.Candidates[0].Reject);
        Assert.True(frame.Candidates[1].Accepted);
    }

    [Fact]
    public void Update_WhenDisabled_ShouldKeepLegacyCategoryOnlyFilterAndOrder()
    {
        var squatDrops = new BgiYoloDetection("drops", 0.5f, new Rect(940, 820, 40, 40));
        var filter = new ScanPickTargetFilter(includeOre: true, enabled: false);

        filter.Update([PillarNearPartyList], 1920, 1080);
        var frame = filter.Update([QSkillIcon, squatDrops, PillarNearPartyList], 1920, 1080);

        Assert.All(frame.Candidates, c => Assert.True(c.Accepted));
        var legacyOrder = new[] { QSkillIcon, squatDrops, PillarNearPartyList }
            .OrderBy(d => ScanPickTargetFilter.SortKey(d.Rect));
        Assert.Equal(legacyOrder, frame.Targets.Select(t => t.Detection));
    }

    [Fact]
    public void Update_ShouldPreferConfirmedPillarsOverNewSummonBox()
    {
        // trial5 0035 → 0036：两根光柱连续可见；0036 新出现芙宁娜召唤物（ore，0.72），旧逻辑去追了召唤物
        var replay = Trial5.Load();
        var filter = new ScanPickTargetFilter(includeOre: true);

        filter.Update(replay["0035"].Boxes, 1920, 1080);
        var frame = filter.Update(replay["0036"].Boxes, 1920, 1080);

        Assert.Equal("ore", ToName(replay["0036"].Selected!.Value, replay["0036"].Boxes));
        Assert.Equal("drops", frame.Targets[0].Detection.Name);
        Assert.True(frame.Targets[0].Confirmed);
    }

    [Fact]
    public void Update_ShouldMatchSameTargetAcrossFramesOnlyOnce()
    {
        var filter = new ScanPickTargetFilter(includeOre: false);
        var pillar = new BgiYoloDetection("drops", 0.9f, new Rect(900, 400, 30, 150));

        filter.Update([pillar], 1920, 1080);
        var frame = filter.Update([pillar with { Rect = new Rect(1000, 420, 30, 150) }, pillar with { Rect = new Rect(1040, 430, 30, 150) }],
            1920, 1080);

        Assert.Equal(1, frame.Candidates.Count(c => c.Confirmed));
        Assert.Equal(new Rect(1000, 420, 30, 150), frame.Targets[0].Detection.Rect);
    }

    [Fact]
    public void Reset_ShouldForgetPreviousPositions()
    {
        var filter = new ScanPickTargetFilter(includeOre: false);
        var pillar = new BgiYoloDetection("drops", 0.9f, new Rect(900, 400, 30, 150));

        filter.Update([pillar], 1920, 1080);
        filter.Reset();
        var frame = filter.Update([pillar], 1920, 1080);

        Assert.False(frame.Targets[0].Confirmed);
    }

    /// <summary>
    /// 119 帧全量回放：按保存顺序逐帧送入过滤器，统计旧逻辑与新逻辑在 70 次移动决策上的差异。
    /// 截图之间相隔不少于 500 毫秒，且扫圈中的检测不一定都保存，所以连续帧确认只是近似回放。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replay_Trial5_ShouldNotChaseKnownFalseOre(bool includeOre)
    {
        var replay = Trial5.Load();
        var filter = new ScanPickTargetFilter(includeOre);
        DateTimeOffset? previousTime = null;
        var hadTargets = false;
        int decisions = 0, legacyOre = 0, newOre = 0, newNone = 0, confirmedPicks = 0;
        var oreChases = new List<string>();
        foreach (var f in replay.Values.OrderBy(f => f.Frame, StringComparer.Ordinal))
        {
            // 新的扫描段，或上一帧没有目标（实际运行会回正镜头、扫圈）：位置不再可比
            if (previousTime is null || (f.Time - previousTime.Value).TotalSeconds > 1.5 || !hadTargets)
            {
                filter.Reset();
            }

            previousTime = f.Time;
            var frame = filter.Update(f.Boxes, 1920, 1080);
            hadTargets = frame.Targets.Count > 0;

            Assert.DoesNotContain(frame.Candidates, c => c.Detection.Name == "drops" && !c.Accepted);
            if (f.Selected is not { } selected)
            {
                continue;
            }

            decisions++;
            if (ToName(selected, f.Boxes) == "ore")
            {
                legacyOre++;
            }

            if (frame.Targets.Count == 0)
            {
                newNone++;
                continue;
            }

            confirmedPicks += frame.Targets[0].Confirmed ? 1 : 0;
            if (frame.Targets[0].Detection.Name == "ore")
            {
                newOre++;
                oreChases.Add(f.Frame);
            }
        }

        output.WriteLine($"includeOre={includeOre}: decisions {decisions}, legacy ore chases {legacyOre}, " +
                         $"new ore chases {newOre} [{string.Join(",", oreChases)}], no target {newNone}, confirmed picks {confirmedPicks}");
        Assert.Equal(70, decisions);
        Assert.Equal(10, legacyOre);
        if (!includeOre)
        {
            Assert.Equal(0, newOre);
        }
        else
        {
            // 剩下的是召唤物等持续多帧的误检，或当时画面里只有误检；需要二级校验器（A4）
            Assert.True(newOre < legacyOre, $"new ore chases {newOre} should be fewer than legacy {legacyOre}");
        }
    }

    private static string ToName(Rect selected, IReadOnlyList<BgiYoloDetection> boxes) =>
        boxes.First(b => b.Rect == selected).Name;

    private sealed record Trial5Frame(string Frame, DateTimeOffset Time, Rect? Selected, IReadOnlyList<BgiYoloDetection> Boxes);

    private static class Trial5
    {
        public static Dictionary<string, Trial5Frame> Load()
        {
            // 时间按原文读取，避免 Newtonsoft 自动转成本地时区的 DateTime
            var json = JsonConvert.DeserializeObject<JObject>(File.ReadAllText(FixturePath()),
                new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })!;
            return json["frames"]!.Select(f =>
            {
                var s = f["selected"] as JArray;
                return new Trial5Frame(
                    f.Value<string>("frame")!,
                    DateTimeOffset.Parse(f.Value<string>("time")!),
                    s is null ? null : new Rect(s[0].Value<int>(), s[1].Value<int>(), s[2].Value<int>(), s[3].Value<int>()),
                    f["boxes"]!.Select(b => new BgiYoloDetection(b.Value<string>("name")!, b.Value<float>("confidence"),
                        new Rect(b.Value<int>("x"), b.Value<int>("y"), b.Value<int>("width"), b.Value<int>("height")))).ToList());
            }).ToDictionary(f => f.Frame);
        }

        private static string FixturePath()
        {
            // 隔离构建目录不一定在源码树下；仍读取相同真实回放夹具。
            if (Environment.GetEnvironmentVariable("BETTERGI_TEST_SOURCE_ROOT") is { Length: > 0 } sourceRoot)
                return Path.Combine(sourceRoot, "Test", "BetterGenshinImpact.UnitTest", "GameTaskTests", "ScanPickTests", "trial5-replay.json");
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "BetterGenshinImpact.UnitTest.csproj")))
                {
                    // 放在测试代码旁边，不放进上游的 Assets 子模块
                    return Path.Combine(dir.FullName, "GameTaskTests", "ScanPickTests", "trial5-replay.json");
                }
            }

            throw new FileNotFoundException("找不到 BetterGenshinImpact.UnitTest 项目目录");
        }
    }
}
