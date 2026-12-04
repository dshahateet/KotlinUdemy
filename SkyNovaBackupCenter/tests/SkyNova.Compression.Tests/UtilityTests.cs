using System.Security.Cryptography;
using SkyNova.Compression.Engines;
using SkyNova.Core.Model;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Compression.Tests;

public class UtilityTests
{
    [Fact]
    public async Task Sha256Hasher_MatchesFrameworkHash_AndReportsProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("x.bin"), DataKind.Random, 3 * 1024 * 1024 + 5);
        long last = 0;
        var hash = await Sha256Hasher.ComputeFileAsync(src, new SyncProgress<long>(v => last = v), ct);
        Assert.Equal(TestData.Sha256(src), hash);
        Assert.Equal(hash.ToLowerInvariant(), hash);
        Assert.Equal(new FileInfo(src).Length, last);
    }

    [Fact]
    public async Task Sha256Hasher_HonoursCancellation()
    {
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("x.bin"), DataKind.Random, 1024 * 1024);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sha256Hasher.ComputeFileAsync(src, null, cts.Token));
    }

    [Fact]
    public async Task HashingWriteStream_HashesAndForwards()
    {
        var data = RandomNumberGenerator.GetBytes(100_000);
        using var copy = new MemoryStream();
        using var sink = new HashingWriteStream(copy);
        await sink.WriteAsync(data.AsMemory(0, 40_000), TestContext.Current.CancellationToken);
        sink.Write(data, 40_000, 60_000);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), sink.GetHashHex());
        Assert.Equal(data.Length, sink.Length);
        Assert.Equal(data, copy.ToArray());
        Assert.Throws<InvalidOperationException>(() => sink.Write(data, 0, 1));
    }

    [Fact]
    public async Task Sampler_RandomData_IsNearZero()
    {
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("r.bin"), DataKind.Random, 24 * 1024 * 1024);
        var pct = await CompressionSampler.EstimateSavingsPercentAsync(src, ct: TestContext.Current.CancellationToken);
        Assert.InRange(pct, 0, 1.0);
    }

    [Fact]
    public async Task Sampler_RepetitiveData_IsHigh()
    {
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("t.sql"), DataKind.Text, 40 * 1024 * 1024);
        var pct = await CompressionSampler.EstimateSavingsPercentAsync(src, ct: TestContext.Current.CancellationToken);
        Assert.True(pct > 60, $"expected high saving, got {pct}");

        var zeros = dir.File("z.bin");
        await using (var fs = File.Create(zeros)) fs.SetLength(10 * 1024 * 1024);
        Assert.True(await CompressionSampler.EstimateSavingsPercentAsync(zeros, ct: TestContext.Current.CancellationToken) > 99);

        var empty = TestData.Create(dir.File("e.bin"), DataKind.Empty);
        Assert.Equal(0, await CompressionSampler.EstimateSavingsPercentAsync(empty, ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Benchmark_VerifiesEachCandidate_AndCleansUp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("db.bak"), DataKind.Text, 3 * 1024 * 1024);
        var work = Directory.CreateDirectory(dir.File("bench")).FullName;
        var registry = new CompressionEngineRegistry([new ZstdCompressionEngine(), new GzipCompressionEngine(), new ZipCompressionEngine(),
            new SevenZipCompressionEngine()]);
        var bench = new CompressionBenchmark(registry);
        var results = await bench.RunAsync(src,
            [(ArchiveFormat.Zstd, CompressionLevel.Fast), (ArchiveFormat.Zstd, CompressionLevel.High), (ArchiveFormat.Gzip, CompressionLevel.Balanced),
             (ArchiveFormat.Zip, CompressionLevel.Fastest), (ArchiveFormat.SevenZip, CompressionLevel.Fast), (ArchiveFormat.None, CompressionLevel.Fast)],
            new SkyNova.Core.Abstractions.CompressionOptions { Threads = 2 }, work, null, ct);

        Assert.Equal(6, results.Count);
        foreach (var r in results.Where(r => r.Format != ArchiveFormat.None && registry.TryGet(r.Format, out _)))
        {
            Assert.True(r.Success && r.Verified, $"{r.Format}/{r.Level}: {r.Error}");
            Assert.True(r.SavingsPercent > 50);
            Assert.True(r.OutputBytes > 0);
        }
        Assert.False(results[^1].Success);
        Assert.Empty(Directory.GetFiles(work));
    }

    [Fact]
    public void Registry_ExposesAllFormats()
    {
        var registry = CompressionEngineRegistry.CreateDefault();
        Assert.Equal(".zst", registry.Get(ArchiveFormat.Zstd).Extension);
        Assert.Equal(".gz", registry.Get(ArchiveFormat.Gzip).Extension);
        Assert.Equal(".zip", registry.Get(ArchiveFormat.Zip).Extension);
        Assert.Equal(4, registry.All.Count);
        Assert.Equal(ArchiveFormat.Zstd, registry.FindByFileName("a.bak.ZST")!.Format);
        Assert.Null(registry.FindByFileName("a.bak"));
    }

    [Theory]
    [InlineData(CompressionLevel.Fastest, 1)]
    [InlineData(CompressionLevel.Fast, 3)]
    [InlineData(CompressionLevel.Balanced, 6)]
    [InlineData(CompressionLevel.High, 12)]
    [InlineData(CompressionLevel.Maximum, 17)]
    [InlineData(CompressionLevel.Ultra, 19)]
    [InlineData(CompressionLevel.Automatic, 6)]
    public void Zstd_LevelMap(CompressionLevel level, int expected) => Assert.Equal(expected, ZstdCompressionEngine.MapLevel(level));

    [Fact]
    public void Zstd_MemoryLimit_LowersWindowLogOnly()
    {
        Assert.Null(ZstdCompressionEngine.WindowLogFor(new() { Level = CompressionLevel.Ultra }));
        Assert.Null(ZstdCompressionEngine.WindowLogFor(new() { Level = CompressionLevel.Ultra, MaxMemoryMb = 8192 }));
        Assert.Equal(21, ZstdCompressionEngine.WindowLogFor(new() { Level = CompressionLevel.Ultra, MaxMemoryMb = 16, Threads = 2 }));
    }
}
