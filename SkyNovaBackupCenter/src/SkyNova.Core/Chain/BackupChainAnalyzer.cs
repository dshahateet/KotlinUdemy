using SkyNova.Core.Model;

namespace SkyNova.Core.Chain;

public sealed class RestorePlan
{
    public bool IsValid => Error is null;
    public string? Error { get; init; }
    public IReadOnlyList<BackupRecord> Sequence { get; init; } = Array.Empty<BackupRecord>();
    public DateTimeOffset? RecoverableToUtc { get; init; }
    public DateTime? StopAt { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Reasons about SQL Server LSN chains. Rules (from SQL Server documentation):
///  * A differential is based on the full whose CheckpointLsn equals the differential's DifferentialBaseLsn.
///    COPY_ONLY fulls never become a differential base.
///  * The first log after a full/diff restore is the one with FirstLsn &lt;= base.LastLsn &lt; LastLsn.
///  * Logs are contiguous when next.FirstLsn == previous.LastLsn.
/// </summary>
public static class BackupChainAnalyzer
{
    public static bool IsDifferentialBase(BackupRecord full, BackupRecord diff) =>
        full.BackupType == BackupType.Full && !full.CopyOnly && diff.BackupType == BackupType.Differential
        && diff.DifferentialBaseLsn is not null && full.CheckpointLsn == diff.DifferentialBaseLsn
        && (diff.DifferentialBaseGuid is null || full.BackupSetGuid is null || diff.DifferentialBaseGuid == full.BackupSetGuid);

    public static BackupRecord? FindDifferentialBase(IEnumerable<BackupRecord> records, BackupRecord diff) =>
        records.FirstOrDefault(r => IsDifferentialBase(r, diff));

    private static bool Usable(BackupRecord r) => !r.IsDeleted && r.Locations.Any(l => l.DeletedUtc is null && l.Status is TransferStatus.Completed or TransferStatus.Verified)
                                                  || (!r.IsDeleted && r.Locations.Count == 0); // records under construction/tests

    /// <summary>Builds the restore sequence for the latest point, or for <paramref name="pointInTimeUtc"/>.</summary>
    public static RestorePlan BuildRestorePlan(IReadOnlyCollection<BackupRecord> all, DateTimeOffset? pointInTimeUtc = null, Guid? forceFullId = null)
    {
        var records = all.Where(Usable).ToList();
        var fulls = records.Where(r => r.BackupType == BackupType.Full && r.LastLsn is not null)
            .Where(r => pointInTimeUtc is null || r.EndUtc <= pointInTimeUtc)
            .OrderByDescending(r => r.EndUtc).ToList();
        if (forceFullId is { } fid) fulls = fulls.Where(f => f.Id == fid).ToList();
        if (fulls.Count == 0)
            return new RestorePlan { Error = pointInTimeUtc is null ? "No full backup is available." : "No full backup exists before the requested point in time." };

        var warnings = new List<string>();
        var logs = records.Where(r => r.BackupType == BackupType.Log && r.FirstLsn is not null && r.LastLsn is not null).OrderBy(r => r.FirstLsn).ToList();

        foreach (var full in fulls)
        {
            var seq = new List<BackupRecord> { full };
            var baseRecord = full;
            var diff = records.Where(r => IsDifferentialBase(full, r) && (pointInTimeUtc is null || r.EndUtc <= pointInTimeUtc))
                .OrderByDescending(r => r.LastLsn).FirstOrDefault();
            if (diff is not null) { seq.Add(diff); baseRecord = diff; }

            // Log chain from base
            var lastLsn = baseRecord.LastLsn!.Value;
            // A log whose LastLsn equals the base LastLsn ends before the base and is "too early" (error 4326).
            var first = logs.FirstOrDefault(l => l.FirstLsn <= lastLsn && l.LastLsn > lastLsn);
            var recoverable = baseRecord.EndUtc;
            DateTime? stopAt = null;

            if (pointInTimeUtc is null || pointInTimeUtc > baseRecord.EndUtc)
            {
                var current = first;
                while (current is not null)
                {
                    seq.Add(current);
                    recoverable = current.EndUtc;
                    if (pointInTimeUtc is not null && current.EndUtc >= pointInTimeUtc)
                    {
                        stopAt = pointInTimeUtc.Value.UtcDateTime;
                        recoverable = pointInTimeUtc.Value;
                        break;
                    }
                    var prevLast = current.LastLsn!.Value;
                    current = logs.FirstOrDefault(l => l.FirstLsn == prevLast);
                }
            }

            if (pointInTimeUtc is not null && recoverable < pointInTimeUtc)
            {
                warnings.Add($"Log chain from {full.FileName} ends at {recoverable:u}; requested {pointInTimeUtc:u} is not reachable from this base.");
                continue;
            }

            return new RestorePlan { Sequence = seq, RecoverableToUtc = recoverable, StopAt = stopAt, Warnings = warnings };
        }

        return new RestorePlan { Error = "The transaction log chain is broken: the requested point in time is not reachable from any full backup.", Warnings = warnings };
    }

    /// <summary>Validates log continuity and returns human-readable gaps (used by Diagnostics and the Restore Center).</summary>
    public static IReadOnlyList<string> FindLogGaps(IReadOnlyCollection<BackupRecord> records)
    {
        var gaps = new List<string>();
        var logs = records.Where(r => !r.IsDeleted && r.BackupType == BackupType.Log && r.FirstLsn is not null).OrderBy(r => r.FirstLsn).ToList();
        for (var i = 1; i < logs.Count; i++)
        {
            if (logs[i].FirstLsn != logs[i - 1].LastLsn)
                gaps.Add($"Gap between {logs[i - 1].FileName} (LastLSN {logs[i - 1].LastLsn}) and {logs[i].FileName} (FirstLSN {logs[i].FirstLsn}).");
        }
        return gaps;
    }

    /// <summary>
    /// Returns ids of records that must be kept because a kept record depends on them:
    /// a kept differential needs its full; a kept log needs the full before it and every log bridging the two.
    /// </summary>
    public static HashSet<Guid> ComputeDependencies(IReadOnlyCollection<BackupRecord> records, IReadOnlySet<Guid> kept)
    {
        var required = new HashSet<Guid>(kept);
        var byId = records.ToDictionary(r => r.Id);
        foreach (var id in kept)
        {
            if (!byId.TryGetValue(id, out var r)) continue;
            if (r.BackupType == BackupType.Differential && FindDifferentialBase(records, r) is { } full) required.Add(full.Id);
            if (r.BackupType == BackupType.Log)
            {
                // A kept log needs a full (and the logs in between) to be useful: keep the most recent full before it
                // plus the contiguous logs from that full up to this log.
                var baseFull = records.Where(f => f.BackupType == BackupType.Full && f.LastLsn is not null && f.LastLsn <= r.LastLsn && !f.IsDeleted)
                    .OrderByDescending(f => f.LastLsn).FirstOrDefault();
                if (baseFull is not null)
                {
                    required.Add(baseFull.Id);
                    foreach (var l in records.Where(l => l.BackupType == BackupType.Log && l.LastLsn > baseFull.LastLsn && l.LastLsn <= r.LastLsn))
                        required.Add(l.Id);
                }
            }
        }
        return required;
    }
}
