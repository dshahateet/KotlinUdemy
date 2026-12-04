using SkyNova.Core.Chain;
using SkyNova.Core.Model;

namespace SkyNova.Core.Tests;

public class BackupChainAnalyzerTests
{
    internal static readonly DateTimeOffset T0 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    internal static BackupRecord Full(string name, decimal first, decimal last, decimal checkpoint, double endHours, bool copyOnly = false) => new()
    {
        FileName = name, BackupType = BackupType.Full, CopyOnly = copyOnly, FirstLsn = first, LastLsn = last, CheckpointLsn = checkpoint,
        StartUtc = T0.AddHours(endHours - 0.5), EndUtc = T0.AddHours(endHours), BackupSetGuid = Guid.NewGuid(),
    };

    internal static BackupRecord Diff(string name, BackupRecord @base, decimal first, decimal last, double endHours) => new()
    {
        FileName = name, BackupType = BackupType.Differential, FirstLsn = first, LastLsn = last, CheckpointLsn = first,
        DifferentialBaseLsn = @base.CheckpointLsn, DifferentialBaseGuid = @base.BackupSetGuid,
        StartUtc = T0.AddHours(endHours - 0.25), EndUtc = T0.AddHours(endHours),
    };

    internal static BackupRecord Log(string name, decimal first, decimal last, double endHours) => new()
    {
        FileName = name, BackupType = BackupType.Log, FirstLsn = first, LastLsn = last,
        StartUtc = T0.AddHours(endHours - 0.1), EndUtc = T0.AddHours(endHours),
    };

    // F1 (LSN 100..200, checkpoint 150) @1h, L1 100..250 @2h, D1 based on F1 (300..400) @6h, L2 250..500 @7h, L3 500..600 @8h
    private sealed record Chain(BackupRecord F1, BackupRecord L1, BackupRecord D1, BackupRecord L2, BackupRecord L3)
    {
        public List<BackupRecord> All => new() { F1, L1, D1, L2, L3 };
    }

    private static Chain Build()
    {
        var f1 = Full("F1", 100, 200, 150, 1);
        return new Chain(f1, Log("L1", 100, 250, 2), Diff("D1", f1, 300, 400, 6), Log("L2", 250, 500, 7), Log("L3", 500, 600, 8));
    }

    private static string Names(RestorePlan p) => string.Join(",", p.Sequence.Select(r => r.FileName));

    [Fact]
    public void Latest_restore_uses_full_newest_diff_and_following_logs()
    {
        var c = Build();
        var plan = BackupChainAnalyzer.BuildRestorePlan(c.All);
        Assert.True(plan.IsValid, plan.Error);
        Assert.Equal("F1,D1,L2,L3", Names(plan));
        Assert.Equal(c.L3.EndUtc, plan.RecoverableToUtc);
        Assert.Null(plan.StopAt);
    }

    [Fact]
    public void Latest_restore_picks_the_newest_differential()
    {
        var c = Build();
        var d2 = Diff("D2", c.F1, 550, 580, 7.9);
        var all = c.All; all.Add(d2);
        var plan = BackupChainAnalyzer.BuildRestorePlan(all);
        Assert.Equal("F1,D2,L3", Names(plan));
    }

    [Fact]
    public void Point_in_time_after_diff_uses_stopat_in_the_covering_log()
    {
        var c = Build();
        var pit = T0.AddHours(7.5);
        var plan = BackupChainAnalyzer.BuildRestorePlan(c.All, pit);
        Assert.True(plan.IsValid, plan.Error);
        Assert.Equal("F1,D1,L2,L3", Names(plan));
        Assert.Equal(pit.UtcDateTime, plan.StopAt);
        Assert.Equal(pit, plan.RecoverableToUtc);
    }

    [Fact]
    public void Point_in_time_before_diff_ignores_the_later_diff()
    {
        var c = Build();
        var pit = T0.AddHours(3);
        var plan = BackupChainAnalyzer.BuildRestorePlan(c.All, pit);
        Assert.True(plan.IsValid, plan.Error);
        Assert.Equal("F1,L1,L2", Names(plan));
        Assert.Equal(pit.UtcDateTime, plan.StopAt);
    }

    [Fact]
    public void Point_in_time_exactly_at_a_full_needs_no_logs()
    {
        var c = Build();
        var plan = BackupChainAnalyzer.BuildRestorePlan(c.All, c.F1.EndUtc);
        Assert.Equal("F1", Names(plan));
        Assert.Equal(c.F1.EndUtc, plan.RecoverableToUtc);
    }

    [Fact]
    public void Point_in_time_before_any_full_is_an_error()
    {
        var plan = BackupChainAnalyzer.BuildRestorePlan(Build().All, T0);
        Assert.False(plan.IsValid);
        Assert.Contains("before the requested point in time", plan.Error);
    }

    [Fact]
    public void No_full_is_an_error()
    {
        var c = Build();
        var plan = BackupChainAnalyzer.BuildRestorePlan(new[] { c.L1, c.L2, c.D1 });
        Assert.False(plan.IsValid);
        Assert.Equal("No full backup is available.", plan.Error);
    }

    [Fact]
    public void Log_gap_is_detected()
    {
        var c = Build();
        Assert.Empty(BackupChainAnalyzer.FindLogGaps(c.All));
        var gaps = BackupChainAnalyzer.FindLogGaps(new[] { c.F1, c.L1, c.L3 });
        var gap = Assert.Single(gaps);
        Assert.Contains("L1", gap);
        Assert.Contains("L3", gap);
    }

    [Fact]
    public void Deleted_logs_count_as_gaps()
    {
        var c = Build();
        c.L2.IsDeleted = true;
        Assert.Single(BackupChainAnalyzer.FindLogGaps(c.All));
    }

    [Fact]
    public void Broken_log_chain_makes_point_in_time_unreachable()
    {
        var c = Build();
        var plan = BackupChainAnalyzer.BuildRestorePlan(new[] { c.F1, c.L1, c.D1, c.L3 }, T0.AddHours(7.5));
        Assert.False(plan.IsValid);
        Assert.Contains("broken", plan.Error);
        Assert.NotEmpty(plan.Warnings);
    }

    [Fact]
    public void Broken_log_chain_latest_restore_stops_at_the_diff()
    {
        var c = Build();
        var plan = BackupChainAnalyzer.BuildRestorePlan(new[] { c.F1, c.L1, c.D1, c.L3 });
        Assert.True(plan.IsValid);
        Assert.Equal("F1,D1", Names(plan));
        Assert.Equal(c.D1.EndUtc, plan.RecoverableToUtc);
    }

    [Fact]
    public void Falls_back_to_an_older_full_when_newer_one_cannot_reach_the_point_in_time()
    {
        var c = Build();
        // A newer full (LSN 890..900) that no log follows; PIT 7.9h is only reachable from F1.
        var f2 = Full("F2", 890, 900, 895, 7.2);
        var all = c.All; all.Add(f2);
        var pit = T0.AddHours(7.9);
        var plan = BackupChainAnalyzer.BuildRestorePlan(all, pit);
        Assert.True(plan.IsValid, plan.Error);
        Assert.Equal("F1,D1,L2,L3", Names(plan));
        Assert.Equal(pit, plan.RecoverableToUtc);
        Assert.Contains(plan.Warnings, w => w.Contains("F2"));
    }

    [Fact]
    public void Copy_only_full_is_never_a_differential_base()
    {
        var copy = Full("C", 100, 200, 150, 1, copyOnly: true);
        var diff = new BackupRecord { BackupType = BackupType.Differential, DifferentialBaseLsn = 150 };
        Assert.False(BackupChainAnalyzer.IsDifferentialBase(copy, diff));

        var real = Full("F", 100, 200, 150, 0.5);
        Assert.True(BackupChainAnalyzer.IsDifferentialBase(real, diff));
        Assert.Same(real, BackupChainAnalyzer.FindDifferentialBase(new[] { copy, real }, diff));
    }

    [Fact]
    public void Diff_after_copy_only_full_is_based_on_the_real_full()
    {
        var c = Build();
        var copy = Full("COPY", 700, 710, 705, 9, copyOnly: true);
        var d2 = Diff("D2", c.F1, 720, 730, 10);
        var all = c.All; all.Add(copy); all.Add(d2);
        Assert.Same(c.F1, BackupChainAnalyzer.FindDifferentialBase(all, d2));
        // restoring latest starts from the copy-only full (newest), which has no diffs of its own
        var plan = BackupChainAnalyzer.BuildRestorePlan(all);
        Assert.Equal("COPY", plan.Sequence[0].FileName);
        Assert.DoesNotContain(plan.Sequence, r => r.FileName == "D2");
    }

    [Fact]
    public void Diff_base_guid_mismatch_is_not_a_base()
    {
        var full = Full("F", 100, 200, 150, 1);
        var diff = Diff("D", full, 300, 400, 2);
        diff.DifferentialBaseGuid = Guid.NewGuid();
        Assert.False(BackupChainAnalyzer.IsDifferentialBase(full, diff));
    }

    [Fact]
    public void Full_with_only_deleted_locations_is_not_used()
    {
        var c = Build();
        c.F1.Locations.Add(new BackupLocation { BackupId = c.F1.Id, Status = TransferStatus.Verified, DeletedUtc = T0 });
        var plan = BackupChainAnalyzer.BuildRestorePlan(c.All);
        Assert.False(plan.IsValid);

        c.F1.Locations.Add(new BackupLocation { BackupId = c.F1.Id, Status = TransferStatus.Completed });
        Assert.True(BackupChainAnalyzer.BuildRestorePlan(c.All).IsValid);
    }

    [Fact]
    public void Failed_transfer_location_is_not_usable()
    {
        var c = Build();
        c.F1.Locations.Add(new BackupLocation { BackupId = c.F1.Id, Status = TransferStatus.Failed });
        Assert.False(BackupChainAnalyzer.BuildRestorePlan(c.All).IsValid);
    }

    [Fact]
    public void Forced_full_is_honoured()
    {
        var c = Build();
        var f2 = Full("F2", 600, 610, 605, 9);
        var all = c.All; all.Add(f2);
        Assert.Equal("F2", BackupChainAnalyzer.BuildRestorePlan(all).Sequence[0].FileName);
        Assert.Equal("F1,D1,L2,L3", Names(BackupChainAnalyzer.BuildRestorePlan(all, forceFullId: c.F1.Id)));
    }

    [Fact]
    public void ComputeDependencies_kept_diff_keeps_its_full()
    {
        var c = Build();
        var req = BackupChainAnalyzer.ComputeDependencies(c.All, new HashSet<Guid> { c.D1.Id });
        Assert.Equal(new HashSet<Guid> { c.D1.Id, c.F1.Id }, req);
    }

    [Fact]
    public void ComputeDependencies_kept_log_keeps_full_and_bridging_logs()
    {
        var c = Build();
        var req = BackupChainAnalyzer.ComputeDependencies(c.All, new HashSet<Guid> { c.L3.Id });
        Assert.Equal(new HashSet<Guid> { c.F1.Id, c.L1.Id, c.L2.Id, c.L3.Id }, req);
        Assert.DoesNotContain(c.D1.Id, req);
    }

    [Fact]
    public void ComputeDependencies_kept_full_needs_nothing_else()
    {
        var c = Build();
        Assert.Equal(new HashSet<Guid> { c.F1.Id }, BackupChainAnalyzer.ComputeDependencies(c.All, new HashSet<Guid> { c.F1.Id }));
    }
}
