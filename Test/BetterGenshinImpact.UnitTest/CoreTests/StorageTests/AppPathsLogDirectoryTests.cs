using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Infrastructure.Storage;

namespace BetterGenshinImpact.UnitTest.CoreTests.StorageTests;

/// <summary>
/// 日志目录配置（StorageConfig.LogDirectory → AppPaths.LogDirectory）的解析和启动时的退回规则。
/// </summary>
public class AppPathsLogDirectoryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Resolve_EmptyMeansLogUnderProgramDirectory(string? configured)
    {
        Assert.Equal(Path.Combine(Global.StartUpPath, "log"), AppPaths.ResolveLogDirectory(configured));
    }

    [Fact]
    public void Resolve_RelativeIsUnderProgramDirectoryAndAbsoluteIsKept()
    {
        Assert.Equal(Path.GetFullPath(Path.Combine(Global.StartUpPath, "logs", "bgi")), AppPaths.ResolveLogDirectory(@"logs\bgi"));
        Assert.Equal(@"E:\DevCaches\BetterGI\log", AppPaths.ResolveLogDirectory(@" E:\DevCaches\BetterGI\log "));
    }

    [Fact]
    public void Use_ConfiguredDirectoryIsCreatedAndUnusableOneFallsBackToDefault()
    {
        var root = Path.Combine(Path.GetTempPath(), "bgi-log-dir-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 能用的目录：创建并作为本次运行的日志目录
            var configured = Path.Combine(root, "log");
            Assert.Null(AppPaths.UseLogDirectory(configured));
            Assert.True(Directory.Exists(configured));
            Assert.Equal(configured, AppPaths.LogDirectory);
            Assert.Equal(Path.Combine(configured, "screenshot", "a.png"), AppPaths.LogPath("screenshot", "a.png"));

            // 建不了的目录（上级是一个文件）：返回原因，退回默认目录
            var blocker = Path.Combine(root, "file");
            File.WriteAllText(blocker, "");
            Assert.NotNull(AppPaths.UseLogDirectory(Path.Combine(blocker, "log")));
            Assert.Equal(AppPaths.DefaultLogDirectory, AppPaths.LogDirectory);
        }
        finally
        {
            AppPaths.UseLogDirectory(null);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }
}
