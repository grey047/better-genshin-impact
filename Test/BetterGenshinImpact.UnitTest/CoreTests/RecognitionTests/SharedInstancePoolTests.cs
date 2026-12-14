using BetterGenshinImpact.Core.Recognition.ONNX;
using Microsoft.Extensions.Time.Testing;

namespace BetterGenshinImpact.UnitTest.CoreTests.RecognitionTests;

/// <summary>共用实例池：只加载一份、没人用了过一会儿才释放</summary>
public class SharedInstancePoolTests
{
    /// <summary>最后一个归还后留多久</summary>
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(60);

    /// <summary>测试用的时钟</summary>
    private readonly FakeTimeProvider _time = new();

    /// <summary>加载过几次</summary>
    private int _loads;

    /// <summary>记下有没有被释放的实例</summary>
    private sealed class Item : IDisposable
    {
        /// <summary>释放过</summary>
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private SharedInstancePool<string, Item> CreatePool() => new(KeepAlive, _time);

    private Item Load()
    {
        _loads++;
        return new Item();
    }

    [Fact]
    public void Acquire_SharesOneInstanceWhileInUse()
    {
        var pool = CreatePool();
        using var fight = pool.Acquire("world", Load);
        using var walk = pool.Acquire("world", Load);
        using var ore = pool.Acquire("ore", Load);

        Assert.Same(fight.Value, walk.Value);
        Assert.NotSame(fight.Value, ore.Value);
        Assert.Equal(2, _loads);
    }

    [Fact]
    public void Return_KeepsInstanceForAWhileThenDisposes()
    {
        var pool = CreatePool();
        var fight = pool.Acquire("world", Load);
        var item = fight.Value;
        fight.Dispose();
        _time.Advance(KeepAlive / 2);
        Assert.False(item.Disposed);

        _time.Advance(KeepAlive);
        Assert.True(item.Disposed);
        using var later = pool.Acquire("world", Load);
        Assert.NotSame(item, later.Value);
    }

    /// <summary>打完接着捡：前一次的倒计时不能把后一次正在用的释放掉</summary>
    [Fact]
    public void Acquire_DuringCountdown_RestartsIt()
    {
        var pool = CreatePool();
        var fight = pool.Acquire("world", Load);
        var item = fight.Value;
        fight.Dispose();
        _time.Advance(KeepAlive / 2);

        var pickup = pool.Acquire("world", Load);
        Assert.Same(item, pickup.Value);
        _time.Advance(KeepAlive * 2);
        Assert.False(item.Disposed);

        // 又还了：从这时候重新计时，第一次的倒计时不算
        pickup.Dispose();
        _time.Advance(KeepAlive * 0.9);
        Assert.False(item.Disposed);
        _time.Advance(KeepAlive * 0.2);
        Assert.True(item.Disposed);
        Assert.Equal(1, _loads);
    }

    [Fact]
    public void Dispose_Twice_ReturnsOnce()
    {
        var pool = CreatePool();
        var fight = pool.Acquire("world", Load);
        using var walk = pool.Acquire("world", Load);
        fight.Dispose();
        fight.Dispose();
        _time.Advance(KeepAlive * 2);

        Assert.False(walk.Value.Disposed);
    }

    /// <summary>加载失败不记住：下次再借重新加载</summary>
    [Fact]
    public void Acquire_AfterFailedLoad_TriesAgain()
    {
        var pool = CreatePool();
        Assert.Throws<InvalidOperationException>(() => pool.Acquire("world", () => throw new InvalidOperationException()));

        using var retry = pool.Acquire("world", Load);
        Assert.Equal(1, _loads);
    }
}
