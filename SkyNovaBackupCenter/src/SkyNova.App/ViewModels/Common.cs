namespace SkyNova.App.ViewModels;

/// <summary>Combo/list option with a localized display text.</summary>
public sealed record Option<T>(T Value, string Text)
{
    public override string ToString() => Text;
}

/// <summary>Checkable option for checklists.</summary>
public sealed partial class Selectable<T>(T value, string text, bool isSelected = false) : ObservableObject
{
    public T Value { get; } = value;
    public string Text { get; } = text;
    [ObservableProperty] private bool _isSelected = isSelected;
    public override string ToString() => Text;
}

public static class Options
{
    public static List<Option<T>> ForEnum<T>(params T[] exclude) where T : struct, Enum
        => Enum.GetValues<T>().Where(v => !exclude.Contains(v)).Select(v => new Option<T>(v, Loc.Enum(v))).ToList();

    public static List<Option<T?>> ForEnumWithAll<T>(string allKey = "Common.All") where T : struct, Enum
    {
        var list = new List<Option<T?>> { new(null, Loc.T(allKey)) };
        list.AddRange(Enum.GetValues<T>().Select(v => new Option<T?>(v, Loc.Enum(v))));
        return list;
    }

    public static List<Option<Guid?>> Servers(IEnumerable<ServerRow> servers, string allKey = "Common.AllServers")
    {
        var list = new List<Option<Guid?>> { new(null, Loc.T(allKey)) };
        list.AddRange(servers.OrderBy(s => s.Server.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(s => new Option<Guid?>(s.Server.Id, ServerName(s.Server))));
        return list;
    }

    public static string ServerName(SqlServerRegistration s) => string.IsNullOrWhiteSpace(s.DisplayName) ? s.DataSource : s.DisplayName;
}
