using BetterGenshinImpact.Core.Script.Group;

namespace BetterGenshinImpact.UnitTest.CoreTests.Script;

public class ScriptGroupFailurePolicyTests
{
    [Fact]
    public void ExistingGroup_ContinuesOnErrorByDefault()
    {
        Assert.False(ScriptGroup.FromJson("{\"name\":\"legacy\"}").Config.StopOnError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalProfileFailurePolicy_RoundTripsThroughBothSerializers(bool stopOnError)
    {
        var group = ScriptGroup.FromJson("{\"name\":\"test\",\"config\":{\"stopOnError\":"
            + (stopOnError ? "true" : "false") + "}}");
        Assert.Equal(stopOnError, group.Config.StopOnError);
        Assert.Equal(stopOnError, ScriptGroup.FromJson(group.ToJson()).Config.StopOnError);
    }
}
