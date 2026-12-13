using BetterGenshinImpact.GameTask.AutoFight.Config;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>技能图标上冷却数字的上限：点按、长按取长的，长按的冷却不能当成读错扔掉。</summary>
public class SkillCooldownLimitTests
{
    [Theory]
    [InlineData(4, 12, 12)]
    [InlineData(15, 0, 15)]
    [InlineData(10, 6, 10)]
    public void LimitIsTheLongerOfTapAndHold(double tap, double hold, double expected)
    {
        Assert.Equal(expected, new CombatAvatar { SkillCd = tap, SkillHoldCd = hold }.LongestSkillCd);
    }

    /// <summary>钟离长按盾 12 秒、点按 4 秒：按点按的上限收，长按后的读数会全被扔掉。</summary>
    [Fact]
    public void ZhongliHoldShieldCooldownIsAccepted()
    {
        Assert.Equal(12, DefaultAutoFightConfig.CombatAvatarMap["钟离"].LongestSkillCd);
    }
}
