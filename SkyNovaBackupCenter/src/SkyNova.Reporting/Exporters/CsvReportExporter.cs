using System.Text;

namespace SkyNova.Reporting;

/// <summary>
/// RFC 4180 CSV: CRLF line endings, fields containing comma, quote, CR or LF are quoted and quotes doubled.
/// Written as UTF-8 with BOM so Excel detects Unicode (Arabic) correctly.
/// Formula-injection protection: a field starting with = + - @ TAB or CR is prefixed with a single quote, unless the
/// whole field is a plain number (e.g. "-12.5"), which spreadsheets cannot execute.
/// Layout: header row, data rows (raw machine values, not display-formatted), then - when totals exist - an empty record
/// followed by one "name,value" record per total.
/// </summary>
public sealed class CsvReportExporter : ReportExporterBase
{
    public override string Format => "csv";
    public override string FileExtension => ".csv";
    public override string ContentType => "text/csv";

    /// <summary>Field separator; ',' per RFC 4180. Some locales prefer ';'.</summary>
    public char Delimiter { get; init; } = ',';
    public bool IncludeTotals { get; init; } = true;

    public override async Task ExportAsync(ReportDocument doc, Stream output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        doc.Validate();
        var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 65536, leaveOpen: true) { NewLine = "\r\n" };
        await using (writer.ConfigureAwait(false))
        {
            var cols = doc.Columns.Count;
            await writer.WriteAsync(BuildRecord(doc.Columns.Select(c => (string?)c.Header), Delimiter).AsMemory(), ct).ConfigureAwait(false);
            var i = 0;
            foreach (var row in doc.Rows)
            {
                if ((++i & 1023) == 0) ct.ThrowIfCancellationRequested();
                var fields = Enumerable.Range(0, cols).Select(c => ReportDocument.Cell(row, c));
                await writer.WriteAsync(BuildRecord(fields, Delimiter).AsMemory(), ct).ConfigureAwait(false);
            }
            if (IncludeTotals && doc.Totals.Count > 0)
            {
                await writer.WriteAsync("\r\n".AsMemory(), ct).ConfigureAwait(false);
                foreach (var t in doc.Totals)
                    await writer.WriteAsync(BuildRecord([t.Name, t.Value], Delimiter).AsMemory(), ct).ConfigureAwait(false);
            }
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>One CSV record terminated by CRLF.</summary>
    public static string BuildRecord(IEnumerable<string?> fields, char delimiter = ',')
    {
        var sb = new StringBuilder();
        var first = true;
        foreach (var f in fields)
        {
            if (!first) sb.Append(delimiter);
            first = false;
            sb.Append(EscapeField(f, delimiter));
        }
        sb.Append("\r\n");
        return sb.ToString();
    }

    /// <summary>Neutralizes formula injection, then applies RFC 4180 quoting.</summary>
    public static string EscapeField(string? value, char delimiter = ',')
    {
        if (string.IsNullOrEmpty(value)) return "";
        var v = NeutralizeFormula(value);
        var needsQuotes = v.IndexOfAny([delimiter, '"', '\r', '\n']) >= 0 || v[0] == ' ' || v[^1] == ' ';
        return needsQuotes ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    public static string NeutralizeFormula(string value)
    {
        if (value.Length == 0) return value;
        var c = value[0];
        if (c is not ('=' or '+' or '-' or '@' or '\t' or '\r')) return value;
        // A plain signed number ("-5", "+1.25e3") is data, not a formula.
        if ((c is '-' or '+') && value.Length > 1 && ReportFormatting.TryParseNumber(value, out _) && value.All(ch => char.IsAsciiDigit(ch) || ch is '-' or '+' or '.' or 'e' or 'E'))
            return value;
        return "'" + value;
    }
}
