using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.Helpers;

/// <summary>
/// 同样的未处理异常一分钟最多记一次，其余只计数。
/// 界面控件画不出来时 WPF 会每秒重试几百次，每次都记完整堆栈会写满日志文件，也会拖慢整个程序。
/// </summary>
public sealed class RepeatedErrorFilter
{
    /// <summary>同样的报错两次记录之间至少隔这么久。</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>最多同时记住这么多种报错，避免内容每次都变的报错一直占内存。</summary>
    private const int MaximumKinds = 64;

    /// <summary>每种报错上次记录的时间，以及之后没有记录的次数。</summary>
    private readonly Dictionary<string, (DateTime LoggedAt, int Skipped)> _kinds = [];

    /// <summary>当前时间来源，测试时替换。</summary>
    private readonly Func<DateTime> _now;

    /// <summary>建立过滤器，默认使用系统时间。</summary>
    public RepeatedErrorFilter(Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// 这次要不要记录。要记录时 <paramref name="skipped"/> 是上次记录之后略过的次数。
    /// 各线程的未处理异常都会走到这里，所以要加锁。
    /// </summary>
    public bool ShouldLog(Exception exception, out int skipped)
    {
        var kind = KindOf(exception);
        var now = _now();
        lock (_kinds)
        {
            var known = _kinds.TryGetValue(kind, out var last);
            skipped = last.Skipped;
            if (known && now - last.LoggedAt < Interval)
            {
                _kinds[kind] = (last.LoggedAt, ++skipped);
                return false;
            }

            if (!known && _kinds.Count >= MaximumKinds) RemoveOldest();
            _kinds[kind] = (now, 0);
            return true;
        }
    }

    /// <summary>外层类型、最内层类型和内容都一样，就算同样的报错；同一个毛病的堆栈常有几种走法，不参与比较。</summary>
    private static string KindOf(Exception exception)
    {
        var root = exception.GetBaseException();
        return $"{exception.GetType().FullName}|{root.GetType().FullName}|{root.Message}";
    }

    /// <summary>种类满了，去掉最久没记录的一种。</summary>
    private void RemoveOldest()
    {
        _kinds.Remove(_kinds.MinBy(kind => kind.Value.LoggedAt).Key);
    }
}
