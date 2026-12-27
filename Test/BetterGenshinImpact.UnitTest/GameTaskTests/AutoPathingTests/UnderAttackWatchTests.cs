using BetterGenshinImpact.GameTask.AutoPathing;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>走在路上是不是正在挨打</summary>
public class UnderAttackWatchTests
{
    /// <summary>2026-12-16 层岩带路的真实读数：导弹打中的那一张就该停下来打，不用等到剩三成血</summary>
    [Fact]
    public void Observe_RealHitByMissiles_FiresOnTheFirstHit()
    {
        var watch = new UnderAttackWatch();
        foreach (var time in new[] { 4.8, 5.2, 5.5, 5.8 })
        {
            watch.SawEnemy(time);
            Assert.False(watch.Observe(1, time));
        }

        Assert.True(watch.Observe(0.75, 6.2));
    }

    /// <summary>看不到怪的掉血（摔的、毒的）不算，几秒前看到过的怪也不算</summary>
    [Fact]
    public void Observe_DropWithoutEnemy_IsNotAnAttack()
    {
        var watch = new UnderAttackWatch();
        Assert.False(watch.Observe(1, 0));
        Assert.False(watch.Observe(0.6, 1));

        watch.SawEnemy(1);
        Assert.False(watch.Observe(0.6, 4.5));
    }

    /// <summary>看得到怪但没掉血、只有读数抖动、血条读不到，都不算</summary>
    [Fact]
    public void Observe_EnemyWithoutRealDrop_IsNotAnAttack()
    {
        var watch = new UnderAttackWatch();
        watch.SawEnemy(0);

        Assert.False(watch.Observe(0.80, 0));
        Assert.False(watch.Observe(0.78, 0.5));
        Assert.False(watch.Observe(null, 1));
    }

    /// <summary>几下小的加起来也算；打完一场从头看起，没再掉血就不再打</summary>
    [Fact]
    public void Observe_SmallHitsAddUp_AndResetStartsOver()
    {
        var watch = new UnderAttackWatch();
        watch.SawEnemy(0);
        Assert.False(watch.Observe(1, 0));
        Assert.False(watch.Observe(0.97, 1));
        Assert.True(watch.Observe(0.94, 2));

        watch.Reset();
        watch.SawEnemy(3);
        Assert.False(watch.Observe(0.94, 3));
    }
}
