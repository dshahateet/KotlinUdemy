using System.Globalization;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using SkyNova.Reporting.Pdf;

namespace SkyNova.Reporting;

/// <summary>
/// PDF export via MigraDoc/PDFsharp 6: A4 (landscape when more than <see cref="LandscapeColumnThreshold"/> columns),
/// header with product name, report title and generation time, table with repeating header row and zebra striping,
/// status cells as text plus colour, totals, "Page X of Y" and a confidentiality footer.
/// <para><b>Arabic / RTL limitation:</b> PDFsharp has no OpenType shaping and no Unicode bidi algorithm. Arabic text
/// is embedded with the correct code points (searchable/copyable) but may render with unjoined letters in logical order.
/// For RTL documents the column order and alignment are mirrored, which is the best that can be done without a
/// shaping engine. Excel/CSV exports are fully Unicode and should be preferred for Arabic reports.</para>
/// </summary>
public sealed class PdfReportExporter : ReportExporterBase
{
    public const int LandscapeColumnThreshold = 6;
    private static readonly SemaphoreSlim RenderGate = new(1, 1); // PDFsharp font state is process-global.

    private static readonly Color Navy = Color.Parse("#FF0B2545");
    private static readonly Color Zebra = Color.Parse("#FFF3F6FA");
    private static readonly Color Grid = Color.Parse("#FFDADCE0");
    private static readonly Color Muted = Color.Parse("#FF5F6368");

    public override string Format => "pdf";
    public override string FileExtension => ".pdf";
    public override string ContentType => "application/pdf";

    public override async Task ExportAsync(ReportDocument doc, Stream output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        doc.Validate();
        SkyNovaFontResolver.EnsureInstalled();
        if (!SkyNovaFontResolver.Instance.IsAvailable)
            throw new InvalidOperationException(
                "No usable TrueType font was found for PDF export. On Windows, Segoe UI or Arial is expected in the Fonts folder; " +
                "on Linux install DejaVu Sans or Liberation Sans (e.g. 'apt-get install fonts-dejavu-core'), or set SKYNOVA_PDF_FONT_DIR.");

        await RenderGate.WaitAsync(ct).ConfigureAwait(false);
        MemoryStream buffer;
        try
        {
            buffer = await Task.Run(() => Render(doc, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            RenderGate.Release();
        }
        await using (buffer.ConfigureAwait(false))
        {
            buffer.Position = 0;
            await buffer.CopyToAsync(output, ct).ConfigureAwait(false);
        }
    }

    private static MemoryStream Render(ReportDocument report, CancellationToken ct)
    {
        var document = BuildDocument(report, ct);
        ct.ThrowIfCancellationRequested();
        var renderer = new PdfDocumentRenderer { Document = document };
        renderer.RenderDocument();
        ct.ThrowIfCancellationRequested();
        var ms = new MemoryStream();
        renderer.PdfDocument.Save(ms, false);
        return ms;
    }

    /// <summary>Builds the MigraDoc object model (exposed for tests and previews).</summary>
    public static Document BuildDocument(ReportDocument report, CancellationToken ct = default)
    {
        var culture = report.Culture;
        var zone = report.DisplayZone;
        var rtl = report.RightToLeft;
        var cols = report.Columns.Count;
        // RTL: mirror the column order so the first logical column is on the right.
        var order = Enumerable.Range(0, cols).ToArray();
        if (rtl) Array.Reverse(order);

        var document = new Document();
        document.Info.Title = report.Title;
        document.Info.Subject = report.Subtitle;
        document.Info.Author = string.IsNullOrWhiteSpace(report.Author) ? "SkyNova Backup Center" : report.Author;
        document.Info.Keywords = "SkyNova Backup Center report";

        var normal = document.Styles[StyleNames.Normal]!;
        normal.Font.Name = SkyNovaFontResolver.FamilyName;
        normal.Font.Size = cols > 10 ? 7 : 8.5;
        normal.ParagraphFormat.Alignment = rtl ? ParagraphAlignment.Right : ParagraphAlignment.Left;
        document.Styles[StyleNames.Header]!.Font.Name = SkyNovaFontResolver.FamilyName;
        document.Styles[StyleNames.Footer]!.Font.Name = SkyNovaFontResolver.FamilyName;

        var section = document.AddSection();
        var ps = section.PageSetup;
        ps.PageFormat = PageFormat.A4;
        var landscape = cols > LandscapeColumnThreshold;
        ps.Orientation = landscape ? Orientation.Landscape : Orientation.Portrait;
        ps.LeftMargin = ps.RightMargin = Unit.FromCentimeter(1.5);
        ps.TopMargin = Unit.FromCentimeter(2.4);
        ps.BottomMargin = Unit.FromCentimeter(2.0);
        ps.HeaderDistance = Unit.FromCentimeter(0.8);
        ps.FooterDistance = Unit.FromCentimeter(0.8);
        var pageWidthCm = landscape ? 29.7 : 21.0;
        var usableCm = pageWidthCm - 3.0;
        var usable = Unit.FromCentimeter(usableCm);

        // Header: product name | report title, generated time on the right.
        var generatedLocal = TimeZoneInfo.ConvertTime(report.GeneratedUtc, zone);
        var header = section.Headers.Primary.AddParagraph();
        header.Format.Alignment = ParagraphAlignment.Left;
        header.Format.Font.Size = 8;
        header.Format.Font.Color = Muted;
        header.Format.Borders.Bottom.Width = 0.75;
        header.Format.Borders.Bottom.Color = Navy;
        header.Format.Borders.DistanceFromBottom = 3;
        header.Format.TabStops.AddTabStop(usable, TabAlignment.Right);
        var product = header.AddFormattedText("SkyNova Backup Center", TextFormat.Bold);
        product.Color = Navy;
        header.AddText("  |  " + Clean(report.Title));
        header.AddTab();
        header.AddText("Generated " + generatedLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " " + FormatOffset(generatedLocal.Offset));

        // Footer: confidentiality notice and "Page X of Y".
        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Font.Size = 7.5;
        footer.Format.Font.Color = Muted;
        footer.Format.Alignment = ParagraphAlignment.Left;
        footer.Format.TabStops.AddTabStop(usable, TabAlignment.Right);
        footer.AddText("SkyNova Backup Center — Confidential");
        footer.AddTab();
        footer.AddText("Page ");
        footer.AddPageField();
        footer.AddText(" of ");
        footer.AddNumPagesField();

        // Title block.
        var title = section.AddParagraph(Clean(string.IsNullOrWhiteSpace(report.Title) ? "Report" : report.Title));
        title.Format.Font.Size = 15;
        title.Format.Font.Bold = true;
        title.Format.Font.Color = Navy;
        title.Format.SpaceAfter = Unit.FromPoint(2);
        if (!string.IsNullOrWhiteSpace(report.Subtitle))
        {
            var sub = section.AddParagraph(Clean(report.Subtitle));
            sub.Format.Font.Size = 9.5;
            sub.Format.Font.Color = Muted;
        }
        var meta = section.AddParagraph($"{report.Rows.Count.ToString("#,##0", CultureInfo.InvariantCulture)} row(s)");
        meta.Format.Font.Size = 8;
        meta.Format.Font.Color = Muted;
        meta.Format.SpaceAfter = Unit.FromPoint(8);

        // Table.
        var table = section.AddTable();
        table.Borders.Width = 0.4;
        table.Borders.Color = Grid;
        table.TopPadding = table.BottomPadding = Unit.FromPoint(2);
        table.LeftPadding = table.RightPadding = Unit.FromPoint(3);

        var weights = order.Select(i => report.Columns[i].Width > 0 ? report.Columns[i].Width : DefaultWeight(report.Columns[i].Kind)).ToArray();
        var totalWeight = weights.Sum();
        foreach (var w in weights)
            table.AddColumn(Unit.FromCentimeter(usableCm * w / totalWeight));

        var headRow = table.AddRow();
        headRow.HeadingFormat = true; // repeated on every page
        headRow.Shading.Color = Navy;
        headRow.Format.Font.Bold = true;
        headRow.Format.Font.Color = Colors.White;
        headRow.VerticalAlignment = VerticalAlignment.Center;
        for (var c = 0; c < cols; c++)
        {
            var def = report.Columns[order[c]];
            var p = headRow.Cells[c].AddParagraph(Clean(def.Header));
            p.Format.Alignment = Align(def.Kind, rtl);
        }

        var r = 0;
        foreach (var data in report.Rows)
        {
            if ((r & 255) == 0) ct.ThrowIfCancellationRequested();
            var row = table.AddRow();
            if (r % 2 == 1) row.Shading.Color = Zebra;
            for (var c = 0; c < cols; c++)
            {
                var col = order[c];
                var def = report.Columns[col];
                var raw = ReportDocument.Cell(data, col);
                var text = ReportFormatting.FormatCell(raw, def.Kind, culture, zone);
                var cell = row.Cells[c];
                var p = cell.AddParagraph(Clean(text));
                p.Format.Alignment = Align(def.Kind, rtl);
                if (def.Kind == ReportColumnKind.Status)
                {
                    var (fill, font) = StatusColors(ReportFormatting.ClassifyStatus(raw));
                    if (fill is { } f)
                    {
                        cell.Shading.Color = f;
                        p.Format.Font.Color = font!.Value;
                        p.Format.Font.Bold = true;
                    }
                }
            }
            r++;
        }

        if (report.Rows.Count == 0)
        {
            var empty = table.AddRow();
            empty.Cells[0].MergeRight = cols - 1;
            var p = empty.Cells[0].AddParagraph("No data for the selected period.");
            p.Format.Font.Italic = true;
            p.Format.Font.Color = Muted;
        }

        // Totals.
        if (report.Totals.Count > 0)
        {
            var spacer = section.AddParagraph();
            spacer.Format.SpaceBefore = Unit.FromPoint(10);
            var heading = section.AddParagraph("Totals");
            heading.Format.Font.Bold = true;
            heading.Format.Font.Color = Navy;
            heading.Format.SpaceAfter = Unit.FromPoint(3);
            heading.Format.KeepWithNext = true;

            var totals = section.AddTable();
            totals.Borders.Width = 0.4;
            totals.Borders.Color = Grid;
            totals.TopPadding = totals.BottomPadding = Unit.FromPoint(2);
            totals.LeftPadding = totals.RightPadding = Unit.FromPoint(4);
            var nameWidth = Unit.FromCentimeter(Math.Min(7, usableCm / 2));
            var valueWidth = Unit.FromCentimeter(Math.Min(6, usableCm / 2));
            if (rtl) { totals.AddColumn(valueWidth); totals.AddColumn(nameWidth); }
            else { totals.AddColumn(nameWidth); totals.AddColumn(valueWidth); }
            if (rtl) totals.Rows.LeftIndent = Unit.FromCentimeter(usableCm) - nameWidth - valueWidth;
            foreach (var t in report.Totals)
            {
                var row = totals.AddRow();
                row.Shading.Color = Color.Parse("#FFE8EEF7");
                var nameCell = row.Cells[rtl ? 1 : 0];
                var valueCell = row.Cells[rtl ? 0 : 1];
                var np = nameCell.AddParagraph(Clean(t.Name));
                np.Format.Font.Bold = true;
                np.Format.Alignment = rtl ? ParagraphAlignment.Right : ParagraphAlignment.Left;
                var vp = valueCell.AddParagraph(Clean(t.Value));
                vp.Format.Alignment = ParagraphAlignment.Right;
            }
        }

        return document;
    }

    private static double DefaultWeight(ReportColumnKind kind) => kind switch
    {
        ReportColumnKind.Text => 2.0,
        ReportColumnKind.Date => 1.6,
        ReportColumnKind.Status => 1.2,
        ReportColumnKind.Bytes => 1.2,
        _ => 1.0,
    };

    private static ParagraphAlignment Align(ReportColumnKind kind, bool rtl) => kind switch
    {
        ReportColumnKind.Number or ReportColumnKind.Bytes or ReportColumnKind.Percent => ParagraphAlignment.Right,
        ReportColumnKind.Status or ReportColumnKind.Date => ParagraphAlignment.Center,
        _ => rtl ? ParagraphAlignment.Right : ParagraphAlignment.Left,
    };

    private static (Color? Fill, Color? Font) StatusColors(StatusTone tone) => tone switch
    {
        StatusTone.Success => (Color.Parse("#FFE6F4EA"), Color.Parse("#FF137333")),
        StatusTone.Error => (Color.Parse("#FFFCE8E6"), Color.Parse("#FFA50E0E")),
        StatusTone.Warning => (Color.Parse("#FFFEF3E0"), Color.Parse("#FFB06000")),
        StatusTone.Info => (Color.Parse("#FFE8F0FE"), Color.Parse("#FF174EA6")),
        _ => (null, null),
    };

    /// <summary>
    /// Removes control characters that would break text layout (tabs/newlines become spaces) and invisible Unicode
    /// format characters (bidi marks such as U+200F/U+061C emitted by Arabic cultures): PDFsharp has no bidi support and
    /// would draw them as missing-glyph boxes.
    /// </summary>
    private static string Clean(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var chars = s.Select(ch => ch is '\t' or '\r' or '\n' ? ' ' : ch)
            .Where(ch => !char.IsControl(ch) && CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.Format).ToArray();
        return new string(chars);
    }

    private static string FormatOffset(TimeSpan offset)
        => (offset < TimeSpan.Zero ? "UTC-" : "UTC+") + offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture);
}
