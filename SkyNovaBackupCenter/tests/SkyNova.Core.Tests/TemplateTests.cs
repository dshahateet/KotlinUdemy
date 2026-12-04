using SkyNova.Core.Model;
using SkyNova.Core.Naming;

namespace SkyNova.Core.Tests;

public class TemplateTests
{
    private static NamingContext Ctx(string db = "RIVAGE_JOR_LIVE", BackupType type = BackupType.Full, string server = "Jordan-Server", string instance = "MSSQLSERVER")
        => new(server, instance, db, new DateTimeOffset(2026, 3, 7, 21, 5, 9, TimeSpan.FromHours(3)), type, false, true, "job-42");

    [Fact]
    public void Render_replaces_every_token()
    {
        var s = TemplateEngine.Render("{ServerName}|{InstanceName}|{DatabaseName}|{Year}|{Month}|{Day}|{Date}|{Time}|{BackupType}|{CompressionType}|{JobID}", Ctx());
        Assert.Equal("Jordan-Server|MSSQLSERVER|RIVAGE_JOR_LIVE|2026|03|07|2026-03-07|21-05-09|FULL|NATIVE|job-42", s);
    }

    [Fact]
    public void Render_tokens_are_case_insensitive_and_unknown_tokens_are_left_verbatim()
    {
        Assert.Equal("RIVAGE_JOR_LIVE-{Nope}", TemplateEngine.Render("{databasename}-{Nope}", Ctx()));
    }

    [Theory]
    [InlineData(BackupType.Full, "FULL")]
    [InlineData(BackupType.Differential, "DIFF")]
    [InlineData(BackupType.Log, "LOG")]
    public void BackupType_token(BackupType type, string expected)
        => Assert.Equal(expected, TemplateEngine.Render("{BackupType}", Ctx(type: type)));

    [Fact]
    public void CompressionType_token_reflects_native_compression()
    {
        var raw = Ctx() with { NativeCompression = false };
        Assert.Equal("RAW", TemplateEngine.Render("{CompressionType}", raw));
    }

    [Fact]
    public void Token_values_are_sanitized()
    {
        var s = TemplateEngine.Render("{DatabaseName}", Ctx(db: "a/b:c*d"));
        Assert.Equal("a_b_c_d", s);
    }

    [Fact]
    public void FindUnknownTokens_reports_only_unknown_names()
    {
        Assert.Empty(TemplateEngine.FindUnknownTokens(FileNameTemplate.Default));
        Assert.Empty(TemplateEngine.FindUnknownTokens(FolderTemplate.Default));
        Assert.Empty(TemplateEngine.FindUnknownTokens("{jobid}_{DATE}"));
        Assert.Equal(new[] { "Foo", "Bar" }, TemplateEngine.FindUnknownTokens("{Foo}_{DatabaseName}_{Bar}_{Foo}"));
    }

    [Fact]
    public void Default_file_name_preview()
    {
        Assert.Equal("RIVAGE_JOR_LIVE_2026-12-04_08-00-00_FULL.bak", FileNameTemplate.Preview(FileNameTemplate.Default, format: ArchiveFormat.None));
        Assert.Equal("RIVAGE_JOR_LIVE_2026-12-04_08-00-00_FULL.bak.7z", FileNameTemplate.Preview(FileNameTemplate.Default));
        Assert.Equal("RIVAGE_JOR_LIVE_2026-12-04_08-00-00_FULL.bak.zst", FileNameTemplate.Preview(FileNameTemplate.Default, format: ArchiveFormat.Zstd));
        Assert.Equal("RIVAGE_JOR_LIVE_2026-12-04_08-00-00_FULL.bak.zip", FileNameTemplate.Preview(FileNameTemplate.Default, format: ArchiveFormat.Zip));
        Assert.Equal("RIVAGE_JOR_LIVE_2026-12-04_08-00-00_FULL.bak.gz", FileNameTemplate.Preview(FileNameTemplate.Default, format: ArchiveFormat.Gzip));
        // blank template falls back to the default
        Assert.Equal(FileNameTemplate.Preview(FileNameTemplate.Default), FileNameTemplate.Preview("  "));
    }

    [Fact]
    public void Extensions_bak_for_full_and_diff_trn_for_log()
    {
        Assert.Equal(".bak", FileNameTemplate.ExtensionFor(BackupType.Full));
        Assert.Equal(".bak", FileNameTemplate.ExtensionFor(BackupType.Differential));
        Assert.Equal(".trn", FileNameTemplate.ExtensionFor(BackupType.Log));
    }

    [Fact]
    public void RenderBaseName_never_contains_path_separators_and_is_bounded()
    {
        var name = FileNameTemplate.RenderBaseName("{ServerName}/{DatabaseName}\\{Date}", Ctx());
        Assert.Equal("Jordan-Server_RIVAGE_JOR_LIVE_2026-03-07", name);
        var longName = FileNameTemplate.RenderBaseName(new string('x', 500), Ctx());
        Assert.True(longName.Length <= 180);
        Assert.DoesNotContain('/', longName);
    }

    [Fact]
    public void Folder_template_default_and_traversal_removal()
    {
        Assert.Equal("Jordan-Server/MSSQLSERVER/RIVAGE_JOR_LIVE/2026/03/07", FolderTemplate.Render(FolderTemplate.Default, Ctx()));
        Assert.Equal("RIVAGE_JOR_LIVE/x", FolderTemplate.Render("{DatabaseName}/../x/./", Ctx()));
        Assert.Equal("a/b", FolderTemplate.Render("a\\\\b//", Ctx()));
        Assert.Equal("", FolderTemplate.Render("", Ctx()));
        // a hostile database name cannot escape its folder
        var hostile = FolderTemplate.Render("{DatabaseName}", Ctx(db: "../../etc"));
        Assert.DoesNotContain("/", hostile);
        Assert.NotEqual("..", hostile);
    }

    [Fact]
    public void Unicode_names_are_preserved()
    {
        Assert.Equal("قاعدة_البيانات", TemplateEngine.Render("{DatabaseName}", Ctx(db: "قاعدة_البيانات")));
    }

    [Theory]
    [InlineData("a<b>c", "a_b_c")]
    [InlineData("x:y\"z|w?v*u", "x_y_z_w_v_u")]
    [InlineData("tab\there", "tab_here")]
    [InlineData("name. . ", "name")]
    [InlineData("  padded  ", "padded")]
    [InlineData("", "_")]
    [InlineData("...", "_")]
    [InlineData("CON", "_CON")]
    [InlineData("nul", "_nul")]
    [InlineData("com1.txt", "_com1.txt")]
    [InlineData("LPT9", "_LPT9")]
    [InlineData("CONSOLE", "CONSOLE")]
    [InlineData("Sales.2026", "Sales.2026")]
    public void SanitizeSegment(string input, string expected) => Assert.Equal(expected, PathSanitizer.SanitizeSegment(input));

    [Fact]
    public void SanitizeSegment_limits_length()
        => Assert.Equal(120, PathSanitizer.SanitizeSegment(new string('a', 300)).Length);

    [Fact]
    public void MakeUnique_never_returns_an_existing_name()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "db.bak", "db_2.bak", "db_3.bak" };
        var name = PathSanitizer.MakeUnique("db", ".bak", existing.Contains);
        Assert.Equal("db_4.bak", name);
        Assert.DoesNotContain(name, existing);
        Assert.Equal("other.bak", PathSanitizer.MakeUnique("other", ".bak", existing.Contains));
    }

    [Fact]
    public void MakeUnique_gives_up_instead_of_overwriting()
        => Assert.Throws<IOException>(() => PathSanitizer.MakeUnique("db", ".bak", _ => true));
}
