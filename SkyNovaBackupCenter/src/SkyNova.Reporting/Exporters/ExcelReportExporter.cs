using ClosedXML.Excel;

namespace SkyNova.Reporting;

/// <summary>
/// Excel (.xlsx) export via ClosedXML: title/subtitle rows, styled frozen header with autofilter, typed cells
/// (numbers, bytes as GB numbers, real DateTime values, percentages), totals block, RTL sheet for Arabic and
/// document properties. Excel is fully Unicode, so Arabic text renders and shapes correctly here.
/// </summary>
public sealed class ExcelReportExporter : ReportExporterBase
{
    public const string BytesFormat = "#,##0.00 \"GB\"";
    public const string DateFormat = "yyyy-mm-dd hh:mm";
    public const string PercentFormat = "0.0%";
    public const string NumberFormat = "#,##0.##";

    private static readonly XLColor HeaderFill = XLColor.FromHtml("#0B2545");
    private static readonly XLColor ZebraFill = XLColor.FromHtml("#F3F6FA");

    public override string Format => "xlsx";
    public override string FileExtension => ".xlsx";
    public override string ContentType => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public override async Task ExportAsync(ReportDocument doc, Stream output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        doc.Validate();
        // ClosedXML is synchronous; build into memory off the caller's thread, then copy.
        var buffer = await Task.Run(() => Build(doc, ct), ct).ConfigureAwait(false);
        await using (buffer.ConfigureAwait(false))
        {
            buffer.Position = 0;
            await buffer.CopyToAsync(output, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Header row number (1-based) for a document, useful to readers/tests.</summary>
    public static int HeaderRow(ReportDocument doc) => string.IsNullOrWhiteSpace(doc.Subtitle) ? 4 : 5;

    private static MemoryStream Build(ReportDocument doc, CancellationToken ct)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(SheetName(doc.Title));
        ws.RightToLeft = doc.RightToLeft;
        var cols = doc.Columns.Count;
        var zone = doc.DisplayZone;

        // Title block.
        var row = 1;
        var title = ws.Cell(row, 1);
        title.Value = string.IsNullOrWhiteSpace(doc.Title) ? "Report" : doc.Title;
        title.Style.Font.SetBold().Font.SetFontSize(16).Font.SetFontColor(HeaderFill);
        if (cols > 1) ws.Range(row, 1, row, cols).Merge();
        row++;
        if (!string.IsNullOrWhiteSpace(doc.Subtitle))
        {
            ws.Cell(row, 1).Value = doc.Subtitle;
            ws.Cell(row, 1).Style.Font.SetFontSize(11).Font.SetFontColor(XLColor.FromHtml("#5F6368"));
            if (cols > 1) ws.Range(row, 1, row, cols).Merge();
            row++;
        }
        var generatedLocal = TimeZoneInfo.ConvertTime(doc.GeneratedUtc, zone);
        ws.Cell(row, 1).Value = $"SkyNova Backup Center - generated {generatedLocal:yyyy-MM-dd HH:mm} ({FormatOffset(generatedLocal.Offset)})";
        ws.Cell(row, 1).Style.Font.SetFontSize(9).Font.SetItalic().Font.SetFontColor(XLColor.FromHtml("#80868B"));
        if (cols > 1) ws.Range(row, 1, row, cols).Merge();
        row += 2;

        // Header.
        var headerRow = row;
        for (var c = 0; c < cols; c++)
        {
            var cell = ws.Cell(headerRow, c + 1);
            cell.Value = doc.Columns[c].Header;
            if (doc.Columns[c].Kind == ReportColumnKind.Bytes && !doc.Columns[c].Header.Contains("GB", StringComparison.OrdinalIgnoreCase))
                cell.CreateComment().AddText("Values in GB (1 GB = 1024^3 bytes)");
        }
        var header = ws.Range(headerRow, 1, headerRow, cols);
        header.Style.Font.SetBold().Font.SetFontColor(XLColor.White).Fill.SetBackgroundColor(HeaderFill)
            .Alignment.SetVertical(XLAlignmentVerticalValues.Center).Alignment.SetWrapText(true)
            .Border.SetBottomBorder(XLBorderStyleValues.Thin);
        ws.Row(headerRow).Height = 22;

        // Data.
        row = headerRow + 1;
        foreach (var data in doc.Rows)
        {
            if ((row & 511) == 0) ct.ThrowIfCancellationRequested();
            for (var c = 0; c < cols; c++)
                WriteCell(ws.Cell(row, c + 1), ReportDocument.Cell(data, c), doc.Columns[c].Kind, zone);
            if ((row - headerRow) % 2 == 0)
                ws.Range(row, 1, row, cols).Style.Fill.SetBackgroundColor(ZebraFill);
            row++;
        }
        var lastDataRow = row - 1;

        // Status colours (after zebra so they win). Text stays visible; colour is supplementary.
        for (var c = 0; c < cols; c++)
        {
            if (doc.Columns[c].Kind != ReportColumnKind.Status) continue;
            for (var r = headerRow + 1; r <= lastDataRow; r++)
            {
                var cell = ws.Cell(r, c + 1);
                var (fill, font) = StatusColors(ReportFormatting.ClassifyStatus(cell.GetString()));
                if (fill is null) continue;
                cell.Style.Fill.SetBackgroundColor(fill).Font.SetFontColor(font!).Font.SetBold();
            }
        }

        var table = ws.Range(headerRow, 1, Math.Max(headerRow, lastDataRow), cols);
        table.Style.Border.SetOutsideBorder(XLBorderStyleValues.Thin).Border.SetOutsideBorderColor(XLColor.FromHtml("#DADCE0"));
        table.SetAutoFilter();
        ws.SheetView.FreezeRows(headerRow);

        // Totals block.
        if (doc.Totals.Count > 0)
        {
            row = lastDataRow + 2;
            ws.Cell(row, 1).Value = "Totals";
            ws.Cell(row, 1).Style.Font.SetBold().Font.SetFontColor(HeaderFill);
            row++;
            foreach (var t in doc.Totals)
            {
                var name = ws.Cell(row, 1);
                name.Value = t.Name;
                name.Style.Font.SetBold();
                var value = ws.Cell(row, Math.Min(2, Math.Max(cols, 2)));
                if (ReportFormatting.TryParseNumber(t.Value, out var n)) { value.Value = n; value.Style.NumberFormat.Format = NumberFormat; }
                else value.Value = t.Value;
                ws.Range(row, 1, row, Math.Max(2, cols > 1 ? 2 : 1)).Style.Fill.SetBackgroundColor(XLColor.FromHtml("#E8EEF7"))
                    .Border.SetTopBorder(XLBorderStyleValues.Thin);
                row++;
            }
        }

        // Column widths.
        var sampleEnd = Math.Min(lastDataRow, headerRow + 1000);
        for (var c = 0; c < cols; c++)
        {
            var column = ws.Column(c + 1);
            var def = doc.Columns[c];
            if (def.Width > 0) column.Width = Math.Clamp(def.Width, 4, 120);
            else
            {
                column.AdjustToContents(headerRow, Math.Max(headerRow, sampleEnd));
                column.Width = Math.Clamp(column.Width + 2, def.Kind == ReportColumnKind.Date ? 17 : 8, 60);
            }
        }

        ws.PageSetup.PageOrientation = cols > 6 ? XLPageOrientation.Landscape : XLPageOrientation.Portrait;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.FitToPages(1, 0);
        ws.PageSetup.SetRowsToRepeatAtTop(headerRow, headerRow);
        ws.PageSetup.Footer.Center.AddText("SkyNova Backup Center — Confidential");
        var right = ws.PageSetup.Footer.Right;
        right.AddText("Page ");
        right.AddText(XLHFPredefinedText.PageNumber);
        right.AddText(" of ");
        right.AddText(XLHFPredefinedText.NumberOfPages);

        wb.Properties.Title = doc.Title;
        wb.Properties.Subject = doc.Subtitle;
        wb.Properties.Author = string.IsNullOrWhiteSpace(doc.Author) ? "SkyNova Backup Center" : doc.Author;
        wb.Properties.Company = "SkyNova";
        wb.Properties.Category = "Report";
        wb.Properties.Created = doc.GeneratedUtc.UtcDateTime;
        wb.Properties.Comments = "Generated by SkyNova Backup Center";

        var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms;
    }

    private static void WriteCell(IXLCell cell, string? raw, ReportColumnKind kind, TimeZoneInfo zone)
    {
        if (string.IsNullOrEmpty(raw)) return;
        switch (kind)
        {
            case ReportColumnKind.Number when ReportFormatting.TryParseNumber(raw, out var n):
                cell.Value = n;
                cell.Style.NumberFormat.Format = NumberFormat;
                return;
            case ReportColumnKind.Bytes when ReportFormatting.TryParseBytes(raw, out var b):
                cell.Value = ReportFormatting.BytesToGb(b);
                cell.Style.NumberFormat.Format = BytesFormat;
                return;
            case ReportColumnKind.Date when ReportFormatting.TryParseDate(raw, out var d):
                cell.Value = TimeZoneInfo.ConvertTime(d, zone).DateTime;
                cell.Style.NumberFormat.Format = DateFormat;
                return;
            case ReportColumnKind.Percent when ReportFormatting.TryParsePercent(raw, out var p):
                cell.Value = p;
                cell.Style.NumberFormat.Format = PercentFormat;
                return;
            default:
                // Text is stored as a string value (never a formula), so formula injection is not possible here.
                cell.Value = raw;
                return;
        }
    }

    private static (XLColor? Fill, XLColor? Font) StatusColors(StatusTone tone) => tone switch
    {
        StatusTone.Success => (XLColor.FromHtml("#E6F4EA"), XLColor.FromHtml("#137333")),
        StatusTone.Error => (XLColor.FromHtml("#FCE8E6"), XLColor.FromHtml("#A50E0E")),
        StatusTone.Warning => (XLColor.FromHtml("#FEF3E0"), XLColor.FromHtml("#B06000")),
        StatusTone.Info => (XLColor.FromHtml("#E8F0FE"), XLColor.FromHtml("#174EA6")),
        _ => (null, null),
    };

    internal static string SheetName(string? title)
    {
        var invalid = new[] { '[', ']', ':', '*', '?', '/', '\\' };
        var name = new string((title ?? "").Where(ch => !invalid.Contains(ch) && !char.IsControl(ch)).ToArray()).Trim().Trim('\'');
        if (name.Length == 0) name = "Report";
        return name.Length > 31 ? name[..31].TrimEnd() : name;
    }

    private static string FormatOffset(TimeSpan offset)
        => (offset < TimeSpan.Zero ? "UTC-" : "UTC+") + offset.Duration().ToString(@"hh\:mm");
}
