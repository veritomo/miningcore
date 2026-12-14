using System.Data.Common;
using System.Net.Sockets;

namespace Miningcore.Util;

/// <summary>
/// Lightweight, Native AOT-safe retry helpers for transient database and network operations.
/// </summary>
public static class RetryHelper
{
    public static bool IsTransientDbException(Exception ex) =>
        ex is DbException or SocketException or TimeoutException;

    public static Task ExecuteWithRetryAsync(
        Func<Task> action,
        int maxRetries,
        Func<int, TimeSpan> delayFactory,
        Func<Exception, bool> shouldRetry,
        Action<Exception, TimeSpan, int>? onRetry = null,
        CancellationToken ct = default)
    {
        return ExecuteWithRetryAsync(
            async () =>
            {
                await action();
                return true;
            },
            maxRetries,
            delayFactory,
            shouldRetry,
            onRetry,
            ct);
    }

    public static async Task<T> ExecuteWithRetryAsync<T>(
        Func<Task<T>> action,
        int maxRetries,
        Func<int, TimeSpan> delayFactory,
        Func<Exception, bool> shouldRetry,
        Action<Exception, TimeSpan, int>? onRetry = null,
        CancellationToken ct = default)
    {
        for(var attempt = 1; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch(Exception ex) when (attempt <= maxRetries && shouldRetry(ex) && !ct.IsCancellationRequested)
            {
                var delay = delayFactory(attempt);
                onRetry?.Invoke(ex, delay, attempt);

                if(delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct);
            }
        }
    }
}
