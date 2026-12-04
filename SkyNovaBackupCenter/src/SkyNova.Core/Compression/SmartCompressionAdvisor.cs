using SkyNova.Core.Model;

namespace SkyNova.Core.Compression;

/// <summary>Everything the advisor may consider. All fields are measured, never assumed.</summary>
public sealed class CompressionContext
{
    public required long BackupFileBytes { get; init; }
    public long DatabaseBytes { get; init; }
    public bool NativeCompressed { get; init; }
    public bool SqlEncrypted { get; init; }   // encrypted .bak (native encryption or TDE without MAXTRANSFERSIZE) is incompressible
    public int LogicalProcessors { get; init; } = Environment.ProcessorCount;
    public long AvailableMemoryBytes { get; init; }
    public long StagingFreeBytes { get; init; }
    /// <summary>Measured throughput of the staging disk in bytes/s (0 = unknown).</summary>
    public double DiskBytesPerSecond { get; init; }
    /// <summary>Slowest required upload in bytes/s (0 = none/unknown). Slow links favour smaller output.</summary>
    public double SlowestUploadBytesPerSecond { get; init; }
    /// <summary>Saving (0..100) observed by compressing a sample of the file with fast zstd. Null = not sampled.</summary>
    public double? SampleSavingsPercent { get; init; }
    /// <summary>Previous results for the same database (newest first).</summary>
    public IReadOnlyList<CompressionHistoryEntry> History { get; init; } = Array.Empty<CompressionHistoryEntry>();
    /// <summary>Time until the next scheduled run of this database; compression should finish well before it.</summary>
    public TimeSpan? TimeBudget { get; init; }
}

public sealed record CompressionHistoryEntry(ArchiveFormat Format, CompressionLevel Level, long InputBytes, long OutputBytes, double Seconds, bool NativeCompressed)
{
    public double SavingsPercent => InputBytes <= 0 ? 0 : 100.0 * (1 - (double)OutputBytes / InputBytes);
    public double BytesPerSecond => Seconds <= 0 ? 0 : InputBytes / Seconds;
}

public sealed class CompressionDecision
{
    public bool Compress { get; init; }
    public ArchiveFormat Format { get; init; }
    public CompressionLevel Level { get; init; }
    public double? ExpectedSavingsPercent { get; init; }
    public TimeSpan? ExpectedDuration { get; init; }
    public List<string> Reasons { get; init; } = new();

    public static CompressionDecision Skip(params string[] reasons) => new() { Compress = false, Format = ArchiveFormat.None, Level = CompressionLevel.Fastest, Reasons = reasons.ToList() };
}

public static class SmartCompressionAdvisor
{
    private const long GiB = 1024L * 1024 * 1024;

    /// <summary>Rough single-thread throughput (bytes/s) used only when no history exists. Conservative.</summary>
    public static double EstimatedThroughput(ArchiveFormat f, CompressionLevel l, int threads) => f switch
    {
        ArchiveFormat.Zstd => l switch
        {
            CompressionLevel.Fastest => 400e6, CompressionLevel.Fast => 250e6, CompressionLevel.Balanced => 90e6,
            CompressionLevel.High => 35e6, CompressionLevel.Maximum => 8e6, _ => 3e6,
        } * Math.Max(1, threads) * 0.8,
        ArchiveFormat.SevenZip => l switch
        {
            CompressionLevel.Fastest => 40e6, CompressionLevel.Fast => 20e6, CompressionLevel.Balanced => 6e6,
            CompressionLevel.High => 3e6, _ => 2e6,
        } * Math.Max(1, Math.Min(threads, 8)) * 0.7,
        ArchiveFormat.Zip or ArchiveFormat.Gzip => l is CompressionLevel.Fastest or CompressionLevel.Fast ? 80e6 : 25e6,
        _ => 1e9,
    };

    public static CompressionDecision Decide(CompressionSettings settings, CompressionContext ctx)
    {
        if (settings.Format is ArchiveFormat.None or ArchiveFormat.NativeOnly)
            return CompressionDecision.Skip(settings.Format == ArchiveFormat.NativeOnly ? "Plan uses SQL Server native compression only." : "Plan has no additional compression.");

        if (ctx.SqlEncrypted)
            return CompressionDecision.Skip("The backup is encrypted by SQL Server; encrypted data does not compress. Keeping the .bak.");

        var threads = settings.MaxThreads > 0 ? settings.MaxThreads : Math.Max(1, ctx.LogicalProcessors / 2);

        if (settings.Format != ArchiveFormat.Smart)
        {
            var lvl = settings.Level == CompressionLevel.Automatic ? CompressionLevel.Balanced : settings.Level;
            var d = new CompressionDecision { Compress = true, Format = settings.Format, Level = lvl, Reasons = { $"Format {settings.Format} / {lvl} chosen explicitly in the plan." } };
            if (ctx.SampleSavingsPercent is { } s && s < settings.MinimumAdditionalSavingsPercent * 0.5)
                d.Reasons.Add($"Sample suggests only {s:0.0}% extra saving; the archive will be discarded if it saves less than {settings.MinimumAdditionalSavingsPercent:0.#}%.");
            return d;
        }

        var reasons = new List<string>();

        // 1. Expected benefit: history first, then sample, then heuristics.
        var history = ctx.History.Where(h => h.NativeCompressed == ctx.NativeCompressed).Take(10).ToList();
        double expected;
        if (history.Count > 0)
        {
            expected = history.Max(h => h.SavingsPercent);
            reasons.Add($"Best saving in {history.Count} previous run(s) for this database: {expected:0.0}%.");
        }
        else if (ctx.SampleSavingsPercent is { } sample)
        {
            // fast zstd on a sample under-estimates strong codecs slightly; it's the right order of magnitude
            expected = sample;
            reasons.Add($"Sample compression test saved {sample:0.0}%.");
        }
        else
        {
            expected = ctx.NativeCompressed ? 3 : 60;
            reasons.Add(ctx.NativeCompressed ? "No measurements: natively compressed backups usually gain little." : "No measurements: uncompressed SQL backups usually compress well.");
        }

        if (expected < settings.MinimumAdditionalSavingsPercent)
            return CompressionDecision.Skip(reasons.Append($"Expected extra saving {expected:0.0}% is below the {settings.MinimumAdditionalSavingsPercent:0.#}% threshold – keeping the native .bak.").ToArray());

        // 2. Disk space: we need room for the archive next to the .bak.
        var estimatedOutput = (long)(ctx.BackupFileBytes * (1 - expected / 100.0)) + 64 * 1024 * 1024;
        if (ctx.StagingFreeBytes > 0 && ctx.StagingFreeBytes < estimatedOutput)
            return CompressionDecision.Skip(reasons.Append($"Not enough staging space for the archive (need ≈{estimatedOutput / (double)GiB:0.0} GB, free {ctx.StagingFreeBytes / (double)GiB:0.0} GB).").ToArray());

        // 3. Candidate formats/levels.
        var memOk7zHigh = ctx.AvailableMemoryBytes == 0 || ctx.AvailableMemoryBytes > 2 * GiB;
        var settingsMemOk = settings.MaxMemoryMb == 0 || settings.MaxMemoryMb >= 1024;
        var candidates = new List<(ArchiveFormat f, CompressionLevel l)>
        {
            (ArchiveFormat.Zstd, CompressionLevel.Fast),
            (ArchiveFormat.Zstd, CompressionLevel.Balanced),
            (ArchiveFormat.Zstd, CompressionLevel.High),
        };
        if (memOk7zHigh && settingsMemOk)
        {
            candidates.Add((ArchiveFormat.SevenZip, CompressionLevel.Balanced));
            candidates.Add((ArchiveFormat.SevenZip, CompressionLevel.High));
        }
        else reasons.Add("Limited memory: LZMA2 high levels excluded.");

        // Respect the explicit level preference if the user set one with Smart format.
        if (settings.Level != CompressionLevel.Automatic)
            candidates = candidates.Select(c => (c.f, settings.Level)).Distinct().ToList();

        // 4. Time budget: compression must take less than ~60% of the interval to the next run.
        var budget = ctx.TimeBudget is { } tb ? tb.TotalSeconds * 0.6 : double.MaxValue;
        // Slow uploads make extra ratio worth more time: transfer time saved counts against compression time.
        var uploadBps = ctx.SlowestUploadBytesPerSecond;

        (ArchiveFormat f, CompressionLevel l)? best = null;
        double bestCost = double.MaxValue;
        TimeSpan? bestDuration = null;
        double bestSaving = 0;
        foreach (var c in candidates)
        {
            var hist = history.FirstOrDefault(h => h.Format == c.f && h.Level == c.l);
            var throughput = hist?.BytesPerSecond > 0 ? hist.BytesPerSecond : EstimatedThroughput(c.f, c.l, threads);
            if (ctx.DiskBytesPerSecond > 0) throughput = Math.Min(throughput, ctx.DiskBytesPerSecond);
            var seconds = ctx.BackupFileBytes / Math.Max(1, throughput);
            if (seconds > budget) continue;

            var saving = Math.Min(99.0, hist?.SavingsPercent ?? expected * FormatRatioFactor(c.f, c.l));
            var outBytes = ctx.BackupFileBytes * (1 - saving / 100.0);
            var transferSeconds = uploadBps > 0 ? outBytes / uploadBps : 0;
            // cost = compression time + transfer time + storage weight (1 GB stored ≈ 30 s of work)
            var cost = seconds + transferSeconds + outBytes / GiB * 30;
            if (cost < bestCost) { bestCost = cost; best = c; bestDuration = TimeSpan.FromSeconds(seconds); bestSaving = saving; }
        }

        if (best is null)
        {
            // Nothing fits the time budget: fastest option, or skip if even that does not fit.
            var fastest = (ArchiveFormat.Zstd, CompressionLevel.Fastest);
            var secs = ctx.BackupFileBytes / EstimatedThroughput(fastest.Item1, fastest.Item2, threads);
            if (secs > budget) return CompressionDecision.Skip(reasons.Append("No compression method fits before the next scheduled run.").ToArray());
            best = fastest; bestDuration = TimeSpan.FromSeconds(secs); bestSaving = expected * 0.85;
            reasons.Add("Time budget is tight: using the fastest level.");
        }

        reasons.Add($"Selected {best.Value.f} / {best.Value.l} (≈{bestSaving:0.0}% expected, ≈{bestDuration:hh\\:mm\\:ss}) using {threads} thread(s).");
        return new CompressionDecision
        {
            Compress = true, Format = best.Value.f, Level = best.Value.l,
            ExpectedSavingsPercent = bestSaving, ExpectedDuration = bestDuration, Reasons = reasons,
        };
    }

    /// <summary>Relative ratio factor versus the fast-zstd sample (empirical, conservative).</summary>
    private static double FormatRatioFactor(ArchiveFormat f, CompressionLevel l) => (f, l) switch
    {
        (ArchiveFormat.Zstd, CompressionLevel.Fastest) => 0.97,
        (ArchiveFormat.Zstd, CompressionLevel.Fast) => 1.0,
        (ArchiveFormat.Zstd, CompressionLevel.Balanced) => 1.04,
        (ArchiveFormat.Zstd, CompressionLevel.High) => 1.08,
        (ArchiveFormat.Zstd, _) => 1.11,
        (ArchiveFormat.SevenZip, CompressionLevel.Balanced) => 1.10,
        (ArchiveFormat.SevenZip, CompressionLevel.High) => 1.13,
        (ArchiveFormat.SevenZip, _) => 1.15,
        _ => 0.95,
    };

    /// <summary>Whether a produced archive is worth keeping instead of the .bak.</summary>
    public static bool IsWorthKeeping(long bakBytes, long archiveBytes, double minimumSavingsPercent)
    {
        if (bakBytes <= 0) return false;
        var saving = 100.0 * (1 - (double)archiveBytes / bakBytes);
        return saving >= minimumSavingsPercent;
    }
}
