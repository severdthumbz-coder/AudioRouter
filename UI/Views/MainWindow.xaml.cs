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
        // again once shown: WPF-UI may restyle the frame while the window loads
        ContentRendered += (_, _) => ThemeService.ApplyTitleBar(this);

        // Guided tour: steps switch tabs through the view model; first run starts once the window has drawn.
        OnboardingKit.OnboardingController.Current.SetTabSelector(i => vm.SelectedTab = i);
        Loaded += (_, _) => OnboardingKit.OnboardingController.Current.ScheduleAutoStart(Dispatcher);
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

    /// <summary>Double-click on a balance slider puts it back in the middle.</summary>
    private void OnBalanceDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.Slider s) s.Value = 0;
    }
}
