using System.Collections.Concurrent;
using System.Security.Cryptography;
using SkyNova.Core.Abstractions;

namespace SkyNova.Security.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skynova-stest-" + Guid.NewGuid().ToString("N")[..10]);
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>In-memory secret store for tests.</summary>
public sealed class MemorySecretStore : ISecretStore
{
    public ConcurrentDictionary<string, string> Values { get; } = new();
    public Task SetAsync(string secretRef, string value, CancellationToken ct = default) { Values[secretRef] = value; return Task.CompletedTask; }
    public Task<string?> GetAsync(string secretRef, CancellationToken ct = default) => Task.FromResult(Values.TryGetValue(secretRef, out var v) ? v : null);
    public Task DeleteAsync(string secretRef, CancellationToken ct = default) { Values.TryRemove(secretRef, out _); return Task.CompletedTask; }
    public Task<IReadOnlyList<string>> ListRefsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(Values.Keys.ToList());
}

public sealed class FixedClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;
}

public static class Bytes
{
    public static byte[] Random(int n) => RandomNumberGenerator.GetBytes(n);
    public static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(System.IO.File.ReadAllBytes(path)));
}
