using System;
using BetterGenshinImpact.GameTask.Common.Situation;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SituationTests;

/// <summary>接 4b 的命令：换端口、展开环境变量、拆成程序和参数</summary>
public class SituationLinkTests
{
    /// <summary>程序路径带空格用双引号括起来；{port} 换成 4b 地址的端口，出现几次换几次</summary>
    [Fact]
    public void QuotedProgram_PortReplaced()
    {
        var (file, arguments) = SituationLink.BuildCommand(
            "\"C:\\Program Files\\Git\\usr\\bin\\ssh.exe\" -N -L 127.0.0.1:{port}:127.0.0.1:{port} host", 8024);
        Assert.Equal("C:\\Program Files\\Git\\usr\\bin\\ssh.exe", file);
        Assert.Equal("-N -L 127.0.0.1:8024:127.0.0.1:8024 host", arguments);
    }

    /// <summary>不带引号时第一个空格前是程序；环境变量展开</summary>
    [Fact]
    public void PlainProgram_EnvironmentExpanded()
    {
        var (file, arguments) = SituationLink.BuildCommand("ssh.exe -i \"%WINDIR%\\key\" host", 1);
        Assert.Equal("ssh.exe", file);
        Assert.Equal($"-i \"{Environment.GetEnvironmentVariable("WINDIR")}\\key\" host", arguments);
    }

    /// <summary>只有程序没有参数</summary>
    [Fact]
    public void ProgramOnly()
    {
        Assert.Equal(("tunnel.exe", string.Empty), SituationLink.BuildCommand("  tunnel.exe  ", 1));
    }

    /// <summary>少了一个双引号报写法不对</summary>
    [Fact]
    public void MissingQuote_Throws()
    {
        Assert.Throws<FormatException>(() => SituationLink.BuildCommand("\"C:\\a b\\ssh.exe -N", 1));
    }
}
