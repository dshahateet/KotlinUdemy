using System.ComponentModel.DataAnnotations;
using SkyNova.Core.Abstractions;

namespace SkyNova.App.ViewModels.Dialogs;

/// <summary>One line of a check list (plan test, staging test, provider test, diagnostics...).</summary>
public sealed record CheckItem(string Name, bool Passed, Severity Severity, string Detail)
{
    public object Status => !Passed ? (Severity == Severity.Warning ? Severity.Warning : Severity.Error) : Severity == Severity.Warning ? Severity.Warning : Severity.Success;
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);

    public static CheckItem From(PlanCheck c) => new(c.Name, c.Success, c.Severity, c.Detail);
}

/// <summary>Shows a list of checks with pass / warning / fail icons and an overall verdict.</summary>
public sealed partial class ChecksDialogViewModel : DialogViewModel
{
    public ChecksDialogViewModel(string title, string? summary, IEnumerable<CheckItem> items)
    {
        Title = title;
        Items = items.ToList();
        Summary = summary ?? (AllPassed ? Loc.T("Checks.AllPassed") : Loc.F("Checks.SomeFailed", Items.Count(i => !i.Passed), Items.Count));
    }

    public List<CheckItem> Items { get; }
    public string Summary { get; }
    public bool AllPassed => Items.All(i => i.Passed);
    public Tone SummaryTone => AllPassed ? (Items.Any(i => i.Severity == Severity.Warning) ? Tone.Warning : Tone.Success) : Tone.Danger;
    public override double DialogWidth => 680;

    [RelayCommand]
    private void Close() => Close(true);

    public static ChecksDialogViewModel FromChecks(string title, IEnumerable<PlanCheck> checks) => new(title, null, checks.Select(CheckItem.From));

    public static ChecksDialogViewModel FromProvider(string title, ProviderCheckResult r)
    {
        var items = new List<CheckItem> { new(r.Summary, r.Success, r.Success ? Severity.Success : Severity.Error, "") };
        items.AddRange(r.Details.Select(d => new CheckItem(d, r.Success, Severity.Info, "")));
        if (r.Space is { } sp)
            items.Add(new CheckItem(Loc.T("Storage.Space"), sp.Available, Severity.Info,
                Loc.F("Storage.SpaceFormat", Format.Bytes(sp.FreeBytes), Format.Bytes(sp.TotalBytes))));
        return new ChecksDialogViewModel(title, r.Success ? Loc.T("Checks.DestinationOk") : Loc.T("Checks.DestinationFailed"), items);
    }
}

/// <summary>Single-line text prompt (names, reasons...).</summary>
public sealed partial class TextInputDialogViewModel : DialogViewModel
{
    public TextInputDialogViewModel(string title, string label, string initial = "", string? hint = null)
    {
        Title = title;
        Label = label;
        Hint = hint;
        _text = initial;
    }

    public string Label { get; }
    public string? Hint { get; }
    public bool HasHint => !string.IsNullOrWhiteSpace(Hint);

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    [Required]
    private string _text;

    private bool CanConfirm() => !string.IsNullOrWhiteSpace(Text);

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm() => Close(true);
}

/// <summary>Passphrase entry with confirmation and strength meter (recovery kits, configuration backups).</summary>
public sealed partial class PassphraseDialogViewModel : DialogViewModel
{
    public const int MinimumLength = 12;

    public PassphraseDialogViewModel(string title, string message, bool requireConfirmation)
    {
        Title = title;
        Message = message;
        RequireConfirmation = requireConfirmation;
    }

    public string Message { get; }
    public bool RequireConfirmation { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Strength), nameof(StrengthText), nameof(StrengthTone), nameof(ValidationText)), NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private string? _passphrase;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ValidationText)), NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private string? _confirmation;

    /// <summary>0..4 (very weak .. strong) – length and character variety.</summary>
    public int Strength
    {
        get
        {
            var p = Passphrase ?? "";
            if (p.Length == 0) return 0;
            var classes = new[] { p.Any(char.IsLower), p.Any(char.IsUpper), p.Any(char.IsDigit), p.Any(c => !char.IsLetterOrDigit(c)) }.Count(b => b);
            var score = p.Length >= 20 ? 3 : p.Length >= 16 ? 2 : p.Length >= MinimumLength ? 1 : 0;
            score += classes >= 3 ? 1 : 0;
            if (p.Length < MinimumLength) score = Math.Min(score, 1);
            return Math.Clamp(score, 0, 4);
        }
    }

    public double StrengthPercent => Strength * 25.0;
    public string StrengthText => Loc.T($"Passphrase.Strength{Strength}");
    public Tone StrengthTone => Strength switch { >= 3 => Tone.Success, 2 => Tone.Warning, _ => Tone.Danger };

    public string? ValidationText
    {
        get
        {
            var p = Passphrase ?? "";
            if (p.Length == 0) return null;
            if (p.Length < MinimumLength) return Loc.F("Passphrase.TooShort", MinimumLength);
            if (RequireConfirmation && !string.IsNullOrEmpty(Confirmation) && Confirmation != p) return Loc.T("Passphrase.Mismatch");
            return null;
        }
    }

    partial void OnPassphraseChanged(string? value) => OnPropertyChanged(nameof(StrengthPercent));

    private bool CanConfirm()
    {
        var p = Passphrase ?? "";
        if (p.Length < MinimumLength) return false;
        return !RequireConfirmation || Confirmation == p;
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm() => Close(true);
}
