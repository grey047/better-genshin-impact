using BetterGenshinImpact.GameTask;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

/// <summary>启动游戏后等窗口的规则测试：进程在就接着等，不能因为窗口出来得慢就当成没启动</summary>
public class GameLaunchWaitTests
{
    /// <summary>进程还没出来最多等 30 秒，进程在就最多等 3 分钟</summary>
    /// <param name="isProcessRunning">游戏进程在不在</param>
    /// <param name="seconds">已经等了多久（秒）</param>
    /// <param name="expected">要不要接着等</param>
    [Theory]
    [InlineData(false, 0, true)]
    [InlineData(false, 31, false)]
    [InlineData(true, 31, true)]
    [InlineData(true, 170, true)]
    [InlineData(true, 181, false)]
    public void KeepsWaitingWhileProcessIsRunning(bool isProcessRunning, double seconds, bool expected) =>
        Assert.Equal(expected, SystemControl.ShouldKeepWaitingForGame(isProcessRunning, seconds));
}
