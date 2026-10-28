using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>限量合成的单次提交边界；识别失败或提交异常都不重放。</summary>
public static class ResinCraftLimit
{
    public static int ParseQuantity(string text)
    {
        var value = text.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(value, @"^[1-9][0-9]{0,2}$")
            || !int.TryParse(value, out var count))
            throw new InvalidOperationException("无法确认合成数量，未提交合成");
        return count;
    }

    public static async Task<int> ExecuteAsync(int limit, Func<CancellationToken, Task<int>> read,
        Func<CancellationToken, Task> reduce, Func<int, CancellationToken, Task> submit,
        CancellationToken ct)
    {
        if (limit < 1 || limit > 5) throw new ArgumentOutOfRangeException(nameof(limit));
        for (var attempt = 0; attempt < 10; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var count = await read(ct);
            if (count < 1) throw new InvalidOperationException("合成数量不可用，未提交合成");
            if (count > limit)
            {
                await reduce(ct);
                continue;
            }
            // 两次独立新帧必须一致，不能在截图滞后时提交。
            if (await read(ct) != count)
                throw new InvalidOperationException("合成数量尚未稳定，未提交合成");
            ct.ThrowIfCancellationRequested();
            await submit(count, ct);
            return count;
        }
        throw new InvalidOperationException("无法在有限次数内调低合成数量，未提交合成");
    }
}
