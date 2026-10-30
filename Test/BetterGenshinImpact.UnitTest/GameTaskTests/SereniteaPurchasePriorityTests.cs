using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class SereniteaPurchasePriorityTests
{
    [Fact]
    public void SortsWithoutMutatingConfig()
    {
        var input = new[] { "大英雄的经验", "摩拉", "须臾树脂" };
        Assert.Equal(new[] { "须臾树脂", "摩拉", "大英雄的经验" }, SereniteaPurchasePriority.BuildOrder(input));
        Assert.Equal("大英雄的经验", input[0]);
    }

    [Theory]
    [InlineData(SereniteaStockState.Unknown)]
    [InlineData(SereniteaStockState.Available)]
    public async Task UnconfirmedResinBlocksAllLowerPurchases(SereniteaStockState state)
    {
        var visited = new List<string>();
        var blocked = await SereniteaPurchasePriority.RunAsync(SereniteaPurchasePriority.Order,
            (item, _) => { visited.Add(item); return Task.FromResult(state); }, default);
        Assert.Equal("须臾树脂", blocked); Assert.Equal(new[] { "须臾树脂" }, visited);
    }

    [Fact]
    public async Task UnfinishedMoraBlocksBooks()
    {
        var visited = new List<string>();
        var blocked = await SereniteaPurchasePriority.RunAsync(SereniteaPurchasePriority.Order,
            (item, _) => { visited.Add(item); return Task.FromResult(item == "须臾树脂" ? SereniteaStockState.SoldOut : SereniteaStockState.Available); }, default);
        Assert.Equal("摩拉", blocked); Assert.Equal(new[] { "须臾树脂", "摩拉" }, visited);
    }

    [Fact]
    public async Task AllSoldOutAdvancesInPriorityOrder()
    {
        var visited = new List<string>();
        Assert.Null(await SereniteaPurchasePriority.RunAsync(SereniteaPurchasePriority.Order,
            (item, _) => { visited.Add(item); return Task.FromResult(SereniteaStockState.SoldOut); }, default));
        Assert.Equal(SereniteaPurchasePriority.Order, visited);
    }

    [Theory]
    [InlineData("须臾树脂 已售罄", SereniteaStockState.SoldOut)]
    [InlineData("须臾树脂 本周剩余购买次数：0", SereniteaStockState.SoldOut)]
    [InlineData("须臾树脂 本周剩余购买次数：1", SereniteaStockState.Available)]
    [InlineData("须臾树脂 余额不足", SereniteaStockState.Available)]
    [InlineData("摩拉 已售罄", SereniteaStockState.Unknown)]
    [InlineData("", SereniteaStockState.Unknown)]
    [InlineData("须臾树脂 已售出0", SereniteaStockState.Available)]
    public void RequiresMatchingItemAndExplicitSoldOutEvidence(string text, SereniteaStockState expected)
        => Assert.Equal(expected, SereniteaPurchasePriority.ParseStock("须臾树脂", text));

    [Fact]
    public void LegacyProfilesRemainUnchanged()
    {
        Assert.False(new OneDragonFlowConfig().StrictSereniteaPurchasePriority);
        var profile = Newtonsoft.Json.JsonConvert.DeserializeObject<OneDragonFlowConfig>("{\"StrictSereniteaPurchasePriority\":true}")!;
        Assert.True(profile.StrictSereniteaPurchasePriority);
    }
}
