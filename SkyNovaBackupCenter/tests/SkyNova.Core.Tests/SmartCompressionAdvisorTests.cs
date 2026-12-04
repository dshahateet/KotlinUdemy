using SkyNova.Core.Compression;
using SkyNova.Core.Model;

namespace SkyNova.Core.Tests;

public class SmartCompressionAdvisorTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private static CompressionSettings Smart(double threshold = 5) => new() { Format = ArchiveFormat.Smart, Level = CompressionLevel.Automatic, MinimumAdditionalSavingsPercent = threshold };

    private static CompressionContext Ctx(bool native = false, double? sample = null, IReadOnlyList<CompressionHistoryEntry>? history = null,
        long bytes = 10 * GiB, long free = 0, TimeSpan? budget = null, long memory = 0, bool encrypted = false) => new()
    {
        BackupFileBytes = bytes, NativeCompressed = native, SampleSavingsPercent = sample, History = history ?? Array.Empty<CompressionHistoryEntry>(),
        StagingFreeBytes = free, TimeBudget = budget, AvailableMemoryBytes = memory, SqlEncrypted = encrypted, LogicalProcessors = 8,
    };

    [Theory]
    [InlineData(ArchiveFormat.None)]
    [InlineData(ArchiveFormat.NativeOnly)]
    public void Plans_without_additional_compression_skip(ArchiveFormat format)
    {
        var d = SmartCompressionAdvisor.Decide(new CompressionSettings { Format = format }, Ctx());
        Assert.False(d.Compress);
        Assert.Equal(ArchiveFormat.None, d.Format);
        Assert.NotEmpty(d.Reasons);
    }

    [Fact]
    public void Sql_encrypted_backup_is_never_recompressed()
    {
        var d = SmartCompressionAdvisor.Decide(Smart(), Ctx(encrypted: true, sample: 80));
        Assert.False(d.Compress);
        Assert.Contains("encrypted", d.Reasons.Single());
    }

    [Fact]
    public void Explicit_format_is_used_and_automatic_level_becomes_balanced()
    {
        var d = SmartCompressionAdvisor.Decide(new CompressionSettings { Format = ArchiveFormat.Zstd, Level = CompressionLevel.Automatic }, Ctx());
        Assert.True(d.Compress);
        Assert.Equal(ArchiveFormat.Zstd, d.Format);
        Assert.Equal(CompressionLevel.Balanced, d.Level);

        var high = SmartCompressionAdvisor.Decide(new CompressionSettings { Format = ArchiveFormat.SevenZip, Level = CompressionLevel.High }, Ctx());
        Assert.Equal((ArchiveFormat.SevenZip, CompressionLevel.High), (high.Format, high.Level));
    }

    [Fact]
    public void Explicit_format_warns_when_sample_shows_little_gain()
    {
        var d = SmartCompressionAdvisor.Decide(new CompressionSettings { Format = ArchiveFormat.Zstd, MinimumAdditionalSavingsPercent = 10 }, Ctx(sample: 1));
        Assert.True(d.Compress);
        Assert.Contains(d.Reasons, r => r.Contains("discarded"));
    }

    [Fact]
    public void History_takes_precedence_over_sample()
    {
        var history = new[] { new CompressionHistoryEntry(ArchiveFormat.Zstd, CompressionLevel.Balanced, 10 * GiB, (long)(9.8 * GiB), 60, false) }; // 2%
        var d = SmartCompressionAdvisor.Decide(Smart(), Ctx(sample: 70, history: history));
        Assert.False(d.Compress);
        Assert.Contains(d.Reasons, r => r.Contains("previous run"));
        Assert.Contains(d.Reasons, r => r.Contains("threshold"));
    }

    [Fact]
    public void History_with_different_native_compression_is_ignored()
    {
        var history = new[] { new CompressionHistoryEntry(ArchiveFormat.Zstd, CompressionLevel.Balanced, 10 * GiB, 9 * GiB, 60, NativeCompressed: true) };
        var d = SmartCompressionAdvisor.Decide(Smart(), Ctx(native: false, sample: 70, history: history));
        Assert.True(d.Compress);
        Assert.Contains(d.Reasons, r => r.Contains("Sample compression test saved 70.0%"));
    }

    [Fact]
    public void Sample_used_when_no_history_and_below_threshold_skips()
    {
        var d = SmartCompressionAdvisor.Decide(Smart(threshold: 5), Ctx(sample: 3));
        Assert.False(d.Compress);
        Assert.Contains(d.Reasons, r => r.Contains("Sample"));
    }

    [Fact]
    public void Heuristics_natively_compressed_backup_is_not_recompressed()
    {
        var d = SmartCompressionAdvisor.Decide(Smart(), Ctx(native: true));
        Assert.False(d.Compress);
        Assert.Contains(d.Reasons, r => r.Contains("natively compressed"));
    }

    [Fact]
    public void Heuristics_uncompressed_backup_is_compressed()
    {
        var d = SmartCompressionAdvisor.Decide(Smart(), Ctx(native: false));
        Assert.True(d.Compress);
        Assert.NotEqual(ArchiveFormat.None, d.Format);
        Assert.NotEqual(ArchiveFormat.Smart, d.Format);
        Assert.NotNull(d.ExpectedSavingsPercent);
        Assert.NotNull(d.ExpectedDuration);
    }

    [Fact]
    public void Threshold_is_inclusive_of_savings_equal_to_minimum()
    {
        // expected 5% with threshold 5% -> not below the threshold -> compress
        Assert.True(SmartCompressionAdvisor.Decide(Smart(5), Ctx(sample: 5)).Compress);
        Assert.False(SmartCompressionAdvisor.Decide(Smart(5.1), Ctx(sample: 5)).Compress);
    }

    [Fact]
    public void Not_enough_staging_space_skips()
    {
        var d = SmartCompressionAdvisor.Decide(Smart(), Ctx(sample: 50, free: 1 * GiB));
        Assert.False(d.Compress);
        Assert.Contains(d.Reasons, r => r.Contains("staging space"));
    }

    [Fact]
    public void Tiny_time_budget_skips()
    {
        var d = SmartCompressionAdvisor.Decide(Smart(), Ctx(sample: 50, bytes: 100 * GiB, budget: TimeSpan.FromSeconds(1)));
        Assert.False(d.Compress);
        Assert.Contains(d.Reasons, r => r.Contains("next scheduled run"));
    }

    [Fact]
    public void Limited_memory_excludes_7zip()
    {
        var d = SmartCompressionAdvisor.Decide(Smart(), Ctx(sample: 50, memory: 1 * GiB));
        Assert.True(d.Compress);
        Assert.Equal(ArchiveFormat.Zstd, d.Format);
        Assert.Contains(d.Reasons, r => r.Contains("Limited memory"));
    }

    [Fact]
    public void Explicit_level_with_smart_format_is_respected()
    {
        var s = Smart(); s.Level = CompressionLevel.Fast;
        var d = SmartCompressionAdvisor.Decide(s, Ctx(sample: 50));
        Assert.True(d.Compress);
        Assert.Equal(CompressionLevel.Fast, d.Level);
    }

    [Theory]
    [InlineData(100, 95, 5, true)]
    [InlineData(100, 96, 5, false)]
    [InlineData(100, 100, 0, true)]
    [InlineData(100, 120, 0, false)]
    [InlineData(0, 0, 0, false)]
    [InlineData(1000, 400, 50, true)]
    public void IsWorthKeeping(long bak, long archive, double min, bool expected)
        => Assert.Equal(expected, SmartCompressionAdvisor.IsWorthKeeping(bak, archive, min));

    [Fact]
    public void History_entry_math()
    {
        var h = new CompressionHistoryEntry(ArchiveFormat.Zstd, CompressionLevel.Fast, 1000, 250, 4, false);
        Assert.Equal(75, h.SavingsPercent, 6);
        Assert.Equal(250, h.BytesPerSecond, 6);
        Assert.Equal(0, new CompressionHistoryEntry(ArchiveFormat.Zstd, CompressionLevel.Fast, 0, 0, 0, false).SavingsPercent);
    }
}
