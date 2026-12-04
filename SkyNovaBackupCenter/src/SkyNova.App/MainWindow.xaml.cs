using System.Windows;
using System.Windows.Input;
using SkyNova.App.ViewModels;

namespace SkyNova.App;

/// <summary>Shell window. Code-behind only handles pure view concerns: caption buttons, window placement, focus shortcuts.</summary>
public partial class MainWindow : Window
{
    private readonly ShellViewModel _shell;
    private readonly PreferencesService _preferences;

    public MainWindow(ShellViewModel shell, PreferencesService preferences)
    {
        _shell = shell;
        _preferences = preferences;
        InitializeComponent();
        DataContext = shell;
        Width = preferences.Current.WindowWidth;
        Height = preferences.Current.WindowHeight;
        StateChanged += (_, _) => UpdateMaximizedState();
        Closing += (_, _) => SavePlacement();
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) => UpdateMaximizedState();
    }

    private void SavePlacement()
    {
        if (WindowState == WindowState.Normal)
            _preferences.Update(p => { p.WindowWidth = ActualWidth; p.WindowHeight = ActualHeight; });
        else
            _preferences.Update(p => { p.WindowWidth = RestoreBounds.Width > 0 ? RestoreBounds.Width : p.WindowWidth; p.WindowHeight = RestoreBounds.Height > 0 ? RestoreBounds.Height : p.WindowHeight; });
    }

    private void UpdateMaximizedState()
    {
        // A maximized chrome-less window overhangs the screen by the resize border; compensate.
        WindowFrame.BorderThickness = WindowState == WindowState.Maximized ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        Controls.Assist.SetGlyph(MaxButton, WindowState == WindowState.Maximized ? IconGlyph.RestoreWindow : IconGlyph.Maximize);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_shell.Dialogs.Top is { } dialog)
            {
                dialog.CancelCommand.Execute(null);
                e.Handled = true;
            }
            else if (SearchBox.IsKeyboardFocusWithin)
            {
                _shell.SearchText = "";
                PageHost.Focus();
                e.Handled = true;
            }
        }
    }

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximize(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
