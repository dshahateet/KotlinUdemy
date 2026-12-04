using PdfSharp.Fonts;

namespace SkyNova.Reporting.Pdf;

/// <summary>
/// Cross-platform PDFsharp 6 font resolver. PDFsharp's "Core" build has no access to system fonts on Linux, so every
/// family request is mapped to one sans-serif family found on disk, in this order:
/// <list type="number">
/// <item>Directory named by the SKYNOVA_PDF_FONT_DIR environment variable (if set).</item>
/// <item>Windows: Segoe UI, then Arial, from the Windows Fonts folder (system and per-user).</item>
/// <item>Linux/macOS: DejaVu Sans, Liberation Sans, Noto Sans, FreeSans, Arial (common font folders, searched recursively).</item>
/// </list>
/// Missing bold/italic faces are simulated from the regular face. Only TrueType (.ttf) outlines are used because
/// PDFsharp does not embed CFF-flavoured OpenType fonts reliably.
/// <para>Arabic: DejaVu Sans / Segoe UI / Arial contain Arabic glyphs, but PDFsharp performs no OpenType shaping and no
/// bidi reordering, so Arabic text in PDFs may appear with unjoined letters in logical (left-to-right) order. Excel and
/// CSV exports are fully Unicode and should be preferred for Arabic reports.</para>
/// </summary>
public sealed class SkyNovaFontResolver : IFontResolver
{
    public const string FamilyName = "SkyNova Sans";
    private const string FaceRegular = "SkyNovaSans#R", FaceBold = "SkyNovaSans#B", FaceItalic = "SkyNovaSans#I", FaceBoldItalic = "SkyNovaSans#BI";

    private static readonly object InstallLock = new();
    private static bool _installed;

    public static SkyNovaFontResolver Instance { get; } = new();

    private readonly Lazy<FontSet?> _fonts;
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.Ordinal);

    public SkyNovaFontResolver() : this(null) { }

    /// <summary>Creates a resolver that searches only <paramref name="searchDirectories"/> (null = platform defaults).</summary>
    public SkyNovaFontResolver(IEnumerable<string>? searchDirectories)
    {
        var dirs = searchDirectories?.ToArray();
        _fonts = new Lazy<FontSet?>(() => Discover(dirs ?? DefaultDirectories()), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>True when a usable regular face was found.</summary>
    public bool IsAvailable => _fonts.Value is not null;

    /// <summary>Description of the selected family and files (for diagnostics).</summary>
    public string? Description => _fonts.Value is { } f ? $"{f.Family} ({f.Regular})" : null;

    /// <summary>
    /// Registers this resolver with PDFsharp once per process. If the host already registered its own resolver,
    /// ours becomes the fallback resolver so "SkyNova Sans" still resolves.
    /// </summary>
    public static void EnsureInstalled()
    {
        if (_installed) return;
        lock (InstallLock)
        {
            if (_installed) return;
            if (GlobalFontSettings.FontResolver is null || ReferenceEquals(GlobalFontSettings.FontResolver, Instance))
                GlobalFontSettings.FontResolver = Instance;
            else if (GlobalFontSettings.FallbackFontResolver is null)
                GlobalFontSettings.FallbackFontResolver = Instance;
            _installed = true;
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic)
    {
        var f = _fonts.Value;
        if (f is null) return null;
        // Every family maps to our sans family (MigraDoc may internally ask for e.g. "Arial" or "Courier New").
        if (bold && italic)
        {
            if (f.BoldItalic is not null) return new FontResolverInfo(FaceBoldItalic);
            if (f.Bold is not null) return new FontResolverInfo(FaceBold, false, true);
            if (f.Italic is not null) return new FontResolverInfo(FaceItalic, true, false);
            return new FontResolverInfo(FaceRegular, true, true);
        }
        if (bold) return f.Bold is not null ? new FontResolverInfo(FaceBold) : new FontResolverInfo(FaceRegular, true, false);
        if (italic) return f.Italic is not null ? new FontResolverInfo(FaceItalic) : new FontResolverInfo(FaceRegular, false, true);
        return new FontResolverInfo(FaceRegular);
    }

    public byte[]? GetFont(string faceName)
    {
        var f = _fonts.Value;
        if (f is null) return null;
        var path = faceName switch
        {
            FaceBold => f.Bold, FaceItalic => f.Italic, FaceBoldItalic => f.BoldItalic, _ => f.Regular,
        } ?? f.Regular;
        lock (_cache)
        {
            if (_cache.TryGetValue(path, out var bytes)) return bytes;
            bytes = File.ReadAllBytes(path);
            _cache[path] = bytes;
            return bytes;
        }
    }

    private sealed record FontSet(string Family, string Regular, string? Bold, string? Italic, string? BoldItalic);

    private sealed record Candidate(string Family, string Regular, string Bold, string Italic, string BoldItalic);

    private static readonly Candidate[] WindowsCandidates =
    [
        new("Segoe UI", "segoeui.ttf", "segoeuib.ttf", "segoeuii.ttf", "segoeuiz.ttf"),
        new("Arial", "arial.ttf", "arialbd.ttf", "ariali.ttf", "arialbi.ttf"),
        new("Tahoma", "tahoma.ttf", "tahomabd.ttf", "", ""),
    ];

    private static readonly Candidate[] UnixCandidates =
    [
        new("DejaVu Sans", "DejaVuSans.ttf", "DejaVuSans-Bold.ttf", "DejaVuSans-Oblique.ttf", "DejaVuSans-BoldOblique.ttf"),
        new("Liberation Sans", "LiberationSans-Regular.ttf", "LiberationSans-Bold.ttf", "LiberationSans-Italic.ttf", "LiberationSans-BoldItalic.ttf"),
        new("Noto Sans", "NotoSans-Regular.ttf", "NotoSans-Bold.ttf", "NotoSans-Italic.ttf", "NotoSans-BoldItalic.ttf"),
        new("FreeSans", "FreeSans.ttf", "FreeSansBold.ttf", "FreeSansOblique.ttf", "FreeSansBoldOblique.ttf"),
        new("Arial", "Arial.ttf", "Arial Bold.ttf", "Arial Italic.ttf", "Arial Bold Italic.ttf"),
        new("Arial", "arial.ttf", "arialbd.ttf", "ariali.ttf", "arialbi.ttf"),
    ];

    internal static IReadOnlyList<string> DefaultDirectories()
    {
        var dirs = new List<string>();
        var env = Environment.GetEnvironmentVariable("SKYNOVA_PDF_FONT_DIR");
        if (!string.IsNullOrWhiteSpace(env)) dirs.Add(env);
        if (OperatingSystem.IsWindows())
        {
            var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (string.IsNullOrEmpty(fonts))
                fonts = Path.Combine(Environment.GetEnvironmentVariable("WINDIR") ?? @"C:\Windows", "Fonts");
            dirs.Add(fonts);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(local)) dirs.Add(Path.Combine(local, "Microsoft", "Windows", "Fonts"));
        }
        else
        {
            dirs.AddRange(["/usr/share/fonts", "/usr/local/share/fonts", "/usr/X11R6/lib/X11/fonts"]);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home)) dirs.AddRange([Path.Combine(home, ".fonts"), Path.Combine(home, ".local", "share", "fonts")]);
            if (OperatingSystem.IsMacOS()) dirs.AddRange(["/Library/Fonts", "/System/Library/Fonts", "/System/Library/Fonts/Supplemental"]);
        }
        return dirs;
    }

    private static FontSet? Discover(IReadOnlyList<string> directories)
    {
        // Index *.ttf files by file name (case-insensitive) across all directories; the first hit wins.
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.ttf", new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true,
                    MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0,
                });
                foreach (var file in files) index.TryAdd(Path.GetFileName(file), file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var candidates = OperatingSystem.IsWindows() ? WindowsCandidates.Concat(UnixCandidates) : UnixCandidates.Concat(WindowsCandidates);
        foreach (var c in candidates)
        {
            if (!index.TryGetValue(c.Regular, out var regular) || !IsReadable(regular)) continue;
            string? Find(string name) => name.Length > 0 && index.TryGetValue(name, out var p) && IsReadable(p) ? p : null;
            return new FontSet(c.Family, regular, Find(c.Bold), Find(c.Italic), Find(c.BoldItalic));
        }
        return null;
    }

    private static bool IsReadable(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return fs.Length > 1024;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
