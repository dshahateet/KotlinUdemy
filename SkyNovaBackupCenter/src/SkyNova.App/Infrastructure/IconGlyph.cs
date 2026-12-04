namespace SkyNova.App.Infrastructure;

/// <summary>Glyphs of "Segoe Fluent Icons" with "Segoe MDL2 Assets" fallback (same code points for these icons).</summary>
public static class IconGlyph
{
    public const string FontFamily = "Segoe Fluent Icons, Segoe MDL2 Assets";

    public const string Menu = "";
    public const string Home = "";
    public const string Server = "";
    public const string Database = "";
    public const string Plan = "";
    public const string Calendar = "";
    public const string Storage = "";
    public const string Compression = "";
    public const string Activity = "";
    public const string History = "";
    public const string Restore = "";
    public const string RecoveryTest = "";
    public const string Report = "";
    public const string Bell = "";
    public const string Diagnostics = "";
    public const string Lock = "";
    public const string Unlock = "";
    public const string System = "";
    public const string Settings = "";
    public const string Search = "";
    public const string Refresh = "";
    public const string Add = "";
    public const string Delete = "";
    public const string Edit = "";
    public const string Copy = "";
    public const string Play = "";
    public const string Pause = "";
    public const string Stop = "";
    public const string Skip = "";
    public const string Check = "";
    public const string Completed = "";
    public const string Cancel = "";
    public const string Close = "";
    public const string Minimize = "";
    public const string Maximize = "";
    public const string RestoreWindow = "";
    public const string Warning = "";
    public const string Error = "";
    public const string Info = "";
    public const string Unknown = "";
    public const string Sync = "";
    public const string Network = "";
    public const string Folder = "";
    public const string FolderOpen = "";
    public const string Usb = "";
    public const string Cloud = "";
    public const string Shield = "";
    public const string Key = "";
    public const string Mail = "";
    public const string Send = "";
    public const string Globe = "";
    public const string Link = "";
    public const string Download = "";
    public const string Upload = "";
    public const string Save = "";
    public const string Print = "";
    public const string Clock = "";
    public const string Stopwatch = "";
    public const string Filter = "";
    public const string More = "";
    public const string Speed = "";
    public const string Health = "";
    public const string Sun = "";
    public const string Moon = "";
    public const string Person = "";
    public const string People = "";
    public const string Back = "";
    public const string Forward = "";
    public const string ChevronDown = "";
    public const string ChevronUp = "";
    public const string ChevronRight = "";
    public const string ChevronLeft = "";
    public const string OpenExternal = "";
    public const string Test = "";
    public const string Tag = "";
    public const string Plug = "";
    public const string Disconnected = "";
    public const string Chart = "";
    public const string Wizard = "";

    public static string For(DestinationKind kind) => kind switch
    {
        DestinationKind.Local => Folder,
        DestinationKind.Network => Network,
        DestinationKind.Usb => Usb,
        DestinationKind.GoogleDrive => Cloud,
        DestinationKind.OneDrive => Cloud,
        _ => Storage,
    };

    public static string For(NotificationChannelKind kind) => kind switch
    {
        NotificationChannelKind.Email => Mail,
        NotificationChannelKind.Telegram => Send,
        NotificationChannelKind.Teams => People,
        NotificationChannelKind.Webhook => Link,
        _ => Bell,
    };
}
