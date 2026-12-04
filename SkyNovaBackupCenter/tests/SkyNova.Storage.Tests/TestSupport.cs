using System.Security.Cryptography;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Storage;
using SkyNova.Storage.Cloud;

namespace SkyNova.Storage.Tests;

internal sealed class FakeSecretStore : ISecretStore
{
    public Dictionary<string, string> Values { get; } = new();
    public Task SetAsync(string secretRef, string value, CancellationToken ct = default) { lock (Values) Values[secretRef] = value; return Task.CompletedTask; }
    public Task<string?> GetAsync(string secretRef, CancellationToken ct = default) { lock (Values) return Task.FromResult(Values.TryGetValue(secretRef, out var v) ? v : null); }
    public Task DeleteAsync(string secretRef, CancellationToken ct = default) { lock (Values) Values.Remove(secretRef); return Task.CompletedTask; }
    public Task<IReadOnlyList<string>> ListRefsAsync(CancellationToken ct = default) { lock (Values) return Task.FromResult<IReadOnlyList<string>>(Values.Keys.ToList()); }
}

internal sealed class FakeAccounts(params CloudAccount[] accounts) : ICloudAccountResolver
{
    public Task<CloudAccount?> GetAsync(Guid accountId, CancellationToken ct) => Task.FromResult(accounts.FirstOrDefault(a => a.Id == accountId));
}

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
}

internal sealed class SyncProgress(Action<long> onReport) : IProgress<long>
{
    public List<long> Reports { get; } = new();
    public void Report(long value) { Reports.Add(value); onReport(value); }
}

internal sealed class TempDir : IDisposable
{
    public TempDir() { Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skynova-storage-tests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Path); }
    public string Path { get; }
    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);
    public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}

internal static class TestData
{
    public static byte[] Bytes(int size, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    public static string WriteFile(string path, int size, int seed = 1)
    {
        File.WriteAllBytes(path, Bytes(size, seed));
        return path;
    }

    public static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    public static string Sha256File(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    public static RetryPolicy FastRetry { get; } = new() { MaxAttempts = 5, BaseDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5) };

    public static CloudTransferOptions FastOptions { get; } = new()
    {
        GoogleChunkSize = 256 * 1024,
        OneDriveFragmentSize = 320 * 1024,
        Retry = FastRetry,
    };

    public static Func<string?, Task> Capture(List<string?> states) => s => { states.Add(s); return Task.CompletedTask; };
}
