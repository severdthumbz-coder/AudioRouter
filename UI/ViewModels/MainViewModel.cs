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
    private readonly DispatcherTimer _sessionTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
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
    public ICollectionView BrowserSessions { get; }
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
    public DeviceItem? MirrorSource { get => _mirrorSource; set { if (Set(ref _mirrorSource, value)) Raise(nameof(IsMirrorRunning)); } }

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

        var cvs = new CollectionViewSource { Source = SessionSvc.Sessions };
        BrowserSessions = cvs.View;
        BrowserSessions.Filter = o => o is SessionItem { IsBrowser: true };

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
        StartMirrorCommand = new RelayCommand(StartMirror);
        StopMirrorCommand = new RelayCommand(() =>
        {
            if (MirrorSource != null) Mirror.Stop(MirrorSource.Id);
            MirrorStatus = "Mirror stopped."; Raise(nameof(IsMirrorRunning));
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
        SessionSvc.RouteRequested += OnRouteRequested;
        SessionSvc.SessionAppeared += OnSessionAppeared;
        Mirror.Status += msg => _ui.InvokeAsync(() => { MirrorStatus = msg; StatusText = msg; Raise(nameof(IsMirrorRunning)); });
        Devices.DevicesChanged += () => _ui.InvokeAsync(() => { _hotplugTimer.Stop(); _hotplugTimer.Start(); });
        _hotplugTimer.Tick += (_, _) => { _hotplugTimer.Stop(); OnHotplug(); };

        RefreshDevices();
        MirrorSource = DeviceList.FirstOrDefault(d => d.IsDefault) ?? DeviceList.FirstOrDefault();
        SessionSvc.Refresh();
        SyncMaster();

        _meterTimer.Tick += (_, _) => TickMeters();
        _sessionTimer.Tick += (_, _) => TickSessions();
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveNow(); };
        _mediaTimer.Tick += async (_, _) => await RefreshMedia();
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
            // pick up external volume/mute changes (hardware keys, Windows mixer)
            foreach (var d in DeviceList)
                if (Devices.Get(d.Id) is { } dev && Devices.TryReadVolume(dev, out var v, out var m)) d.SetFromEngine(v, m, Devices.ReadBalance(dev));
            SyncInputVolumes();
            SyncMaster();
            Raise(nameof(BridgeStatus));
        }
        catch { }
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
        RefreshDevices();
        SessionSvc.Refresh();
        Mirror.Prune(DeviceList.Select(d => d.Id).ToHashSet(), SelectedBuffer);
        if (MirrorSource == null || DeviceList.All(d => d.Id != MirrorSource.Id))
            MirrorSource = DeviceList.FirstOrDefault(d => d.IsDefault) ?? DeviceList.FirstOrDefault();
        Raise(nameof(IsMirrorRunning));
        RebuildProfileExtras();
        RefreshInputs();
        SurroundHotplug();
        StatusText = "Audio devices changed.";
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

    private string NameOfDevice(string id) =>
        string.IsNullOrEmpty(id) ? "System default" : DeviceList.FirstOrDefault(d => d.Id == id)?.Name ?? id;

    private void OnRouteRequested(SessionItem s, string target)
    {
        if (!Routing.PerAppAvailable) { StatusText = "Per-app routing is not available on this Windows build."; return; }
        bool ok = Routing.RouteProcess(s.Pid, target);
        SessionSvc.ReflectRoute(s.Pid, target);
        if (ok) Remember(s, target);
        StatusText = ok ? $"{s.Name} -> {NameOfDevice(target)}" : $"Could not route {s.Name} (process may be elevated or protected).";
    }

    private void OnSessionAppeared(SessionItem s)
    {
        if (s.IsSystemSounds) return;
        var rule = Routing.MatchRule(s.ExePath);
        if (rule == null) { ApplyRemembered(s); return; }
        if (!Routing.MarkRuleRouted(s.Pid)) return;

        if (Routing.RouteProcess(s.Pid, rule.TargetId))
        {
            SessionSvc.ReflectRoute(s.Pid, rule.TargetId);
            StatusText = $"{s.Name} started: routed to {NameOfDevice(rule.TargetId)}.";
        }
        if (rule.Mirror && rule.ExtraIds.Count > 0)
        {
            string src = string.IsNullOrEmpty(rule.TargetId) ? Devices.GetDefaultId() : rule.TargetId;
            if (src.Length > 0) Mirror.StartOrUpdate(src, rule.ExtraIds, rule.BufferMs);
            Raise(nameof(IsMirrorRunning));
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
        Raise(nameof(IsMirrorRunning));
        MirrorStatus = "Mirror idle.";
        StatusText = "All routes, mirrors and default devices restored.";
    }

    // ---- test / preview ------------------------------------------------------------------------------

    private void TestIds(IEnumerable<string> ids, string label)
    {
        int n = Tester.Play(ids, Config.TestFilePath);
        StatusText = n > 0 ? $"Playing test sound on {n} device(s) ({label})." : "Could not start playback on that device.";
    }

    // ---- channel test -------------------------------------------------------------------------------

    /// <summary>Index of the Channel test tab in MainWindow.xaml.</summary>
    public const int ChannelTestTab = TabChannel;

    private void LoadChannels()
    {
        _channelRun++;
        TestChannels.Clear();
        if (ChannelTestDevice == null) { ChannelLayoutText = "No output device."; return; }

        var layout = Tester.GetLayout(ChannelTestDevice.Id);
        foreach (var c in layout)
            TestChannels.Add(new ChannelItem { Index = c.Index, Name = c.Name, Short = c.Short, IsLfe = c.IsLfe, IsSelected = true });

        ChannelLayoutText = layout.Count switch
        {
            0 => "Could not read this device's channels.",
            1 => "Mono (1 channel)",
            2 => "Stereo (2 channels). Center plays on both speakers at once (phantom center).",
            6 => "5.1 surround (6 channels)",
            8 => "7.1 surround (8 channels)",
            var n => $"{n} channels"
        };
    }

    private void ApplyChannelPreset(string preset)
    {
        bool hasCenter = TestChannels.Any(c => c.Short == "C");
        foreach (var c in TestChannels)
        {
            c.IsSelected = preset switch
            {
                "Left" => c.Short is "FL" or "M",
                "Right" => c.Short is "FR" or "M",
                // a real center speaker if there is one, otherwise both front speakers (phantom center)
                "Center" => hasCenter ? c.Short is "C" : c.Short is "FL" or "FR" or "M",
                "All" => true,
                _ => false
            };
        }
    }

    private void PlayChannels(bool oneByOne)
    {
        var device = ChannelTestDevice;
        var picked = TestChannels.Where(c => c.IsSelected).ToList();
        if (device == null) { ChannelStatus = "Choose a device first."; return; }
        if (picked.Count == 0) { ChannelStatus = "Tick at least one channel (or use a preset)."; return; }

        int run = ++_channelRun;
        foreach (var c in TestChannels) c.IsPlaying = false;

        void OnChannel(int ch) => _ui.InvokeAsync(() =>
        {
            if (run != _channelRun) return;
            if (ch < 0)
            {
                foreach (var c in TestChannels) c.IsPlaying = false;
                ChannelStatus = "Channel test finished.";
                return;
            }
            foreach (var c in TestChannels) c.IsPlaying = oneByOne ? c.Index == ch : c.IsSelected;
            var now = TestChannels.FirstOrDefault(c => c.Index == ch);
            ChannelStatus = oneByOne && now != null ? $"Now playing: {now.Name}" : $"Playing {picked.Count} channel(s) together";
        });

        bool ok = Tester.PlayChannels(device.Id, picked.Select(c => c.Index), oneByOne, ChannelRepeat,
                                      (TestSignal)SelectedSignal, ChannelLevel / 100.0, OnChannel);
        if (!ok) { ChannelStatus = "Could not start playback on that device."; return; }
        if (!oneByOne)
        {
            foreach (var c in picked) c.IsPlaying = true;
            ChannelStatus = "Playing together: " + string.Join(" + ", picked.Select(c => c.Short));
        }
        else ChannelStatus = "Playing each channel in turn...";
        StatusText = $"Channel test on {device.Name}.";
    }

    // ---- mirror -------------------------------------------------------------------------------------

    private void StartMirror()
    {
        if (MirrorSource == null) { MirrorStatus = "Choose a source device."; return; }
        var targets = DeviceList.Where(d => d.IsMirrorTarget && d.Id != MirrorSource.Id).Select(d => d.Id).ToList();
        Mirror.StartOrUpdate(MirrorSource.Id, targets, SelectedBuffer, MirrorDelays());
        Raise(nameof(IsMirrorRunning));
    }

    // ---- launcher ------------------------------------------------------------------------------------

    private string ResolveProfileTarget(AppProfile p)
    {
        if (string.IsNullOrEmpty(p.TargetDeviceId)) return "";
        if (DeviceList.Any(d => d.Id == p.TargetDeviceId)) return p.TargetDeviceId;
        return DeviceList.FirstOrDefault(d => d.Name == p.TargetDeviceName)?.Id ?? "";
    }

    private void LaunchProfile(AppProfile? p)
    {
        if (p == null) return;
        string target = ResolveProfileTarget(p);
        p.TargetDeviceName = NameOfDevice(target);
        var extras = p.ExtraDeviceIds.Where(id => DeviceList.Any(d => d.Id == id)).ToList();
        Routing.AddRule(new RoutingRule(p.ExePath, target, extras, p.AlsoMirror, p.BufferMs));

        // If the app is already producing audio, apply immediately.
        foreach (var s in Sessions.Where(x => ProcessUtil.SamePath(x.ExePath, p.ExePath)).ToList()) OnSessionAppeared(s);

        AppLauncher.Launch(p);
        StatusText = $"Launched {p.Name}; it will be routed to {NameOfDevice(target)} when it opens an audio session.";
        SaveNow();
    }

    private void RebuildProfileExtras()
    {
        ProfileExtras.Clear();
        if (SelectedProfile == null) return;
        foreach (var d in DeviceList)
        {
            var x = new ProfileExtra { Id = d.Id, Name = d.Name };
            x.SetSilently(SelectedProfile.ExtraDeviceIds.Contains(d.Id));
            x.Toggled += e =>
            {
                if (SelectedProfile == null) return;
                SelectedProfile.ExtraDeviceIds.RemoveAll(i => i == e.Id);
                if (e.IsChecked) SelectedProfile.ExtraDeviceIds.Add(e.Id);
                ScheduleSave();
            };
            ProfileExtras.Add(x);
        }
    }

    private void HookProfile(AppProfile p) => p.PropertyChanged += (_, _) => ScheduleSave();

    // ---- browser ----------------------------------------------------------------------------------------

    private void SyncBrowser()
    {
        if (Bridge == null) return;
        _syncingTabs = true;
        try
        {
            var incoming = Bridge.Tabs;
            string K(string c, int t) => c + ":" + t;
            var keys = incoming.Select(t => K(t.ConnectionId, t.TabId)).ToHashSet();
            foreach (var gone in BrowserTabs.Where(t => !keys.Contains(K(t.ConnectionId, t.TabId))).ToList()) BrowserTabs.Remove(gone);

            foreach (var t in incoming)
            {
                var item = BrowserTabs.FirstOrDefault(x => x.ConnectionId == t.ConnectionId && x.TabId == t.TabId);
                if (item == null)
                {
                    item = new BrowserTabItem { ConnectionId = t.ConnectionId, TabId = t.TabId, Browser = t.Browser };
                    item.PropertyChanged += OnTabPropertyChanged;
                    BrowserTabs.Add(item);
                }
                item.Title = t.Title; item.Audible = t.Audible; item.Muted = t.Muted; item.Captured = t.Captured; item.Sink = t.Sink;
            }

            var sinks = Bridge.Sinks;
            foreach (var s in BrowserSinks.Where(s => !sinks.Contains(s)).ToList()) BrowserSinks.Remove(s);
            foreach (var s in sinks) if (!BrowserSinks.Contains(s)) BrowserSinks.Add(s);
        }
        finally { _syncingTabs = false; }
        Raise(nameof(BridgeStatus));
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncingTabs || e.PropertyName != nameof(BrowserTabItem.Sink)) return;
        if (sender is BrowserTabItem t && t.Captured && !string.IsNullOrEmpty(t.Sink) && Bridge != null)
            _ = Bridge.SetTabSink(t.ConnectionId, t.TabId, t.Sink);
    }

    private async Task RefreshMedia()
    {
        if (_mediaBusy || _disposed) return;
        _mediaBusy = true;
        try
        {
            var list = await MediaSessionReader.ReadAsync();
            MediaSessions.Clear();
            foreach (var m in list) MediaSessions.Add(m);
        }
        catch { }
        finally { _mediaBusy = false; }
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
        foreach (var t in new[] { _meterTimer, _sessionTimer, _hotplugTimer, _mediaTimer, _saveTimer })
        { try { t.Stop(); } catch { } }
        try { SaveNow(); } catch { }
        try { Bridge?.Dispose(); } catch { }
        try { SessionSvc.Clear(); } catch { }
        try { Devices.Dispose(); } catch { }
    }
}
