using BetterGenshinImpact.GameTask.Common;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

/// <summary>验证焦点门的真实回读、有限等待和取消；不模拟真实Win32激活已通过。</summary>
public sealed class GameTaskStartFocusTests
{
    /// <summary>已可操作的窗口不执行激活或等待。</summary>
    [Fact]
    public async Task AlreadyReady_DoesNotActivate()
    {
        await GameTaskStartFocus.WaitAsync(() => true, () => throw new Exception("unexpected activation"),
            () => { }, CancellationToken.None, pause: _ => throw new Exception("unexpected delay"));
    }

    /// <summary>激活后仍未得到真实前台时不能提前放行业务。</summary>
    [Fact]
    public async Task ActivationRequest_RequiresObservedReadiness()
    {
        var calls = 0;
        var ready = false;
        await GameTaskStartFocus.WaitAsync(() => ready, () => calls++, () => { }, CancellationToken.None,
            pause: _ => { ready = calls == 3; return Task.CompletedTask; });
        Assert.Equal(3, calls);
    }

    /// <summary>窗口一直拒绝激活时在指定边界失败。</summary>
    [Fact]
    public async Task NeverReady_FailsAtBound()
    {
        var calls = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => GameTaskStartFocus.WaitAsync(() => false,
            () => calls++, () => { }, CancellationToken.None, 3, _ => Task.CompletedTask));
        Assert.Equal(3, calls);
    }

    /// <summary>已取消时连窗口读数都不能访问。</summary>
    [Fact]
    public async Task Cancelled_DoesNotTouchWindow()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTaskStartFocus.WaitAsync(
            () => throw new Exception("read"), () => throw new Exception("activate"), () => throw new Exception("alive"), stop.Token));
    }

    /// <summary>等待期间取消后不再重试。</summary>
    [Fact]
    public async Task CancellationDuringWait_StopsFurtherActivation()
    {
        using var stop = new CancellationTokenSource();
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTaskStartFocus.WaitAsync(() => false,
            () => calls++, () => { }, stop.Token, pause: _ => { stop.Cancel(); return Task.CompletedTask; }));
        Assert.Equal(1, calls);
    }

    /// <summary>运行环境在等待期间丢失时，不再激活旧窗口。</summary>
    [Fact]
    public async Task RuntimeLost_StopsFurtherActivation()
    {
        var calls = 0;
        var alive = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => GameTaskStartFocus.WaitAsync(() => false,
            () => calls++, () => { if (!alive) throw new InvalidOperationException("stopped"); }, CancellationToken.None,
            pause: _ => { alive = false; return Task.CompletedTask; }));
        Assert.Equal(1, calls);
    }
}
