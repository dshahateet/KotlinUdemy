using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Engine.Tests;

/// <summary>
/// End-to-end tests of the backup lifecycle against a real SQL Server (lab container): BACKUP → VERIFYONLY →
/// staging → compression → encryption → destination → verification → catalog → restore. Skipped without the lab server.
/// </summary>
public sealed class PipelineEndToEndTests
{
    private static async Task<EngineHarness> HarnessOrSkip()
    {
        var h = await EngineHarness.TryCreateAsync();
        Assert.SkipWhen(h is null, "Lab SQL Server / share not available (set SKYNOVA_IT_* variables).");
        return h!;
    }

    [Fact]
    public async Task Full_copy_only_backup_compressed_encrypted_is_cataloged_and_restorable()
    {
        await using var h = await HarnessOrSkip();
        var db = await h.CreateDatabaseAsync("full");
        var key = await h.Vault.CreateKeyAsync("e2e");
        var plan = await h.SavePlanAsync(db, p => { p.Encryption.EncryptArchive = true; p.Encryption.KeyId = key.Id; });
        var fullsBefore = await EngineHarness.CountMsdbBackupsAsync(db, 'D');

        var job = await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Full, copyOnly: true));

        Assert.True(job.Status == JobStatus.Completed, job.ErrorMessage);
        Assert.Equal(fullsBefore + 1, await EngineHarness.CountMsdbBackupsAsync(db, 'D'));
        Assert.True(job.Verification.HasFlag(BackupVerificationState.BackupVerified));
        Assert.True(job.Verification.HasFlag(BackupVerificationState.ArchiveVerified));
        Assert.True(job.Verification.HasFlag(BackupVerificationState.BackupEncrypted));
        Assert.True(job.Encrypted);

        var record = await h.Ctx.Catalog.GetAsync(job.CatalogBackupId!.Value);
        Assert.NotNull(record);
        Assert.True(record!.CopyOnly);
        Assert.Equal(key.Id, record.EncryptionKeyId);
        var loc = Assert.Single(record.Locations);
        var file = Path.Combine(h.Destination.RootPath!, loc.Path.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(file), file);
        Assert.Equal(record.FinalSizeBytes, new FileInfo(file).Length);
        Assert.True(File.Exists(file + BackupManifest.Extension), "manifest next to the artifact");
        var manifest = await File.ReadAllTextAsync(file + BackupManifest.Extension);
        Assert.DoesNotContain(EngineHarness.SqlPassword, manifest);

        // Restore to a NEW database name (never over the source) and compare the data.
        var target = db + "_restored";
        h.Track(target);
        var analysis = await h.Restore.AnalyzeAsync(new RestoreSourceRequest { BackupId = record.Id }, h.Server.Id, CancellationToken.None);
        Assert.True(analysis.Plan.IsValid, analysis.Plan.Error);
        var op = await h.Restore.ExecuteAsync(new RestoreExecution
        {
            Source = new RestoreSourceRequest { BackupId = record.Id }, TargetServerId = h.Server.Id, TargetDatabaseName = target, RequestedBy = "e2e",
        }, CancellationToken.None);
        Assert.True(op.Status == JobStatus.Completed, op.ErrorMessage);
        Assert.Equal(await EngineHarness.ScalarAsync<int>(db, "SELECT COUNT(*) FROM dbo.T"), await EngineHarness.ScalarAsync<int>(target, "SELECT COUNT(*) FROM dbo.T"));
    }

    [Fact]
    public async Task Restore_refuses_to_overwrite_existing_database_without_approval()
    {
        await using var h = await HarnessOrSkip();
        var db = await h.CreateDatabaseAsync("noover", rows: 200);
        var plan = await h.SavePlanAsync(db);
        var job = await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Full, copyOnly: true));
        Assert.True(job.Status == JobStatus.Completed, job.ErrorMessage);
        var rowsBefore = await EngineHarness.ScalarAsync<int>(db, "SELECT COUNT(*) FROM dbo.T");
        await EngineHarness.ExecAsync(db, "INSERT dbo.T (Txt) VALUES ('after backup')");

        var exec = new RestoreExecution
        {
            Source = new RestoreSourceRequest { BackupId = job.CatalogBackupId }, TargetServerId = h.Server.Id, TargetDatabaseName = db,
            OverwriteExisting = true, OverwriteConfirmationName = db, OverwriteApprovalToken = "forged-token", RequestedBy = "e2e",
        };
        var failed = false;
        try { var op = await h.Restore.ExecuteAsync(exec, CancellationToken.None); failed = op.Status != JobStatus.Completed; }
        catch (Exception) { failed = true; }
        Assert.True(failed, "restore over an existing database must be refused without a valid approval token");
        Assert.Equal(rowsBefore + 1, await EngineHarness.ScalarAsync<int>(db, "SELECT COUNT(*) FROM dbo.T")); // database untouched
    }

    [Fact]
    public async Task Log_backup_without_chain_consent_is_refused_and_takes_no_backup()
    {
        await using var h = await HarnessOrSkip();
        var db = await h.CreateDatabaseAsync("logconsent", rows: 100);
        var plan = await h.SavePlanAsync(db, p => p.ChainImpactAcknowledged = false);
        // A normal full exists (so a log backup would be technically possible) – taken by "another tool" here.
        await EngineHarness.ExecAsync("master", $"BACKUP DATABASE [{db}] TO DISK = N'{EngineHarness.ServerShare}/e2e-{h.RunId}/other-tool.bak' WITH INIT");
        var logsBefore = await EngineHarness.CountMsdbBackupsAsync(db, 'L');
        var job = await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Log, copyOnly: false, confirmed: false));
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("chain", job.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(logsBefore, await EngineHarness.CountMsdbBackupsAsync(db, 'L'));
    }

    [Fact]
    public async Task Differential_needs_non_copy_only_full_base()
    {
        await using var h = await HarnessOrSkip();
        var db = await h.CreateDatabaseAsync("diffbase", rows: 100);
        var plan = await h.SavePlanAsync(db, p => p.ChainImpactAcknowledged = true);
        // Only a copy-only full exists → a differential would be based on someone else's full: refused.
        Assert.Equal(JobStatus.Completed, (await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Full, copyOnly: true))).Status);
        var diff = await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Differential, copyOnly: false));
        Assert.NotEqual(JobStatus.Completed, diff.Status);

        // With a cataloged non-copy-only full it works, and the catalog links the differential to its base.
        var full = await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Full, copyOnly: false));
        Assert.True(full.Status == JobStatus.Completed, full.ErrorMessage);
        await EngineHarness.ExecAsync(db, "INSERT dbo.T (Txt) VALUES ('changed')");
        var diff2 = await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Differential, copyOnly: false));
        Assert.True(diff2.Status == JobStatus.Completed, diff2.ErrorMessage);
        var fullRec = await h.Ctx.Catalog.GetAsync(full.CatalogBackupId!.Value);
        var diffRec = await h.Ctx.Catalog.GetAsync(diff2.CatalogBackupId!.Value);
        Assert.True(Core.Chain.BackupChainAnalyzer.IsDifferentialBase(fullRec!, diffRec!));
    }

    [Fact]
    public async Task Simple_recovery_database_log_backup_is_skipped_not_failed()
    {
        await using var h = await HarnessOrSkip();
        var db = await h.CreateDatabaseAsync("simple", rows: 100);
        await EngineHarness.ExecAsync("master", $"ALTER DATABASE [{db}] SET RECOVERY SIMPLE"); // lab database created by this test
        var plan = await h.SavePlanAsync(db, p => p.ChainImpactAcknowledged = true);
        var job = await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Log, copyOnly: false));
        Assert.Equal(JobStatus.Skipped, job.Status);
        Assert.Equal("SIMPLE", (await EngineHarness.ScalarAsync<string>("master", $"SELECT recovery_model_desc FROM sys.databases WHERE name = N'{db}'")));
    }

    [Fact]
    public async Task Crash_during_compression_resumes_without_a_second_sql_backup()
    {
        await using var h = await HarnessOrSkip();
        var db = await h.CreateDatabaseAsync("crash", rows: 6000);
        var plan = await h.SavePlanAsync(db);
        var job = await h.NewJobAsync(plan, db, BackupType.Full, copyOnly: true);
        var before = await EngineHarness.CountMsdbBackupsAsync(db, 'D');

        using var crash = new CancellationTokenSource();
        h.Events.OnJob = j => { if (j.Id == job.Id && j.Stage >= JobStage.Compressing) crash.Cancel(); };
        var interrupted = await h.RunAsync(job, crash.Token);
        h.Events.OnJob = null;
        Assert.Equal(JobStatus.Queued, interrupted.Status);
        Assert.True(interrupted.Stage >= JobStage.AnalyzingCompression, $"stage was {interrupted.Stage}");

        // "Service restart": a fresh job object from the catalog database.
        var reloaded = (await h.Ctx.Jobs.GetAsync(job.Id))!;
        var done = await h.RunAsync(reloaded);
        Assert.True(done.Status == JobStatus.Completed, done.ErrorMessage);
        Assert.Equal(before + 1, await EngineHarness.CountMsdbBackupsAsync(db, 'D'));
        var rec = await h.Ctx.Catalog.GetAsync(done.CatalogBackupId!.Value);
        Assert.Single(rec!.Locations);
    }

    [Fact]
    public async Task Optional_destination_failure_gives_partial_success_and_required_copy_is_kept()
    {
        await using var h = await HarnessOrSkip();
        var db = await h.CreateDatabaseAsync("partial", rows: 200);
        var broken = new StorageDestination { Name = "Broken", Kind = DestinationKind.Local, RootPath = "/proc/skynova-cannot-write" };
        await h.Ctx.Destinations.UpsertAsync(broken);
        var plan = await h.SavePlanAsync(db, p =>
        {
            p.Destinations.Add(new PlanDestination { DestinationId = broken.Id, Role = DestinationRole.Optional });
            p.Retry = new RetryPolicy { MaxAttempts = 1 };
        });
        var job = await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Full, copyOnly: true));
        Assert.Equal(JobStatus.PartialSuccess, job.Status);
        var transfers = await h.Ctx.Jobs.GetTransfersAsync(job.Id);
        Assert.Contains(transfers, t => t.DestinationId == h.Destination.Id && t.Status is TransferStatus.Verified or TransferStatus.Completed);
        Assert.Contains(transfers, t => t.DestinationId == broken.Id && t.Status is not (TransferStatus.Verified or TransferStatus.Completed));
    }

    [Fact]
    public async Task Disabled_or_unapproved_retention_never_deletes_anything()
    {
        await using var h = await HarnessOrSkip();
        var db = await h.CreateDatabaseAsync("retention", rows: 100);
        var plan = await h.SavePlanAsync(db, p => p.Retention = new RetentionPolicy { Enabled = false, KeepLastCount = 1 });
        for (var i = 0; i < 3; i++)
            Assert.Equal(JobStatus.Completed, (await h.RunAsync(await h.NewJobAsync(plan, db, BackupType.Full, copyOnly: true))).Status);
        int Files() => Directory.EnumerateFiles(h.Destination.RootPath!, "*", SearchOption.AllDirectories).Count(f => !f.EndsWith(BackupManifest.Extension));
        Assert.Equal(3, Files());

        // The preview simulates the configured rules (what WOULD be removed once approved): newest kept, 2 candidates.
        var preview = await h.Retention.PreviewAsync(plan, CancellationToken.None);
        Assert.Equal(1, preview.Count(p => p.Keep));
        Assert.Equal(2, preview.Count(p => !p.Keep));

        // Enabled but NOT approved: applying deletes nothing.
        plan.Retention.Enabled = true;
        plan.Retention.ApprovedUtc = null;
        await h.Ctx.Plans.UpsertAsync(plan);
        await h.Retention.ApplyForDatabaseAsync(plan, h.Server, db, CancellationToken.None);
        Assert.Equal(3, Files());
        Assert.All(await h.Ctx.Catalog.QueryAsync(new CatalogQuery { DatabaseName = db }), r => Assert.All(r.Locations, l => Assert.Null(l.DeletedUtc)));

        // Approved: only the older copies go; the newest verified full always stays.
        plan.Retention.ApprovedUtc = DateTimeOffset.UtcNow;
        plan.Retention.ApprovedBy = "e2e";
        await h.Ctx.Plans.UpsertAsync(plan);
        await h.Retention.ApplyForDatabaseAsync(plan, h.Server, db, CancellationToken.None);
        Assert.Equal(1, Files());
    }
}
