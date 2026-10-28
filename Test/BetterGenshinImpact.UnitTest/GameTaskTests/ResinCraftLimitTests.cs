using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class ResinCraftLimitTests
{
    [Theory]
    [InlineData(5, 2, 3)]
    [InlineData(2, 2, 0)]
    [InlineData(1, 1, 0)]
    public async Task QuantityAboveCapIsReducedBeforeOneSubmission(int initial, int expected, int reductions)
    {
        var quantity = initial; var clicks = 0; var submits = 0;
        var result = await ResinCraftLimit.ExecuteAsync(2,
            _ => Task.FromResult(quantity), _ => { clicks++; quantity--; return Task.CompletedTask; },
            (count, _) => { Assert.Equal(expected, count); submits++; return Task.CompletedTask; }, default);
        Assert.Equal(expected, result); Assert.Equal(reductions, clicks); Assert.Equal(1, submits);
    }

    [Fact]
    public async Task StaleQuantityCannotCauseOversizedSubmission()
    {
        var clicks = 0; var submits = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResinCraftLimit.ExecuteAsync(2,
            _ => Task.FromResult(5), _ => { clicks++; return Task.CompletedTask; },
            (_, _) => { submits++; return Task.CompletedTask; }, default));
        Assert.Equal(10, clicks); Assert.Equal(0, submits);
    }

    [Fact]
    public async Task ChangedSecondFrameAbortsWithoutSubmission()
    {
        var values = new Queue<int>([2, 5]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResinCraftLimit.ExecuteAsync(2,
            _ => Task.FromResult(values.Dequeue()), _ => throw new Exception("No click expected"),
            (_, _) => throw new Exception("Must not submit"), default));
    }

    [Fact]
    public async Task SubmissionFailureIsNotReplayed()
    {
        var submits = 0;
        await Assert.ThrowsAsync<IOException>(() => ResinCraftLimit.ExecuteAsync(2,
            _ => Task.FromResult(2), _ => throw new Exception("No reduction expected"),
            (_, _) => { submits++; throw new IOException("uncertain result"); }, default));
        Assert.Equal(1, submits);
    }

    [Theory]
    [InlineData("")][InlineData("0")][InlineData("2/5")][InlineData("数量2")][InlineData("-2")]
    public void AmbiguousOcrIsRejected(string text) => Assert.Throws<InvalidOperationException>(() => ResinCraftLimit.ParseQuantity(text));

    [Fact]
    public void ProfileCapRoundTripsAndOldProfilesKeepTheirBehavior()
    {
        var legacy = new OneDragonFlowConfig();
        Assert.Equal(0, legacy.MaxCondensedResinCraftCount); Assert.False(legacy.DeferBattlePassRewards);
        var profile = Newtonsoft.Json.JsonConvert.DeserializeObject<OneDragonFlowConfig>(
            "{\"MaxCondensedResinCraftCount\":2,\"DeferBattlePassRewards\":true}")!;
        var restored = Newtonsoft.Json.JsonConvert.DeserializeObject<OneDragonFlowConfig>(Newtonsoft.Json.JsonConvert.SerializeObject(profile))!;
        Assert.Equal(2, restored.MaxCondensedResinCraftCount); Assert.True(restored.DeferBattlePassRewards);
    }
}
