using System.IO;
using System.Text.Json;

namespace SkyNova.App.Infrastructure;

/// <summary>Per-user UI preferences stored in %LOCALAPPDATA%\SkyNova\ui-preferences.json.</summary>
public sealed class PreferencesService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyNova");
    public string FilePath { get; } = Path.Combine(Folder, "ui-preferences.json");

    public UiPreferences Current { get; private set; } = new();

    public UiPreferences Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(FilePath), JsonOptions) ?? new UiPreferences();
        }
        catch (Exception ex)
        {
            UiLog.Warn("Could not read UI preferences; defaults are used. " + ex.Message);
            Current = new UiPreferences();
        }
        if (Current.Language is not ("en" or "ar")) Current.Language = "en";
        if (Current.WindowWidth < 900) Current.WindowWidth = 1440;
        if (Current.WindowHeight < 600) Current.WindowHeight = 900;
        return Current;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOptions));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            UiLog.Warn("Could not save UI preferences: " + ex.Message);
        }
    }

    public void Update(Action<UiPreferences> change)
    {
        change(Current);
        Save();
    }
}
