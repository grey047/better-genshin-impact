using BetterGenshinImpact.GameTask.AutoDomain;
namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;
public class DomainFightOnlyTests {
[Fact] public void FightOnlyCannotEnterRewardClaiming() => Assert.Throws<InvalidOperationException>(()=>AutoDomainParam.EnsureRewardAllowed(true));
[Fact] public void NormalModeRetainsRewardClaiming() => AutoDomainParam.EnsureRewardAllowed(false);
}
