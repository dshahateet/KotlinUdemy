using System.Text;

namespace SkyNova.Reporting.Tests;

public class CsvTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("line1\nline2", "\"line1\nline2\"")]
    [InlineData("line1\r\nline2", "\"line1\r\nline2\"")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("مرحبا", "مرحبا")]
    public void Escapes_per_rfc4180(string? input, string expected)
        => Assert.Equal(expected, CsvReportExporter.EscapeField(input));

    [Theory]
    [InlineData("=1+2", "'=1+2")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tx", "'\tx")]
    [InlineData("=HYPERLINK(\"http://x\",\"y\")", "\"'=HYPERLINK(\"\"http://x\"\",\"\"y\"\")\"")]
    [InlineData("\rfoo", "\"'\rfoo\"")]
    [InlineData("-12.5", "-12.5")]
    [InlineData("+3", "+3")]
    public void Neutralizes_formula_injection(string input, string expected)
        => Assert.Equal(expected, CsvReportExporter.EscapeField(input));

    [Fact]
    public async Task Writes_utf8_bom_crlf_and_totals()
    {
        var doc = new ReportDocument
        {
            Title = "t",
            Columns = [new("Name"), new("Note")],
            Rows = [["قاعدة", "a,b"], ["=cmd|' /C calc'!A0", "x"], ["short"]],
            Totals = [new("Count", "3")],
        };
        using var ms = new MemoryStream();
        await new CsvReportExporter().ExportAsync(doc, ms, TestContext.Current.CancellationToken);
        var bytes = ms.ToArray();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Equal("Name,Note\r\nقاعدة,\"a,b\"\r\n'=cmd|' /C calc'!A0,x\r\nshort,\r\n\r\nCount,3\r\n", text);
    }

    [Fact]
    public async Task Export_to_path_is_atomic_and_overwrites()
    {
        var dir = Path.Combine(Path.GetTempPath(), "skynova-rpt-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "r.csv");
        try
        {
            var exporter = new ReportExporterFactory().Get("CSV");
            await exporter.ExportAsync(TestData.Sample(3), path, TestContext.Current.CancellationToken);
            await exporter.ExportAsync(TestData.Sample(2), path, TestContext.Current.CancellationToken);
            Assert.Equal(1 + 2 + 1 + 2, File.ReadAllLines(path).Length);
            Assert.Single(Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }
}
