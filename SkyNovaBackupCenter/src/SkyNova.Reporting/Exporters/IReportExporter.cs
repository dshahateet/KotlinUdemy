namespace SkyNova.Reporting;

public interface IReportExporter
{
    /// <summary>"csv", "xlsx" or "pdf".</summary>
    string Format { get; }
    /// <summary>File extension including the dot.</summary>
    string FileExtension { get; }
    string ContentType { get; }

    /// <summary>Writes the report to <paramref name="path"/> atomically (temp file + rename).</summary>
    Task ExportAsync(ReportDocument doc, string path, CancellationToken ct);

    /// <summary>Writes the report to a caller-owned stream (left open).</summary>
    Task ExportAsync(ReportDocument doc, Stream output, CancellationToken ct);
}

/// <summary>Base class providing atomic file writes.</summary>
public abstract class ReportExporterBase : IReportExporter
{
    public abstract string Format { get; }
    public abstract string FileExtension { get; }
    public abstract string ContentType { get; }

    public async Task ExportAsync(ReportDocument doc, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = full + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await ExportAsync(doc, fs, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public abstract Task ExportAsync(ReportDocument doc, Stream output, CancellationToken ct);
}
