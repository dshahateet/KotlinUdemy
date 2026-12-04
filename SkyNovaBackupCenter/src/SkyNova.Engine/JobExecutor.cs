using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Model;
using SkyNova.Core.Scheduling;

namespace SkyNova.Engine;

/// <summary>
/// Persistent job queue executor. Picks due jobs by priority while respecting: global backup concurrency,
/// per-server concurrency, per-database incompatibility locks, plan maintenance windows. Recovers interrupted jobs
/// on start (they resume from their persisted stage) and retries transient failures with exponential backoff.
/// </summary>
public sealed class JobExecutor(EngineContext ctx, BackupPipeline pipeline, NotificationService notify, ILogger<JobExecutor> log) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly SemaphoreSlim _wake = new(0);
    public DateTimeOffset? LastLoopUtc { get; private set; }

    public void Wake() { if (_wake.CurrentCount == 0) _wake.Release(); }

    public bool Cancel(Guid jobId)
    {
        if (_running.TryGetValue(jobId, out var cts)) { cts.Cancel(); return true; }
        return false;
    }

    public int RunningCount => _running.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverInterruptedAsync(stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                LastLoopUtc = ctx.Clock.UtcNow;
                ctx.Limits.Apply(await ctx.GetEngineSettingsAsync(stoppingToken).ConfigureAwait(false));
                await DispatchDueJobsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Job dispatch loop error"); }
            await _wake.WaitAsync(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { }, CancellationToken.None).ConfigureAwait(false);
        }
        // Graceful shutdown: cancel running jobs; their persisted stage lets them resume after restart.
        foreach (var cts in _running.Values) cts.Cancel();
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (!_running.IsEmpty && DateTime.UtcNow < deadline) await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Jobs left Running by a crash/reboot are re-queued at their persisted stage.</summary>
    private async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        foreach (var job in await ctx.Jobs.GetActiveAsync(ct).ConfigureAwait(false))
        {
            if (job.Status != JobStatus.Running) continue;
            job.Status = JobStatus.Queued;
            job.NextAttemptUtc = null;
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
            await ctx.LogAsync(job, Severity.Warning, $"Service restarted while the job was at stage {job.Stage}; resuming safely from that stage.", ct).ConfigureAwait(false);
        }
    }

    private async Task DispatchDueJobsAsync(CancellationToken ct)
    {
        var now = ctx.Clock.UtcNow;
        var active = await ctx.Jobs.GetActiveAsync(ct).ConfigureAwait(false);
        var plans = (await ctx.Plans.GetAllAsync(ct).ConfigureAwait(false)).ToDictionary(p => p.Id);
        foreach (var job in active.Where(j => j.Status is JobStatus.Queued or JobStatus.WaitingForRetry && (j.NextAttemptUtc is null || j.NextAttemptUtc <= now))
                     .OrderBy(j => j.Priority).ThenBy(j => j.ScheduledForUtc ?? j.CreatedUtc))
        {
            if (_running.ContainsKey(job.Id)) continue;
            if (job.CancelRequested) { await FinishAsync(job, JobStatus.Cancelled, "Cancelled before start.", null).ConfigureAwait(false); continue; }
            if (job.PlanId is { } pid && plans.TryGetValue(pid, out var plan) && !job.IsManual)
            {
                if (!ScheduleCalculator.IsInsideWindow(plan.MaintenanceWindow, now, ScheduleCalculator.ResolveTimeZone(plan.TimeZoneId))) continue;
            }
            // Jobs past the backup phase (compression/transfer) do not need SQL Server slots.
            var needsSql = job.Stage <= JobStage.VerifyingSqlBackup;
            var serverLimiter = ctx.Limits.ForServer(job.ServerId);
            if (!ctx.Locks.TryAcquire(job.ServerId, job.DatabaseName, job.BackupType)) continue;
            if (!ctx.Limits.Backups.TryEnter()) { ctx.Locks.Release(job.ServerId, job.DatabaseName, job.BackupType); break; }
            if (needsSql && !serverLimiter.TryEnter())
            {
                ctx.Limits.Backups.Exit();
                ctx.Locks.Release(job.ServerId, job.DatabaseName, job.BackupType);
                continue;
            }
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _running[job.Id] = cts;
            _ = Task.Run(() => RunJobAsync(job, cts.Token, needsSql ? serverLimiter : null), CancellationToken.None);
        }
    }

    private async Task RunJobAsync(BackupJob job, CancellationToken ct, DynamicLimiter? serverLimiter)
    {
        try
        {
            job.Status = JobStatus.Running;
            job.Attempt = Math.Max(1, job.Attempt + (job.NextAttemptUtc is null ? 0 : 1));
            if (job.Attempt == 0) job.Attempt = 1;
            job.NextAttemptUtc = null;
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
            var outcome = await pipeline.RunAsync(job, ct).ConfigureAwait(false);
            await FinishAsync(job, outcome.Status, outcome.Message, null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var fresh = await ctx.Jobs.GetAsync(job.Id, CancellationToken.None).ConfigureAwait(false);
            if (fresh?.CancelRequested == true || job.CancelRequested)
            {
                await FinishAsync(job, JobStatus.Cancelled, "Cancelled by operator.", null).ConfigureAwait(false);
            }
            else
            {
                // Service shutdown: leave the job resumable.
                job.Status = JobStatus.Queued;
                await ctx.SaveJobAsync(job).ConfigureAwait(false);
                await ctx.LogAsync(job, Severity.Warning, "Interrupted by service shutdown; will resume at the same stage.", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            var (transient, category) = ErrorClassifier.Classify(ex);
            job.ErrorMessage = ex.Message;
            job.ErrorCategory = category;
            var plan = job.PlanId is { } pid ? await ctx.Plans.GetAsync(pid, CancellationToken.None).ConfigureAwait(false) : null;
            var retry = plan?.Retry ?? new RetryPolicy();
            if (transient && job.Attempt < retry.MaxAttempts)
            {
                job.Status = JobStatus.WaitingForRetry;
                job.NextAttemptUtc = ctx.Clock.UtcNow + retry.DelayForAttempt(job.Attempt);
                await ctx.SaveJobAsync(job).ConfigureAwait(false);
                await ctx.LogAsync(job, Severity.Warning, $"Attempt {job.Attempt}/{retry.MaxAttempts} failed at {job.Stage} ({category}): {ex.Message}. Next attempt at {job.NextAttemptUtc:u}.", CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                log.LogError(ex, "Job {Job} failed", job.ShortId);
                await FinishAsync(job, JobStatus.Failed, ex.Message, category).ConfigureAwait(false);
            }
        }
        finally
        {
            ctx.Progress.End(job.Id);
            serverLimiter?.Exit();
            ctx.Limits.Backups.Exit();
            ctx.Locks.Release(job.ServerId, job.DatabaseName, job.BackupType);
            if (_running.TryRemove(job.Id, out var cts)) cts.Dispose();
            Wake();
        }
    }

    private async Task FinishAsync(BackupJob job, JobStatus status, string? message, string? category)
    {
        job.Status = status;
        job.FinishedUtc = ctx.Clock.UtcNow;
        if (message is not null) job.ErrorMessage = status == JobStatus.Completed ? null : message;
        if (category is not null) job.ErrorCategory = category;
        await ctx.SaveJobAsync(job).ConfigureAwait(false);
        var sev = status switch { JobStatus.Completed => Severity.Success, JobStatus.PartialSuccess or JobStatus.Skipped or JobStatus.Cancelled => Severity.Warning, _ => Severity.Error };
        await ctx.LogAsync(job, sev, $"Job finished: {status}{(message is null ? "" : " – " + message)}", CancellationToken.None).ConfigureAwait(false);
        await notify.JobFinishedAsync(job).ConfigureAwait(false);
    }
}

/// <summary>Retries destination transfers independently of the backup (no SQL Server work is repeated).</summary>
public sealed class TransferRetryWorker(EngineContext ctx, TransferService transfers, BackupPipeline pipeline, CatalogService catalog, ILogger<TransferRetryWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Transfer retry loop error"); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var now = ctx.Clock.UtcNow;
        var pending = await ctx.Jobs.GetPendingTransfersAsync(ct).ConfigureAwait(false);
        foreach (var group in pending.GroupBy(t => t.JobId))
        {
            var job = await ctx.Jobs.GetAsync(group.Key, ct).ConfigureAwait(false);
            // Jobs still in the pipeline handle their own transfers.
            if (job is null || job.Status is JobStatus.Running or JobStatus.Queued or JobStatus.WaitingForRetry) continue;
            if (job.PlanId is not { } pid || await ctx.Plans.GetAsync(pid, ct).ConfigureAwait(false) is not { } plan) continue;
            var server = await ctx.Servers.GetAsync(job.ServerId, ct).ConfigureAwait(false);
            if (server is null) continue;
            var due = group.Where(t => t.NextAttemptUtc is null || t.NextAttemptUtc <= now).ToList();
            if (due.Count == 0) continue;
            if (!ctx.Locks.TryAcquire(job.ServerId, job.DatabaseName, job.BackupType)) continue;
            try
            {
                foreach (var t in due.Where(t => t.Status != TransferStatus.InProgress || t.StartedUtc < now.AddHours(-12)))
                    await transfers.TransferOneAsync(job, plan, server, t, ct).ConfigureAwait(false);

                var state = await transfers.EvaluateAsync(job, plan, ct).ConfigureAwait(false);
                if (state.AnySucceeded) await catalog.UpsertFromJobAsync(job, server, plan, ct).ConfigureAwait(false);
                var newStatus = state.AllRequiredSucceeded && state.AllSucceeded ? JobStatus.Completed : state.AnySucceeded ? JobStatus.PartialSuccess : JobStatus.Failed;
                if (newStatus != job.Status && state.AllTerminal || newStatus == JobStatus.Completed)
                {
                    job.Status = newStatus;
                    job.ErrorMessage = newStatus == JobStatus.Completed ? null : state.Summary;
                    job.FinishedUtc = ctx.Clock.UtcNow;
                    await ctx.SaveJobAsync(job).ConfigureAwait(false);
                    await ctx.LogAsync(job, newStatus == JobStatus.Completed ? Severity.Success : Severity.Warning, $"Destination retries finished: {newStatus}. {state.Summary}", ct).ConfigureAwait(false);
                }
                if (state.AllRequiredSucceeded && state.AllTerminal)
                    await pipeline.CleanupAsync(job, server, await ctx.GetEngineSettingsAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
            }
            finally { ctx.Locks.Release(job.ServerId, job.DatabaseName, job.BackupType); }
        }
    }
}
