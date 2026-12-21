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
        FitToScreen();
        SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(this);
        // again once shown: WPF-UI may restyle the frame while the window loads
        ContentRendered += (_, _) => ThemeService.ApplyTitleBar(this);

        // Guided tour: steps switch tabs through the view model; first run starts once the window has drawn.
        OnboardingKit.OnboardingController.Current.SetTabSelector(i => vm.SelectedTab = i);
        Loaded += (_, _) => OnboardingKit.OnboardingController.Current.ScheduleAutoStart(Dispatcher);
    }

    /// <summary>The designed size (1120 x 740) is taller than the usable screen on many laptops at 125-150% scaling
    /// (1366 x 768 at 125% leaves about 580 px). Shrink to 92% of the work area so the title and status bars stay visible.</summary>
    private void FitToScreen()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Floor(area.Width * 0.92));
        Height = Math.Min(Height, Math.Floor(area.Height * 0.92));
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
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
