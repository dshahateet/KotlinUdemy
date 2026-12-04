using System.Globalization;

namespace SkyNova.Reporting;

/// <summary>Column kinds understood by all exporters.</summary>
public enum ReportColumnKind { Text, Number, Bytes, Date, Percent, Status }

/// <summary>
/// A report column. Cell value conventions (cells are strings, parsed with the invariant culture):
/// <list type="bullet">
/// <item><b>number</b>: invariant decimal ("1234.5").</item>
/// <item><b>bytes</b>: raw byte count as an integer ("1073741824"); exported as GB in Excel, human readable in PDF.</item>
/// <item><b>date</b>: ISO-8601 / round-trip ("2026-12-04T10:15:00Z"); values without an offset are treated as UTC.</item>
/// <item><b>percent</b>: a fraction ("0.953" = 95.3%) or an explicit percentage with a % sign ("95.3%").</item>
/// <item><b>status</b>: free text (Success, Failed, Partial, Warning, Running...); colour is derived from the text and the text is always shown.</item>
/// </list>
/// Unparseable values are exported as text rather than dropped.
/// </summary>
public sealed record ReportColumnDef(string Header, ReportColumnKind Kind = ReportColumnKind.Text, double Width = 0)
{
    /// <summary>Creates a column from the string kind used over IPC ("text|number|bytes|date|percent|status").</summary>
    public static ReportColumnDef FromKindName(string header, string? kind, double width = 0) => new(header, ParseKind(kind), width);

    public static ReportColumnKind ParseKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "number" or "int" or "integer" or "decimal" => ReportColumnKind.Number,
        "bytes" or "size" => ReportColumnKind.Bytes,
        "date" or "datetime" or "time" => ReportColumnKind.Date,
        "percent" or "percentage" or "%" => ReportColumnKind.Percent,
        "status" => ReportColumnKind.Status,
        _ => ReportColumnKind.Text,
    };
}

public sealed record ReportTotal(string Name, string Value);

/// <summary>Format-neutral report model (independent of the IPC DTOs; the UI maps ReportDataset to this).</summary>
public sealed class ReportDocument
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public DateTimeOffset GeneratedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<ReportColumnDef> Columns { get; set; } = new();
    /// <summary>Each row has one entry per column (shorter rows are padded with empty cells, extra cells ignored).</summary>
    public List<string?[]> Rows { get; set; } = new();
    public List<ReportTotal> Totals { get; set; } = new();

    /// <summary>Right-to-left layout (Arabic). Excel sheets are mirrored; PDF alignment is mirrored (see PDF limitations).</summary>
    public bool RightToLeft { get; set; }
    /// <summary>Culture used for display formatting in PDF and date formats (e.g. "en-US", "ar-SA"). Null = invariant.</summary>
    public string? CultureName { get; set; }
    /// <summary>Zone used to display dates (Excel/PDF). Null = the machine's local zone. CSV keeps the original values.</summary>
    public TimeZoneInfo? TimeZone { get; set; }
    public string? Author { get; set; }

    public CultureInfo Culture
    {
        get
        {
            if (string.IsNullOrWhiteSpace(CultureName)) return CultureInfo.InvariantCulture;
            try { return CultureInfo.GetCultureInfo(CultureName); }
            catch (CultureNotFoundException) { return CultureInfo.InvariantCulture; }
        }
    }

    public TimeZoneInfo DisplayZone => TimeZone ?? TimeZoneInfo.Local;

    /// <summary>Returns the cell at (row, col) or null when the row is short.</summary>
    public static string? Cell(string?[] row, int col) => col < row.Length ? row[col] : null;

    internal void Validate()
    {
        if (Columns.Count == 0) throw new ArgumentException("A report needs at least one column.");
    }
}
