using System.Text;
using SkyNova.Reporting.Pdf;

namespace SkyNova.Reporting.Tests;

public class PdfTests
{
    [Fact]
    public void Font_resolver_finds_a_font_on_this_machine()
    {
        Assert.True(SkyNovaFontResolver.Instance.IsAvailable, "No TrueType font found; install fonts-dejavu-core");
        Assert.NotNull(SkyNovaFontResolver.Instance.ResolveTypeface("Arial", true, false));
        Assert.NotEmpty(SkyNovaFontResolver.Instance.GetFont(SkyNovaFontResolver.Instance.ResolveTypeface("x", false, false)!.FaceName)!);
    }

    [Fact]
    public void Font_resolver_with_no_fonts_reports_unavailable()
    {
        var r = new SkyNovaFontResolver([Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid())]);
        Assert.False(r.IsAvailable);
        Assert.Null(r.ResolveTypeface("Arial", false, false));
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(5, true)]
    [InlineData(0, false)]
    public async Task Produces_valid_pdf(int rows, bool arabic)
    {
        var dir = Path.Combine(Path.GetTempPath(), "skynova-pdf-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "report.pdf");
        try
        {
            await new ReportExporterFactory().ForPath(path).ExportAsync(TestData.Sample(rows, arabic), path, TestContext.Current.CancellationToken);
            var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            Assert.True(bytes.Length > 1000);
            Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
            var tail = Encoding.ASCII.GetString(bytes, Math.Max(0, bytes.Length - 64), Math.Min(64, bytes.Length));
            Assert.Contains("%%EOF", tail);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Many_rows_span_multiple_pages_with_repeating_header()
    {
        var doc = PdfReportExporter.BuildDocument(TestData.Sample(200), TestContext.Current.CancellationToken);
        var section = doc.Sections[0]!;
        Assert.Equal(MigraDoc.DocumentObjectModel.Orientation.Landscape, section.PageSetup.Orientation);
        var table = section.Elements.OfType<MigraDoc.DocumentObjectModel.Tables.Table>().First();
        Assert.True(table.Rows[0]!.HeadingFormat);
        Assert.Equal(201, table.Rows.Count);
    }
}
