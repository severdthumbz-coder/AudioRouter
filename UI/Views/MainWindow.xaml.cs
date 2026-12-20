using System.ComponentModel;
using System.Windows;
using AudioRouter.UI.ViewModels;

namespace AudioRouter.UI.Views;

public partial class MainWindow : Window
{
    public Func<bool>? CloseToTray { get; set; }
    public event Action? HiddenToTray;
    public event Action? ExitRequested;
    private bool _toldAboutTray;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        Title = Models.AppInfo.Title;
        DataContext = vm;
        SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(this);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (CloseToTray?.Invoke() == true)
        {
            e.Cancel = true;
            Hide();
            if (!_toldAboutTray) { _toldAboutTray = true; HiddenToTray?.Invoke(); }
            return;
        }
        base.OnClosing(e);
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => ExitRequested?.Invoke();
}
