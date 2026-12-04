using System.Text.Json;
using System.Text.Json.Serialization;

namespace SkyNova.Storage;

/// <summary>
/// Opaque resume token persisted by the engine through <c>saveResumeState</c>. Encoded as compact JSON:
/// <c>{"v":1,"k":"file|gdrive|onedrive","rel":"a/b/x.bak","size":123,"mtime":638...,"session":"https://...","folder":"id"}</c>.
/// <c>session</c> holds a cloud upload-session URL (a bearer capability) — the engine must store the state as a secret and never log it.
/// A state that does not match the current source file (size / last-write time / target) is ignored and the upload restarts.
/// </summary>
internal sealed class ResumeState
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("v")] public int Version { get; set; } = CurrentVersion;
    [JsonPropertyName("k")] public string Kind { get; set; } = "";
    [JsonPropertyName("rel")] public string RelativePath { get; set; } = "";
    [JsonPropertyName("size")] public long SourceSize { get; set; }
    [JsonPropertyName("mtime")] public long SourceMtimeTicks { get; set; }
    [JsonPropertyName("session")] public string? SessionUrl { get; set; }
    [JsonPropertyName("folder")] public string? FolderId { get; set; }

    public static ResumeState For(string kind, string relativePath, FileInfo source) => new()
    {
        Kind = kind,
        RelativePath = relativePath,
        SourceSize = source.Length,
        SourceMtimeTicks = source.LastWriteTimeUtc.Ticks,
    };

    public bool Matches(string kind, string relativePath, FileInfo source)
        => Version == CurrentVersion && Kind == kind && RelativePath == relativePath
           && SourceSize == source.Length && SourceMtimeTicks == source.LastWriteTimeUtc.Ticks;

    public string Serialize() => JsonSerializer.Serialize(this);

    public static ResumeState? TryParse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return JsonSerializer.Deserialize<ResumeState>(value); }
        catch (JsonException) { return null; }
    }
}
