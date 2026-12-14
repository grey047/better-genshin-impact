using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Core.Recognition.ONNX;

/// <summary>
/// 共用的实例池：同一个键只加载一份，谁要用就借一份引用，用完归还。
/// 最后一个归还后再留一会儿才释放，战斗、拾取、走路这样接连借用时不用反复加载。线程安全
/// </summary>
/// <typeparam name="TKey">区分实例的键</typeparam>
/// <typeparam name="TValue">共用的实例</typeparam>
/// <param name="keepAlive">最后一个归还后再留多久</param>
/// <param name="timeProvider">计时用的时钟，测试时替换；为 null 时用系统时钟</param>
public sealed class SharedInstancePool<TKey, TValue>(TimeSpan keepAlive, TimeProvider? timeProvider = null)
    where TKey : notnull
    where TValue : class, IDisposable
{
    /// <summary>保护 <see cref="_entries"/> 和每一项的借用计数；加载和释放实例都在锁外</summary>
    private readonly object _gate = new();

    /// <summary>现有的实例</summary>
    private readonly Dictionary<TKey, Entry> _entries = [];

    /// <summary>计时用的时钟</summary>
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// 借一份：没有就加载，别人正在加载时等它。加载失败时抛出原来的异常，下次再借会重新加载
    /// </summary>
    /// <param name="key">区分实例的键</param>
    /// <param name="create">加载实例</param>
    /// <returns>借到的引用，用完释放它（不要直接释放里面的实例）</returns>
    public Lease Acquire(TKey key, Func<TValue> create)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry))
            {
                entry = new Entry(create);
                _entries[key] = entry;
            }

            entry.Users++;
            entry.Version++;
        }

        try
        {
            return new Lease(this, key, entry, entry.Instance.Value);
        }
        catch
        {
            lock (_gate)
            {
                // 失败的这一项不留着，免得以后一直借到同一个异常
                if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(key);
                }
            }

            throw;
        }
    }

    /// <summary>归还一份；没人用了就开始计时，到点还没人借才释放</summary>
    /// <param name="key">区分实例的键</param>
    /// <param name="entry">归还的那一项</param>
    private void Return(TKey key, Entry entry)
    {
        long version;
        lock (_gate)
        {
            entry.Users--;
            if (entry.Users > 0)
            {
                return;
            }

            version = entry.Version;
        }

        _ = Task.Delay(keepAlive, _time).ContinueWith(_ => ReleaseIfIdle(key, entry, version), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>计时到点：这期间没有人再借过就释放</summary>
    /// <param name="key">区分实例的键</param>
    /// <param name="entry">归还的那一项</param>
    /// <param name="version">开始计时时的借用序号</param>
    private void ReleaseIfIdle(TKey key, Entry entry, long version)
    {
        lock (_gate)
        {
            if (entry.Users > 0 || entry.Version != version)
            {
                return;
            }

            _entries.Remove(key);
        }

        entry.Instance.Value.Dispose();
    }

    /// <summary>池里的一项</summary>
    /// <param name="create">加载实例</param>
    private sealed class Entry(Func<TValue> create)
    {
        /// <summary>实例，第一次取值时加载，同时来借的都等这一次</summary>
        public Lazy<TValue> Instance { get; } = new(create);

        /// <summary>现在有几个在用</summary>
        public int Users { get; set; }

        /// <summary>借用序号，每借一次加一：计时期间又借过、又还了的，由后一次归还重新计时</summary>
        public long Version { get; set; }
    }

    /// <summary>借到的一份引用，释放即归还，重复释放没有影响</summary>
    public sealed class Lease : IDisposable
    {
        /// <summary>归还的动作，归还后为 null</summary>
        private Action? _return;

        /// <summary>共用的实例</summary>
        public TValue Value { get; }

        internal Lease(SharedInstancePool<TKey, TValue> pool, TKey key, object entry, TValue value)
        {
            Value = value;
            _return = () => pool.Return(key, (Entry)entry);
        }

        /// <summary>归还</summary>
        public void Dispose() => Interlocked.Exchange(ref _return, null)?.Invoke();
    }
}
