using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.SqlServer.Integration.Tests;

[Collection(SqlServerCollection.Name)]
public sealed class RestoreTests(SqlServerFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string NewTarget(string label)
    {
        var name = $"{SqlServerGateway.RestoreTestPrefix}{fx.RunId}_{label}";
        fx.TrackDatabase(name);
        return name;
    }

    [Fact]
    public async Task Restore_full_diff_logs_as_new_database_then_replace_when_approved()
    {
        fx.SkipIfUnavailable();
        var c = await fx.GetChainAsync();
        var reg = fx.Registration(restoreTestServer: true);
        var target = NewTarget("chain");
        var progress = new List<SqlProgress>();

        await fx.Gateway.RestoreAsync(reg, new SqlRestoreRequest
        {
            TargetDatabaseName = target,
            ServerSidePaths = [c.FullPath, c.DiffPath, c.Log1Path, c.Log2Path],
        }, new SyncProgress(progress), Ct);

        Assert.True(await fx.Gateway.DatabaseExistsAsync(reg, target, Ct));
        Assert.Equal(c.PayloadRows, await fx.ScalarAsync<int>(target, "SELECT COUNT(*) FROM dbo.Payload"));
        Assert.Equal(c.EventRows, await fx.ScalarAsync<int>(target, "SELECT COUNT(*) FROM dbo.Events"));
        Assert.Equal(1, await fx.ScalarAsync<int>(target, "SELECT COUNT(*) FROM dbo.Events WHERE Phase = N'before-log2'"));
        lock (progress)
        {
            Assert.NotEmpty(progress);
            Assert.Equal(100, progress[^1].Percent);
        }

        // Files were moved to target-derived names in the default data folder.
        var physical = await fx.ScalarAsync<string>(target, "SELECT TOP (1) physical_name FROM sys.database_files WHERE type = 0 ORDER BY file_id");
        Assert.Contains(target + "_", physical);
        Assert.EndsWith(".mdf", physical);
        var logPhysical = await fx.ScalarAsync<string>(target, "SELECT TOP (1) physical_name FROM sys.database_files WHERE type = 1");
        Assert.EndsWith(".ldf", logPhysical);

        Assert.StartsWith("OK", await fx.Gateway.RunCheckDbAsync(reg, target, Ct));

        // Existing target: refused without approval ...
        var refused = await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.RestoreAsync(reg,
            new SqlRestoreRequest { TargetDatabaseName = target, ServerSidePaths = [c.FullPath] }, null, Ct));
        Assert.Contains("already exists", refused.Message);

        // ... and replaced (WITH REPLACE) only when AllowReplaceExisting is set.
        await fx.Gateway.RestoreAsync(reg, new SqlRestoreRequest
        {
            TargetDatabaseName = target,
            ServerSidePaths = [c.FullPath],
            AllowReplaceExisting = true,
        }, null, Ct);
        Assert.Equal(1, await fx.ScalarAsync<int>(target, "SELECT COUNT(*) FROM dbo.Events")); // only 'before-full'
    }

    [Fact]
    public async Task Restore_onto_existing_or_system_database_is_refused()
    {
        fx.SkipIfUnavailable();
        var c = await fx.GetChainAsync();
        var reg = fx.Registration();
        var before = await fx.ScalarAsync<int>(fx.TestDatabase, "SELECT COUNT(*) FROM dbo.Payload");

        var ex = await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.RestoreAsync(reg,
            new SqlRestoreRequest { TargetDatabaseName = fx.TestDatabase, ServerSidePaths = [c.FullPath] }, null, Ct));
        Assert.Contains("already exists", ex.Message);

        foreach (var system in new[] { "master", "msdb", "model", "tempdb", "MASTER" })
        {
            await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.RestoreAsync(reg,
                new SqlRestoreRequest { TargetDatabaseName = system, ServerSidePaths = [c.FullPath], AllowReplaceExisting = true }, null, Ct));
        }

        // A sequence must start with a full backup.
        var target = NewTarget("badseq");
        await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.RestoreAsync(reg,
            new SqlRestoreRequest { TargetDatabaseName = target, ServerSidePaths = [c.DiffPath] }, null, Ct));
        Assert.False(await fx.Gateway.DatabaseExistsAsync(reg, target, Ct));

        var info = await fx.Gateway.GetDatabaseAsync(reg, fx.TestDatabase, Ct);
        Assert.Equal("ONLINE", info!.State);
        Assert.Equal(before, await fx.ScalarAsync<int>(fx.TestDatabase, "SELECT COUNT(*) FROM dbo.Payload"));
    }

    [Fact]
    public async Task Point_in_time_restore_with_stopat()
    {
        fx.SkipIfUnavailable();
        var c = await fx.GetChainAsync();
        var reg = fx.Registration(restoreTestServer: true);

        await fx.ExecAsync(fx.TestDatabase, "INSERT dbo.Pitr (Batch) SELECT TOP (100) 1 FROM sys.all_objects;");
        await Task.Delay(1500, Ct);
        var stopAt = await fx.ScalarAsync<DateTime>(fx.TestDatabase, "SELECT SYSDATETIME()");
        await Task.Delay(1500, Ct);
        await fx.ExecAsync(fx.TestDatabase, "INSERT dbo.Pitr (Batch) SELECT TOP (50) 2 FROM sys.all_objects;");
        var (log3Path, log3) = await fx.AddLogBackupAsync("log-pitr");
        Assert.True(log3.FirstLsn > 0);

        var paths = new List<string> { c.FullPath, c.DiffPath };
        paths.AddRange(fx.LogBackups.Select(l => l.Path));
        Assert.Equal(log3Path, paths[^1]);

        var target = NewTarget("pitr");
        await fx.Gateway.RestoreAsync(reg, new SqlRestoreRequest
        {
            TargetDatabaseName = target,
            ServerSidePaths = paths,
            StopAt = stopAt,
        }, null, Ct);

        Assert.Equal(100, await fx.ScalarAsync<int>(target, "SELECT COUNT(*) FROM dbo.Pitr"));
        Assert.Equal(0, await fx.ScalarAsync<int>(target, "SELECT COUNT(*) FROM dbo.Pitr WHERE Batch = 2"));
        Assert.Equal(150, await fx.ScalarAsync<int>(fx.TestDatabase, "SELECT COUNT(*) FROM dbo.Pitr"));
    }

    [Fact]
    public async Task Leave_restoring_keeps_database_in_restoring_state()
    {
        fx.SkipIfUnavailable();
        var c = await fx.GetChainAsync();
        var reg = fx.Registration(restoreTestServer: true);
        var target = NewTarget("norecovery");
        await fx.Gateway.RestoreAsync(reg, new SqlRestoreRequest
        {
            TargetDatabaseName = target,
            ServerSidePaths = [c.FullPath],
            LeaveRestoring = true,
        }, null, Ct);
        var info = await fx.Gateway.GetDatabaseAsync(reg, target, Ct);
        Assert.Equal("RESTORING", info!.State);
    }

    [Fact]
    public async Task Mark_and_drop_restore_test_database_with_all_safety_checks()
    {
        fx.SkipIfUnavailable();
        var c = await fx.GetChainAsync();
        var testServer = fx.Registration(restoreTestServer: true);
        var productionServer = fx.Registration(restoreTestServer: false);
        var target = NewTarget("drop");

        await fx.Gateway.RestoreAsync(testServer, new SqlRestoreRequest { TargetDatabaseName = target, ServerSidePaths = [c.FullPath] }, null, Ct);

        // Not marked yet: refused even on a test server.
        var unmarked = await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.DropRestoreTestDatabaseAsync(testServer, target, Ct));
        Assert.Contains("marker", unmarked.Message);
        Assert.False(await fx.Gateway.HasRestoreTestMarkerAsync(testServer, target, Ct));

        // Marking is only allowed on a restore-test server.
        await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.MarkRestoreTestDatabaseAsync(productionServer, target, Ct));
        await fx.Gateway.MarkRestoreTestDatabaseAsync(testServer, target, Ct);
        await fx.Gateway.MarkRestoreTestDatabaseAsync(testServer, target, Ct); // idempotent
        Assert.True(await fx.Gateway.HasRestoreTestMarkerAsync(testServer, target, Ct));

        // Server not flagged as restore-test server: refused.
        var notTest = await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.DropRestoreTestDatabaseAsync(productionServer, target, Ct));
        Assert.Contains("not flagged", notTest.Message);
        Assert.True(await fx.Gateway.DatabaseExistsAsync(testServer, target, Ct));

        // Name without the SkyNovaRT_ prefix: refused (also for the marker method).
        await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.DropRestoreTestDatabaseAsync(testServer, fx.TestDatabase, Ct));
        await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.MarkRestoreTestDatabaseAsync(testServer, fx.TestDatabase, Ct));
        await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.DropRestoreTestDatabaseAsync(testServer, "master", Ct));
        Assert.True(await fx.Gateway.DatabaseExistsAsync(testServer, fx.TestDatabase, Ct));

        // Prefixed but never marked database (e.g. created by someone else): refused.
        var foreign = NewTarget("foreign");
        await fx.CreateDatabaseAsync(foreign);
        await Assert.ThrowsAsync<SqlOperationRefusedException>(() => fx.Gateway.DropRestoreTestDatabaseAsync(testServer, foreign, Ct));
        Assert.True(await fx.Gateway.DatabaseExistsAsync(testServer, foreign, Ct));

        // All conditions met: dropped, even with an open connection to it (ROLLBACK IMMEDIATE).
        await using (var open = await OpenTo(target))
        {
            await fx.Gateway.DropRestoreTestDatabaseAsync(testServer, target, Ct);
        }
        Assert.False(await fx.Gateway.DatabaseExistsAsync(testServer, target, Ct));
    }

    private async Task<Microsoft.Data.SqlClient.SqlConnection> OpenTo(string database)
    {
        var b = fx.Factory.Build(fx.Registration(), fx.Password);
        b.InitialCatalog = database;
        b.Pooling = false;
        return await SqlConnectionFactory.OpenAsync(b, Ct);
    }
}
