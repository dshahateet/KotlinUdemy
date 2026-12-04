using SkyNova.Core.Model;
using SkyNova.Core.Retention;

namespace SkyNova.Core.Tests;

public class RetentionPlannerTests
{
    private static readonly DateTimeOffset Day0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private const BackupVerificationState Healthy = BackupVerificationState.BackupCreated | BackupVerificationState.BackupVerified;

    private static BackupRecord Full(int day, double hour = 1, BackupVerificationState v = Healthy, bool copyOnly = false) => new()
    {
        FileName = $"F{day}" + (hour != 1 ? $"@{hour}" : ""), BackupType = BackupType.Full, CopyOnly = copyOnly,
        FirstLsn = day * 1000 + (decimal)hour, LastLsn = day * 1000 + 10 + (decimal)hour, CheckpointLsn = day * 1000 + 5 + (decimal)hour,
        StartUtc = Day0.AddDays(day).AddHours(hour - 0.5), EndUtc = Day0.AddDays(day).AddHours(hour), Verification = v,
    };

    private static BackupRecord Log(int day) => new()
    {
        FileName = $"L{day}", BackupType = BackupType.Log, FirstLsn = day * 1000 + 20, LastLsn = day * 1000 + 500,
        StartUtc = Day0.AddDays(day).AddHours(12.9), EndUtc = Day0.AddDays(day).AddHours(13), Verification = Healthy,
    };

    private static RetentionPolicy Approved(Action<RetentionPolicy> configure)
    {
        var p = new RetentionPolicy { Enabled = true, ApprovedUtc = Day0, ApprovedBy = "admin" };
        configure(p);
        return p;
    }

    private static List<BackupRecord> TenDays()
    {
        var list = new List<BackupRecord>();
        for (var d = 1; d <= 10; d++) { list.Add(Full(d)); list.Add(Log(d)); }
        return list;
    }

    private static DateTimeOffset Now => Day0.AddDays(10).AddHours(23);

    private static string[] KeptNames(IEnumerable<RetentionDecision> decisions) => decisions.Where(d => d.Keep).Select(d => d.Record.FileName).OrderBy(n => n).ToArray();

    [Fact]
    public void Disabled_policy_keeps_everything()
    {
        var records = TenDays();
        var policy = new RetentionPolicy { Enabled = false, ApprovedUtc = Day0, KeepLastCount = 1 };
        var decisions = RetentionPlanner.Plan(records, policy, Now, TimeZoneInfo.Utc);
        Assert.Equal(records.Count, decisions.Count);
        Assert.All(decisions, d => { Assert.True(d.Keep); Assert.Contains("disabled", d.Reasons.Single()); });
    }

    [Fact]
    public void Unapproved_policy_keeps_everything()
    {
        var policy = new RetentionPolicy { Enabled = true, ApprovedUtc = null, KeepLastCount = 1 };
        var decisions = RetentionPlanner.Plan(TenDays(), policy, Now, TimeZoneInfo.Utc);
        Assert.All(decisions, d => { Assert.True(d.Keep); Assert.Contains("approved", d.Reasons.Single()); });
    }

    [Fact]
    public void Policy_without_rules_keeps_everything()
    {
        var decisions = RetentionPlanner.Plan(TenDays(), Approved(_ => { }), Now, TimeZoneInfo.Utc);
        Assert.All(decisions, d => Assert.True(d.Keep));
    }

    [Fact]
    public void Already_deleted_records_are_not_returned()
    {
        var records = TenDays();
        records[0].IsDeleted = true;
        var decisions = RetentionPlanner.Plan(records, Approved(p => p.KeepLastCount = 1), Now, TimeZoneInfo.Utc);
        Assert.DoesNotContain(decisions, d => d.Record.Id == records[0].Id);
    }

    [Fact]
    public void KeepLastCount_keeps_newest_fulls_and_current_chain()
    {
        var decisions = RetentionPlanner.Plan(TenDays(), Approved(p => p.KeepLastCount = 3), Now, TimeZoneInfo.Utc);
        Assert.Equal(new[] { "F10", "F8", "F9", "L10" }, KeptNames(decisions));
        Assert.All(decisions.Where(d => !d.Keep), d => Assert.Contains("Outside every retention rule", d.Reasons));
    }

    [Fact]
    public void Newest_healthy_full_and_its_chain_are_kept_even_if_newer_full_is_unhealthy()
    {
        var records = TenDays();
        var broken = Full(11, v: BackupVerificationState.BackupCreated); // created, never verified
        var failedRestore = Full(12); failedRestore.RestoreTest = RestoreTestResult.Failed;
        records.Add(broken); records.Add(failedRestore);
        var decisions = RetentionPlanner.Plan(records, Approved(p => p.KeepLastCount = 1), Day0.AddDays(13), TimeZoneInfo.Utc);
        var kept = KeptNames(decisions);
        Assert.Contains("F10", kept);   // newest *healthy* full
        Assert.Contains("L10", kept);   // chain after it
        Assert.Contains("F12", kept);   // last count
        Assert.DoesNotContain("F9", kept);
        Assert.Contains(decisions, d => d.Record.FileName == "F10" && d.Reasons.Any(r => r.Contains("Newest healthy full")));
    }

    [Fact]
    public void When_no_full_is_healthy_all_fulls_are_kept()
    {
        var records = Enumerable.Range(1, 5).Select(d => Full(d, v: BackupVerificationState.BackupCreated)).ToList();
        var decisions = RetentionPlanner.Plan(records, Approved(p => p.KeepLastCount = 1), Now, TimeZoneInfo.Utc);
        Assert.All(decisions, d => Assert.True(d.Keep));
    }

    [Fact]
    public void Incomplete_records_are_never_deleted()
    {
        var records = TenDays();
        var incomplete = Full(2, hour: 5, v: BackupVerificationState.None);
        records.Add(incomplete);
        var decisions = RetentionPlanner.Plan(records, Approved(p => p.KeepLastCount = 1), Now, TimeZoneInfo.Utc);
        Assert.True(decisions.Single(d => d.Record.Id == incomplete.Id).Keep);
    }

    [Fact]
    public void ManualLock_and_Protected_are_kept()
    {
        var records = TenDays();
        records.Single(r => r.FileName == "F1").ManualLock = true;
        records.Single(r => r.FileName == "F2").Protected = true;
        var decisions = RetentionPlanner.Plan(records, Approved(p => p.KeepLastCount = 1), Now, TimeZoneInfo.Utc);
        var kept = KeptNames(decisions);
        Assert.Contains("F1", kept);
        Assert.Contains("F2", kept);
        Assert.DoesNotContain("F3", kept);
        Assert.Contains("Manually locked", decisions.Single(d => d.Record.FileName == "F1").Reasons);
        Assert.Contains("Protected", decisions.Single(d => d.Record.FileName == "F2").Reasons);
    }

    [Fact]
    public void Locked_log_keeps_its_base_full_and_bridging_logs()
    {
        var records = TenDays();
        records.Single(r => r.FileName == "L3").ManualLock = true;
        var decisions = RetentionPlanner.Plan(records, Approved(p => p.KeepLastCount = 1), Now, TimeZoneInfo.Utc);
        var kept = KeptNames(decisions);
        Assert.Contains("F3", kept);
        Assert.Contains("L3", kept);
        Assert.Contains(decisions, d => d.Record.FileName == "F3" && d.Reasons.Contains("Required by the backup chain of a kept backup"));
    }

    [Fact]
    public void KeepLastDays_keeps_everything_newer_than_cutoff()
    {
        var decisions = RetentionPlanner.Plan(TenDays(), Approved(p => p.KeepLastDays = 3), Now, TimeZoneInfo.Utc);
        // cutoff = day 7 23:00 -> F8, L8, F9, L9, F10, L10
        Assert.Equal(new[] { "F10", "F8", "F9", "L10", "L8", "L9" }, KeptNames(decisions));
    }

    [Fact]
    public void Gfs_daily_keeps_one_full_per_day()
    {
        var records = new List<BackupRecord>();
        for (var d = 1; d <= 5; d++) { records.Add(Full(d, 1)); records.Add(Full(d, 13)); }
        var decisions = RetentionPlanner.Plan(records, Approved(p => p.KeepDaily = 3), Day0.AddDays(6), TimeZoneInfo.Utc);
        // newest of each of the 3 newest days
        Assert.Equal(new[] { "F3@13", "F4@13", "F5@13" }, KeptNames(decisions));
    }

    [Fact]
    public void Gfs_monthly_and_yearly()
    {
        var records = new List<BackupRecord>();
        // one full on the 1st of each month Jan 2025 .. Nov 2026 (23 months)
        for (var m = 0; m < 23; m++)
        {
            var end = new DateTimeOffset(2025, 1, 1, 2, 0, 0, TimeSpan.Zero).AddMonths(m);
            records.Add(new BackupRecord { FileName = end.ToString("yyyy-MM"), BackupType = BackupType.Full, StartUtc = end.AddHours(-1), EndUtc = end, Verification = Healthy });
        }
        var monthly = RetentionPlanner.Plan(records, Approved(p => p.KeepMonthly = 3), Day0.AddDays(30), TimeZoneInfo.Utc);
        Assert.Equal(new[] { "2026-09", "2026-10", "2026-11" }, KeptNames(monthly));

        var yearly = RetentionPlanner.Plan(records, Approved(p => p.KeepYearly = 2), Day0.AddDays(30), TimeZoneInfo.Utc);
        // newest full of 2026 and newest full of 2025
        Assert.Equal(new[] { "2025-12", "2026-11" }, KeptNames(yearly));
    }

    [Fact]
    public void Gfs_weekly_uses_iso_weeks()
    {
        var records = Enumerable.Range(1, 21).Select(d => Full(d)).ToList(); // Nov 2 .. Nov 22 2026
        var decisions = RetentionPlanner.Plan(records, Approved(p => p.KeepWeekly = 2), Day0.AddDays(22), TimeZoneInfo.Utc);
        // Nov 22 2026 is a Sunday (end of ISO week 47); Nov 15 is the Sunday of week 46.
        Assert.Equal(new[] { "F14", "F21" }, KeptNames(decisions));
    }

    [Fact]
    public void Differential_in_current_chain_keeps_its_older_base_full()
    {
        // Newest healthy full is copy-only; the differential taken after it is based on an older full.
        var baseFull = Full(1);
        var middle = Full(2);
        var copy = Full(3, copyOnly: true);
        var diff = new BackupRecord
        {
            FileName = "D", BackupType = BackupType.Differential, DifferentialBaseLsn = baseFull.CheckpointLsn,
            FirstLsn = 3100, LastLsn = 3200, StartUtc = Day0.AddDays(3).AddHours(5), EndUtc = Day0.AddDays(3).AddHours(6), Verification = Healthy,
        };
        var decisions = RetentionPlanner.Plan(new[] { baseFull, middle, copy, diff }, Approved(p => p.KeepLastCount = 1), Day0.AddDays(4), TimeZoneInfo.Utc);
        Assert.Equal(new[] { "D", "F1", "F3" }, KeptNames(decisions));
        Assert.Contains("Required by the backup chain of a kept backup", decisions.Single(d => d.Record.FileName == "F1").Reasons);
    }

    // ---------------- CanDeleteLocation ----------------

    private static BackupLocation Loc(BackupRecord r, TransferStatus s = TransferStatus.Verified)
    {
        var l = new BackupLocation { BackupId = r.Id, Status = s };
        r.Locations.Add(l);
        return l;
    }

    [Fact]
    public void CanDeleteLocation_allows_old_full_with_newer_healthy_copy()
    {
        var old = Full(1); var newer = Full(2);
        var loc = Loc(old); Loc(newer);
        Assert.Null(RetentionPlanner.CanDeleteLocation(old, loc, new[] { old, newer }));
    }

    [Fact]
    public void CanDeleteLocation_vetoes_protected_and_locked()
    {
        var old = Full(1); var newer = Full(2);
        var loc = Loc(old); Loc(newer);
        old.Protected = true;
        Assert.NotNull(RetentionPlanner.CanDeleteLocation(old, loc, new[] { old, newer }));
        old.Protected = false; old.ManualLock = true;
        Assert.NotNull(RetentionPlanner.CanDeleteLocation(old, loc, new[] { old, newer }));
    }

    [Fact]
    public void CanDeleteLocation_vetoes_foreign_location()
    {
        var old = Full(1); var newer = Full(2);
        var foreign = Loc(newer);
        Assert.Equal("Location does not belong to this backup", RetentionPlanner.CanDeleteLocation(old, foreign, new[] { old, newer }));
    }

    [Fact]
    public void CanDeleteLocation_vetoes_newest_healthy_full_even_with_several_copies()
    {
        var old = Full(1); var newest = Full(2);
        var a = Loc(newest); Loc(newest);
        Assert.Equal("Newest healthy full backup is never deleted", RetentionPlanner.CanDeleteLocation(newest, a, new[] { old, newest }));
    }

    [Fact]
    public void CanDeleteLocation_vetoes_last_healthy_copy_of_database()
    {
        // Only healthy record is a log... the record being deleted is an unverified full with one location and nothing else healthy.
        var lonely = Full(1, v: BackupVerificationState.BackupCreated);
        var loc = Loc(lonely);
        Assert.Equal("This is the last healthy copy of the database", RetentionPlanner.CanDeleteLocation(lonely, loc, new[] { lonely }));
    }

    [Fact]
    public void IsHealthy_rules()
    {
        Assert.True(RetentionPlanner.IsHealthy(Full(1)));
        Assert.True(RetentionPlanner.IsHealthy(Full(1, v: BackupVerificationState.BackupCreated | BackupVerificationState.ArchiveVerified)));
        Assert.False(RetentionPlanner.IsHealthy(Full(1, v: BackupVerificationState.BackupCreated)));
        Assert.False(RetentionPlanner.IsHealthy(Full(1, v: BackupVerificationState.BackupVerified)));
        var failed = Full(1); failed.RestoreTest = RestoreTestResult.Failed;
        Assert.False(RetentionPlanner.IsHealthy(failed));
    }
}
