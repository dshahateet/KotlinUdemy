namespace SkyNova.Reporting.Tests;

public class FormattingTests
{
    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(1073741824L, "1 GB")]
    [InlineData(-2048L, "-2 KB")]
    public void Bytes(long b, string expected) => Assert.Equal(expected, ReportFormatting.FormatBytes(b));

    [Fact]
    public void Durations_and_percent()
    {
        Assert.Equal("45 s", ReportFormatting.FormatDuration(TimeSpan.FromSeconds(45)));
        Assert.Equal("3 min 05 s", ReportFormatting.FormatDuration(TimeSpan.FromSeconds(185)));
        Assert.Equal("2 h 07 min", ReportFormatting.FormatDuration(new TimeSpan(2, 7, 0)));
        Assert.Equal("1 d 03 h", ReportFormatting.FormatDuration(new TimeSpan(1, 3, 0, 0)));
        Assert.Equal("95.3%", ReportFormatting.FormatPercent(0.953));
        Assert.True(ReportFormatting.TryParsePercent("95%", out var p) && Math.Abs(p - 0.95) < 1e-9);
    }

    [Theory]
    [InlineData("Success", StatusTone.Success)]
    [InlineData("Failed", StatusTone.Error)]
    [InlineData("Partial success", StatusTone.Warning)]
    [InlineData("Running", StatusTone.Info)]
    [InlineData("Unsuccessful", StatusTone.Error)]
    public void Status_classification(string s, StatusTone tone) => Assert.Equal(tone, ReportFormatting.ClassifyStatus(s));

    [Fact]
    public void Factory_resolves_formats_and_kind_names()
    {
        var f = new ReportExporterFactory();
        Assert.IsType<ExcelReportExporter>(f.Get("excel"));
        Assert.IsType<PdfReportExporter>(f.Get(".pdf"));
        Assert.Throws<NotSupportedException>(() => f.Get("docx"));
        Assert.Equal(ReportColumnKind.Bytes, ReportColumnDef.ParseKind("bytes"));
        Assert.Equal(ReportColumnKind.Text, ReportColumnDef.ParseKind(null));
    }
}
