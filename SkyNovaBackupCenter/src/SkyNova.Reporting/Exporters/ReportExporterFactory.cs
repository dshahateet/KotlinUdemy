namespace SkyNova.Reporting;

/// <summary>Resolves an exporter by format name ("csv", "xlsx"/"excel", "pdf"; a leading dot is accepted).</summary>
public sealed class ReportExporterFactory
{
    private readonly Dictionary<string, IReportExporter> _byFormat = new(StringComparer.OrdinalIgnoreCase);

    public ReportExporterFactory() : this([new CsvReportExporter(), new ExcelReportExporter(), new PdfReportExporter()]) { }

    public ReportExporterFactory(IEnumerable<IReportExporter> exporters)
    {
        foreach (var e in exporters) _byFormat[e.Format] = e;
    }

    public IReadOnlyCollection<string> SupportedFormats => _byFormat.Keys;

    public IReportExporter Get(string format)
        => TryGet(format, out var e) ? e : throw new NotSupportedException($"Report format '{format}' is not supported. Supported: {string.Join(", ", _byFormat.Keys)}.");

    public bool TryGet(string format, out IReportExporter exporter)
    {
        var key = (format ?? "").Trim().TrimStart('.').ToLowerInvariant() switch
        {
            "excel" or "xls" => "xlsx",
            var k => k,
        };
        return _byFormat.TryGetValue(key, out exporter!);
    }

    /// <summary>Picks the exporter from a file name's extension.</summary>
    public IReportExporter ForPath(string path) => Get(Path.GetExtension(path));
}
