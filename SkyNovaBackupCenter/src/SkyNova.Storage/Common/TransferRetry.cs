using System.Net;
using System.Net.Http.Headers;

namespace SkyNova.Storage;

/// <summary>Retry parameters for transient failures.</summary>
public sealed class RetryPolicy
{
    /// <summary>Total attempts including the first one.</summary>
    public int MaxAttempts { get; init; } = 8;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>Upper bound for server-provided Retry-After values.</summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromMinutes(10);

    public static RetryPolicy Default { get; } = new();
}

/// <summary>Exponential backoff with jitter, honoring Retry-After.</summary>
public static class TransferRetry
{
    /// <summary>
    /// Delay before retry number <paramref name="attempt"/> (1-based): exponential with "equal jitter"
    /// (half fixed, half random) capped at <see cref="RetryPolicy.MaxDelay"/>. A larger Retry-After wins (capped).
    /// </summary>
    public static TimeSpan GetDelay(RetryPolicy policy, int attempt, TimeSpan? retryAfter = null)
    {
        var exp = policy.BaseDelay.TotalMilliseconds * Math.Pow(2, Math.Clamp(attempt - 1, 0, 30));
        var capped = Math.Min(exp, policy.MaxDelay.TotalMilliseconds);
        var delay = TimeSpan.FromMilliseconds(capped / 2 + Random.Shared.NextDouble() * capped / 2);
        if (retryAfter is { } ra && ra > delay) delay = ra > policy.MaxRetryAfter ? policy.MaxRetryAfter : ra;
        return delay;
    }

    public static Task DelayAsync(RetryPolicy policy, int attempt, TimeSpan? retryAfter, CancellationToken ct)
    {
        var d = GetDelay(policy, attempt, retryAfter);
        return d > TimeSpan.Zero ? Task.Delay(d, ct) : Task.CompletedTask;
    }

    /// <summary>Parses Retry-After (delta-seconds or HTTP date).</summary>
    public static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? ra = response.Headers.RetryAfter;
        if (ra is null) return null;
        if (ra.Delta is { } d) return d;
        if (ra.Date is { } date)
        {
            var delta = date - DateTimeOffset.UtcNow;
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }
        return null;
    }

    /// <summary>408, 429, 500, 502, 503, 504.</summary>
    public static bool IsTransientStatus(HttpStatusCode code)
        => code is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    /// <summary>Network-level failures that are worth retrying (not caller cancellation).</summary>
    public static bool IsTransientException(Exception ex, CancellationToken ct)
        => !ct.IsCancellationRequested && ex is HttpRequestException or TimeoutException or TransientHttpException
            or HttpIOException or IOException { InnerException: System.Net.Sockets.SocketException }
            or TaskCanceledException;

    /// <summary>Runs <paramref name="operation"/>, retrying transient failures per <paramref name="policy"/>.</summary>
    public static async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, RetryPolicy policy,
        CancellationToken ct, Func<Exception, bool>? isTransient = null)
    {
        isTransient ??= ex => IsTransientException(ex, ct);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < policy.MaxAttempts && !ct.IsCancellationRequested && isTransient(ex))
            {
                await DelayAsync(policy, attempt, (ex as TransientHttpException)?.RetryAfter, ct).ConfigureAwait(false);
            }
        }
    }

    public static Task ExecuteAsync(Func<CancellationToken, Task> operation, RetryPolicy policy, CancellationToken ct,
        Func<Exception, bool>? isTransient = null)
        => ExecuteAsync<bool>(async c => { await operation(c).ConfigureAwait(false); return true; }, policy, ct, isTransient);
}
