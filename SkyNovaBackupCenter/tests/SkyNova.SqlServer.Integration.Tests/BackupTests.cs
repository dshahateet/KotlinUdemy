using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.SqlServer.Integration.Tests;

[Collection(SqlServerCollection.Name)]
public sealed class BackupTests(SqlServerFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CopyOnly_full_with_compression_and_checksum_then_verify_header_and_filelist()
    {
        fx.SkipIfUnavailable();
        var reg = fx.Registration();
        var (serverPart, hostPart) = fx.NewBackupPath("copyonly");
        var progress = new List<SqlProgress>();

        var result = await fx.Gateway.BackupAsync(reg, new SqlBackupRequest
        {
            DatabaseName = fx.TestDatabase,
            BackupType = BackupType.Full,
            CopyOnly = true,
            ServerSidePath = serverPart,
            Compression = true,
            Checksum = true,
            MaxTransferSize = 1024 * 1024,
            Description = "copy-only integration test",
        }, new SyncProgress(progress), Ct);

        // Backup result from msdb
        Assert.True(File.Exists(hostPart), "the .bak.part must be visible on the share");
        Assert.True(result.Compressed);
        Assert.True(result.HasChecksum);
        Assert.False(result.Encrypted);
        Assert.Equal("FULL", result.RecoveryModel);
        Assert.NotNull(result.BackupSetGuid);
        Assert.NotNull(result.FamilyGuid);
        Assert.True(result.FirstLsn > 0 && result.LastLsn >= result.FirstLsn && result.CheckpointLsn >= result.FirstLsn);
        Assert.True(result.UncompressedSize >= 20L * 1024 * 1024, $"backup_size={result.UncompressedSize}");
        Assert.True(result.CompressedSize < result.UncompressedSize / 4, $"compressed={result.CompressedSize} uncompressed={result.UncompressedSize}");
        Assert.Equal(TimeSpan.Zero, result.StartUtc.Offset);
        Assert.True(result.EndUtc >= result.StartUtc);
        Assert.True((DateTimeOffset.UtcNow - result.EndUtc).Duration() < TimeSpan.FromMinutes(30));

        // Progress via InfoMessage
        lock (progress)
        {
            Assert.True(progress.Count >= 3, $"progress events: {progress.Count}");
            Assert.Equal(100, progress[^1].Percent);
            Assert.Contains(progress, p => p.Percent > 0 && p.Percent < 100);
            for (var i = 1; i < progress.Count; i++) Assert.True(progress[i].Percent >= progress[i - 1].Percent);
        }

        // Engine-side atomic rename, then verify the final file
        var serverFinal = fx.CommitPart(serverPart);
        var verifyProgress = new List<SqlProgress>();
        await fx.Gateway.VerifyBackupAsync(reg, serverFinal, checksum: true, new SyncProgress(verifyProgress), Ct);
        Assert.NotEmpty(verifyProgress);

        var header = Assert.Single(await fx.Gateway.ReadHeaderAsync(reg, serverFinal, Ct));
        Assert.Equal(fx.TestDatabase, header.DatabaseName);
        Assert.Equal(BackupType.Full, header.BackupType);
        Assert.True(header.IsCopyOnly);
        Assert.True(header.HasBackupChecksums);
        Assert.Equal(result.FirstLsn, header.FirstLsn);
        Assert.Equal(result.LastLsn, header.LastLsn);
        Assert.Equal(result.CheckpointLsn, header.CheckpointLsn);
        Assert.Equal(result.BackupSetGuid, header.BackupSetGuid);
        Assert.Equal(result.UncompressedSize, header.BackupSize);
        Assert.Equal(result.CompressedSize, header.CompressedBackupSize);
        Assert.Equal(16, header.SoftwareVersionMajor);
        Assert.Equal("FULL", header.RecoveryModel);
        Assert.False(header.IsEncrypted);

        var files = await fx.Gateway.ReadFileListAsync(reg, serverFinal, Ct);
        Assert.Contains(files, f => f.Type == "D" && f.FileGroupName == "PRIMARY" && f.SizeBytes > 0);
        Assert.Contains(files, f => f.Type == "L");
        Assert.All(files, f => Assert.False(string.IsNullOrEmpty(f.LogicalName)));
    }

    [Fact]
    public async Task Full_diff_and_log_backups_form_a_consistent_lsn_chain()
    {
        fx.SkipIfUnavailable();
        var c = await fx.GetChainAsync();

        Assert.NotEmpty(c.FullProgress);
        Assert.Equal(100, c.FullProgress[^1].Percent);

        // Differential is based on the full backup
        Assert.Equal(c.Full.CheckpointLsn, c.Diff.DifferentialBaseLsn);
        Assert.Equal(c.Full.BackupSetGuid, c.Diff.DifferentialBaseGuid);
        Assert.Equal(c.Full.CheckpointLsn, c.Diff.DatabaseBackupLsn);
        Assert.Equal(c.Full.FamilyGuid, c.Diff.FamilyGuid);

        // Log chain is contiguous and covers the full backup
        Assert.True(c.Log1.FirstLsn <= c.Full.LastLsn, $"log1.First={c.Log1.FirstLsn} full.Last={c.Full.LastLsn}");
        Assert.True(c.Log1.LastLsn > c.Log1.FirstLsn);
        Assert.Equal(c.Log1.LastLsn, c.Log2.FirstLsn);
        Assert.Equal(c.Full.CheckpointLsn, c.Log1.DatabaseBackupLsn);
        Assert.Equal(c.Full.CheckpointLsn, c.Log2.DatabaseBackupLsn);

        // Headers agree with msdb
        var reg = fx.Registration();
        var diffHeader = Assert.Single(await fx.Gateway.ReadHeaderAsync(reg, c.DiffPath, Ct));
        Assert.Equal(BackupType.Differential, diffHeader.BackupType);
        Assert.False(diffHeader.IsCopyOnly);
        Assert.Equal(c.Full.CheckpointLsn, diffHeader.DifferentialBaseLsn);
        var logHeader = Assert.Single(await fx.Gateway.ReadHeaderAsync(reg, c.Log2Path, Ct));
        Assert.Equal(BackupType.Log, logHeader.BackupType);
        Assert.Equal(c.Log2.FirstLsn, logHeader.FirstLsn);

        Assert.NotNull(await fx.Gateway.GetLastNonCopyOnlyFullAsync(reg, fx.TestDatabase, Ct));
    }

    [Fact]
    public async Task Differential_is_refused_without_a_non_copy_only_full_base()
    {
        fx.SkipIfUnavailable();
        var reg = fx.Registration();
        var db = $"SkyNovaIT_{fx.RunId}_nobase";
        await fx.CreateDatabaseAsync(db);
        await fx.ExecAsync(db, "CREATE TABLE dbo.T (Id int); INSERT dbo.T VALUES (1);");

        // A copy-only full does NOT establish a differential base.
        var (copyPath, _) = fx.NewBackupPath("nobase-copy");
        await fx.Gateway.BackupAsync(reg, new SqlBackupRequest { DatabaseName = db, BackupType = BackupType.Full, CopyOnly = true, ServerSidePath = copyPath }, null, Ct);
        Assert.Null(await fx.Gateway.GetLastNonCopyOnlyFullAsync(reg, db, Ct));

        var (diffPath, diffHost) = fx.NewBackupPath("nobase-diff");
        var ex = await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.BackupAsync(reg,
            new SqlBackupRequest { DatabaseName = db, BackupType = BackupType.Differential, ServerSidePath = diffPath }, null, Ct));
        Assert.Contains("full", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(diffHost));
    }

    [Fact]
    public async Task Log_backup_is_refused_for_simple_recovery_database()
    {
        fx.SkipIfUnavailable();
        var reg = fx.Registration();
        var db = $"SkyNovaIT_{fx.RunId}_simple";
        await fx.CreateDatabaseAsync(db);
        await fx.ExecAsync("master", $"ALTER DATABASE [{db}] SET RECOVERY SIMPLE"); // test database only

        var (path, host) = fx.NewBackupPath("simple-log");
        var ex = await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.BackupAsync(reg,
            new SqlBackupRequest { DatabaseName = db, BackupType = BackupType.Log, ServerSidePath = path }, null, Ct));
        Assert.Contains("SIMPLE", ex.Message);
        Assert.False(File.Exists(host));

        var info = await fx.Gateway.GetDatabaseAsync(reg, db, Ct);
        Assert.Equal("SIMPLE", info!.RecoveryModel); // untouched
    }

    [Fact]
    public async Task Backup_rejects_bad_requests_and_never_appends_to_an_existing_file()
    {
        fx.SkipIfUnavailable();
        var reg = fx.Registration();
        var db = $"SkyNovaIT_{fx.RunId}_append";
        await fx.CreateDatabaseAsync(db);

        await Assert.ThrowsAsync<ArgumentException>(() => fx.Gateway.BackupAsync(reg,
            new SqlBackupRequest { DatabaseName = db, BackupType = BackupType.Full, ServerSidePath = fx.ServerShare + "/x.bak" }, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => fx.Gateway.BackupAsync(reg,
            new SqlBackupRequest { DatabaseName = db, BackupType = BackupType.Full, ServerSidePath = fx.NewBackupPath("bad-mts").ServerPath, MaxTransferSize = 1000 }, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => fx.Gateway.BackupAsync(reg,
            new SqlBackupRequest { DatabaseName = db, BackupType = BackupType.Full, ServerSidePath = fx.NewBackupPath("bad-alg").ServerPath, EncryptionCertificate = "c", EncryptionAlgorithm = "AES_256; DROP TABLE x" }, null, Ct));
        await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.BackupAsync(reg,
            new SqlBackupRequest { DatabaseName = "SkyNova_does_not_exist", BackupType = BackupType.Full, ServerSidePath = fx.NewBackupPath("nodb").ServerPath }, null, Ct));

        var (path, _) = fx.NewBackupPath("append");
        var request = new SqlBackupRequest { DatabaseName = db, BackupType = BackupType.Full, CopyOnly = true, ServerSidePath = path };
        await fx.Gateway.BackupAsync(reg, request, null, Ct);
        var ex = await Assert.ThrowsAsync<SqlGatewayException>(() => fx.Gateway.BackupAsync(reg, request, null, Ct));
        Assert.Contains("already existed", ex.Message);
    }

    [Fact]
    public async Task Backup_with_unknown_encryption_certificate_is_diagnosed()
    {
        fx.SkipIfUnavailable();
        var (path, _) = fx.NewBackupPath("enc");
        var ex = await Assert.ThrowsAsync<SqlGatewayException>(() => fx.Gateway.BackupAsync(fx.Registration(), new SqlBackupRequest
        {
            DatabaseName = fx.TestDatabase, BackupType = BackupType.Full, CopyOnly = true, ServerSidePath = path,
            EncryptionCertificate = "SkyNova]Missing Cert",
        }, null, Ct));
        Assert.Equal(15151, ex.SqlErrorNumber);
        Assert.Equal(DiagnosisCategories.Configuration, ex.Diagnosis.Category);
    }

    [Fact]
    public async Task Verify_of_missing_file_is_diagnosed_as_backup_device_problem()
    {
        fx.SkipIfUnavailable();
        var ex = await Assert.ThrowsAsync<SqlGatewayException>(() =>
            fx.Gateway.VerifyBackupAsync(fx.Registration(), fx.ServerShare + "/skynova-missing-file.bak", true, null, Ct));
        Assert.Equal(DiagnosisCategories.BackupDevice, ex.Diagnosis.Category);
        Assert.Contains("3201", ex.Diagnosis.TechnicalDetail);
    }

    [Fact]
    public async Task Backup_can_be_cancelled()
    {
        fx.SkipIfUnavailable();
        var (path, _) = fx.NewBackupPath("cancel");
        using var cts = new CancellationTokenSource();
        var progress = new CancelOnFirstProgress(cts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fx.Gateway.BackupAsync(fx.Registration(), new SqlBackupRequest
        {
            DatabaseName = fx.TestDatabase, BackupType = BackupType.Full, CopyOnly = true, ServerSidePath = path, Compression = false,
        }, progress, cts.Token));
    }

    private sealed class CancelOnFirstProgress(CancellationTokenSource cts) : IProgress<SqlProgress>
    {
        public void Report(SqlProgress value) => _ = Task.Run(cts.Cancel);
    }
}
