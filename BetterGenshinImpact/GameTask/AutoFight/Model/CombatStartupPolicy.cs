using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>战斗启动的有效队伍、加载等待和有限重读策略；不发送游戏输入。</summary>
internal static class CombatStartupPolicy
{
    /// <summary>识别失败或刚完成加载时，留给游戏更新画面的最短等待。</summary>
    internal const int RetryDelayMilliseconds = 2000;
    /// <summary>持续识别不完整时的尝试上限。</summary>
    internal const int MaximumAttempts = 5;

    /// <summary>未知占位不能算初始化成功；保留联机单人/双人及重复角色的合法情况。</summary>
    internal static bool HasRecognizedTeam(IEnumerable<string> names, int expectedCount)
    {
        var values = names.ToArray();
        return expectedCount is > 0 and <= 4 && values.Length == expectedCount &&
               values.All(name => !string.IsNullOrWhiteSpace(name) && name.Trim() != "未知角色");
    }

    /// <summary>只检查槽位控件；首次允许原生支持的非满编队，复用时按已确认人数判断。</summary>
    internal static bool IsHudReady(int indexCount, bool activeArrow, int? expectedCount)
        => expectedCount is { } count
            ? indexCount == count || (indexCount == count - 1 && activeArrow)
            : indexCount == 4 || activeArrow;

    /// <summary>失败结果先释放，至少隔2秒再识别；成功、取消和超时有各自明确结果。</summary>
    internal static async Task<T> RecognizeAsync<T>(Func<T> recognize, Func<T, bool> valid,
        Action<T> discard, Func<int, CancellationToken, Task> delay, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaximumAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var value = recognize();
            var accepted = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (valid(value))
                {
                    accepted = true;
                    return value;
                }
            }
            finally
            {
                if (!accepted) discard(value);
            }

            if (attempt < MaximumAttempts)
                await delay(RetryDelayMilliseconds, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("识别队伍角色失败（已重试5次，仍有缺失或未知角色）");
    }

    /// <summary>切场信号后先等2秒；角色栏连续两次可用才交给战斗，避免把过渡帧当就绪。</summary>
    internal static async Task WaitForHudAsync(Func<bool> ready,
        Func<int, CancellationToken, Task> delay, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await delay(RetryDelayMilliseconds, ct).ConfigureAwait(false);
        var consecutive = 0;
        for (var observation = 0; observation < 20; observation++)
        {
            ct.ThrowIfCancellationRequested();
            consecutive = ready() ? consecutive + 1 : 0;
            if (consecutive == 2) return;
            if (observation < 19) await delay(250, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("加载后角色栏仍不可用，停止启动战斗。");
    }
}
