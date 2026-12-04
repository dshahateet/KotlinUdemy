using ClosedXML.Excel;

namespace SkyNova.Reporting.Tests;

public class ExcelTests
{
    private static async Task<XLWorkbook> ExportAsync(ReportDocument doc)
    {
        var ms = new MemoryStream();
        await new ExcelReportExporter().ExportAsync(doc, ms, TestContext.Current.CancellationToken);
        ms.Position = 0;
        return new XLWorkbook(ms);
    }

    [Fact]
    public async Task Produces_typed_cells_autofilter_frozen_header_and_totals()
    {
        var doc = TestData.Sample(10);
        using var wb = await ExportAsync(doc);
        var ws = wb.Worksheets.Single();
        var h = ExcelReportExporter.HeaderRow(doc);

        Assert.Equal("Backup History", ws.Cell(1, 1).GetString());
        Assert.Equal("Server", ws.Cell(h, 1).GetString());
        Assert.True(ws.Cell(h, 1).Style.Font.Bold);
        Assert.Equal(h, ws.SheetView.SplitRow);
        Assert.True(ws.AutoFilter.IsEnabled);
        Assert.Equal(h, ws.AutoFilter.Range.FirstRow().RowNumber());
        Assert.Equal(h + 10, ws.AutoFilter.Range.LastRow().RowNumber());

        var first = h + 1;
        var date = ws.Cell(first, 3);
        Assert.Equal(XLDataType.DateTime, date.DataType);
        Assert.Equal(new DateTime(2026, 12, 1, 0, 15, 0), date.GetDateTime());

        var size = ws.Cell(first, 4);
        Assert.Equal(XLDataType.Number, size.DataType);
        Assert.Equal(1.0, size.GetDouble(), 6);
        Assert.Equal(ExcelReportExporter.BytesFormat, size.Style.NumberFormat.Format);

        Assert.Equal(XLDataType.Number, ws.Cell(first + 1, 5).DataType);
        Assert.Equal(3.0, ws.Cell(first + 1, 5).GetDouble());

        var pct = ws.Cell(first, 6);
        Assert.Equal(0.425, pct.GetDouble(), 6);
        Assert.Equal("0.0%", pct.Style.NumberFormat.Format);

        Assert.Equal("Failed", ws.Cell(first, 7).GetString());
        Assert.Equal(XLDataType.Text, ws.Cell(first, 8).DataType);

        var totalsRow = h + 10 + 2;
        Assert.Equal("Totals", ws.Cell(totalsRow, 1).GetString());
        Assert.Equal("Backups", ws.Cell(totalsRow + 1, 1).GetString());
        Assert.Equal(10.0, ws.Cell(totalsRow + 1, 2).GetDouble());

        Assert.Equal("Backup History", wb.Properties.Title);
        Assert.False(ws.RightToLeft);
        Assert.All(Enumerable.Range(1, 8), c => Assert.InRange(ws.Column(c).Width, 4, 120));
    }

    [Fact]
    public async Task Arabic_report_is_rtl_and_keeps_unicode()
    {
        using var wb = await ExportAsync(TestData.Sample(3, arabic: true));
        var ws = wb.Worksheets.Single();
        Assert.True(ws.RightToLeft);
        Assert.Equal("سجل النسخ الاحتياطي", ws.Cell(1, 1).GetString());
    }

    [Fact]
    public async Task Formula_like_text_is_stored_as_text_and_unparseable_values_fall_back()
    {
        var doc = new ReportDocument
        {
            Title = "x/y:z*?",
            Columns = [new("A"), new("N", ReportColumnKind.Number)],
            Rows = [["=1+2", "n/a"]],
        };
        using var wb = await ExportAsync(doc);
        var ws = wb.Worksheets.Single();
        Assert.Equal("xyz", ws.Name);
        var h = ExcelReportExporter.HeaderRow(doc);
        Assert.False(ws.Cell(h + 1, 1).HasFormula);
        Assert.Equal("=1+2", ws.Cell(h + 1, 1).GetString());
        Assert.Equal("n/a", ws.Cell(h + 1, 2).GetString());
    }
}
