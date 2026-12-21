using System.Windows;
using System.Windows.Controls;
using AudioRouter.UI.ViewModels;

namespace AudioRouter.UI.Views;

/// <summary>Small panel above the tray icon (left click). Closes when it loses focus.</summary>
public partial class QuickPanel : Window
{
    private readonly MainViewModel _vm;
    private readonly Action _openMain;

    public QuickPanel(MainViewModel vm, Action openMain)
    {
        InitializeComponent();
        _vm = vm;
        _openMain = openMain;
        DataContext = vm;
        Deactivated += (_, _) => Hide();
        SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(this);
    }

    /// <summary>Shows the panel in the corner of the screen next to the taskbar (bottom right on most setups).</summary>
    public void ShowNearTray()
    {
        Show();
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 12;
        Top = area.Bottom - ActualHeight - 12;
        Activate();
    }

    private void OnPickOutput(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) _vm.SetOutput(id);
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        Hide();
        _openMain();
    }
}
