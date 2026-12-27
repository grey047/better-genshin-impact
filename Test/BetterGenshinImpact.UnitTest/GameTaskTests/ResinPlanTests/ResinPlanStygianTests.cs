using BetterGenshinImpact.GameTask.ResinPlan;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ResinPlanTests;

/// <summary>体力计划什么时候不去打幽境危战，不启动游戏。</summary>
public sealed class ResinPlanStygianTests
{
    /// <summary>爆发期结束或列表里没有危战时跳过；进行中、没读到提示、活动页没读成功时照常去打。</summary>
    [Theory]
    [InlineData(true, StygianBurstState.Ended, true)]
    [InlineData(true, StygianBurstState.NotFound, true)]
    [InlineData(true, StygianBurstState.Active, false)]
    [InlineData(true, StygianBurstState.Unknown, false)]
    [InlineData(false, StygianBurstState.NotFound, false)]
    public void ClosedOnlyWhenTheEventPageSaysSo(bool recognized, StygianBurstState burst, bool closed)
    {
        var events = new ResinPlanEventReport { Recognized = recognized, StygianBurst = burst };
        Assert.Equal(closed, ResinPlanSchedule.StygianClosedMessage(events) is not null);
    }

    /// <summary>没有识别活动时由危战任务自己判断。</summary>
    [Fact]
    public void NoReport_IsNotClosed() => Assert.Null(ResinPlanSchedule.StygianClosedMessage(null));
}
