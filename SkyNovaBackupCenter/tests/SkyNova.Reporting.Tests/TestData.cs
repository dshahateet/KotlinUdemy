namespace SkyNova.Reporting.Tests;

internal static class TestData
{
    public static ReportDocument Sample(int rows = 40, bool arabic = false) => new()
    {
        Title = arabic ? "سجل النسخ الاحتياطي" : "Backup History",
        Subtitle = "Last 7 days - all servers",
        GeneratedUtc = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero),
        RightToLeft = arabic,
        CultureName = arabic ? "ar-SA" : "en-US",
        TimeZone = TimeZoneInfo.Utc,
        Columns =
        [
            new("Server"), new("Database"), new("Started", ReportColumnKind.Date), new("Size", ReportColumnKind.Bytes),
            new("Files", ReportColumnKind.Number), new("Ratio", ReportColumnKind.Percent), new("Status", ReportColumnKind.Status),
            new("Message"),
        ],
        Rows = Enumerable.Range(0, rows).Select(i => new string?[]
        {
            "SQL01", arabic ? "قاعدة_المبيعات" : $"Db{i}", $"2026-12-0{1 + i % 3}T0{i % 10}:15:00Z", (1073741824L * (i + 1)).ToString(),
            (i * 3).ToString(), "0.425", i % 5 == 0 ? "Failed" : i % 7 == 0 ? "Partial" : "Success",
            i % 5 == 0 ? "Operating system error 112 (There is not enough space on the disk.)" : "OK",
        }).ToList(),
        Totals = [new("Backups", rows.ToString()), new("Saved", "12.5 GB")],
    };
}
