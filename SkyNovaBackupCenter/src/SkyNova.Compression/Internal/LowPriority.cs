namespace SkyNova.Compression.Internal;

/// <summary>Runs CPU-bound synchronous work on a dedicated background thread with <see cref="ThreadPriority.BelowNormal"/>.</summary>
internal static class LowPriority
{
    public static Task<T> Run<T>(Func<T> work, string name)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(work()); }
            catch (OperationCanceledException oce) { tcs.TrySetCanceled(oce.CancellationToken); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        })
        {
            IsBackground = true,
            Name = name,
        };
        try { thread.Priority = ThreadPriority.BelowNormal; }
        catch (Exception) { /* priority not supported on this platform: run at normal priority */ }
        thread.Start();
        return tcs.Task;
    }
}
