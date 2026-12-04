using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SkyNova.Compression.Internal;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Compression.Engines;

/// <summary>Configuration for <see cref="SevenZipCompressionEngine"/>.</summary>
public sealed class SevenZipEngineOptions
{
    /// <summary>Explicit path of the 7-Zip console executable (7za.exe / 7z.exe / 7zz). Takes precedence over discovery.</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>Folder searched before PATH. Defaults to <c>{AppContext.BaseDirectory}/tools/7zip</c>.</summary>
    public string? ToolsDirectory { get; init; }

    /// <summary>Whether PATH is searched when no bundled executable is found (default true).</summary>
    public bool SearchPath { get; init; } = true;
}

/// <summary>
/// LZMA2 (.7z) engine driving the external 7-Zip console executable. Passwords are never passed on the command line
/// (artifact encryption is performed separately). The child process is killed (whole tree) on cancellation.
/// </summary>
public sealed partial class SevenZipCompressionEngine : ICompressionEngine
{
    private const int BufferSize = 1 << 20;
    private readonly string? _executable;

    /// <summary>Creates the engine, resolving the executable from options, the bundled tools folder, or PATH.</summary>
    public SevenZipCompressionEngine(SevenZipEngineOptions? options = null)
    {
        options ??= new SevenZipEngineOptions();
        _executable = ResolveExecutable(options, out var reason);
        UnavailableReason = _executable is null ? reason : null;
    }

    /// <inheritdoc />
    public ArchiveFormat Format => ArchiveFormat.SevenZip;
    /// <inheritdoc />
    public string Extension => ".7z";
    /// <inheritdoc />
    public bool IsAvailable => _executable is not null;
    /// <inheritdoc />
    public string? UnavailableReason { get; }
    /// <summary>Full path of the resolved 7-Zip executable, or null when unavailable.</summary>
    public string? ExecutablePath => _executable;

    /// <summary>Maps a product level to 7-Zip <c>-mx</c>: Fastest=1, Fast=3, Balanced=5, High=7, Maximum=9, Ultra=9 (+64 MiB dictionary).</summary>
    public static int MapLevel(CompressionLevel level) => level switch
    {
        CompressionLevel.Fastest => 1,
        CompressionLevel.Fast => 3,
        CompressionLevel.High => 7,
        CompressionLevel.Maximum or CompressionLevel.Ultra => 9,
        _ => 5,
    };

    /// <summary>Approximate LZMA2 dictionary (MiB) per -mx level in 7-Zip 23.</summary>
    private static int DictionaryMb(int mx, bool ultraDict) => ultraDict ? 64 : mx switch { 1 => 1, 3 => 4, 5 => 16, 7 => 32, _ => 64 };

    /// <summary>Builds the compression argument list (exposed for tests). Never contains a password switch.</summary>
    internal static IReadOnlyList<string> BuildCompressArguments(string archive, string source, CompressionOptions options, long? availableMemoryBytes = null)
    {
        var level = options.Level == CompressionLevel.Automatic ? CompressionLevel.Balanced : options.Level;
        var mx = MapLevel(level);
        availableMemoryBytes ??= GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var ultraDict = level == CompressionLevel.Ultra
                        && (options.MaxMemoryMb == 0 || options.MaxMemoryMb >= 2048)
                        && (availableMemoryBytes <= 0 || availableMemoryBytes >= 4L * 1024 * 1024 * 1024);

        var threads = options.Threads;
        if (options.MaxMemoryMb > 0)
        {
            // LZMA2 needs roughly 11.5 x dictionary (+ buffers) per pair of threads.
            var perPairMb = DictionaryMb(mx, ultraDict) * 11.5 + 32;
            var maxThreads = Math.Max(1, (int)(options.MaxMemoryMb / perPairMb) * 2);
            threads = threads > 0 ? Math.Min(threads, maxThreads) : Math.Min(Environment.ProcessorCount, maxThreads);
        }

        var args = new List<string> { "a", "-t7z", "-m0=lzma2", $"-mx={mx}", threads > 0 ? $"-mmt={threads}" : "-mmt=on" };
        if (ultraDict) args.Add("-md=64m");
        args.AddRange(["-bsp1", "-bso0", "-bse2", "-y", "--", archive, source]);
        return args;
    }

    /// <inheritdoc />
    /// <remarks>Progress is derived from 7-Zip's percentage output (x source length).</remarks>
    public async Task<CompressionResult> CompressAsync(string sourceFile, string destinationFile, CompressionOptions options,
        IProgress<long>? bytesProcessed, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        ArgumentNullException.ThrowIfNull(options);
        var exe = EnsureAvailable();
        if (!File.Exists(sourceFile)) throw new FileNotFoundException("Source file not found.", sourceFile);
        ct.ThrowIfCancellationRequested();

        var source = Path.GetFullPath(sourceFile);
        var inputLength = new FileInfo(source).Length;
        var part = AtomicOutput.Begin(destinationFile);
        var args = BuildCompressArguments(part, source, options);
        var sw = Stopwatch.StartNew();
        try
        {
            using var run = SevenZipProcess.Start(exe, args, options.LowPriority);
            long lastReported = -1;
            var stdoutTask = run.ReadPercentagesAsync(run.Process.StandardOutput, pct =>
            {
                var bytes = (long)(inputLength * (pct / 100.0));
                if (bytes > lastReported) { lastReported = bytes; bytesProcessed?.Report(bytes); }
            });
            var stderrTask = run.Process.StandardError.ReadToEndAsync(CancellationToken.None);
            var exit = await run.WaitAsync(ct, stdoutTask, stderrTask).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (exit != 0) throw new IOException($"7-Zip failed with exit code {exit} ({DescribeExitCode(exit)}). {Tail(stderr)}".TrimEnd());
            if (!File.Exists(part)) throw new IOException("7-Zip reported success but produced no archive.");
            ct.ThrowIfCancellationRequested();

            var outputLength = new FileInfo(part).Length;
            AtomicOutput.Commit(part, destinationFile);
            sw.Stop();
            bytesProcessed?.Report(inputLength);
            var (cpu, peak) = run.Measurements;
            return new CompressionResult
            {
                OutputPath = Path.GetFullPath(destinationFile),
                InputBytes = inputLength,
                OutputBytes = outputLength,
                Duration = sw.Elapsed,
                CpuPercent = cpu is { } c ? ResourceMeter.CpuPercent(c, sw.Elapsed) : null,
                PeakMemoryBytes = peak,
                EngineDetail = "7-Zip LZMA2 " + string.Join(' ', args.Where(a => a.StartsWith("-m", StringComparison.Ordinal))) + (options.LowPriority ? ", low priority" : ""),
            };
        }
        catch
        {
            AtomicOutput.TryDelete(part);
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>Streams <c>7z e -so</c> output into the destination ".part" file. Progress is derived from 7-Zip's percentage x archive length.</remarks>
    public async Task DecompressAsync(string archiveFile, string destinationFile, IProgress<long>? bytesProcessed, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveFile);
        EnsureAvailable();
        if (!File.Exists(archiveFile)) throw new FileNotFoundException("Archive not found.", archiveFile);
        ct.ThrowIfCancellationRequested();
        var part = AtomicOutput.Begin(destinationFile);
        try
        {
            await using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
            {
                await ExtractToStreamAsync(archiveFile, dst, bytesProcessed, ct).ConfigureAwait(false);
                await dst.FlushAsync(ct).ConfigureAwait(false);
                dst.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            AtomicOutput.Commit(part, destinationFile);
        }
        catch
        {
            AtomicOutput.TryDelete(part);
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>Streams <c>7z e -so</c> output straight into a SHA-256 sink; the payload never touches the disk.</remarks>
    public async Task<(string Sha256, long Length)> HashDecompressedAsync(string archiveFile, IProgress<long>? bytesProcessed, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveFile);
        EnsureAvailable();
        if (!File.Exists(archiveFile)) throw new FileNotFoundException("Archive not found.", archiveFile);
        using var sink = new HashingWriteStream();
        await ExtractToStreamAsync(archiveFile, sink, bytesProcessed, ct).ConfigureAwait(false);
        return (sink.GetHashHex(), sink.Length);
    }

    private async Task ExtractToStreamAsync(string archiveFile, Stream sink, IProgress<long>? progress, CancellationToken ct)
    {
        var exe = EnsureAvailable();
        var archive = Path.GetFullPath(archiveFile);
        var archiveLength = new FileInfo(archive).Length;
        string[] args = ["e", "-so", "-bsp2", "-bse2", "-y", "--", archive];
        using var run = SevenZipProcess.Start(exe, args, lowPriority: false);
        var stderrText = new StringBuilder();
        long lastReported = -1;
        var stderrTask = run.ReadPercentagesAsync(run.Process.StandardError, pct =>
        {
            var bytes = (long)(archiveLength * (pct / 100.0));
            if (bytes > lastReported) { lastReported = bytes; progress?.Report(bytes); }
        }, stderrText);
        var copyTask = run.Process.StandardOutput.BaseStream.CopyToAsync(sink, BufferSize, ct);
        var exit = await run.WaitAsync(ct, copyTask, stderrTask).ConfigureAwait(false);
        if (exit != 0) throw new IOException($"7-Zip extraction failed with exit code {exit} ({DescribeExitCode(exit)}). {Tail(stderrText.ToString())}".TrimEnd());
        progress?.Report(archiveLength);
    }

    private string EnsureAvailable()
        => _executable ?? throw new InvalidOperationException(UnavailableReason ?? "7-Zip is not available.");

    private static string DescribeExitCode(int code) => code switch
    {
        1 => "warning",
        2 => "fatal error",
        7 => "command line error",
        8 => "not enough memory",
        255 => "stopped",
        _ => "unexpected",
    };

    private static string Tail(string text)
    {
        text = text.Replace('\b', ' ').Trim();
        return text.Length <= 800 ? text : "…" + text[^800..];
    }

    /// <summary>Finds the 7-Zip console executable: explicit path, bundled tools folder, then PATH.</summary>
    internal static string? ResolveExecutable(SevenZipEngineOptions options, out string reason)
    {
        if (!string.IsNullOrWhiteSpace(options.ExecutablePath))
        {
            if (File.Exists(options.ExecutablePath)) { reason = ""; return Path.GetFullPath(options.ExecutablePath); }
            reason = $"Configured 7-Zip executable '{options.ExecutablePath}' was not found.";
            return null;
        }

        var names = OperatingSystem.IsWindows() ? new[] { "7za.exe", "7z.exe", "7zz.exe" } : new[] { "7zz", "7za", "7z" };
        var toolsDir = options.ToolsDirectory ?? Path.Combine(AppContext.BaseDirectory, "tools", "7zip");
        foreach (var n in names)
        {
            var candidate = Path.Combine(toolsDir, n);
            if (File.Exists(candidate)) { reason = ""; return candidate; }
        }

        if (options.SearchPath)
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                foreach (var n in names)
                {
                    try
                    {
                        var candidate = Path.Combine(dir.Trim('"'), n);
                        if (File.Exists(candidate)) { reason = ""; return candidate; }
                    }
                    catch (ArgumentException) { /* malformed PATH entry */ }
                }
            }
        }

        reason = $"7-Zip console executable not found (looked for {string.Join(", ", names)} in '{toolsDir}'{(options.SearchPath ? " and PATH" : "")}).";
        return null;
    }

    [GeneratedRegex(@"(\d{1,3})%", RegexOptions.CultureInvariant)]
    private static partial Regex PercentRegex();

    /// <summary>A running 7-Zip child process with resource sampling and tree-kill on cancellation.</summary>
    private sealed class SevenZipProcess : IDisposable
    {
        private readonly CancellationTokenSource _samplingCts = new();
        private readonly Task _sampling;
        private TimeSpan? _cpu;
        private long? _peak;

        public Process Process { get; }

        private SevenZipProcess(Process process)
        {
            Process = process;
            _sampling = SampleLoopAsync(_samplingCts.Token);
        }

        public (TimeSpan? Cpu, long? Peak) Measurements => (_cpu, _peak);

        public static SevenZipProcess Start(string exe, IEnumerable<string> args, bool lowPriority)
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,   // closed immediately: 7-Zip can never block on a password prompt
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            var p = new Process { StartInfo = psi };
            if (!p.Start()) throw new IOException("Failed to start 7-Zip.");
            try { p.StandardInput.Close(); } catch (IOException) { /* process already exited */ }
            if (lowPriority)
            {
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception) { /* not permitted / unsupported: continue at normal priority */ }
            }
            return new SevenZipProcess(p);
        }

        /// <summary>Reads the stream, invoking <paramref name="onPercent"/> for every "NN%" token; non-progress text is captured.</summary>
        public async Task ReadPercentagesAsync(StreamReader reader, Action<int> onPercent, StringBuilder? capture = null)
        {
            var buffer = new char[4096];
            var carry = "";
            int n;
            while ((n = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false)) > 0)
            {
                var text = carry + new string(buffer, 0, n);
                var matches = PercentRegex().Matches(text);
                if (matches.Count > 0)
                {
                    var last = matches[^1];
                    if (int.TryParse(last.Groups[1].ValueSpan, out var pct) && pct is >= 0 and <= 100) onPercent(pct);
                }
                if (capture is not null && capture.Length < 64 * 1024)
                    capture.Append(PercentRegex().Replace(new string(buffer, 0, n), "").Replace("\b", ""));
                carry = text.Length > 8 ? text[^8..] : text;
                // avoid re-reporting a token wholly contained in the carry
                if (carry.Contains('%')) carry = carry[(carry.LastIndexOf('%') + 1)..];
            }
        }

        /// <summary>Waits for exit and for the I/O pumps; kills the process tree and throws on cancellation.</summary>
        public async Task<int> WaitAsync(CancellationToken ct, params Task[] pumps)
        {
            // A failing pump (e.g. the sink throws) would leave 7-Zip blocked on a full pipe: kill it.
            foreach (var pump in pumps)
                _ = pump.ContinueWith(_ => Kill(), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            await using (ct.Register(Kill))
            {
                await Process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                try { await Task.WhenAll(pumps).ConfigureAwait(false); }
                catch (Exception) when (ct.IsCancellationRequested) { /* pipes broken by kill */ }
            }
            await StopSamplingAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return Process.ExitCode;
        }

        public void Kill()
        {
            try { if (!Process.HasExited) Process.Kill(entireProcessTree: true); }
            catch (Exception) { /* already gone */ }
        }

        private async Task SampleLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    Sample();
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        private void Sample()
        {
            try
            {
                if (Process.HasExited) return;
                Process.Refresh();
                var cpu = Process.TotalProcessorTime;
                if (_cpu is null || cpu > _cpu) _cpu = cpu;
                long mem = 0;
                try { mem = Process.PeakWorkingSet64; } catch (Exception) { }
                if (mem <= 0) mem = Process.WorkingSet64;
                if (mem > (_peak ?? 0)) _peak = mem;
            }
            catch (Exception) { /* process exited between checks */ }
        }

        private async Task StopSamplingAsync()
        {
            _samplingCts.Cancel();
            await _sampling.ConfigureAwait(false);
            // After exit the OS still reports final CPU time on Windows (and on Linux until reaped).
            try
            {
                var cpu = Process.TotalProcessorTime;
                if (_cpu is null || cpu > _cpu) _cpu = cpu;
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            Kill();
            _samplingCts.Cancel();
            _samplingCts.Dispose();
            Process.Dispose();
        }
    }
}
