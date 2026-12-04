using SkyNova.Reporting;

namespace SkyNova.App.Services;

/// <summary>
/// The only place the app touches SkyNova.Reporting: maps the IPC <see cref="ReportDataset"/> to a
/// <see cref="ReportDocument"/> and exports it (xlsx / csv / pdf).
/// </summary>
public sealed class ReportExportService
{
    private readonly ReportExporterFactory _factory = new();

    public static readonly IReadOnlyList<string> Formats = new[] { "xlsx", "csv", "pdf" };

    public async Task ExportAsync(ReportDataset dataset, string format, string path, bool rightToLeft, string culture, CancellationToken ct = default)
    {
        var doc = new ReportDocument
        {
            Title = dataset.Title,
            Subtitle = dataset.Subtitle,
            GeneratedUtc = dataset.GeneratedUtc,
            Columns = dataset.Columns.Select(c => ReportColumnDef.FromKindName(c.Header, c.Kind, c.Width)).ToList(),
            Rows = dataset.Rows.Select(r => r.ToArray()).ToList(),
            Totals = dataset.Totals.Select(t => new ReportTotal(t.Name, t.Value.ToString("0.##", CultureInfo.InvariantCulture))).ToList(),
            RightToLeft = rightToLeft,
            CultureName = culture,
            Author = Environment.UserName,
        };
        var exporter = _factory.Get(format);
        await Task.Run(() => exporter.ExportAsync(doc, path, ct), ct).ConfigureAwait(false);
    }
}
