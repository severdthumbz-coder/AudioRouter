using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using AudioRouter.Core.AudioEngine;
using AudioRouter.Core.BrowserBridge;
using AudioRouter.Core.Routing;
using AudioRouter.Models;
using Microsoft.Win32;

namespace AudioRouter.UI.ViewModels;

/// <summary>Checkbox row used by the profile editor for "also mirror to".</summary>
public sealed class ProfileExtra : ObservableObject
{
    private bool _checked;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsChecked { get => _checked; set { if (Set(ref _checked, value)) Toggled?.Invoke(this); } }
    public event Action<ProfileExtra>? Toggled;
    public void SetSilently(bool v) { _checked = v; Raise(nameof(IsChecked)); }
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _ui = Application.Current.Dispatcher;
    private readonly DispatcherTimer _meterTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    // New apps are reported by Windows (SessionCreated); this poll only picks up app volume changes and stragglers.
    private readonly DispatcherTimer _sessionTimer = new() { Interval = VisiblePoll };
    private static readonly TimeSpan VisiblePoll = TimeSpan.FromMilliseconds(1000), HiddenPoll = TimeSpan.FromSeconds(4);
    private readonly DispatcherTimer _sessionSoon = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _hotplugRetries, _sessionTicks;
    private bool _windowVisible = true;
    private readonly DispatcherTimer _hotplugTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _mediaTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _syncingTabs, _syncingMaster, _disposed;
    private bool _mediaBusy;

    public AppConfig Config { get; }
    public DeviceService Devices { get; } = new();
    public RoutingManager Routing { get; }
    public SessionService SessionSvc { get; }
    public MirrorManager Mirror { get; }
    public TestPlayer Tester { get; }
    public BrowserBridgeServer? Bridge { get; }

    public ObservableCollection<DeviceItem> DeviceList { get; } = new();
    public ObservableCollection<DeviceChoice> OutputChoices { get; } = new();
    public ObservableCollection<SessionItem> Sessions => SessionSvc.Sessions;
    public bool HasSessions => SessionSvc.Sessions.Count > 0;
    public bool HasBrowserSessions => SessionSvc.Sessions.Any(x => x.IsBrowser);
    public bool PerAppAvailable => Routing.PerAppAvailable;

    private string _currentOutputName = "";
    /// <summary>Name of the Windows default output (tray tooltip).</summary>
    public string CurrentOutputName { get => _currentOutputName; private set => Set(ref _currentOutputName, value); }
    public ICollectionView BrowserSessions { get; }
    /// <summary>One row per app: leftover sessions on devices it moved away from are hidden.</summary>
    public ICollectionView AppSessions { get; }
    public ObservableCollection<AppProfile> Profiles { get; } = new();
    public ObservableCollection<ProfileExtra> ProfileExtras { get; } = new();
    public ObservableCollection<BrowserTabItem> BrowserTabs { get; } = new();
    public ObservableCollection<string> BrowserSinks { get; } = new();
    public ObservableCollection<MediaSessionItem> MediaSessions { get; } = new();
    public IReadOnlyList<CommonApp> CommonApps { get; }
    public int[] BufferOptions { get; } = { 20, 50, 100, 200 };

    // ---- bindable state -----------------------------------------------------------------------

    private string _status = "Ready.";
    public string StatusText { get => _status; set => Set(ref _status, value); }

    private bool _masterMuted;
    public bool IsMasterMuted
    {
        get => _masterMuted;
        set
        {
            if (!Set(ref _masterMuted, value) || _syncingMaster) return;
            Devices.SetMasterMute(value);
            StatusText = value ? "System output muted." : "System output unmuted.";
            MasterMuteChanged?.Invoke();
        }
    }
    public event Action? MasterMuteChanged;

    public string[] ThemeOptions => ThemeService.Modes;
    public string ThemeMode
    {
        get => Config.Theme;
        set
        {
            if (value == null || value == Config.Theme) return;
            Config.Theme = value;
            ThemeService.Apply(value);
            Raise(); ScheduleSave();
        }
    }

    private int _selectedTab;
    public int SelectedTab { get => _selectedTab; set { if (Set(ref _selectedTab, value)) OnTabChanged(); } }

    private DeviceItem? _mirrorSource;
    public DeviceItem? MirrorSource
    {
        get => _mirrorSource;
        set
        {
            var old = _mirrorSource;
            if (!Set(ref _mirrorSource, value)) return;
            if (old != null) old.IsMirrorSource = false;
            if (value != null) value.IsMirrorSource = true;
            RaiseMirrorState();
        }
    }

    private int _selectedBuffer;
    public int SelectedBuffer
    {
        get => _selectedBuffer;
        set
        {
            if (!Set(ref _selectedBuffer, value)) return;
            Config.BufferMs = value; ScheduleSave();
            if (IsMirrorRunning) StartMirror();   // apply new latency live
        }
    }

    /// <summary>Devices are ticked but nothing is mirrored yet: ticking alone does nothing.</summary>
    public bool MirrorNeedsStart => !IsMirrorRunning && DeviceList.Any(d => d.IsMirrorTarget);

    public bool IsMirrorRunning => MirrorSource != null && Mirror.IsRunning(MirrorSource.Id);

    private string _mirrorStatus = "Mirror idle.";
    public string MirrorStatus { get => _mirrorStatus; set => Set(ref _mirrorStatus, value); }

    public string TestFileText => string.IsNullOrWhiteSpace(Config.TestFilePath) ? "Built-in chime (L / R / center)" : Path.GetFileName(Config.TestFilePath);

    private AppProfile? _selectedProfile;
    public AppProfile? SelectedProfile
    {
        get => _selectedProfile;
        set { if (Set(ref _selectedProfile, value)) RebuildProfileExtras(); }
    }

    private CommonApp? _pickedCommon;
    public CommonApp? PickedCommonApp
    {
        get => _pickedCommon;
        set
        {
            _pickedCommon = value;
            if (value is { } v && SelectedProfile != null)
            {
                SelectedProfile.ExePath = v.Path;
                if (SelectedProfile.Name == "New profile") SelectedProfile.Name = v.Name;
            }
            Raise();
        }
    }

    public string BridgeStatus => Bridge == null ? "Bridge disabled" : $"{Bridge.Status} - {Bridge.ConnectionCount} browser(s) connected";
    public string BridgeToken => Config.BridgeToken;
    public int BridgePort => Config.BridgePort;
    public string ExtensionFolder => Path.Combine(AppConfig.BaseDir, "BrowserExtension");
    // ---- channel test tab ------------------------------------------------------------------------

    public ObservableCollection<ChannelItem> TestChannels { get; } = new();
    public string[] SignalOptions { get; } = { "Chime", "Tone (440 Hz)", "Pink noise" };

    private DeviceItem? _channelDevice;
    public DeviceItem? ChannelTestDevice
    {
        get => _channelDevice;
        set { if (Set(ref _channelDevice, value)) LoadChannels(); }
    }

    private int _signalIndex;
    public int SelectedSignal { get => _signalIndex; set => Set(ref _signalIndex, value); }

    private double _channelLevel = 60;
    public double ChannelLevel { get => _channelLevel; set => Set(ref _channelLevel, value); }

    private bool _channelRepeat;
    public bool ChannelRepeat { get => _channelRepeat; set => Set(ref _channelRepeat, value); }

    private string _channelLayoutText = "";
    public string ChannelLayoutText { get => _channelLayoutText; set => Set(ref _channelLayoutText, value); }

    private string _channelStatus = "Pick channels, then press a Play button.";
    public string ChannelStatus { get => _channelStatus; set => Set(ref _channelStatus, value); }

    private int _channelRun;   // ignores late callbacks from a test that was replaced

    // About tab
    public string AppVersion => AppInfo.Version;
    public IReadOnlyList<ChangelogBuild> BuildHistory { get; } = Changelog.Load();

    public string CapabilityText =>
        $"Per-app routing: {(Routing.PerAppAvailable ? "available (" + Routing.PerAppVariant + ")" : "NOT available on this build")}   |   " +
        $"Default-device switching: {(Routing.SystemSwitchAvailable ? "available" : "NOT available")}";

    // ---- commands -------------------------------------------------------------------------------

    public ICommand ToggleMasterMuteCommand { get; }
    public ICommand ResetAllCommand { get; }
    public ICommand TestDeviceCommand { get; }
    public ICommand SetDefaultCommand { get; }
    public ICommand TestSessionCommand { get; }
    public ICommand MirrorFromSessionCommand { get; }
    public ICommand StartMirrorCommand { get; }
    public ICommand StopMirrorCommand { get; }
    public ICommand TestMirrorCommand { get; }
    public ICommand PickTestFileCommand { get; }
    public ICommand ClearTestFileCommand { get; }
    public ICommand AddProfileCommand { get; }
    public ICommand RemoveProfileCommand { get; }
    public ICommand BrowseExeCommand { get; }
    public ICommand LaunchProfileCommand { get; }
    public ICommand TestProfileCommand { get; }
    public ICommand ToggleTabMuteCommand { get; }
    public ICommand ReleaseTabCommand { get; }
    public ICommand CopyTokenCommand { get; }
    public ICommand OpenExtensionFolderCommand { get; }
    public ICommand StopTestCommand { get; }
    public ICommand ChannelPresetCommand { get; }
    public ICommand PlayChannelsTogetherCommand { get; }
    public ICommand PlayChannelsInTurnCommand { get; }
    public ICommand ChannelTestFromDeviceCommand { get; }

    public MainViewModel(AppConfig config)
    {
        Config = config;
        Routing = new RoutingManager(Devices);
        SessionSvc = new SessionService(Devices, Routing.GetRoute);
        Mirror = new MirrorManager(Devices);
        Tester = new TestPlayer(Devices);
        CommonApps = AppLauncher.CommonApps().ToList();
        _selectedBuffer = Array.IndexOf(BufferOptions, config.BufferMs) >= 0 ? config.BufferMs : 50;

        BrowserSessions = ShownSessions(x => x.IsBrowser);
        AppSessions = ShownSessions(_ => true);

        foreach (var p in config.Profiles) { Profiles.Add(p); HookProfile(p); }
        Profiles.CollectionChanged += (_, _) => ScheduleSave();
        SelectedProfile = Profiles.FirstOrDefault();

        // commands
        ToggleMasterMuteCommand = new RelayCommand(() => IsMasterMuted = !IsMasterMuted);
        ResetAllCommand = new RelayCommand(ResetAll);
        TestDeviceCommand = new RelayCommand(o => { if (o is DeviceItem d) TestIds(new[] { d.Id }, d.Name); });
        SetDefaultCommand = new RelayCommand(o =>
        {
            if (o is not DeviceItem d) return;
            StatusText = Routing.SetSystemDefault(d.Id) ? $"Default output is now {d.Name}." : "Could not switch default device on this system.";
            RefreshDevices();
        });
        TestSessionCommand = new RelayCommand(o =>
        {
            if (o is SessionItem s) TestIds(new[] { string.IsNullOrEmpty(s.TargetDeviceId) ? Devices.GetDefaultId() : s.TargetDeviceId }, s.Name);
        });
        MirrorFromSessionCommand = new RelayCommand(o =>
        {
            if (o is not SessionItem s) return;
            MirrorSource = DeviceList.FirstOrDefault(d => d.Id == s.SourceDeviceId) ?? MirrorSource;
            SelectedTab = TabMirror;
            StatusText = $"Mirror source set to the device {s.Name} plays on. Tick targets and press Start.";
        });
        StartMirrorCommand = new RelayCommand(() => { if (MirrorSource != null) _mirrorRetried.Remove(MirrorSource.Id); StartMirror(); });
        StopMirrorCommand = new RelayCommand(() =>
        {
            if (MirrorSource != null) Mirror.Stop(MirrorSource.Id);
            MirrorStatus = "Mirror stopped."; RaiseMirrorState();
        });
        TestMirrorCommand = new RelayCommand(() =>
        {
            var ids = DeviceList.Where(d => d.IsMirrorTarget).Select(d => d.Id).ToList();
            if (MirrorSource != null) ids.Add(MirrorSource.Id);
            TestIds(ids, "mirror group");
        });
        StopTestCommand = new RelayCommand(() => Tester.Stop());
        PickTestFileCommand = new RelayCommand(() =>
        {
            var dlg = new OpenFileDialog { Filter = "Audio|*.wav;*.mp3;*.m4a;*.wma;*.aac;*.flac|All files|*.*", Title = "Choose a test sound" };
            if (dlg.ShowDialog() == true) { Config.TestFilePath = dlg.FileName; Raise(nameof(TestFileText)); ScheduleSave(); }
        });
        ClearTestFileCommand = new RelayCommand(() => { Config.TestFilePath = null; Raise(nameof(TestFileText)); ScheduleSave(); });

        AddProfileCommand = new RelayCommand(() =>
        {
            var p = new AppProfile { BufferMs = SelectedBuffer };
            Profiles.Add(p); HookProfile(p); SelectedProfile = p;
        });
        RemoveProfileCommand = new RelayCommand(() =>
        {
            if (SelectedProfile == null) return;
            var i = Profiles.IndexOf(SelectedProfile);
            Profiles.Remove(SelectedProfile);
            SelectedProfile = Profiles.Count > 0 ? Profiles[Math.Min(i, Profiles.Count - 1)] : null;
        });
        BrowseExeCommand = new RelayCommand(() =>
        {
            if (SelectedProfile == null) return;
            var dlg = new OpenFileDialog { Filter = "Programs|*.exe|All files|*.*", Title = "Choose an executable" };
            if (dlg.ShowDialog() == true)
            {
                SelectedProfile.ExePath = dlg.FileName;
                if (SelectedProfile.Name == "New profile") SelectedProfile.Name = Path.GetFileNameWithoutExtension(dlg.FileName);
            }
        });
        LaunchProfileCommand = new RelayCommand(o => LaunchProfile(o as AppProfile ?? SelectedProfile));
        TestProfileCommand = new RelayCommand(o =>
        {
            var p = o as AppProfile ?? SelectedProfile; if (p == null) return;
            var ids = new List<string> { ResolveProfileTarget(p) };
            if (p.AlsoMirror) ids.AddRange(p.ExtraDeviceIds);
            TestIds(ids, p.Name);
        });
        ToggleTabMuteCommand = new RelayCommand(o =>
        {
            if (o is BrowserTabItem t && Bridge != null) _ = Bridge.SetTabMuted(t.ConnectionId, t.TabId, !t.Muted);
        });
        ReleaseTabCommand = new RelayCommand(o =>
        {
            if (o is BrowserTabItem t && Bridge != null) _ = Bridge.ReleaseTab(t.ConnectionId, t.TabId);
        });
        CopyTokenCommand = new RelayCommand(() => { Clipboard.SetText(Config.BridgeToken); StatusText = "Bridge token copied."; });
        ChannelPresetCommand = new RelayCommand(o => ApplyChannelPreset(o as string ?? ""));
        PlayChannelsTogetherCommand = new RelayCommand(() => PlayChannels(oneByOne: false));
        PlayChannelsInTurnCommand = new RelayCommand(() => PlayChannels(oneByOne: true));
        ChannelTestFromDeviceCommand = new RelayCommand(o =>
        {
            if (o is not DeviceItem d) return;
            ChannelTestDevice = d;
            SelectedTab = ChannelTestTab;
        });

        OpenExtensionFolderCommand = new RelayCommand(() =>
        {
            Directory.CreateDirectory(ExtensionFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{ExtensionFolder}\"") { UseShellExecute = true });
        });

        // engine wiring
        RelayCommand.ErrorSink = msg =>
        {
            StatusText = msg;
            if (!_windowVisible) Notify?.Invoke(msg);
        };
        SessionSvc.RouteRequested += OnRouteRequested;
        SessionSvc.SessionAppeared += OnSessionAppeared;
        SessionSvc.Sessions.CollectionChanged += (_, _) => { Raise(nameof(HasSessions)); Raise(nameof(HasBrowserSessions)); };
        SessionSvc.SessionCreated += () => _ui.InvokeAsync(() => { _sessionSoon.Stop(); _sessionSoon.Start(); });
        _sessionSoon.Tick += (_, _) => { _sessionSoon.Stop(); try { SessionSvc.Refresh(); } catch { } };
        Mirror.Status += msg => _ui.InvokeAsync(() => { MirrorStatus = msg; StatusText = msg; RaiseMirrorState(); });
        Mirror.CaptureLost += src => _ui.InvokeAsync(() => OnMirrorCaptureLost(src));
        Mirror.OtherRoutes = () => _surround == null
            ? Array.Empty<(string, IEnumerable<string>)>()
            : new[] { (_surround.SourceId, (IEnumerable<string>)_surround.TargetIds) };
        Devices.DevicesChanged += () => _ui.InvokeAsync(() => { _hotplugTimer.Stop(); _hotplugTimer.Start(); });
        Devices.VolumeChanged += id => _ui.InvokeAsync(() => OnDeviceVolumeChanged(id));
        _hotplugTimer.Tick += (_, _) =>
        {
            _hotplugTimer.Stop();
            try { OnHotplug(); _hotplugRetries = 0; }
            catch (Exception ex)
            {
                // Windows is often mid-change; the device list settles within a second.
                Debug.WriteLine(ex);
                if (++_hotplugRetries <= 3) _hotplugTimer.Start();
                else { _hotplugRetries = 0; StatusText = "Couldn't read the new device list. Replug the device or restart AudioRouter."; }
            }
        };

        RefreshDevices();
        MirrorSource = DeviceList.FirstOrDefault(d => d.IsDefault) ?? DeviceList.FirstOrDefault();
        SessionSvc.Refresh();
        SyncMaster();

        _meterTimer.Tick += (_, _) => TickMeters();
        _sessionTimer.Tick += (_, _) => TickSessions();
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveNow(); };
        _mediaTimer.Tick += async (_, _) =>
        {
            // Only the Browser tab shows media sessions: don't ask Windows for them otherwise.
            if (_windowVisible && SelectedTab == TabBrowser) await RefreshMedia();
        };
        _meterTimer.Start(); _sessionTimer.Start(); _mediaTimer.Start();

        if (config.BridgeEnabled)
        {
            Bridge = new BrowserBridgeServer(config.BridgePort, config.BridgeToken);
            Bridge.Changed += () => _ui.InvokeAsync(SyncBrowser);
            Bridge.Start();
        }
        Raise(nameof(BridgeStatus));
        _ = RefreshMedia();
        InitFeatures();
        StatusText = Routing.PerAppAvailable ? "Ready." : "Ready - but per-app routing is unavailable on this Windows build.";
    }

    // ---- timers -----------------------------------------------------------------------------------

    private void TickMeters()
    {
        try
        {
            foreach (var d in DeviceList)
                if (Devices.Get(d.Id) is { } dev) d.Peak = Math.Sqrt(Devices.ReadPeak(dev));
            SessionSvc.UpdateMeters();
            TickInputs();
        }
        catch { }
    }

    private void TickSessions()
    {
        try
        {
            SessionSvc.Refresh();
            // Device volume/mute changes arrive as notifications (OnDeviceVolumeChanged). This slow re-read is only a
            // safety net in case a driver doesn't send them.
            if (++_sessionTicks % 10 == 0)
            {
                foreach (var d in DeviceList)
                    if (Devices.Get(d.Id) is { } dev && Devices.TryReadVolume(dev, out var v, out var m)) d.SetFromEngine(v, m, Devices.ReadBalance(dev));
                SyncInputVolumes();
            }
            SyncMaster();
            UpdateEngineHealth();
            Raise(nameof(BridgeStatus));
        }
        catch { }
    }

    /// <summary>A device's volume, mute or balance changed outside AudioRouter (keyboard keys, Windows mixer).</summary>
    private void OnDeviceVolumeChanged(string id)
    {
        if (_disposed) return;
        var item = DeviceList.FirstOrDefault(d => d.Id == id) ?? InputList.FirstOrDefault(d => d.Id == id);
        if (item == null || Devices.Get(id) is not { } dev || !Devices.TryReadVolume(dev, out var v, out var m)) return;
        item.SetFromEngine(v, m, InputList.Contains(item) ? null : Devices.ReadBalance(dev));
        if (item.IsDefault && !InputList.Contains(item)) SyncMaster();
    }

    /// <summary>Called by the window: meters and polling slow down or stop while AudioRouter sits in the tray.</summary>
    public void SetWindowVisible(bool visible)
    {
        if (_windowVisible == visible) return;
        _windowVisible = visible;
        _sessionTimer.Interval = visible ? VisiblePoll : HiddenPoll;
        if (visible)
        {
            _meterTimer.Start();
            if (SelectedTab == TabMics) OnTabChanged();
            if (SelectedTab == TabBrowser) _ = RefreshMedia();
        }
        else
        {
            _meterTimer.Stop();
            foreach (var d in DeviceList) d.Peak = 0;
            foreach (var x in Sessions) x.Peak = 0;
            if (_inputMeter?.Running == true) { _inputMeter.Stop(); foreach (var i in InputList) i.Peak = 0; }
        }
    }

    private void SyncMaster()
    {
        _syncingMaster = true;
        try { IsMasterMuted = Devices.GetMasterMute(); }
        finally { _syncingMaster = false; }
        MasterMuteChanged?.Invoke();
    }

    // ---- devices (hot-plug aware) --------------------------------------------------------------------

    private void OnHotplug()
    {
        var before = DeviceList.Concat(InputList).Select(d => d.Id).ToHashSet();
        RefreshDevices();
        SessionSvc.Refresh();
        Mirror.Prune(DeviceList.Select(d => d.Id).ToHashSet(), SelectedBuffer);
        if (MirrorSource == null || DeviceList.All(d => d.Id != MirrorSource.Id))
            MirrorSource = DeviceList.FirstOrDefault(d => d.IsDefault) ?? DeviceList.FirstOrDefault();
        RaiseMirrorState();
        RebuildProfileExtras();
        RefreshInputs();
        SurroundHotplug();
        // Switching a default also lands here: keep the message that says what was switched.
        if (!before.SetEquals(DeviceList.Concat(InputList).Select(d => d.Id))) StatusText = "Audio devices changed.";
    }

    public void RefreshDevices()
    {
        var devs = Devices.Refresh();
        string defId = Devices.GetDefaultId();
        var ids = devs.Select(d => d.ID).ToHashSet();

        foreach (var gone in DeviceList.Where(i => !ids.Contains(i.Id)).ToList()) DeviceList.Remove(gone);

        foreach (var d in devs)
        {
            var item = DeviceList.FirstOrDefault(i => i.Id == d.ID);
            if (item == null)
            {
                item = new DeviceItem { Id = d.ID };
                item.UserVolumeChanged += i => Devices.SetVolume(i.Id, i.Volume);
                item.UserMuteChanged += i => Devices.SetMute(i.Id, i.IsMuted);
                HookDeviceItem(item);
                DeviceList.Add(item);
            }
            item.Name = DeviceService.NameOf(d);
            item.IsDefault = d.ID == defId;
            if (Devices.TryReadVolume(d, out var v, out var m)) item.SetFromEngine(v, m, Devices.ReadBalance(d));
        }

        CurrentOutputName = DeviceList.FirstOrDefault(i => i.IsDefault)?.Name ?? "";

        if (ChannelTestDevice == null || !DeviceList.Contains(ChannelTestDevice))
            ChannelTestDevice = DeviceList.FirstOrDefault(i => i.IsDefault) ?? DeviceList.FirstOrDefault();

        // Incremental update so open dropdowns keep their selection (no Clear()).
        if (OutputChoices.Count == 0) OutputChoices.Add(new DeviceChoice("", "System default"));
        foreach (var c in OutputChoices.Where(c => c.Id != "" && !ids.Contains(c.Id)).ToList()) OutputChoices.Remove(c);
        foreach (var item in DeviceList)
        {
            var existing = OutputChoices.FirstOrDefault(c => c.Id == item.Id);
            if (existing == null) OutputChoices.Add(new DeviceChoice(item.Id, item.Name));
            else if (existing.Name != item.Name) OutputChoices[OutputChoices.IndexOf(existing)] = new DeviceChoice(item.Id, item.Name);
        }
    }

    // ---- routing -------------------------------------------------------------------------------------

    private ListCollectionView ShownSessions(Func<SessionItem, bool> match)
    {
        var view = new ListCollectionView(SessionSvc.Sessions) { Filter = o => o is SessionItem { IsShown: true } x && match(x) };
        view.LiveFilteringProperties.Add(nameof(SessionItem.IsShown));
        view.IsLiveFiltering = true;
        return view;
    }

    private string NameOfDevice(string id) =>
        string.IsNullOrEmpty(id) ? "System default" : DeviceList.FirstOrDefault(d => d.Id == id)?.Name ?? id;

    private void OnRouteRequested(SessionItem s, string target)
    {
        if (!Routing.PerAppAvailable) { StatusText = "Per-app routing is not available on this Windows build."; return; }
        bool ok = Routing.RouteProcess(s.Pid, s.ExePath, target);
        if (ok) SessionSvc.ReflectRoute(s.Pid, target);
        else
        {
            // Put the dropdown back on the real route once the ComboBox has finished its own selection change.
            string actual = Routing.GetRoute(s.Pid) ?? (s.SourceDeviceId == Devices.GetDefaultId() ? "" : s.SourceDeviceId);
            Application.Current?.Dispatcher.BeginInvoke(() => SessionSvc.ReflectRoute(s.Pid, actual), DispatcherPriority.Background);
        }
        if (ok) Remember(s, target);
        StatusText = ok
            ? $"{s.Name} -> {NameOfDevice(target)}"
            : $"Could not route {s.Name}: Windows refused it (error 0x{Routing.LastRouteError:X8}). Details are in routing.log next to AudioRouter.exe. " +
              "You can still pick its output in Windows Settings > Sound > Volume mixer.";
        if (ok) VerifyRouteLater(s.Pid, s.Name, target);
    }

    /// <summary>Many apps only move after they reopen their audio stream, and Windows accepts but ignores an app's own
    /// device for an output that hasn't been the default since it connected. Two seconds after a route change, say so if the app is
    /// playing somewhere else.</summary>
    private void VerifyRouteLater(uint pid, string name, string target)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_disposed) return;
            try
            {
                SessionSvc.Refresh();
                string dev = string.IsNullOrEmpty(target) ? Devices.GetDefaultId() : target;
                var playing = Sessions.Where(x => x.Pid == pid && x.IsPlaying).ToList();
                if (playing.Count > 0 && playing.All(x => x.SourceDeviceId != dev))
                    StatusText = $"{name} is set to {NameOfDevice(target)} but is still playing on {playing[0].DeviceName}. Pause and play in {name} to move it. " +
                        (target.Length == 0 ? "" : $"If it stays there, press Set default for {NameOfDevice(target)} on the Devices tab, " +
                        "set your usual default again, then choose the output for the app once more.");
            }
            catch { }
        };
        t.Start();
    }

    private void OnSessionAppeared(SessionItem s)
    {
        if (s.IsSystemSounds) return;
        s.UserVolumeChanged += RememberVolumeSoon;
        // An app we couldn't put back while it was closed (after Exit & restore or a crash) is restored first.
        if (Routing.RestorePending(s.Pid, s.ExePath, out var back))
        {
            SessionSvc.ReflectRoute(s.Pid, back);
            StatusText = $"{s.Name}: device restored to {NameOfDevice(back)}.";
        }
        if (Routing.MatchRule(s.ExePath) is { } rule) ApplyRule(s, rule);
        else ApplyRemembered(s);
    }

    /// <summary>Routes an app started from a profile, once per process and launch.</summary>
    private void ApplyRule(SessionItem s, RoutingRule rule)
    {
        if (!Routing.MarkRuleRouted(s.Pid)) return;

        if (Routing.RouteProcess(s.Pid, s.ExePath, rule.TargetId))
        {
            SessionSvc.ReflectRoute(s.Pid, rule.TargetId);
            StatusText = $"{s.Name}: routed to {NameOfDevice(rule.TargetId)}.";
            VerifyRouteLater(s.Pid, s.Name, rule.TargetId);
        }
        else StatusText = $"Could not route {s.Name}: Windows refused it (error 0x{Routing.LastRouteError:X8}).";
        if (rule.Mirror && rule.ExtraIds.Count > 0)
        {
            string src = string.IsNullOrEmpty(rule.TargetId) ? Devices.GetDefaultId() : rule.TargetId;
            if (src.Length > 0) Mirror.StartOrUpdate(src, rule.ExtraIds, rule.BufferMs);
            RaiseMirrorState();
        }
    }

    public void ResetAll()
    {
        StopSurround(quiet: true);
        SurroundStatus = "Surround is off.";
        MarkActive(null);
        Mirror.StopAll();
        Tester.Stop();
        Routing.ResetAll();
        SessionSvc.Clear();
        RefreshDevices();
        SessionSvc.Refresh();
        RaiseMirrorState();
        MirrorStatus = "Mirror idle.";
        StatusText = "All routes, mirrors and default devices restored.";
    }

    // ---- test / preview ------------------------------------------------------------------------------

    private void TestIds(IEnumerable<string> ids, string label)
    {
        int n = Tester.Play(ids, Config.TestFilePath);
        StatusText = n > 0 ? $"Playing test sound on {n} device(s) ({label})." : "Could not start playback on that device.";
    }

    // ---- persistence & shutdown ------------------------------------------------------------------------------

    public void ScheduleSave() { _saveTimer.Stop(); _saveTimer.Start(); }

    public void SaveNow()
    {
        foreach (var p in Profiles) if (p.TargetDeviceName.Length == 0) p.TargetDeviceName = NameOfDevice(p.TargetDeviceId);
        Config.Profiles = Profiles.ToList();
        Config.Save();
    }

    /// <summary>Restore everything we changed, then release all audio resources. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Most important first: put Windows routing back before anything else can throw.
        try { Routing.ResetAll(); } catch { }
        try { Mirror.StopAll(); } catch { }
        try { DisposeFeatures(); } catch { }
        try { Tester.Dispose(); } catch { }
        foreach (var t in new[] { _meterTimer, _sessionTimer, _sessionSoon, _hotplugTimer, _mediaTimer, _saveTimer })
        { try { t.Stop(); } catch { } }
        try { if (_volumeToRemember.Count > 0) FlushRememberedVolumes(); } catch { }
        try { if (_importing != null) _importing.Save(); else SaveNow(); } catch { }
        try { Bridge?.Dispose(); } catch { }
        try { SessionSvc.Clear(); } catch { }
        try { Devices.Dispose(); } catch { }
    }
}
