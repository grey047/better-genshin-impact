using System.Text;
using BetterGenshinImpact.GameTask.UseRedeemCode;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.UseRedeemCodeTests;

/// <summary>
/// 本地码表读写与公开来源解析：只追加新码、保留旧内容，过期与国服口令码不进入候选。
/// </summary>
public class LocalRedeemCodeFileTests : IDisposable
{
    /// <summary>
    /// 每个测试独立的临时目录
    /// </summary>
    private readonly string _root = Directory.CreateTempSubdirectory("bgi-codes-").FullName;

    /// <summary>
    /// 测试用码表路径
    /// </summary>
    private string CodesPath => Path.Combine(_root, "codes.txt");

    [Fact]
    public void AppendKeepsExistingLinesAndAddsOnlyNewCodes()
    {
        File.WriteAllText(CodesPath, "PJ2KEBRAYSRM\r\nArchonsAnswers,2026-11-29T00:00:00+08:00", new UTF8Encoding(false));

        var added = LocalRedeemCodeFile.AppendNewCodes(CodesPath,
            ["pj2kebraysrm", "ARCHONSANSWERS", "QYJW92K1DS3X", "坏灭肇始之时", "QYJW92K1DS3X", " ab "]);

        Assert.Equal(new[] { "QYJW92K1DS3X" }, added);
        var bytes = File.ReadAllBytes(CodesPath);
        Assert.False(bytes.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.Equal("PJ2KEBRAYSRM\r\nArchonsAnswers,2026-11-29T00:00:00+08:00\r\nQYJW92K1DS3X\r\n", Encoding.UTF8.GetString(bytes));
        Assert.Empty(LocalRedeemCodeFile.AppendNewCodes(CodesPath, ["QYJW92K1DS3X"]));
    }

    [Fact]
    public void AppendCreatesMissingFile()
    {
        var added = LocalRedeemCodeFile.AppendNewCodes(CodesPath, ["POYMANSXF877"]);

        Assert.Equal(new[] { "POYMANSXF877" }, added);
        Assert.Equal("POYMANSXF877\n", File.ReadAllText(CodesPath));
    }

    [Fact]
    public void ReadActiveCodesSkipsExpiredCommentsAndMalformedLines()
    {
        File.WriteAllText(CodesPath, "# 注释\nOLDCODE1,2026-10-26T04:00:00Z\nNEWCODE1,2026-12-01T00:00:00+08:00\nPLAINCODE\nbad code\nA,B,C\n");

        var codes = LocalRedeemCodeFile.ReadActiveCodes(CodesPath, new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeSpan.Zero));

        Assert.Equal(new[] { "NEWCODE1", "PLAINCODE" }, codes);
        Assert.Empty(LocalRedeemCodeFile.ReadActiveCodes(Path.Combine(_root, "missing.txt"), DateTimeOffset.Now));
    }

    [Fact]
    public void HoyoCodesKeepsOnlyOkStatus()
    {
        const string body = """{"codes":[{"code":"PJ2KEBRAYSRM","status":"OK"},{"code":"OLDCODE","status":"NOT_OK"}],"game":"genshin"}""";

        Assert.Equal(new[] { "PJ2KEBRAYSRM" }, RedeemCodeSources.ParseHoyoCodes(body));
    }

    [Fact]
    public void EnneadKeepsOnlyActiveCodes()
    {
        const string body = """{"active":[{"code":"QYJW21ZVV5Z8","rewards":[]}],"inactive":[{"code":"6ALMWAVKLK35"}]}""";

        Assert.Equal(new[] { "QYJW21ZVV5Z8" }, RedeemCodeSources.ParseEnnead(body));
    }

    [Fact]
    public void BetterGiKeepsUnexpiredGlobalAsciiCodes()
    {
        const string body = """
            [
              {"title":"[国际服]前瞻直播","codes":["HourofRuin","ExpertMitya"],"valid":"2026-10-26"},
              {"title":"[国际服]新直播","codes":["NewLive2026","中文口令"],"valid":"2026-11-25"},
              {"title":"原神7.2前瞻","codes":["CNONLYCODE"],"valid":"2026-12-01"}
            ]
            """;

        var codes = RedeemCodeSources.ParseBetterGi(body, new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.FromHours(-5)));

        Assert.Equal(new[] { "NewLive2026" }, codes);
    }

    /// <summary>
    /// 删除临时目录
    /// </summary>
    public void Dispose() => Directory.Delete(_root, true);
}
