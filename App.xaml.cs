using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using AudioRouter.Models;
using AudioRouter.UI;
using AudioRouter.UI.ViewModels;
using AudioRouter.UI.Views;

namespace AudioRouter;

public partial class App : Application
{
    private const string MutexName = @"Local\AudioRouter.Portable.SingleInstance";
    private const string ShowEventName = @"Local\AudioRouter.Portable.ShowWindow";

    private Mutex? _singleInstance;
    private bool _ownsMutex;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showWait;
    private MainViewModel? _vm;
    private MainWindow? _window;
    private TrayService? _tray;
    private QuickPanel? _quick;
    private int _restored;
    private int _softErrors;

    public bool Exiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // ---- single instance: a second launch brings the running window forward and quits -------------
        bool restarting = e.Args.Contains("--restart");
        _singleInstance = new Mutex(false, MutexName);
        try { _ownsMutex = _singleInstance.WaitOne(restarting ? TimeSpan.FromSeconds(10) : TimeSpan.Zero); }
        catch (AbandonedMutexException) { _ownsMutex = true; }   // the previous copy was killed: the mutex is ours now
        if (!_ownsMutex)
        {
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                show.Set();
            }
            catch { MessageBox.Show("AudioRouter is already running (check the system tray).", "AudioRouter"); }
            Shutdown();
            return;
        }
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var signal = _showSignal;
        _showWait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        // ---- crash-safe restore hooks (spec item 7) ----------------------------------------------------
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash(args.ExceptionObject as Exception);
            SafeRestore();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            args.Handled = true;
            // A device that vanishes mid-call throws COM / InvalidOperation errors. That is routine during hot-plug:
            // report it and keep running. Anything else, or a storm of errors, still restores audio and exits.
            bool soft = args.Exception is COMException or InvalidOperationException or ArgumentException;
            if (soft && _vm != null && Interlocked.Increment(ref _softErrors) <= 20)
            {
                _vm.StatusText = "Something went wrong and was logged to crash.log: " + args.Exception.Message;
                return;
            }
            SafeRestore();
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
        if (AppConfig.LoadedFromBackup)
            _vm.StatusText = "config.json couldn't be read, so the last good copy (config.json.bak) was loaded. The broken file was kept next to the exe.";

        _tray = new TrayService(
            isMuted: () => _vm!.IsMasterMuted,
            toggleMute: () => Safe(() => _vm!.IsMasterMuted = !_vm.IsMasterMuted),
            show: () => Safe(ShowWindow),
            resetDefaults: () => Safe(() => _vm!.ResetAll()),
            exitAndRestore: () => Safe(ExitAndRestore));

        _tray.Outputs = () => _vm!.DeviceList.Select(d => (d.Id, d.Name, d.IsDefault)).ToList();
        _tray.SelectOutput = id => Safe(() => _vm!.SetOutput(id));
        _tray.Scenes = () => _vm!.Scenes.Select(s => (s.Name, s.IsActive)).ToList();
        _tray.SelectScene = name => Safe(() =>
        {
            if (_vm!.Scenes.FirstOrDefault(s => s.Name == name) is { } scene) _vm.ApplyScene(scene);
        });
        _tray.QuickPanel = () => Safe(ToggleQuickPanel);
        _tray.SetTooltip(_vm.CurrentOutputName);
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.CurrentOutputName)) _tray?.SetTooltip(_vm.CurrentOutputName);
        };
        _vm.Notify += msg => { if (_window?.IsActive != true) _tray?.Balloon(msg); };
        _vm.ShowWindowAction = ShowWindow;
        _vm.RestartAction = Restart;

        // Global hotkeys need a window handle even when starting hidden in the tray.
        var hwnd = new System.Windows.Interop.WindowInteropHelper(_window).EnsureHandle();
        _vm.Hotkeys = new HotkeyService(hwnd);
        _vm.Hotkeys.Pressed += _vm.OnHotkey;
        _vm.ApplyHotkeys();

        ThemeService.Changed += () => _tray?.ApplyTheme(ThemeService.IsDark);
        _tray.ApplyTheme(ThemeService.IsDark);
        _window.CloseToTray = () => !Exiting && _vm!.Config.CloseToTray;
        _window.HiddenToTray += () => _tray?.Balloon("Still running in the tray. Right-click the icon to exit and restore audio.");
        _window.ExitRequested += ExitAndRestore;
        // Meters and polling pause while the window is hidden or minimized.
        _window.IsVisibleChanged += (_, _) => UpdateVisibility();
        _window.StateChanged += (_, _) => UpdateVisibility();

        bool startHidden = e.Args.Contains("--tray");
        if (!startHidden) _window.Show();
        UpdateVisibility();
    }

    private void UpdateVisibility() =>
        _vm?.SetWindowVisible(_window is { IsVisible: true } w && w.WindowState != WindowState.Minimized);

    /// <summary>Runs a tray or menu action without letting an exception take the app down.</summary>
    private void Safe(Action action)
    {
        Dispatcher.Invoke(() =>
        {
            try { action(); }
            catch (Exception ex)
            {
                LogCrash(ex);
                if (_vm != null) _vm.StatusText = "That didn't work: " + ex.Message;
                _tray?.Balloon("That didn't work: " + ex.Message);
            }
        });
    }

    private void ShowWindow()
    {
        if (_window == null || Exiting) return;
        _quick?.Hide();
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ToggleQuickPanel()
    {
        if (_vm == null || Exiting) return;
        _quick ??= new QuickPanel(_vm, ShowWindow);
        if (_quick.IsVisible) _quick.Hide();
        else _quick.ShowNearTray();
    }

    /// <summary>Normal exit path: restore everything, release devices, quit.</summary>
    public void ExitAndRestore()
    {
        if (Exiting) return;
        Exiting = true;
        SafeRestore();
        _tray?.Dispose();
        ReleaseSingleInstance();
        Shutdown();
    }

    /// <summary>Exit and restore, then start a fresh copy (used after importing settings).</summary>
    private void Restart()
    {
        string? exe = Environment.ProcessPath;
        ExitAndRestore();
        if (exe != null)
        {
            try { Process.Start(new ProcessStartInfo(exe, "--restart") { UseShellExecute = false }); }
            catch (Exception ex) { LogCrash(ex); }
        }
    }

    private void ReleaseSingleInstance()
    {
        try { if (_ownsMutex) _singleInstance?.ReleaseMutex(); } catch { }
        _ownsMutex = false;
        try { _showWait?.Unregister(null); } catch { }
        try { _showSignal?.Dispose(); } catch { }
    }

    private void ForceExit()
    {
        Exiting = true;
        try { _tray?.Dispose(); } catch { }
        ReleaseSingleInstance();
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
