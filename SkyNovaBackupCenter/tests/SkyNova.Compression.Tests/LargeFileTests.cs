using SkyNova.Compression.Engines;
using SkyNova.Core.Abstractions;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Compression.Tests;

/// <summary>
/// &gt;4 GiB round trips (Zip64 / large zstd frames) on a sparse file. Takes ~1 min and needs a little disk;
/// runs only when SKYNOVA_LARGE_TESTS=1.
/// </summary>
[Trait("Category", "Large")]
public class LargeFileTests
{
    private const long Size = 4L * 1024 * 1024 * 1024 + 300L * 1024 * 1024 + 7; // 4.3 GiB

    private static bool Enabled => Environment.GetEnvironmentVariable("SKYNOVA_LARGE_TESTS") == "1";

    [Fact]
    public async Task Zip_Over4GiB_UsesZip64_AndRoundTrips() => await RoundTripAsync(new ZipCompressionEngine());

    [Fact]
    public async Task Zstd_Over4GiB_RoundTrips() => await RoundTripAsync(new ZstdCompressionEngine());

    private static async Task RoundTripAsync(ICompressionEngine engine)
    {
        if (!Enabled) { Assert.Skip("Large test: set SKYNOVA_LARGE_TESTS=1 to run."); return; }
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var src = dir.File("big.bak");
        await using (var fs = new FileStream(src, FileMode.CreateNew, FileAccess.Write))
        {
            fs.SetLength(Size); // sparse zeros ...
            // ... with some non-zero markers so ordering errors would be detected
            foreach (var off in new[] { 0L, 1L << 30, (4L << 30) + 5, Size - 4096 })
            {
                fs.Position = off;
                await fs.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"marker@{off}"), ct);
            }
        }
        var srcHash = await Sha256Hasher.ComputeFileAsync(src, null, ct);
        var archive = dir.File("big.bak" + engine.Extension);
        var r = await engine.CompressAsync(src, archive, new CompressionOptions { Level = CompressionLevel.Fastest, Threads = 4 }, null, ct);
        Assert.Equal(Size, r.InputBytes);

        if (engine is ZipCompressionEngine)
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(archive);
            Assert.Equal(Size, Assert.Single(zip.Entries).Length);
            var sevenZip = TestData.FindOnPath("7z", "7za", "7zz");
            if (sevenZip is not null)
            {
                var (exit, output) = TestData.Run(sevenZip, "t", archive);
                Assert.True(exit == 0, output);
            }
        }

        var (hash, length) = await engine.HashDecompressedAsync(archive, null, ct);
        Assert.Equal(Size, length);
        Assert.Equal(srcHash, hash);
    }
}
