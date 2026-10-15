using BetterGenshinImpact.Core.Script;

namespace BetterGenshinImpact.UnitTest.CoreTests.Script;

public class OneDragonAccountGuardTests
{
    private const string Target = "600000002";

    [Fact]
    public void ProfileJsonRoundTrip_PreservesAccountPreconditions()
    {
        var config = Newtonsoft.Json.JsonConvert.DeserializeObject<BetterGenshinImpact.Core.Config.OneDragonFlowConfig>(
            "{\"Name\":\"test\",\"RequiredUid\":\"600000002\",\"PreExecutionScriptGroupName\":\"account-check\"}")!;
        var restored = Newtonsoft.Json.JsonConvert.DeserializeObject<BetterGenshinImpact.Core.Config.OneDragonFlowConfig>(
            Newtonsoft.Json.JsonConvert.SerializeObject(config))!;
        Assert.Equal(Target, restored.RequiredUid);
        Assert.Equal("account-check", restored.PreExecutionScriptGroupName);
    }

    [Fact]
    public async Task UnconfiguredProfile_DoesNotReadOrSwitchAccount()
    {
        await OneDragonAccountGuard.EnsureAsync("",
            _ => throw new Exception("Legacy profile must not read UID"),
            _ => throw new Exception("Legacy profile must not switch account"));
    }

    [Fact]
    public async Task AlreadyOnTarget_DoesNotSwitch()
    {
        var reads = 0;
        await OneDragonAccountGuard.EnsureAsync(Target,
            _ => { reads++; return Task.FromResult(600000002); },
            _ => throw new Exception("Must not log out the target account"));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task DifferentAccount_SwitchesOnceAndVerifiesTarget()
    {
        var uids = new Queue<int>([600000001, 600000002]);
        var switches = 0;
        await OneDragonAccountGuard.EnsureAsync(Target,
            _ => Task.FromResult(uids.Dequeue()),
            _ => { switches++; return Task.CompletedTask; });
        Assert.Equal(1, switches);
        Assert.Empty(uids);
    }

    [Theory]
    [InlineData(600000001)]
    [InlineData(0)]
    public async Task SwitchDoesNotReachTarget_DoesNotContinueToDailyTasks(int resultUid)
    {
        var uids = new Queue<int>([600000001, resultUid]);
        var dailyTasks = 0;
        await Assert.ThrowsAsync<OneDragonAccountGuardException>(async () =>
        {
            await OneDragonAccountGuard.EnsureAsync(Target,
                _ => Task.FromResult(uids.Dequeue()), _ => Task.CompletedTask);
            dailyTasks++;
        });
        Assert.Equal(0, dailyTasks);
    }

    [Fact]
    public async Task InitialUidUnreadable_DoesNotSwitchOrContinue()
    {
        var switches = 0;
        await Assert.ThrowsAsync<OneDragonAccountGuardException>(() =>
            OneDragonAccountGuard.EnsureAsync(Target, _ => Task.FromResult(0),
                _ => { switches++; return Task.CompletedTask; }));
        Assert.Equal(0, switches);
    }

    [Fact]
    public async Task SwitchThrows_DoesNotContinue()
    {
        var reads = 0;
        await Assert.ThrowsAsync<OneDragonAccountGuardException>(() =>
            OneDragonAccountGuard.EnsureAsync(Target,
                _ => { reads++; return Task.FromResult(600000001); },
                _ => throw new IOException("Missing switch group")));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData("bad-uid")]
    [InlineData("0")]
    [InlineData("-600000002")]
    public async Task InvalidTarget_DoesNotTouchGame(string target)
    {
        await Assert.ThrowsAsync<OneDragonAccountGuardException>(() =>
            OneDragonAccountGuard.EnsureAsync(target,
                _ => throw new Exception("Must not read UID"),
                _ => throw new Exception("Must not switch account")));
    }

    [Fact]
    public async Task CancelledDuringSwitch_DoesNotReadAgainOrContinue()
    {
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OneDragonAccountGuard.EnsureAsync(Target,
                _ => { reads++; return Task.FromResult(600000001); },
                _ => { cancellation.Cancel(); return Task.CompletedTask; }, cancellation.Token));
        Assert.Equal(1, reads);
    }
}
