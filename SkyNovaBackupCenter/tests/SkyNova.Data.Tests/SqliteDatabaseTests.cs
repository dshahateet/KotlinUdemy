using Microsoft.Data.Sqlite;

namespace SkyNova.Data.Tests;

public sealed class SqliteDatabaseTests : IAsyncLifetime
{
    private readonly TempDatabase _t = new();
    public ValueTask InitializeAsync() => _t.InitializeAsync();
    public ValueTask DisposeAsync() => _t.DisposeAsync();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrate_creates_latest_schema_and_is_idempotent()
    {
        var latest = Migrations.All.Max(m => m.Version);
        Assert.Equal(latest, await _t.Db.GetSchemaVersionAsync(Ct));

        await _t.Db.MigrateAsync(Ct);
        await _t.Db.MigrateAsync(Ct);
        Assert.Equal(latest, await _t.Db.GetSchemaVersionAsync(Ct));

        using var c = _t.OpenRaw();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM schema_version";
        Assert.Equal((long)Migrations.All.Count, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public async Task Migrate_preserves_existing_data()
    {
        var settings = new SettingsRepository(_t.Db);
        await settings.SetAsync("k", "v", Ct);
        await _t.Db.MigrateAsync(Ct);
        Assert.Equal("v", await settings.GetAsync<string>("k", Ct));
    }

    [Fact]
    public async Task Migrations_have_unique_increasing_versions()
    {
        var versions = Migrations.All.Select(m => m.Version).ToList();
        Assert.Equal(versions.OrderBy(v => v), versions);
        Assert.Equal(versions.Count, versions.Distinct().Count());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Database_uses_wal_and_foreign_keys()
    {
        await using var c = await _t.Db.OpenAsync(Ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", (string)(await cmd.ExecuteScalarAsync(Ct))!);
        cmd.CommandText = "PRAGMA foreign_keys;";
        Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync(Ct))!);
    }

    [Fact]
    public async Task IntegrityCheck_reports_ok()
        => Assert.Equal("ok", await _t.Db.IntegrityCheckAsync(Ct));

    [Fact]
    public async Task BackupTo_produces_readable_consistent_copy_and_refuses_to_overwrite()
    {
        var settings = new SettingsRepository(_t.Db);
        await settings.SetAsync("greeting", "hello", Ct);
        var copyPath = Path.Combine(_t.Directory, "copy", "backup.db");
        Directory.CreateDirectory(Path.GetDirectoryName(copyPath)!);

        await _t.Db.BackupToAsync(copyPath, Ct);
        Assert.True(File.Exists(copyPath));

        var copy = new SqliteDatabase(copyPath);
        Assert.Equal("ok", await copy.IntegrityCheckAsync(Ct));
        Assert.Equal(await _t.Db.GetSchemaVersionAsync(Ct), await copy.GetSchemaVersionAsync(Ct));
        Assert.Equal("hello", await new SettingsRepository(copy).GetAsync<string>("greeting", Ct));

        await Assert.ThrowsAsync<IOException>(() => _t.Db.BackupToAsync(copyPath, Ct));
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void Constructor_creates_missing_directory()
    {
        var path = Path.Combine(_t.Directory, "nested", "deeper", "x.db");
        _ = new SqliteDatabase(path);
        Assert.True(Directory.Exists(Path.GetDirectoryName(path)));
    }
}
