using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Runtime;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>任务开始前确认输入目标，启动激活与运行中的失焦暂停策略分开。</summary>
internal static class GameTaskStartFocus
{
    /// <summary>最多约5秒尝试激活绑定窗口；取消或运行环境退出时不再操作窗口。</summary>
    internal static Task EnsureAsync(GameRuntime runtime, CancellationToken ct)
    {
        var wait = new GameTaskWait(() => !runtime.IsStopping && runtime.Window.IsAlive, ct);
        return WaitAsync(() => runtime.IsOperable(), () => GameWindowFocus.TryActivate(runtime.Window),
            wait.ThrowIfStopped, ct);
    }

    /// <summary>可独立验证的启动门：激活请求成功不等于输入目标确认，只有实际回读通过才放行。</summary>
    internal static async Task WaitAsync(Func<bool> isOperable, Action activate, Action ensureAlive,
        CancellationToken ct, int maxAttempts = 20, Func<CancellationToken, Task>? pause = null)
    {
        if (maxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        pause ??= token => Task.Delay(250, token);
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            ensureAlive();
            if (isOperable()) return;
            if (attempt >= maxAttempts)
                throw new TimeoutException("启动任务前无法确认游戏窗口已激活，未执行后续任务输入。");
            activate();
            await pause(ct).ConfigureAwait(false);
        }
    }
}
