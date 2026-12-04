using Microsoft.Extensions.DependencyInjection;
using SkyNova.App.ViewModels;

namespace SkyNova.App.Services;

/// <summary>ViewModel-first navigation: the shell's content presenter shows <see cref="Current"/> via DataTemplates.</summary>
public sealed partial class NavigationService(IServiceProvider services) : ObservableObject
{
    private readonly Stack<PageViewModel> _back = new();

    [ObservableProperty] private PageViewModel? _current;
    [ObservableProperty] private int _viewVersion;

    public event Action<PageViewModel>? Navigated;

    public bool CanGoBack => _back.Count > 0;

    public T NavigateTo<T>() where T : PageViewModel
    {
        var page = services.GetRequiredService<T>();
        NavigateTo(page);
        return page;
    }

    public void NavigateTo(PageViewModel page, bool rememberBack = false)
    {
        if (ReferenceEquals(page, Current)) { page.OnNavigatedTo(); return; }
        var previous = Current;
        previous?.OnNavigatedFrom();
        if (rememberBack && previous is not null) _back.Push(previous);
        else if (!rememberBack) _back.Clear();
        Current = page;
        OnPropertyChanged(nameof(CanGoBack));
        page.OnNavigatedTo();
        Navigated?.Invoke(page);
    }

    public void GoBack()
    {
        if (_back.Count == 0) return;
        var page = _back.Pop();
        Current?.OnNavigatedFrom();
        Current = page;
        OnPropertyChanged(nameof(CanGoBack));
        page.OnNavigatedTo();
        Navigated?.Invoke(page);
    }

    /// <summary>Rebuilds the current view (after a language/theme switch) so converter-produced text and brushes refresh.</summary>
    public void ReloadView()
    {
        var page = Current;
        Current = null;
        Current = page;
        ViewVersion++;
    }
}
