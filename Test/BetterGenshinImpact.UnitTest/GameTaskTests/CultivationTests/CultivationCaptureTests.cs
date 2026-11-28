using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Core.Recognition.OCR.Paddle;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Cultivation;
using OpenCvSharp;
using Xunit.Abstractions;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.CultivationTests;

/// <summary>
/// 用 2026-11-26 实机截图离线跑提升指南的读取流程（本机素材，不在仓库里；目录不存在时直接通过）。
/// 截图目录：E:\DevCaches\BetterGI\guide-captures-20261126，说明见其中的 README.txt。
/// </summary>
public class CultivationCaptureTests
{
    /// <summary>截图根目录。</summary>
    private const string Root = @"E:\DevCaches\BetterGI\guide-captures-20261126";

    /// <summary>测试输出。</summary>
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// 创建测试。
    /// </summary>
    /// <param name="output">测试输出。</param>
    public CultivationCaptureTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void RowLocatorFindsCompleteIconsOnLevelPage()
    {
        var path = Path.Combine(Root, "run1-1795724247529", "05-level-0.png");
        if (!File.Exists(path)) return;
        using var frame = Cv2.ImRead(path, ImreadModes.Color);

        var icons = CultivationRowLocator.FindIcons(frame);

        _output.WriteLine(string.Join("\n", icons.Select(icon => icon.ToString())));
        // 启示之花、藏金之花、前往采集、冒险之证；最下面的特辖队行被列表底边截断
        Assert.Equal(4, icons.Count);
        Assert.All(icons, icon => Assert.InRange(icon.Height, 80, 92));
    }

    [Fact]
    public void PlanMarkIsFoundOnLinneaCard()
    {
        var path = Path.Combine(Root, "run1-1795724247529", "05-level-0.png");
        var template = FindTemplate();
        if (!File.Exists(path) || template == null) return;
        using var frame = Cv2.ImRead(path, ImreadModes.Color);
        using var mark = Cv2.ImRead(template, ImreadModes.Color);

        var marks = CultivationGuideNavigator.FindPlanMarks(frame, mark);

        _output.WriteLine(string.Join("\n", marks));
        var only = Assert.Single(marks);
        Assert.InRange(only.X, 140, 150);
        Assert.InRange(only.Y, 355, 365);
    }

    [Fact]
    public async Task ReadAllTabsFromCaptures()
    {
        if (!Directory.Exists(Root)) return;
        using var ocr = new PaddleOcrService(new BgiOnnxSessionFactory(new FakeLogger<BgiOnnxFactory>(), ResolvedInferenceRuntime.Cpu()),
            PaddleOcrService.PaddleOcrModelType.V6);
        using var icons = new ItemRecognizer();
        var reader = new CultivationPageReader(ocr, icons);

        var level = await ReadTab(reader, CultivationTab.Level, "run1-1795724247529", 5, 16);
        var weapon = await ReadTab(reader, CultivationTab.Weapon, "run2-1795724368429", 5, 11);
        var talent = await ReadTab(reader, CultivationTab.Talent, "run3-1795724460303", 7, 16);
        var needs = CultivationNeedMerger.Merge(level.Concat(weapon).Concat(talent));

        foreach (var row in level.Concat(weapon).Concat(talent))
        {
            _output.WriteLine($"{row.Tab} y={row.ListY} [{row.Section}] {row.Material ?? "?" + row.MaterialGuess} {row.CountText}→{row.Held}/{row.Needed} {row.Source.Kind}:{row.Source.Target} 「{row.Source.Text}」");
        }

        _output.WriteLine("---- 合并");
        foreach (var need in needs)
        {
            _output.WriteLine($"{need.Material ?? "?"} {need.Held}/{need.Needed} 缺{need.Deficit} {need.Source.Kind} {need.Status} @ {string.Join("、", need.Places)}");
        }

        // 角色等级页：截图里能直接看到的几行
        Assert.Contains(level, row => row.Source.Kind == CultivationSourceKind.Gather && row.Held == 3 && row.Needed == 135);
        Assert.Contains(level, row => row.Source.Kind == CultivationSourceKind.Gem && row.Held == 1 && row.Needed == 9);
        Assert.Contains(level, row => row.Source.Kind == CultivationSourceKind.Enemy && row.Source.Target == "愚人众特辖队" && row.Held == 0 && row.Needed == 36);
        Assert.Contains(level, row => row.Source.Kind == CultivationSourceKind.LeyLineExp);
        // 武器页：读到「使用率较高的武器参考」之前为止，参考武器不算材料
        Assert.Contains(weapon, row => row.Held == 36 && row.Needed == 41);
        Assert.Contains(weapon, row => row.Source.Kind == CultivationSourceKind.Domain && row.Source.LimitedTimeOpen);
        // 武器页：从上到下 6 行，最后一行是 0/6
        Assert.Equal(new int?[] { null, 41, 5, 14, 14, 6 }, weapon.Select(row => row.Needed).ToArray());
        // 天赋页：周本材料和限时开放的天赋书；三个天赋都读到，覆巢的指引出现三次
        Assert.Contains(talent, row => row.Source.Kind == CultivationSourceKind.Weekly && row.Held == 4 && row.Needed == 6);
        Assert.Contains(talent, row => row.Source.Kind == CultivationSourceKind.Domain && row.Held == 12 && row.Needed == 21);
        Assert.Equal(3, talent.Select(row => row.Section).Distinct().Count());
        // 角色等级页：从上到下 6 行
        Assert.Equal(new int?[] { null, null, 135, 9, 36, 40 }, level.Select(row => row.Needed).ToArray());
    }

    /// <summary>
    /// 按截图序号离线读一个页签。
    /// </summary>
    private async Task<List<CultivationNeedRow>> ReadTab(CultivationPageReader reader, CultivationTab tab, string run, int first, int last)
    {
        var files = Directory.GetFiles(Path.Combine(Root, run), "*.png")
            .Where(file => int.TryParse(Path.GetFileName(file)[..2], out var index) && index >= first && index <= last)
            .OrderBy(file => file)
            .ToList();
        var queue = new Queue<string>(files.Skip(1));
        var start = Cv2.ImRead(files[0], ImreadModes.Color);
        var rows = await CultivationTabScan.ReadAsync(tab, reader, start,
            () => Task.FromResult(queue.Count > 0 ? Cv2.ImRead(queue.Dequeue(), ImreadModes.Color) : null));
        _output.WriteLine($"== {tab}：{files.Count} 张截图，{rows.Count} 行");
        return rows;
    }

    /// <summary>
    /// 找到仓库里的培养计划小图标模板。
    /// </summary>
    private static string? FindTemplate()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "BetterGenshinImpact", "GameTask", "Cultivation", "Assets", "1920x1080", "plan_mark.png");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        var repo = Environment.GetEnvironmentVariable("BETTERGI_TEST_SOURCE_ROOT");
        var fromRepo = repo == null ? null : Path.Combine(repo, "BetterGenshinImpact", "GameTask", "Cultivation", "Assets", "1920x1080", "plan_mark.png");
        return fromRepo != null && File.Exists(fromRepo) ? fromRepo : null;
    }
}
