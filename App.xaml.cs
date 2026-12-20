using System.Diagnostics;
using System.Windows;
using AudioRouter.Models;
using AudioRouter.UI;
using AudioRouter.UI.ViewModels;
using AudioRouter.UI.Views;

namespace AudioRouter;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private MainViewModel? _vm;
    private MainWindow? _window;
    private TrayService? _tray;
    private int _restored;

    public bool Exiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, @"Local\AudioRouter.Portable.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("AudioRouter is already running (check the system tray).", "AudioRouter");
            Shutdown();
            return;
        }

        // ---- crash-safe restore hooks (spec item 7) ----------------------------------------------------
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash(args.ExceptionObject as Exception);
            SafeRestore();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            SafeRestore();
            args.Handled = true;
            MessageBox.Show("AudioRouter hit an unexpected error. All audio routing was restored to its original state.\n\n" + args.Exception.Message,
                "AudioRouter", MessageBoxButton.OK, MessageBoxImage.Error);
            ForceExit();
        };
        TaskScheduler.UnobservedTaskException += (_, args) => { LogCrash(args.Exception); args.SetObserved(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SafeRestore();
        SessionEnding += (_, _) => SafeRestore();     // logoff / shutdown

        var config = AppConfig.Load();
        ThemeService.Apply(config.Theme);
        OnboardingKit.OnboardingController.Current.Initialize(
            new OnboardingKit.DelegateOnboardingStore(
                () => config.ShowOnboardingHelpers, v => config.ShowOnboardingHelpers = v,
                () => config.HasSeenTour, v => config.HasSeenTour = v,
                config.Save),
            OnboardingContent.TourSteps, OnboardingContent.LegendItems);
        _vm = new MainViewModel(config);
        _window = new MainWindow(_vm);

        _tray = new TrayService(
            isMuted: () => _vm!.IsMasterMuted,
            toggleMute: () => Dispatcher.Invoke(() => _vm!.IsMasterMuted = !_vm.IsMasterMuted),
            show: () => Dispatcher.Invoke(ShowWindow),
            resetDefaults: () => Dispatcher.Invoke(() => _vm!.ResetAll()),
            exitAndRestore: () => Dispatcher.Invoke(ExitAndRestore));

        _tray.Outputs = () => _vm!.DeviceList.Select(d => (d.Id, d.Name, d.IsDefault)).ToList();
        _tray.SelectOutput = id => Dispatcher.Invoke(() => _vm!.SetOutput(id));
        _tray.Scenes = () => _vm!.Scenes.Select(s => (s.Name, s.IsActive)).ToList();
        _tray.SelectScene = name => Dispatcher.Invoke(() =>
        {
            if (_vm!.Scenes.FirstOrDefault(s => s.Name == name) is { } scene) _vm.ApplyScene(scene);
        });
        _vm.Notify += msg => { if (_window?.IsActive != true) _tray?.Balloon(msg); };
        _vm.ShowWindowAction = ShowWindow;

        // Global hotkeys need a window handle even when starting hidden in the tray.
        var hwnd = new System.Windows.Interop.WindowInteropHelper(_window).EnsureHandle();
        _vm.Hotkeys = new HotkeyService(hwnd);
        _vm.Hotkeys.Pressed += _vm.OnHotkey;
        _vm.ApplyHotkeys();

        ThemeService.Changed += () => _tray?.ApplyTheme(ThemeService.IsDark);
        _tray.ApplyTheme(ThemeService.IsDark);
        _window.CloseToTray = () => !Exiting && _vm!.Config.CloseToTray;
        _window.HiddenToTray += () => _tray?.Balloon("Still running in the tray. Right-click the icon to exit and restore audio.");
        _vm.MasterMuteChanged += () => { };
        _window.ExitRequested += ExitAndRestore;

        bool startHidden = e.Args.Contains("--tray");
        if (!startHidden) _window.Show();
    }

    private void ShowWindow()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Normal exit path: restore everything, release devices, quit.</summary>
    public void ExitAndRestore()
    {
        Exiting = true;
        SafeRestore();
        _tray?.Dispose();
        _singleInstance?.ReleaseMutex();
        Shutdown();
    }

    private void ForceExit()
    {
        Exiting = true;
        try { _tray?.Dispose(); } catch { }
        Shutdown(1);
    }

    /// <summary>Idempotent and exception-proof: runs from every exit path.</summary>
    private void SafeRestore()
    {
        if (Interlocked.Exchange(ref _restored, 1) == 1) return;
        try { _vm?.Dispose(); } catch { }
    }

    private static void LogCrash(Exception? ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppConfig.BaseDir, "crash.log"),
                $"[{DateTime.Now:u}] {ex}\n\n");
        }
        catch { }
    }
}
