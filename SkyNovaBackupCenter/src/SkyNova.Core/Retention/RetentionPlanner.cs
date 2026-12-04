using System.Globalization;
using SkyNova.Core.Chain;
using SkyNova.Core.Model;

namespace SkyNova.Core.Retention;

public sealed record RetentionDecision(BackupRecord Record, bool Keep, IReadOnlyList<string> Reasons);

/// <summary>
/// Decides which catalog records may be removed from one destination for one database.
/// Hard safety rules (cannot be overridden by any policy):
///  1. Nothing is deleted unless the policy is enabled AND approved.
///  2. The newest healthy (verified) full backup is always kept.
///  3. Backups a kept backup depends on (differential base, log chain) are kept.
///  4. Protected / manually locked backups are kept.
///  5. Only cataloged records are considered – files the product did not create are never seen here.
///  6. Records whose job has not finished all required destinations are never passed in (caller responsibility, asserted by Verification flags).
/// </summary>
public static class RetentionPlanner
{
    public static IReadOnlyList<RetentionDecision> Plan(IReadOnlyCollection<BackupRecord> databaseRecords, RetentionPolicy policy, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        var records = databaseRecords.Where(r => !r.IsDeleted).OrderByDescending(r => r.EndUtc).ToList();
        var reasons = records.ToDictionary(r => r.Id, _ => new List<string>());

        if (!policy.Enabled || policy.ApprovedUtc is null || !policy.HasAnyRule)
        {
            var why = !policy.Enabled ? "Retention policy is disabled" : policy.ApprovedUtc is null ? "Retention policy has not been approved" : "Retention policy has no rules";
            return records.Select(r => new RetentionDecision(r, true, new[] { why })).ToList();
        }

        var keep = new HashSet<Guid>();
        void Keep(BackupRecord r, string reason) { keep.Add(r.Id); reasons[r.Id].Add(reason); }

        foreach (var r in records.Where(r => r.Protected || r.ManualLock)) Keep(r, r.ManualLock ? "Manually locked" : "Protected");
        foreach (var r in records.Where(r => !IsComplete(r))) Keep(r, "Not fully verified yet – never deleted");

        var fulls = records.Where(r => r.BackupType == BackupType.Full).ToList(); // newest first
        var healthyFulls = fulls.Where(IsHealthy).ToList();
        if (healthyFulls.FirstOrDefault() is { } newestHealthy)
        {
            Keep(newestHealthy, "Newest healthy full backup (always kept)");
            // The current point-in-time chain (differentials and logs after the newest healthy full) is always kept.
            foreach (var r in records.Where(r => r.BackupType != BackupType.Full && r.EndUtc >= newestHealthy.StartUtc))
                Keep(r, "Part of the current recovery chain");
        }
        else foreach (var f in fulls) Keep(f, "No verified full backup exists – keeping all fulls");

        if (policy.KeepLastCount is > 0)
            foreach (var f in fulls.Take(policy.KeepLastCount.Value)) Keep(f, $"Within last {policy.KeepLastCount} backups");

        if (policy.KeepLastDays is > 0)
        {
            var cutoff = nowUtc.AddDays(-policy.KeepLastDays.Value);
            foreach (var r in records.Where(r => r.EndUtc >= cutoff)) Keep(r, $"Newer than {policy.KeepLastDays} days");
        }

        ApplyGfs(fulls, policy.KeepDaily, r => Local(r, tz).Date.ToString("yyyy-MM-dd"), "Daily", Keep);
        ApplyGfs(fulls, policy.KeepWeekly, r => { var d = Local(r, tz); return $"{ISOWeek.GetYear(d)}-W{ISOWeek.GetWeekOfYear(d):00}"; }, "Weekly", Keep);
        ApplyGfs(fulls, policy.KeepMonthly, r => Local(r, tz).ToString("yyyy-MM"), "Monthly", Keep);
        ApplyGfs(fulls, policy.KeepYearly, r => Local(r, tz).ToString("yyyy"), "Yearly", Keep);

        // Dependency closure: differential bases and log bridges of everything kept.
        var closure = BackupChainAnalyzer.ComputeDependencies(records, keep);
        foreach (var id in closure.Where(id => !keep.Contains(id)))
        {
            keep.Add(id);
            reasons[id].Add("Required by the backup chain of a kept backup");
        }

        return records.Select(r =>
        {
            var k = keep.Contains(r.Id);
            var list = reasons[r.Id];
            if (!k) list.Add("Outside every retention rule");
            return new RetentionDecision(r, k, list);
        }).ToList();
    }

    private static DateTime Local(BackupRecord r, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(r.EndUtc, tz).DateTime;

    private static void ApplyGfs(List<BackupRecord> fullsNewestFirst, int? count, Func<BackupRecord, string> bucket, string label, Action<BackupRecord, string> keep)
    {
        if (count is not > 0) return;
        var buckets = 0;
        string? last = null;
        foreach (var f in fullsNewestFirst.Where(IsHealthy))
        {
            var b = bucket(f);
            if (b == last) continue;
            last = b;
            if (++buckets > count) break;
            keep(f, $"{label} retention ({b})");
        }
    }

    public static bool IsHealthy(BackupRecord r) =>
        r.Verification.HasFlag(BackupVerificationState.BackupCreated)
        && (r.Verification.HasFlag(BackupVerificationState.BackupVerified) || r.Verification.HasFlag(BackupVerificationState.ArchiveVerified))
        && r.RestoreTest != RestoreTestResult.Failed;

    private static bool IsComplete(BackupRecord r) => r.Verification.HasFlag(BackupVerificationState.BackupCreated);

    /// <summary>
    /// Final guard used by the executor right before deleting a location: refuses if this is the last remaining
    /// healthy copy of the newest healthy full, or if the location was never cataloged by SkyNova.
    /// </summary>
    public static string? CanDeleteLocation(BackupRecord record, BackupLocation location, IReadOnlyCollection<BackupRecord> databaseRecords)
    {
        if (record.Protected || record.ManualLock) return "Backup is protected";
        if (location.BackupId != record.Id) return "Location does not belong to this backup";
        var liveLocations = record.Locations.Count(l => l.DeletedUtc is null && l.Status is TransferStatus.Completed or TransferStatus.Verified);
        var newestHealthy = databaseRecords.Where(r => !r.IsDeleted && r.BackupType == BackupType.Full && IsHealthy(r)).OrderByDescending(r => r.EndUtc).FirstOrDefault();
        if (newestHealthy?.Id == record.Id) return "Newest healthy full backup is never deleted";
        if (liveLocations <= 1 && !databaseRecords.Any(r => r.Id != record.Id && !r.IsDeleted && IsHealthy(r)))
            return "This is the last healthy copy of the database";
        return null;
    }
}
