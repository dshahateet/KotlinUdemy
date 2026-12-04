using Microsoft.Data.Sqlite;

namespace SkyNova.Data.Tests;

/// <summary>A migrated SQLite database in its own temp directory; deleted on dispose.</summary>
public sealed class TempDatabase : IAsyncLifetime
{
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "skynova-data-tests", Guid.NewGuid().ToString("N"));
    public SqliteDatabase Db { get; private set; } = null!;
    public string FilePath => Path.Combine(Directory, "skynova.db");

    public async ValueTask InitializeAsync()
    {
        Db = new SqliteDatabase(FilePath);
        await Db.MigrateAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true); }
        catch (IOException) { /* best effort */ }
        return ValueTask.CompletedTask;
    }

    /// <summary>Raw connection that bypasses the repositories (used to simulate tampering).</summary>
    public SqliteConnection OpenRaw()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = FilePath, Pooling = false }.ToString());
        c.Open();
        return c;
    }
}
