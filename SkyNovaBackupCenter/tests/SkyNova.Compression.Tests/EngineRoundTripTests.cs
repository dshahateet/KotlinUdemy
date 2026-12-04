using SkyNova.Compression.Engines;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Compression.Tests;

public class EngineRoundTripTests
{
    private static readonly CompressionEngineRegistry Registry = CompressionEngineRegistry.CreateDefault();

    public static TheoryData<ArchiveFormat, DataKind, CompressionLevel, int, bool> Cases()
    {
        var data = new TheoryData<ArchiveFormat, DataKind, CompressionLevel, int, bool>();
        foreach (var f in new[] { ArchiveFormat.Zstd, ArchiveFormat.Gzip, ArchiveFormat.Zip, ArchiveFormat.SevenZip })
        {
            foreach (var k in new[] { DataKind.Text, DataKind.Random, DataKind.Empty, DataKind.Tiny })
                data.Add(f, k, CompressionLevel.Fast, 1, false);
            data.Add(f, DataKind.Text, CompressionLevel.Balanced, 4, true);  // multithreaded + low priority
            data.Add(f, DataKind.Text, CompressionLevel.Automatic, 0, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task RoundTrip_PreservesContent(ArchiveFormat format, DataKind kind, CompressionLevel level, int threads, bool lowPriority)
    {
        var ct = TestContext.Current.CancellationToken;
        if (!Registry.TryGet(format, out var engine) || engine is null) { Assert.Skip($"{format} not available"); return; }

        using var dir = new TempDir();
        var src = TestData.Create(dir.File("db.bak"), kind);
        var srcHash = TestData.Sha256(src);
        var srcLen = new FileInfo(src).Length;
        var archive = dir.File("db.bak" + engine.Extension);

        long lastProgress = 0;
        var result = await engine.CompressAsync(src, archive,
            new CompressionOptions { Level = level, Threads = threads, LowPriority = lowPriority },
            new SyncProgress<long>(v => lastProgress = v), ct);

        Assert.True(File.Exists(archive));
        Assert.False(File.Exists(archive + ".part"));
        Assert.Equal(Path.GetFullPath(archive), result.OutputPath);
        Assert.Equal(srcLen, result.InputBytes);
        Assert.Equal(new FileInfo(archive).Length, result.OutputBytes);
        Assert.True(result.Duration > TimeSpan.Zero);
        Assert.False(string.IsNullOrEmpty(result.EngineDetail));
        if (srcLen > 0) Assert.Equal(srcLen, lastProgress);
        if (kind == DataKind.Text) Assert.True(result.OutputBytes < srcLen / 2, $"text should compress well ({result.OutputBytes}/{srcLen})");

        var (hash, length) = await engine.HashDecompressedAsync(archive, null, ct);
        Assert.Equal(srcHash, hash);
        Assert.Equal(srcLen, length);

        var restored = dir.File("restored.bak");
        await engine.DecompressAsync(archive, restored, null, ct);
        Assert.Equal(srcHash, TestData.Sha256(restored));
        Assert.False(File.Exists(restored + ".part"));
    }

    [Theory]
    [InlineData(ArchiveFormat.Zstd)]
    [InlineData(ArchiveFormat.Gzip)]
    [InlineData(ArchiveFormat.Zip)]
    [InlineData(ArchiveFormat.SevenZip)]
    public async Task Compress_NeverOverwritesExistingDestination(ArchiveFormat format)
    {
        var ct = TestContext.Current.CancellationToken;
        if (!Registry.TryGet(format, out var engine) || engine is null) { Assert.Skip($"{format} not available"); return; }
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("db.bak"), DataKind.Text, 64 * 1024);
        var dest = dir.File("db.bak" + engine.Extension);
        File.WriteAllText(dest, "existing");

        await Assert.ThrowsAsync<IOException>(() => engine.CompressAsync(src, dest, new CompressionOptions(), null, ct));
        Assert.Equal("existing", File.ReadAllText(dest));
        Assert.False(File.Exists(dest + ".part"));

        // Decompression must not overwrite either.
        var archive = dir.File("ok" + engine.Extension);
        await engine.CompressAsync(src, archive, new CompressionOptions(), null, ct);
        var existingRestore = dir.File("restore.bak");
        File.WriteAllText(existingRestore, "keep");
        await Assert.ThrowsAsync<IOException>(() => engine.DecompressAsync(archive, existingRestore, null, ct));
        Assert.Equal("keep", File.ReadAllText(existingRestore));
    }

    [Theory]
    [InlineData(ArchiveFormat.Zstd, false)]
    [InlineData(ArchiveFormat.Zstd, true)]
    [InlineData(ArchiveFormat.Gzip, false)]
    [InlineData(ArchiveFormat.Zip, false)]
    [InlineData(ArchiveFormat.Zip, true)]
    public async Task Cancellation_DeletesPartFile_Managed(ArchiveFormat format, bool lowPriority)
    {
        if (!Registry.TryGet(format, out var engine) || engine is null) { Assert.Skip($"{format} not available"); return; }
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("db.bak"), DataKind.Random, 16 * 1024 * 1024);
        var dest = dir.File("db.bak" + engine.Extension);
        using var cts = new CancellationTokenSource();
        bool partSeen = false;
        var progress = new SyncProgress<long>(v =>
        {
            if (v >= 3 * 1024 * 1024 && !cts.IsCancellationRequested)
            {
                partSeen = File.Exists(dest + ".part");
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.CompressAsync(src, dest, new CompressionOptions { Level = CompressionLevel.Fast, LowPriority = lowPriority }, progress, cts.Token));
        Assert.True(partSeen, "output must be written to a .part file while running");
        Assert.False(File.Exists(dest + ".part"));
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task Cancellation_KillsSevenZipAndDeletesPartFile()
    {
        if (!Registry.TryGet(ArchiveFormat.SevenZip, out var engine) || engine is null) { Assert.Skip("7-Zip not available"); return; }
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("db.bak"), DataKind.Random, 96 * 1024 * 1024);
        var dest = dir.File("db.bak.7z");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.CompressAsync(src, dest, new CompressionOptions { Level = CompressionLevel.Maximum, Threads = 1 }, null, cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20));
        Assert.False(File.Exists(dest + ".part"));
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task Decompress_CorruptArchive_FailsAndLeavesNoOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("db.bak"), DataKind.Text, 2 * 1024 * 1024);
        foreach (var engine in Registry.Available)
        {
            var archive = dir.File("a" + engine.Extension);
            await engine.CompressAsync(src, archive, new CompressionOptions(), null, ct);
            var bytes = await File.ReadAllBytesAsync(archive, ct);
            var truncated = dir.File("t" + engine.Extension);
            await File.WriteAllBytesAsync(truncated, bytes.AsMemory(0, bytes.Length / 2), ct);
            var restored = dir.File($"restored-{engine.Format}.bak");
            var ex = await Record.ExceptionAsync(() => engine.DecompressAsync(truncated, restored, null, ct));
            Assert.True(ex is not null, $"{engine.Format}: truncated archive must fail");
            Assert.False(File.Exists(restored), engine.Format.ToString());
            Assert.False(File.Exists(restored + ".part"), engine.Format.ToString());
        }
    }

    [Fact]
    public async Task Zstd_Output_IsReadableByZstdCli()
    {
        var ct = TestContext.Current.CancellationToken;
        var zstd = TestData.FindOnPath("zstd", "zstd.exe");
        if (zstd is null) { Assert.Skip("zstd CLI not installed"); return; }
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("db.bak"), DataKind.Text, 8 * 1024 * 1024);
        foreach (var threads in new[] { 1, 4 })
        {
            var archive = dir.File($"db{threads}.bak.zst");
            await new ZstdCompressionEngine().CompressAsync(src, archive, new CompressionOptions { Level = CompressionLevel.High, Threads = threads, MaxMemoryMb = 64 }, null, ct);
            var (testExit, testOut) = TestData.Run(zstd, "-t", "-q", archive);
            Assert.True(testExit == 0, testOut);
            var outFile = dir.File($"cli{threads}.bak");
            var (exit, output) = TestData.Run(zstd, "-d", "-q", "-o", outFile, archive);
            Assert.True(exit == 0, output);
            Assert.Equal(TestData.Sha256(src), TestData.Sha256(outFile));
        }
    }

    [Fact]
    public async Task Zstd_CanReadFilesProducedByZstdCli()
    {
        var ct = TestContext.Current.CancellationToken;
        var zstd = TestData.FindOnPath("zstd", "zstd.exe");
        if (zstd is null) { Assert.Skip("zstd CLI not installed"); return; }
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("db.bak"), DataKind.Text, 3 * 1024 * 1024);
        var archive = dir.File("cli.zst");
        Assert.Equal(0, TestData.Run(zstd, "-q", "-3", "-o", archive, src).ExitCode);
        var (hash, len) = await new ZstdCompressionEngine().HashDecompressedAsync(archive, null, ct);
        Assert.Equal(TestData.Sha256(src), hash);
        Assert.Equal(new FileInfo(src).Length, len);
    }

    [Fact]
    public async Task SevenZip_Output_PassesSevenZipTest()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = new SevenZipCompressionEngine();
        if (!engine.IsAvailable) { Assert.Skip(engine.UnavailableReason!); return; }
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("db.bak"), DataKind.Text, 4 * 1024 * 1024);
        var archive = dir.File("db.bak.7z");
        var progressValues = new List<long>();
        var r = await engine.CompressAsync(src, archive, new CompressionOptions { Level = CompressionLevel.Ultra, Threads = 2, LowPriority = true },
            new SyncProgress<long>(progressValues.Add), ct);
        Assert.Contains("-mx=9", r.EngineDetail);
        Assert.NotEmpty(progressValues);
        Assert.Equal(new FileInfo(src).Length, progressValues[^1]);

        var (exit, output) = TestData.Run(engine.ExecutablePath!, "t", archive);
        Assert.True(exit == 0, output);
        Assert.Contains("Everything is Ok", output);
        var (_, listing) = TestData.Run(engine.ExecutablePath!, "l", archive);
        Assert.Contains("db.bak", listing);
        Assert.Contains("LZMA2", TestData.Run(engine.ExecutablePath!, "l", "-slt", archive).Output);
    }

    [Fact]
    public async Task Zip_Output_ContainsSingleEntryNamedAfterSource()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var src = TestData.Create(dir.File("Sales_FULL_20261204.bak"), DataKind.Text, 1024 * 1024);
        var archive = dir.File("out.zip");
        await new ZipCompressionEngine().CompressAsync(src, archive, new CompressionOptions(), null, ct);
        using var zip = System.IO.Compression.ZipFile.OpenRead(archive);
        var entry = Assert.Single(zip.Entries);
        Assert.Equal("Sales_FULL_20261204.bak", entry.FullName);
        Assert.Equal(new FileInfo(src).Length, entry.Length);
    }
}

public class ExternalToolCompatibilityTests
{
    [Fact]
    public async Task Gzip_Output_IsReadableByGzip_IncludingEmptyFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var gzip = TestData.FindOnPath("gzip");
        if (gzip is null) { Assert.Skip("gzip not installed"); return; }
        using var dir = new TempDir();
        foreach (var kind in new[] { DataKind.Empty, DataKind.Text })
        {
            var src = TestData.Create(dir.File($"{kind}.bak"), kind, 512 * 1024);
            var archive = src + ".gz";
            await new SkyNova.Compression.Engines.GzipCompressionEngine().CompressAsync(src, archive, new(), null, ct);
            var (exit, output) = TestData.Run(gzip, "-t", archive);
            Assert.True(exit == 0, $"{kind}: {output}");
        }
    }
}
