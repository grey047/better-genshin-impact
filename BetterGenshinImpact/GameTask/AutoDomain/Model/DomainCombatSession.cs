using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoDomain.Model;

/// <summary>TXT 秘境战斗、结束检测和索敌的共同生命周期；任一退出时取消并汇合全部同伴。</summary>
public static class DomainCombatSession
{
    public static async Task RunAsync(Action<CancellationToken> runRotation,
        Func<CancellationToken, Task> detectEnd, Func<CancellationToken, Task>? trackTarget,
        CancellationToken cancellationToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        async Task RunMember(Func<Task> operation)
        {
            try
            {
                await operation();
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested)
            {
                // 同一会话的正常收尾；外部取消在全部任务汇合后继续向上传递。
            }
            finally
            {
                await session.CancelAsync();
            }
        }

        var rotation = RunMember(() => Task.Run(() => runRotation(session.Token), CancellationToken.None));
        var detection = RunMember(() => detectEnd(session.Token));
        var targeting = trackTarget == null ? Task.CompletedTask : RunMember(() => trackTarget(session.Token));
        await Task.WhenAll(rotation, detection, targeting);
        cancellationToken.ThrowIfCancellationRequested();
    }
}
