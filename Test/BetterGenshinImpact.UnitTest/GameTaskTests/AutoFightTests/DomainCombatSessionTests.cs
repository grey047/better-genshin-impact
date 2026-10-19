using BetterGenshinImpact.GameTask.AutoDomain.Model;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class DomainCombatSessionTests
{
    [Fact]
    public async Task ChallengeCompletion_CancelsAndJoinsRotationAndTargeting()
    {
        var rotating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tracking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool rotationExited = false, targetingExited = false;
        await DomainCombatSession.RunAsync(token =>
        {
            rotating.SetResult();
            try { token.WaitHandle.WaitOne(); }
            finally { rotationExited = true; }
        }, async token =>
        {
            await Task.WhenAll(rotating.Task, tracking.Task).WaitAsync(token);
        }, async token =>
        {
            tracking.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { targetingExited = true; }
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(rotationExited);
        Assert.True(targetingExited);
    }

    [Theory]
    [InlineData("rotation")]
    [InlineData("detection")]
    [InlineData("targeting")]
    public async Task MemberFailure_StopsSiblingsAndPropagatesOriginalError(string failingMember)
    {
        var error = new InvalidOperationException(failingMember);
        int exits = 0;
        async Task Member(string member, CancellationToken token)
        {
            try
            {
                if (member == failingMember) throw error;
                await Task.Delay(Timeout.Infinite, token);
            }
            finally { Interlocked.Increment(ref exits); }
        }
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => DomainCombatSession.RunAsync(token =>
            {
                try
                {
                    if (failingMember == "rotation") throw error;
                    token.WaitHandle.WaitOne();
                }
                finally { Interlocked.Increment(ref exits); }
            },
            token => Member("detection", token), token => Member("targeting", token), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(error, actual);
        Assert.Equal(3, exits);
    }

    [Fact]
    public async Task ExternalCancellation_IsNotReportedAsChallengeCompletion()
    {
        using var external = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = DomainCombatSession.RunAsync(token =>
        {
            started.SetResult();
            token.WaitHandle.WaitOne();
        }, token => Task.Delay(Timeout.Infinite, token), null, external.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await external.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
