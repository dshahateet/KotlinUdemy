using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Data.Tests;

public sealed class RepositoryTests : IAsyncLifetime
{
    private readonly TempDatabase _t = new();
    public ValueTask InitializeAsync() => _t.InitializeAsync();
    public ValueTask DisposeAsync() => _t.DisposeAsync();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);

    // ---------------- servers ----------------

    private static SqlServerRegistration Server(string name) => new()
    {
        DisplayName = name, ServerName = name.ToLowerInvariant() + ".corp", InstanceName = "SQL2022", Port = 1433,
        AuthMode = SqlAuthMode.SqlServer, Username = "backup", PasswordSecretRef = "secret:" + name, Encrypt = SqlEncryptMode.Strict,
        StagingMode = StagingMode.ServerLocalFolderWithShare, ServerBackupFolder = @"D:\Stage", CenterAccessFolder = @"\\srv\stage$",
    };

    [Fact]
    public async Task Servers_round_trip_update_order_and_delete()
    {
        var repo = new ServerRepository(_t.Db);
        var b = Server("Bravo"); var a = Server("alpha");
        await repo.UpsertAsync(b, Ct);
        await repo.UpsertAsync(a, Ct);

        var loaded = await repo.GetAsync(b.Id, Ct);
        Assert.NotNull(loaded);
        Assert.Equal(b.DataSource, loaded.DataSource);
        Assert.Equal(SqlAuthMode.SqlServer, loaded.AuthMode);
        Assert.Equal(SqlEncryptMode.Strict, loaded.Encrypt);
        Assert.Equal(StagingMode.ServerLocalFolderWithShare, loaded.StagingMode);
        Assert.Equal(@"\\srv\stage$", loaded.CenterAccessFolder);
        Assert.Equal("secret:Bravo", loaded.PasswordSecretRef);

        Assert.Equal(new[] { "alpha", "Bravo" }, (await repo.GetAllAsync(Ct)).Select(s => s.DisplayName)); // case-insensitive order

        b.DisplayName = "Charlie"; b.Enabled = false;
        await repo.UpsertAsync(b, Ct);
        var updated = await repo.GetAsync(b.Id, Ct);
        Assert.Equal("Charlie", updated!.DisplayName);
        Assert.False(updated.Enabled);
        Assert.Equal(2, (await repo.GetAllAsync(Ct)).Count);

        await repo.DeleteAsync(b.Id, Ct);
        Assert.Null(await repo.GetAsync(b.Id, Ct));
        Assert.Single(await repo.GetAllAsync(Ct));
    }

    [Fact]
    public async Task Snapshots_round_trip_and_cascade_with_server()
    {
        var repo = new ServerRepository(_t.Db);
        var s = Server("S1");
        await repo.UpsertAsync(s, Ct);
        var snap = new ServerSnapshot { ServerId = s.Id, Status = ServerStatus.Online, ProductVersion = "16.0.4135.4", MajorVersion = 16, LatencyMs = 3.5, CheckedUtc = T0 };
        await repo.SaveSnapshotAsync(snap, Ct);
        snap.Status = ServerStatus.Degraded; snap.LastError = "slow";
        await repo.SaveSnapshotAsync(snap, Ct); // upsert

        var loaded = await repo.GetSnapshotAsync(s.Id, Ct);
        Assert.Equal(ServerStatus.Degraded, loaded!.Status);
        Assert.Equal("slow", loaded.LastError);
        Assert.Equal(T0, loaded.CheckedUtc);
        Assert.Single(await repo.GetSnapshotsAsync(Ct));

        await repo.DeleteAsync(s.Id, Ct);
        Assert.Null(await repo.GetSnapshotAsync(s.Id, Ct));
    }

    [Fact]
    public async Task Databases_are_replaced_and_missing_ones_flagged_not_deleted()
    {
        var repo = new ServerRepository(_t.Db);
        var s = Server("S1"); var other = Server("S2");
        await repo.UpsertAsync(s, Ct); await repo.UpsertAsync(other, Ct);

        await repo.ReplaceDatabasesAsync(s.Id, new[] { new DatabaseInfo { Name = "Sales", DataSizeBytes = 100 }, new DatabaseInfo { Name = "hr" } }, Ct);
        await repo.ReplaceDatabasesAsync(other.Id, new[] { new DatabaseInfo { Name = "Other" } }, Ct);
        await repo.ReplaceDatabasesAsync(s.Id, new[] { new DatabaseInfo { Name = "SALES", DataSizeBytes = 200 } }, Ct); // same db, other case

        var dbs = await repo.GetDatabasesAsync(s.Id, Ct);
        Assert.Equal(2, dbs.Count);
        var sales = dbs.Single(d => d.Name.Equals("sales", StringComparison.OrdinalIgnoreCase));
        Assert.True(sales.ExistsOnServer);
        Assert.Equal(200, sales.DataSizeBytes);
        Assert.Equal(s.Id, sales.ServerId);
        var hr = dbs.Single(d => d.Name == "hr");
        Assert.False(hr.ExistsOnServer); // history must survive

        Assert.Equal(3, (await repo.GetDatabasesAsync(null, Ct)).Count);
        Assert.Single(await repo.GetDatabasesAsync(other.Id, Ct));
    }

    [Fact]
    public async Task Database_settings_upsert_and_delete_with_server()
    {
        var repo = new ServerRepository(_t.Db);
        var s = Server("S1");
        await repo.UpsertAsync(s, Ct);
        var plan = Guid.NewGuid();
        await repo.UpsertDatabaseSettingsAsync(new DatabaseSettings { ServerId = s.Id, DatabaseName = "Sales", BackupEnabled = true }, Ct);
        await repo.UpsertDatabaseSettingsAsync(new DatabaseSettings { ServerId = s.Id, DatabaseName = "sales", BackupEnabled = false, AssignedPlanId = plan, Notes = "n" }, Ct);
        var all = await repo.GetDatabaseSettingsAsync(Ct);
        var only = Assert.Single(all);
        Assert.False(only.BackupEnabled);
        Assert.Equal(plan, only.AssignedPlanId);

        await repo.DeleteAsync(s.Id, Ct);
        Assert.Empty(await repo.GetDatabaseSettingsAsync(Ct));
    }

    // ---------------- plans ----------------

    [Fact]
    public async Task Plans_round_trip_nested_configuration()
    {
        var repo = new PlanRepository(_t.Db);
        var plan = new BackupPlan
        {
            Name = "Nightly", TimeZoneId = "Europe/Berlin", Priority = 2, ChainImpactAcknowledged = true, RpoOverride = TimeSpan.FromHours(6),
            Targets = { new PlanTarget { ServerId = Guid.NewGuid(), IncludedDatabases = { "Sales" }, ExcludedDatabases = { "tempdb" } } },
            Schedules =
            {
                new ScheduleRule { Kind = ScheduleKind.Monthly, DaysOfMonth = { 0, 15 }, TimesOfDay = new() { new TimeOnly(1, 30) }, BackupType = BackupType.Full, CopyOnly = false },
                new ScheduleRule { Kind = ScheduleKind.EveryMinutes, Interval = 15, BackupType = BackupType.Log, WindowStart = new TimeOnly(6, 0), WindowEnd = new TimeOnly(22, 0), StartDate = new DateOnly(2026, 12, 1) },
            },
            Compression = { Format = ArchiveFormat.Zstd, Level = CompressionLevel.High, MinimumAdditionalSavingsPercent = 7.5 },
            Encryption = { EncryptArchive = true, KeyId = "key-1" },
            Destinations = { new PlanDestination { DestinationId = Guid.NewGuid(), IsPrimary = true, Role = DestinationRole.Optional } },
            Retention = { Enabled = true, ApprovedUtc = T0, KeepLastCount = 7, KeepMonthly = 12 },
            Retry = { MaxAttempts = 9, InitialDelay = TimeSpan.FromSeconds(30) },
            MaintenanceWindow = new MaintenanceWindow { Start = new TimeOnly(22, 0), End = new TimeOnly(5, 0), Days = { DayOfWeek.Saturday } },
            MissedRunPolicy = MissedRunPolicy.AlwaysRunOnce,
        };
        await repo.UpsertAsync(plan, Ct);
        var l = await repo.GetAsync(plan.Id, Ct);
        Assert.NotNull(l);
        Assert.Equal("Nightly", l.Name);
        Assert.Equal("Europe/Berlin", l.TimeZoneId);
        Assert.Equal(TimeSpan.FromHours(6), l.RpoOverride);
        Assert.Equal(new[] { "Sales" }, l.Targets.Single().IncludedDatabases);
        Assert.Equal(2, l.Schedules.Count);
        Assert.Equal(new[] { 0, 15 }, l.Schedules[0].DaysOfMonth);
        Assert.Equal(new TimeOnly(1, 30), l.Schedules[0].TimesOfDay.Single());
        Assert.False(l.Schedules[0].CopyOnly);
        Assert.Equal(plan.Schedules[0].Id, l.Schedules[0].Id);
        Assert.Equal(new[] { new TimeOnly(8, 0) }, l.Schedules[1].TimesOfDay); // default list is replaced, not appended to
        Assert.Equal(BackupType.Log, l.Schedules[1].BackupType);
        Assert.Equal(new TimeOnly(22, 0), l.Schedules[1].WindowEnd);
        Assert.Equal(new DateOnly(2026, 12, 1), l.Schedules[1].StartDate);
        Assert.Equal(ArchiveFormat.Zstd, l.Compression.Format);
        Assert.Equal(7.5, l.Compression.MinimumAdditionalSavingsPercent);
        Assert.Equal("key-1", l.Encryption.KeyId);
        Assert.Equal(DestinationRole.Optional, l.Destinations.Single().Role);
        Assert.Equal(T0, l.Retention.ApprovedUtc);
        Assert.Equal(12, l.Retention.KeepMonthly);
        Assert.Equal(TimeSpan.FromSeconds(30), l.Retry.InitialDelay);
        Assert.Equal(new[] { DayOfWeek.Saturday }, l.MaintenanceWindow!.Days);
        Assert.Equal(MissedRunPolicy.AlwaysRunOnce, l.MissedRunPolicy);

        plan.Name = "Renamed";
        await repo.UpsertAsync(plan, Ct);
        Assert.Equal("Renamed", Assert.Single(await repo.GetAllAsync(Ct)).Name);
        await repo.DeleteAsync(plan.Id, Ct);
        Assert.Empty(await repo.GetAllAsync(Ct));
        Assert.Null(await repo.GetAsync(plan.Id, Ct));
    }

    // ---------------- destinations + cloud accounts ----------------

    [Fact]
    public async Task Destinations_and_cloud_accounts_round_trip()
    {
        var repo = new DestinationRepository(_t.Db);
        var account = new CloudAccount { Provider = DestinationKind.OneDrive, DisplayName = "Ops", Tenant = "organizations", ClientId = "cid", TokenSecretRef = "tok" };
        await repo.UpsertCloudAccountAsync(account, Ct);
        var usb = new StorageDestination { Name = "usb", Kind = DestinationKind.Usb, VolumeId = @"\\?\Volume{abc}\", OfflineRotation = true, Retention = new RetentionPolicy { KeepLastCount = 3 } };
        var cloud = new StorageDestination { Name = "Cloud", Kind = DestinationKind.OneDrive, CloudAccountId = account.Id, RemoteFolderPath = "/Backups" };
        await repo.UpsertAsync(usb, Ct);
        await repo.UpsertAsync(cloud, Ct);

        Assert.Equal(new[] { "Cloud", "usb" }, (await repo.GetAllAsync(Ct)).Select(d => d.Name));
        var lu = await repo.GetAsync(usb.Id, Ct);
        Assert.Equal(DestinationKind.Usb, lu!.Kind);
        Assert.Equal(@"\\?\Volume{abc}\", lu.VolumeId);
        Assert.True(lu.OfflineRotation);
        Assert.Equal(3, lu.Retention!.KeepLastCount);
        Assert.Equal(account.Id, (await repo.GetAsync(cloud.Id, Ct))!.CloudAccountId);

        var la = await repo.GetCloudAccountAsync(account.Id, Ct);
        Assert.Equal("organizations", la!.Tenant);
        Assert.Equal(DestinationKind.OneDrive, la.Provider);
        account.LastAuthError = "expired";
        await repo.UpsertCloudAccountAsync(account, Ct);
        Assert.Equal("expired", Assert.Single(await repo.GetCloudAccountsAsync(Ct)).LastAuthError);

        await repo.DeleteAsync(usb.Id, Ct);
        await repo.DeleteCloudAccountAsync(account.Id, Ct);
        Assert.Single(await repo.GetAllAsync(Ct));
        Assert.Null(await repo.GetCloudAccountAsync(account.Id, Ct));
        Assert.Empty(await repo.GetCloudAccountsAsync(Ct));
    }

    // ---------------- jobs ----------------

    private static BackupJob Job(Guid plan, Guid rule, Guid server, string db, DateTimeOffset? scheduledFor, DateTimeOffset? created = null) => new()
    {
        PlanId = plan, ScheduleRuleId = rule, ServerId = server, DatabaseName = db, ScheduledForUtc = scheduledFor,
        BackupType = BackupType.Full, CreatedUtc = created ?? T0,
    };

    [Fact]
    public async Task TryInsert_deduplicates_the_same_scheduled_occurrence()
    {
        var repo = new JobRepository(_t.Db);
        Guid plan = Guid.NewGuid(), rule = Guid.NewGuid(), server = Guid.NewGuid();

        Assert.True(await repo.TryInsertAsync(Job(plan, rule, server, "Sales", T0), Ct));
        // same occurrence, new job id (e.g. scheduler re-evaluated after a restart) -> refused
        Assert.False(await repo.TryInsertAsync(Job(plan, rule, server, "Sales", T0), Ct));
        // database name comparison is case-insensitive
        Assert.False(await repo.TryInsertAsync(Job(plan, rule, server, "SALES", T0), Ct));
        // a different occurrence / database / rule is a different job
        Assert.True(await repo.TryInsertAsync(Job(plan, rule, server, "Sales", T0.AddHours(1)), Ct));
        Assert.True(await repo.TryInsertAsync(Job(plan, rule, server, "HR", T0), Ct));
        Assert.True(await repo.TryInsertAsync(Job(plan, Guid.NewGuid(), server, "Sales", T0), Ct));
        // same job id twice -> refused
        var j = Job(plan, rule, server, "X", T0);
        Assert.True(await repo.TryInsertAsync(j, Ct));
        Assert.False(await repo.TryInsertAsync(j, Ct));

        Assert.Equal(5, (await repo.GetRecentAsync(100, null, Ct)).Count);
    }

    [Fact]
    public async Task Manual_jobs_without_occurrence_are_never_deduplicated()
    {
        var repo = new JobRepository(_t.Db);
        var server = Guid.NewGuid();
        Assert.True(await repo.TryInsertAsync(new BackupJob { ServerId = server, DatabaseName = "Sales", IsManual = true }, Ct));
        Assert.True(await repo.TryInsertAsync(new BackupJob { ServerId = server, DatabaseName = "Sales", IsManual = true }, Ct));
    }

    [Fact]
    public async Task Job_update_active_and_query()
    {
        var repo = new JobRepository(_t.Db);
        var server = Guid.NewGuid(); var other = Guid.NewGuid();
        var low = new BackupJob { ServerId = server, DatabaseName = "Sales", Priority = 9, CreatedUtc = T0 };
        var high = new BackupJob { ServerId = server, DatabaseName = "SalesArchive", Priority = 1, CreatedUtc = T0.AddMinutes(1) };
        var done = new BackupJob { ServerId = other, DatabaseName = "HR", CreatedUtc = T0.AddMinutes(2) };
        foreach (var j in new[] { low, high, done }) Assert.True(await repo.TryInsertAsync(j, Ct));

        done.Status = JobStatus.Completed; done.Stage = JobStage.Done; done.FinishedUtc = T0.AddMinutes(30);
        done.Verification = BackupVerificationState.BackupCreated | BackupVerificationState.BackupVerified;
        done.ArtifactSha256 = "abc";
        await repo.UpdateAsync(done, Ct);

        var loaded = await repo.GetAsync(done.Id, Ct);
        Assert.Equal(JobStatus.Completed, loaded!.Status);
        Assert.Equal(JobStage.Done, loaded.Stage);
        Assert.Equal(T0.AddMinutes(30), loaded.FinishedUtc);
        Assert.Equal(BackupVerificationState.BackupCreated | BackupVerificationState.BackupVerified, loaded.Verification);
        Assert.Equal("abc", loaded.ArtifactSha256);

        // active: queued only, ordered by priority
        Assert.Equal(new[] { high.Id, low.Id }, (await repo.GetActiveAsync(Ct)).Select(j => j.Id));

        Assert.Equal(new[] { done.Id, high.Id, low.Id }, (await repo.GetRecentAsync(10, null, Ct)).Select(j => j.Id));
        Assert.Equal(new[] { done.Id, high.Id }, (await repo.GetRecentAsync(10, T0.AddMinutes(1), Ct)).Select(j => j.Id));
        Assert.Single(await repo.GetRecentAsync(1, null, Ct));

        Assert.Equal(2, (await repo.QueryAsync(new JobQuery { ServerId = server }, Ct)).Count);
        Assert.Equal(2, (await repo.QueryAsync(new JobQuery { DatabaseName = "sales" }, Ct)).Count); // LIKE, case-insensitive
        Assert.Equal(done.Id, Assert.Single(await repo.QueryAsync(new JobQuery { Statuses = new[] { JobStatus.Completed, JobStatus.Failed } }, Ct)).Id);
        Assert.Equal(high.Id, Assert.Single(await repo.QueryAsync(new JobQuery { FromUtc = T0.AddSeconds(30), ToUtc = T0.AddMinutes(1.5) }, Ct)).Id);
        Assert.Single(await repo.QueryAsync(new JobQuery { Take = 1 }, Ct));
        Assert.Null(await repo.GetAsync(Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task Transfers_and_pending_transfers()
    {
        var repo = new JobRepository(_t.Db);
        var job = new BackupJob { ServerId = Guid.NewGuid(), DatabaseName = "Sales" };
        await repo.TryInsertAsync(job, Ct);
        var pending = new JobTransfer { JobId = job.Id, DestinationId = Guid.NewGuid(), Status = TransferStatus.Pending };
        var waiting = new JobTransfer { JobId = job.Id, DestinationId = Guid.NewGuid(), Status = TransferStatus.WaitingForDevice };
        var verified = new JobTransfer { JobId = job.Id, DestinationId = Guid.NewGuid(), Status = TransferStatus.Verified, BytesTransferred = 42 };
        foreach (var t in new[] { pending, waiting, verified }) await repo.UpsertTransferAsync(t, Ct);

        Assert.Equal(3, (await repo.GetTransfersAsync(job.Id, Ct)).Count);
        Assert.Equal(new[] { pending.Id, waiting.Id }.OrderBy(x => x), (await repo.GetPendingTransfersAsync(Ct)).Select(t => t.Id).OrderBy(x => x));

        pending.Status = TransferStatus.Failed; pending.ErrorMessage = "disk full"; pending.Attempt = 3;
        await repo.UpsertTransferAsync(pending, Ct);
        Assert.Equal(waiting.Id, Assert.Single(await repo.GetPendingTransfersAsync(Ct)).Id);
        var reloaded = (await repo.GetTransfersAsync(job.Id, Ct)).Single(t => t.Id == pending.Id);
        Assert.Equal("disk full", reloaded.ErrorMessage);
        Assert.Equal(3, reloaded.Attempt);
        Assert.Equal(42, (await repo.GetTransfersAsync(job.Id, Ct)).Single(t => t.Id == verified.Id).BytesTransferred);
        Assert.Empty(await repo.GetTransfersAsync(Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task Transfer_requires_existing_job()
    {
        var repo = new JobRepository(_t.Db);
        await Assert.ThrowsAnyAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            repo.UpsertTransferAsync(new JobTransfer { JobId = Guid.NewGuid(), DestinationId = Guid.NewGuid() }, Ct));
    }

    [Fact]
    public async Task Job_log_appends_in_order()
    {
        var repo = new JobRepository(_t.Db);
        var jobId = Guid.NewGuid();
        await repo.AppendLogAsync(new JobLogEntry { JobId = jobId, TimestampUtc = T0, Severity = Severity.Info, Stage = JobStage.Connecting, Message = "connecting" }, Ct);
        await repo.AppendLogAsync(new JobLogEntry { JobId = jobId, TimestampUtc = T0.AddSeconds(5), Severity = Severity.Error, Stage = JobStage.BackingUp, Message = "Msg 3201 – عربي" }, Ct);
        await repo.AppendLogAsync(new JobLogEntry { JobId = Guid.NewGuid(), Message = "other job" }, Ct);

        var log = await repo.GetLogAsync(jobId, Ct);
        Assert.Equal(2, log.Count);
        Assert.True(log[0].Id < log[1].Id);
        Assert.Equal("connecting", log[0].Message);
        Assert.Equal(T0, log[0].TimestampUtc);
        Assert.Equal(Severity.Error, log[1].Severity);
        Assert.Equal(JobStage.BackingUp, log[1].Stage);
        Assert.Equal("Msg 3201 – عربي", log[1].Message);
        Assert.All(log, e => Assert.Equal(jobId, e.JobId));
    }

    // ---------------- catalog ----------------

    private static BackupRecord Record(Guid server, string db, BackupType type, DateTimeOffset end, int locations = 1) => new()
    {
        ServerId = server, DatabaseName = db, BackupType = type, StartUtc = end.AddMinutes(-5), EndUtc = end,
        FirstLsn = 25000000012345600001m, LastLsn = 25000000012399900001m, CheckpointLsn = 25000000012350000001m,
        BackupSetGuid = Guid.NewGuid(), FileName = $"{db}_{end:yyyyMMddHHmm}.bak", FinalSha256 = "ff",
        Verification = BackupVerificationState.BackupCreated | BackupVerificationState.ArchiveVerified,
        DatabaseFiles = { new BackupFileEntry { LogicalName = db, PhysicalName = $@"D:\Data\{db}.mdf", SizeBytes = 1024 } },
        Locations = Enumerable.Range(0, locations).Select(i => new BackupLocation
        {
            DestinationId = Guid.NewGuid(), Kind = DestinationKind.Local, Path = $@"E:\B\{db}_{i}.bak", Status = TransferStatus.Verified, SizeBytes = 10,
        }).ToList(),
    };

    [Fact]
    public async Task Catalog_round_trip_with_locations()
    {
        var repo = new CatalogRepository(_t.Db);
        var r = Record(Guid.NewGuid(), "Sales", BackupType.Full, T0, locations: 2);
        await repo.InsertAsync(r, Ct);
        Assert.True(await repo.ExistsAsync(r.Id, Ct));
        Assert.False(await repo.ExistsAsync(Guid.NewGuid(), Ct));

        var l = await repo.GetAsync(r.Id, Ct);
        Assert.NotNull(l);
        Assert.Equal(r.FirstLsn, l.FirstLsn);   // 20-digit LSNs survive as decimals
        Assert.Equal(r.LastLsn, l.LastLsn);
        Assert.Equal(r.CheckpointLsn, l.CheckpointLsn);
        Assert.Equal(r.BackupSetGuid, l.BackupSetGuid);
        Assert.Equal(r.EndUtc, l.EndUtc);
        Assert.Equal(r.Verification, l.Verification);
        Assert.Equal(@"D:\Data\Sales.mdf", l.DatabaseFiles.Single().PhysicalName);
        Assert.Equal(2, l.Locations.Count);
        Assert.All(l.Locations, loc => Assert.Equal(r.Id, loc.BackupId));
        Assert.Equal(r.Locations.Select(x => x.Path).OrderBy(x => x), l.Locations.Select(x => x.Path).OrderBy(x => x));
        Assert.Null(await repo.GetAsync(Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task Catalog_update_and_location_upsert()
    {
        var repo = new CatalogRepository(_t.Db);
        var r = Record(Guid.NewGuid(), "Sales", BackupType.Full, T0);
        await repo.InsertAsync(r, Ct);

        r.ManualLock = true; r.RestoreTest = RestoreTestResult.Passed;
        await repo.UpdateAsync(r, Ct);
        var loc = r.Locations[0];
        loc.Status = TransferStatus.Deleted; loc.DeletedUtc = T0.AddDays(1);
        await repo.UpsertLocationAsync(loc, Ct);
        var added = new BackupLocation { BackupId = r.Id, DestinationId = Guid.NewGuid(), Kind = DestinationKind.GoogleDrive, RemoteId = "gd-1", Status = TransferStatus.Completed };
        await repo.UpsertLocationAsync(added, Ct);

        var l = await repo.GetAsync(r.Id, Ct);
        Assert.True(l!.ManualLock);
        Assert.Equal(RestoreTestResult.Passed, l.RestoreTest);
        Assert.Equal(2, l.Locations.Count);
        Assert.Equal(T0.AddDays(1), l.Locations.Single(x => x.Id == loc.Id).DeletedUtc);
        Assert.Equal("gd-1", l.Locations.Single(x => x.Id == added.Id).RemoteId);
    }

    [Fact]
    public async Task Catalog_query_filters()
    {
        var repo = new CatalogRepository(_t.Db);
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid();
        var full = Record(s1, "Sales", BackupType.Full, T0);
        var diff = Record(s1, "Sales", BackupType.Differential, T0.AddHours(6));
        var log = Record(s1, "Sales", BackupType.Log, T0.AddHours(7), locations: 3);
        var hr = Record(s1, "HR", BackupType.Full, T0.AddHours(1));
        var other = Record(s2, "Sales", BackupType.Full, T0.AddHours(2));
        var deleted = Record(s1, "Sales", BackupType.Full, T0.AddHours(-24)); deleted.IsDeleted = true;
        foreach (var r in new[] { full, diff, log, hr, other, deleted }) await repo.InsertAsync(r, Ct);

        var all = await repo.QueryAsync(new CatalogQuery(), Ct);
        Assert.Equal(new[] { log.Id, diff.Id, other.Id, hr.Id, full.Id }, all.Select(r => r.Id)); // newest first, deleted hidden
        Assert.Equal(3, all.Single(r => r.Id == log.Id).Locations.Count);

        Assert.Equal(6, (await repo.QueryAsync(new CatalogQuery { IncludeDeleted = true }, Ct)).Count);
        Assert.Equal(4, (await repo.QueryAsync(new CatalogQuery { ServerId = s1 }, Ct)).Count);
        Assert.Equal(3, (await repo.QueryAsync(new CatalogQuery { ServerId = s1, DatabaseName = "sales" }, Ct)).Count); // exact, case-insensitive
        Assert.Empty(await repo.QueryAsync(new CatalogQuery { DatabaseName = "Sal" }, Ct));
        Assert.Equal(new[] { other.Id, hr.Id, full.Id }, (await repo.QueryAsync(new CatalogQuery { BackupType = BackupType.Full }, Ct)).Select(r => r.Id));
        Assert.Equal(new[] { other.Id, hr.Id }, (await repo.QueryAsync(new CatalogQuery { FromUtc = T0.AddHours(1), ToUtc = T0.AddHours(2) }, Ct)).Select(r => r.Id));
        Assert.Equal(new[] { log.Id, diff.Id }, (await repo.QueryAsync(new CatalogQuery { Take = 2 }, Ct)).Select(r => r.Id));
    }

    [Fact]
    public async Task Catalog_query_loads_locations_for_many_records()
    {
        var repo = new CatalogRepository(_t.Db);
        var server = Guid.NewGuid();
        for (var i = 0; i < 520; i++) await repo.InsertAsync(Record(server, "Big", BackupType.Log, T0.AddMinutes(i)), Ct); // > one 500-chunk
        var all = await repo.QueryAsync(new CatalogQuery { ServerId = server }, Ct);
        Assert.Equal(520, all.Count);
        Assert.All(all, r => Assert.Single(r.Locations));
    }

    [Fact]
    public async Task Restore_operations_round_trip()
    {
        var repo = new CatalogRepository(_t.Db);
        var a = new RestoreOperation { BackupId = Guid.NewGuid(), TargetDatabaseName = "A", StartedUtc = T0, Status = JobStatus.Running };
        var b = new RestoreOperation { BackupId = Guid.NewGuid(), TargetDatabaseName = "B", StartedUtc = T0.AddHours(1), IsRestoreTest = true };
        await repo.UpsertRestoreOperationAsync(a, Ct);
        await repo.UpsertRestoreOperationAsync(b, Ct);
        a.Status = JobStatus.Completed; a.CheckDbResult = "ok";
        await repo.UpsertRestoreOperationAsync(a, Ct);

        var ops = await repo.GetRestoreOperationsAsync(10, Ct);
        Assert.Equal(new[] { "B", "A" }, ops.Select(o => o.TargetDatabaseName));
        Assert.Equal(JobStatus.Completed, ops[1].Status);
        Assert.True(ops[0].IsRestoreTest);
        Assert.Single(await repo.GetRestoreOperationsAsync(1, Ct));
    }

    // ---------------- settings / users / channels ----------------

    [Fact]
    public async Task Settings_round_trip_typed_values()
    {
        var repo = new SettingsRepository(_t.Db);
        Assert.Null(await repo.GetAsync<EngineSettings>(EngineSettings.Key, Ct));
        var s = new EngineSettings { MaxConcurrentBackups = 7, SchedulerTick = TimeSpan.FromSeconds(5), DefaultRpo = TimeSpan.FromHours(2), StagingFolder = "/tmp/x" };
        await repo.SetAsync(EngineSettings.Key, s, Ct);
        var l = await repo.GetAsync<EngineSettings>(EngineSettings.Key, Ct);
        Assert.Equal(7, l!.MaxConcurrentBackups);
        Assert.Equal(TimeSpan.FromSeconds(5), l.SchedulerTick);
        Assert.Equal(TimeSpan.FromHours(2), l.DefaultRpo);
        Assert.Equal("/tmp/x", l.StagingFolder);

        await repo.SetAsync(EngineSettings.Key, new EngineSettings { MaxConcurrentBackups = 1 }, Ct); // overwrite
        Assert.Equal(1, (await repo.GetAsync<EngineSettings>(EngineSettings.Key, Ct))!.MaxConcurrentBackups);

        await repo.SetAsync("ui", new UiPreferences { Language = "ar", Theme = "Dark" }, Ct);
        Assert.Equal("ar", (await repo.GetAsync<UiPreferences>("ui", Ct))!.Language);
        await repo.SetAsync("count", 42, Ct);
        Assert.Equal(42, await repo.GetAsync<int>("count", Ct));
    }

    [Fact]
    public async Task Users_upsert_is_case_insensitive_and_delete_works()
    {
        var repo = new UserRepository(_t.Db);
        await repo.UpsertAsync(new AppUser { AccountName = @"CORP\alice", Role = UserRole.ReadOnlyViewer, CreatedUtc = T0 }, Ct);
        await repo.UpsertAsync(new AppUser { AccountName = "group:CORP\\DBAs", Role = UserRole.Administrator }, Ct);
        await repo.UpsertAsync(new AppUser { AccountName = @"corp\ALICE", Role = UserRole.BackupOperator }, Ct);

        var users = await repo.GetAllAsync(Ct);
        Assert.Equal(2, users.Count);
        var alice = users.Single(u => u.AccountName.Equals(@"CORP\alice", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(UserRole.BackupOperator, alice.Role);
        Assert.Equal(@"CORP\alice", alice.AccountName); // original key kept
        Assert.Equal(T0, alice.CreatedUtc);

        await repo.DeleteAsync(@"Corp\Alice", Ct);
        Assert.Equal("group:CORP\\DBAs", Assert.Single(await repo.GetAllAsync(Ct)).AccountName);
    }

    [Fact]
    public async Task Notification_channels_round_trip()
    {
        var repo = new NotificationChannelRepository(_t.Db);
        var ch = new NotificationChannel
        {
            Name = "Ops mail", Kind = NotificationChannelKind.Email, SecretRef = "smtp",
            Settings = { ["host"] = "smtp.corp", ["port"] = "587" }, Events = { NotificationEvent.BackupFailed, NotificationEvent.RpoExceeded },
        };
        await repo.UpsertAsync(ch, Ct);
        var l = Assert.Single(await repo.GetAllAsync(Ct));
        Assert.Equal(NotificationChannelKind.Email, l.Kind);
        Assert.Equal("587", l.Settings["port"]);
        Assert.Equal(new[] { NotificationEvent.BackupFailed, NotificationEvent.RpoExceeded }, l.Events);
        ch.Enabled = false;
        await repo.UpsertAsync(ch, Ct);
        Assert.False(Assert.Single(await repo.GetAllAsync(Ct)).Enabled);
        await repo.DeleteAsync(ch.Id, Ct);
        Assert.Empty(await repo.GetAllAsync(Ct));
    }

    // ---------------- metrics ----------------

    [Fact]
    public async Task Metrics_round_trip_and_prune_leaves_catalog_alone()
    {
        var metrics = new MetricsRepository(_t.Db);
        var catalog = new CatalogRepository(_t.Db);
        Guid server = Guid.NewGuid(), dest = Guid.NewGuid();

        var oldRecord = Record(server, "Sales", BackupType.Full, T0.AddDays(-400));
        await catalog.InsertAsync(oldRecord, Ct);

        await metrics.AddAvailabilityAsync(new AvailabilitySample(server, T0.AddDays(-100), false, null, "timeout"), Ct);
        await metrics.AddAvailabilityAsync(new AvailabilitySample(server, T0, true, 4.2, null), Ct);
        await metrics.AddAvailabilityAsync(new AvailabilitySample(Guid.NewGuid(), T0, true, 1, null), Ct);
        await metrics.AddStorageSampleAsync(new StorageSample(dest, T0.AddDays(-100), 1, 2, 3), Ct);
        await metrics.AddStorageSampleAsync(new StorageSample(dest, T0, 10, null, 30), Ct);
        await metrics.AddNotificationAsync(new NotificationMessage(NotificationEvent.BackupFailed, Severity.Error, "old", "b", WhenUtc: T0.AddDays(-100)), Ct);
        await metrics.AddNotificationAsync(new NotificationMessage(NotificationEvent.BackupSucceeded, Severity.Success, "new", "b", "SQL01", "Sales", T0), Ct);
        await metrics.AddBenchmarkAsync(new BenchmarkRecord { BackupId = oldRecord.Id, Format = ArchiveFormat.Zstd, Level = CompressionLevel.High, InputBytes = 100, OutputBytes = 40, CompletedUtc = T0.AddDays(-100) }, Ct);

        var avail = await metrics.GetAvailabilityAsync(T0.AddDays(-365), server, Ct);
        Assert.Equal(2, avail.Count);
        Assert.False(avail[0].Online);
        Assert.Equal("timeout", avail[0].Error);
        Assert.Equal(4.2, avail[1].LatencyMs);
        Assert.Equal(3, (await metrics.GetAvailabilityAsync(T0.AddDays(-365), null, Ct)).Count);
        Assert.Equal(2, (await metrics.GetAvailabilityAsync(T0.AddDays(-1), null, Ct)).Count);

        var storage = await metrics.GetStorageSamplesAsync(T0.AddDays(-365), Ct);
        Assert.Equal(2, storage.Count);
        Assert.Null(storage[1].FreeBytes);
        Assert.Equal(30, storage[1].TotalBytes);

        var notes = await metrics.GetNotificationsAsync(10, Ct);
        Assert.Equal(new[] { "new", "old" }, notes.Select(n => n.Title));
        Assert.Equal(NotificationEvent.BackupSucceeded, notes[0].Event);
        Assert.Equal("Sales", notes[0].DatabaseName);

        var bench = Assert.Single(await metrics.GetBenchmarksAsync(oldRecord.Id, Ct));
        Assert.Equal(CompressionLevel.High, bench.Level);
        Assert.Single(await metrics.GetBenchmarksAsync(null, Ct));
        Assert.Empty(await metrics.GetBenchmarksAsync(Guid.NewGuid(), Ct));

        await metrics.PruneAsync(T0.AddDays(-30), Ct);

        Assert.Equal(2, (await metrics.GetAvailabilityAsync(T0.AddDays(-365), null, Ct)).Count);
        Assert.Single(await metrics.GetStorageSamplesAsync(T0.AddDays(-365), Ct));
        Assert.Equal("new", Assert.Single(await metrics.GetNotificationsAsync(10, Ct)).Title);
        // the catalog (and its locations) is never pruned, however old
        var kept = await catalog.GetAsync(oldRecord.Id, Ct);
        Assert.NotNull(kept);
        Assert.Single(kept.Locations);
        Assert.Single(await catalog.QueryAsync(new CatalogQuery(), Ct));
        Assert.Single(await metrics.GetBenchmarksAsync(null, Ct));
    }
}
