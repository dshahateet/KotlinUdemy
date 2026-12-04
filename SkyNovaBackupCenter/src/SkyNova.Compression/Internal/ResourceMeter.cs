using System.Diagnostics;

namespace SkyNova.Compression.Internal;

/// <summary>
/// Measures wall time, CPU utilisation (processor time delta / wall time / logical cores, in percent)
/// and peak working set of the current process across an operation.
/// </summary>
internal sealed class ResourceMeter
{
    private readonly Stopwatch _wall = Stopwatch.StartNew();
    private readonly TimeSpan _cpuStart;

    private ResourceMeter(TimeSpan cpuStart) => _cpuStart = cpuStart;

    public static ResourceMeter StartCurrentProcess()
    {
        using var p = Process.GetCurrentProcess();
        return new ResourceMeter(SafeCpu(p) ?? TimeSpan.Zero);
    }

    public TimeSpan Elapsed => _wall.Elapsed;

    /// <summary>Stops the clock and returns (duration, cpu %, peak working set bytes of this process).</summary>
    public (TimeSpan Duration, double? CpuPercent, long? PeakMemoryBytes) Stop()
    {
        _wall.Stop();
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        var cpu = SafeCpu(p);
        long? peak = null;
        try { peak = p.PeakWorkingSet64; } catch (Exception) { /* not available on this platform */ }
        return (_wall.Elapsed, cpu is { } c ? CpuPercent(c - _cpuStart, _wall.Elapsed) : null, peak is > 0 ? peak : null);
    }

    public static double? CpuPercent(TimeSpan cpu, TimeSpan wall)
    {
        if (wall <= TimeSpan.Zero) return null;
        var pct = cpu.TotalMilliseconds / wall.TotalMilliseconds / Math.Max(1, Environment.ProcessorCount) * 100.0;
        return Math.Round(Math.Clamp(pct, 0, 100), 2);
    }

    public static TimeSpan? SafeCpu(Process p)
    {
        try { return p.TotalProcessorTime; }
        catch (Exception) { return null; }
    }
}
