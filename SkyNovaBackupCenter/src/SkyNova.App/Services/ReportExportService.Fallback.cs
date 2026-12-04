using System.IO;
using System.Text;

namespace SkyNova.App.Services;

/// <summary>
/// Fallback used when the app is built with SkyNovaUseReporting=false: CSV only; Excel/PDF report a clear error.
/// </summary>
public sealed class ReportExportService
{
    public static readonly IReadOnlyList<string> Formats = new[] { "csv" };

    public async Task ExportAsync(ReportDataset dataset, string format, string path, bool rightToLeft, string culture, CancellationToken ct = default)
    {
        if (!string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Excel and PDF export require the SkyNova.Reporting module, which is not included in this build.");
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", dataset.Columns.Select(c => Escape(c.Header))));
        foreach (var row in dataset.Rows) sb.AppendLine(string.Join(",", row.Select(Escape)));
        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true), ct).ConfigureAwait(false);
    }

    private static string Escape(string? v)
    {
        v ??= "";
        return v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }
}
