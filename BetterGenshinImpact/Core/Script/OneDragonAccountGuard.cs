using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Core.Script;

/// <summary>一条龙入口的账号前置条件；未配置 UID 的现有流程保持原有行为。</summary>
public static class OneDragonAccountGuard
{
    public static async Task EnsureAsync(
        string? requiredUid,
        Func<CancellationToken, Task<int>> readUid,
        Func<CancellationToken, Task> prepareAccount,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(requiredUid))
            return;

        if (!int.TryParse(requiredUid, NumberStyles.None, CultureInfo.InvariantCulture, out var expectedUid)
            || expectedUid <= 0)
            throw new OneDragonAccountGuardException("一条龙目标 UID 配置无效，已停止执行。");

        try
        {
            var currentUid = await readUid(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (currentUid == expectedUid)
                return;
            if (currentUid <= 0)
                throw new OneDragonAccountGuardException("无法识别当前 UID，已停止执行一条龙。");

            await prepareAccount(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            currentUid = await readUid(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (currentUid != expectedUid)
                throw new OneDragonAccountGuardException(
                    $"换号后 UID 校验失败：目标 {expectedUid}，识别结果 {currentUid}。已停止执行一条龙。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (OneDragonAccountGuardException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new OneDragonAccountGuardException("账号前置检查失败，已停止执行一条龙。", exception);
        }
    }
}

public sealed class OneDragonAccountGuardException : Exception
{
    public OneDragonAccountGuardException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}
