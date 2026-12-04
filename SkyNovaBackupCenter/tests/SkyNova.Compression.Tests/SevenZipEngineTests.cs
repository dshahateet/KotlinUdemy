using SkyNova.Compression.Engines;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Compression.Tests;

public class SevenZipEngineTests
{
    [Fact]
    public void MissingExecutable_IsUnavailableWithReason()
    {
        var engine = new SevenZipCompressionEngine(new SevenZipEngineOptions { ExecutablePath = "/nonexistent/7za.exe" });
        Assert.False(engine.IsAvailable);
        Assert.Contains("not found", engine.UnavailableReason);
        var registry = new CompressionEngineRegistry([engine, new ZstdCompressionEngine()]);
        Assert.DoesNotContain(registry.Available, e => e.Format == ArchiveFormat.SevenZip);
        Assert.Throws<InvalidOperationException>(() => registry.Get(ArchiveFormat.SevenZip));
        Assert.Throws<NotSupportedException>(() => registry.Get(ArchiveFormat.Gzip));
    }

    [Fact]
    public void NoPathSearch_AndEmptyToolsDir_IsUnavailable()
    {
        using var dir = new TempDir();
        var engine = new SevenZipCompressionEngine(new SevenZipEngineOptions { ToolsDirectory = dir.Path, SearchPath = false });
        Assert.False(engine.IsAvailable);
        Assert.NotNull(engine.UnavailableReason);
    }

    [Theory]
    [InlineData(CompressionLevel.Fastest, "-mx=1")]
    [InlineData(CompressionLevel.Fast, "-mx=3")]
    [InlineData(CompressionLevel.Balanced, "-mx=5")]
    [InlineData(CompressionLevel.Automatic, "-mx=5")]
    [InlineData(CompressionLevel.High, "-mx=7")]
    [InlineData(CompressionLevel.Maximum, "-mx=9")]
    [InlineData(CompressionLevel.Ultra, "-mx=9")]
    public void Arguments_MapLevels_AndNeverContainPassword(CompressionLevel level, string mx)
    {
        var args = SevenZipCompressionEngine.BuildCompressArguments("/a/x.7z.part", "/a/x.bak", new CompressionOptions { Level = level, Threads = 4 }, 16L << 30);
        Assert.Equal(["a", "-t7z", "-m0=lzma2"], args.Take(3));
        Assert.Contains(mx, args);
        Assert.Contains("-mmt=4", args);
        Assert.Contains("-bsp1", args);
        Assert.Contains("-bso0", args);
        Assert.Contains("-y", args);
        Assert.Equal(["--", "/a/x.7z.part", "/a/x.bak"], args.TakeLast(3));
        Assert.DoesNotContain(args, a => a.StartsWith("-p", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(level == CompressionLevel.Ultra, args.Contains("-md=64m"));
    }

    [Fact]
    public void Ultra_WithLowMemory_SkipsLargeDictionary_AndLimitsThreads()
    {
        var args = SevenZipCompressionEngine.BuildCompressArguments("a", "b", new CompressionOptions { Level = CompressionLevel.Ultra, Threads = 16, MaxMemoryMb = 1024 }, 16L << 30);
        Assert.DoesNotContain("-md=64m", args);
        var mmt = int.Parse(args.Single(a => a.StartsWith("-mmt=")).Split('=')[1]);
        Assert.InRange(mmt, 1, 2);
        var lowRam = SevenZipCompressionEngine.BuildCompressArguments("a", "b", new CompressionOptions { Level = CompressionLevel.Ultra }, 2L << 30);
        Assert.DoesNotContain("-md=64m", lowRam);
        Assert.Contains("-mmt=on", lowRam);
    }
}
