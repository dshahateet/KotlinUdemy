using SkyNova.Core.Model;

namespace SkyNova.SqlServer.Integration.Tests;

[Collection(SqlServerCollection.Name)]
public sealed class ConnectionAndDiscoveryTests(SqlServerFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TestConnection_succeeds_and_fills_snapshot()
    {
        fx.SkipIfUnavailable();
        var reg = fx.Registration();
        var result = await fx.Gateway.TestConnectionAsync(reg, Ct);

        Assert.True(result.Success, result.Diagnosis?.Message);
        var s = Assert.IsType<ServerSnapshot>(result.Snapshot);
        Assert.Equal(reg.Id, s.ServerId);
        Assert.Equal(ServerStatus.Online, s.Status);
        Assert.StartsWith("16.", s.ProductVersion);
        Assert.Equal(16, s.MajorVersion);
        Assert.False(string.IsNullOrEmpty(s.ProductLevel));
        Assert.Contains("Developer", s.Edition);
        Assert.Equal(3, s.EngineEdition);
        Assert.False(string.IsNullOrEmpty(s.MachineName));
        Assert.True(s.LatencyMs > 0);
        Assert.True(s.DatabaseCount >= 4, $"DatabaseCount={s.DatabaseCount}");
        Assert.True(s.IsSysAdmin);
        Assert.True(s.HasBackupPermission);
        Assert.True(s.HasViewServerState);
        Assert.True(s.SupportsNativeCompression);
        Assert.True(s.SupportsBackupEncryption);
        Assert.True(s.SupportsCopyOnly);
        Assert.Contains(s.DefaultBackupCompression, new[] { "On", "Off" });
        Assert.NotNull(s.LastSuccessfulConnectionUtc);
        Assert.Null(s.LastError);
    }

    [Fact]
    public async Task TestConnection_with_explicit_password_overrides_secret_store()
    {
        fx.SkipIfUnavailable();
        var reg = fx.Registration();
        reg.PasswordSecretRef = "does/not/exist";
        var ok = await fx.Gateway.TestConnectionAsync(reg, fx.Password, Ct);
        Assert.True(ok.Success, ok.Diagnosis?.Message);

        var missing = await fx.Gateway.TestConnectionAsync(reg, Ct);
        Assert.False(missing.Success);
        Assert.Equal(DiagnosisCategories.Configuration, missing.Diagnosis!.Category);
    }

    [Fact]
    public async Task TestConnection_wrong_password_is_diagnosed_as_authentication()
    {
        fx.SkipIfUnavailable();
        var result = await fx.Gateway.TestConnectionAsync(fx.Registration(), "definitely-wrong-password", Ct);

        Assert.False(result.Success);
        var d = result.Diagnosis!;
        Assert.Equal(DiagnosisCategories.Authentication, d.Category);
        Assert.NotEmpty(d.Suggestions);
        Assert.Contains("18456", d.TechnicalDetail);
        Assert.DoesNotContain("definitely-wrong-password", d.TechnicalDetail + d.Message + string.Join("", d.Suggestions));
        Assert.Equal(ServerStatus.Degraded, result.Snapshot!.Status);
    }

    [Fact]
    public async Task TestConnection_wrong_port_is_diagnosed_as_network_problem()
    {
        fx.SkipIfUnavailable();
        var reg = fx.Registration(port: 14399, timeoutSeconds: 3);
        var result = await fx.Gateway.TestConnectionAsync(reg, Ct);

        Assert.False(result.Success);
        var d = result.Diagnosis!;
        Assert.Contains(d.Category, new[] { DiagnosisCategories.Network, DiagnosisCategories.Firewall, DiagnosisCategories.Timeout });
        Assert.Contains("14399", d.TechnicalDetail); // TCP probe line
        Assert.NotEmpty(d.Suggestions);
        Assert.Equal(ServerStatus.Offline, result.Snapshot!.Status);
        TestContext.Current.TestOutputHelper?.WriteLine($"{d.Category}: {d.Message}\n{d.TechnicalDetail}");
    }

    [Fact]
    public async Task TestConnection_unknown_host_is_diagnosed_as_dns()
    {
        fx.SkipIfUnavailable();
        var reg = fx.Registration(host: "skynova-no-such-host.invalid", port: 1433, timeoutSeconds: 5);
        var result = await fx.Gateway.TestConnectionAsync(reg, Ct);

        Assert.False(result.Success);
        Assert.Equal(DiagnosisCategories.Dns, result.Diagnosis!.Category);
    }

    [Fact]
    public async Task Discovery_lists_test_database_with_sizes_and_excludes_tempdb()
    {
        fx.SkipIfUnavailable();
        var reg = fx.Registration();
        var dbs = await fx.Gateway.GetDatabasesAsync(reg, Ct);

        Assert.DoesNotContain(dbs, d => d.Name.Equals("tempdb", StringComparison.OrdinalIgnoreCase));
        var master = Assert.Single(dbs, d => d.Name == "master");
        Assert.True(master.IsSystem);
        Assert.Equal("SIMPLE", master.RecoveryModel);

        var db = Assert.Single(dbs, d => d.Name == fx.TestDatabase);
        Assert.Equal(reg.Id, db.ServerId);
        Assert.False(db.IsSystem);
        Assert.Equal("ONLINE", db.State);
        Assert.Equal("FULL", db.RecoveryModel);
        Assert.True(db.CompatibilityLevel >= 100);
        Assert.False(db.IsReadOnly);
        Assert.False(db.IsInAvailabilityGroup);
        Assert.False(db.HasEncryptionKeyTde);
        Assert.True(db.DataSizeBytes >= 20L * 1024 * 1024, $"DataSizeBytes={db.DataSizeBytes}");
        Assert.True(db.LogSizeBytes > 0);
        Assert.Equal(db.DataSizeBytes + db.LogSizeBytes, db.TotalSizeBytes);

        var single = await fx.Gateway.GetDatabaseAsync(reg, fx.TestDatabase, Ct);
        Assert.NotNull(single);
        Assert.Equal(db.DataSizeBytes, single!.DataSizeBytes);
        Assert.Null(await fx.Gateway.GetDatabaseAsync(reg, "SkyNova_does_not_exist", Ct));
        Assert.True(await fx.Gateway.DatabaseExistsAsync(reg, fx.TestDatabase, Ct));
        Assert.False(await fx.Gateway.DatabaseExistsAsync(reg, "SkyNova_does_not_exist", Ct));
    }

    [Fact]
    public async Task Discovery_reports_last_backup_times_in_utc()
    {
        fx.SkipIfUnavailable();
        await fx.GetChainAsync();
        var db = await fx.Gateway.GetDatabaseAsync(fx.Registration(), fx.TestDatabase, Ct);

        Assert.NotNull(db!.LastFullBackupUtc);
        Assert.NotNull(db.LastDiffBackupUtc);
        Assert.NotNull(db.LastLogBackupUtc);
        Assert.Equal(TimeSpan.Zero, db.LastFullBackupUtc!.Value.Offset);
        Assert.True((DateTimeOffset.UtcNow - db.LastFullBackupUtc.Value).Duration() < TimeSpan.FromMinutes(30));

        var lastFull = await fx.Gateway.GetLastNonCopyOnlyFullAsync(fx.Registration(), fx.TestDatabase, Ct);
        Assert.NotNull(lastFull);
        Assert.True((DateTimeOffset.UtcNow - lastFull!.Value).Duration() < TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task Default_paths_are_reported()
    {
        fx.SkipIfUnavailable();
        var (data, log, backup) = await fx.Gateway.GetDefaultPathsAsync(fx.Registration(), Ct);
        Assert.False(string.IsNullOrEmpty(data));
        Assert.False(string.IsNullOrEmpty(log));
        Assert.False(string.IsNullOrEmpty(backup)); // SQL Server 2019+
    }

    [Fact]
    public async Task CheckDb_returns_ok()
    {
        fx.SkipIfUnavailable();
        var summary = await fx.Gateway.RunCheckDbAsync(fx.Registration(), fx.TestDatabase, Ct);
        Assert.StartsWith("OK", summary);
    }
}
