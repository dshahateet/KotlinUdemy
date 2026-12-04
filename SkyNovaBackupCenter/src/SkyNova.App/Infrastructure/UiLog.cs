using System.IO;

namespace SkyNova.App.Infrastructure;

/// <summary>Minimal file logger for the desktop UI: %LOCALAPPDATA%\SkyNova\logs\ui-yyyyMMdd.log.</summary>
public static class UiLog
{
    private static readonly object Gate = new();
    public static string Folder { get; } = Path.Combine(PreferencesService.Folder, "logs");

    public static void Info(string message) => Write("INF", message, null);
    public static void Warn(string message) => Write("WRN", message, null);
    public static void Error(string message, Exception? ex = null) => Write("ERR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var file = Path.Combine(Folder, $"ui-{DateTime.Now:yyyyMMdd}.log");
                var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}";
                if (ex is not null) line += Environment.NewLine + ex;
                File.AppendAllText(file, line + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never take the UI down.
        }
    }
}
