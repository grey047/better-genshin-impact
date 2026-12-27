using System;
using System.Globalization;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Pulonia.Models;

/// <summary>
/// 按字段继承的执行策略；空字段表示未覆盖。
/// </summary>
public sealed class PuloniaTaskPolicy
{
    /// <summary>
    /// 节点时限，单位秒，必须大于 0。
    /// </summary>
    [JsonProperty("timeout_seconds")]
    public double? TimeoutSeconds { get; set; }

    /// <summary>
    /// 失败后行为：stop_plan、skip_group 或 continue。
    /// </summary>
    [JsonProperty("failure_behavior")]
    public string? FailureBehavior { get; set; }

    /// <summary>
    /// 有限重试次数；0 表示不重试。
    /// </summary>
    [JsonProperty("max_retries")]
    public int? MaxRetries { get; set; }

    /// <summary>
    /// 重试间隔，单位秒，允许显式设置为 0。
    /// </summary>
    [JsonProperty("retry_delay_seconds")]
    public double? RetryDelaySeconds { get; set; }

    /// <summary>
    /// 停止时间，本机时间，写成 07:30 或 07:30:00。到了这个时间，正在跑的任务提前结束，后面的不再开始，
    /// 都算跳过、不算失败，所以计划照样正常收尾（执行完成后操作）。运行开始时已经过了就一个也不跑。为空表示不限。
    /// </summary>
    [JsonProperty("stop_at", NullValueHandling = NullValueHandling.Ignore)]
    public string? StopAt { get; set; }

    /// <summary>
    /// 算出这次运行的停止时间：离运行开始最近的那一次 <see cref="StopAt"/>，前后 12 小时以内。
    /// 例如写 07:30：前一晚 22 点或当天 5 点开始，都跑到早上 7:30；早上 9 点补跑时已经过了，不会一直跑到第二天早上。
    /// </summary>
    /// <param name="startedAt">运行开始的时刻</param>
    /// <returns>停止的时刻；没设停止时间时为空</returns>
    public DateTimeOffset? ResolveStopTime(DateTimeOffset startedAt)
    {
        if (StopAt is null || !TryParseStopAt(StopAt, out var time))
            return null;
        var started = startedAt.LocalDateTime;
        var stop = started.Date + time.ToTimeSpan();
        var halfDay = TimeSpan.FromHours(12);
        return new DateTimeOffset(stop - started > halfDay ? stop.AddDays(-1) : started - stop > halfDay ? stop.AddDays(1) : stop);
    }

    /// <summary>
    /// 读停止时间，只认 07:30 和 07:30:00 两种写法。
    /// </summary>
    public static bool TryParseStopAt(string text, out TimeOnly time)
        => TimeOnly.TryParseExact(text, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>
    /// 复制全部字段；运行节点用它保存冻结副本并对外只给出副本。
    /// </summary>
    public PuloniaTaskPolicy Clone() => new()
    {
        TimeoutSeconds = TimeoutSeconds,
        FailureBehavior = FailureBehavior,
        MaxRetries = MaxRetries,
        RetryDelaySeconds = RetryDelaySeconds,
        StopAt = StopAt
    };
}
