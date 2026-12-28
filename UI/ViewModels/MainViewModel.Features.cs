using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Threading;
using AudioRouter.Core.AudioEngine;
using AudioRouter.Core.Routing;
using AudioRouter.Models;

namespace AudioRouter.UI.ViewModels;

/// <summary>
/// Build 1.0.0.4 features: remembered app routes, scenes, hotkeys, microphones, mirror delays, balance,
/// start with Windows, update check and the multi-device Surround tab.
/// </summary>
public sealed partial class MainViewModel
{
    // Tab indexes in MainWindow.xaml (keep in sync with the TabControl and UI/OnboardingContent.cs).
    public const int TabDevices = 0, TabMics = 1, TabApps = 2, TabMirror = 3, TabSurround = 4, TabChannel = 5,
                     TabProfiles = 6, TabScenes = 7, TabBrowser = 8, TabSettings = 9, TabAbout = 10;

    /// <summary>Short status pop-up (tray balloon) for hotkey actions while the window is hidden.</summary>
    public event Action<string>? Notify;
    /// <summary>Set by App: brings the window to the front (Show window hotkey).</summary>
    public Action? ShowWindowAction { get; set; }

    private readonly HashSet<uint> _rememberApplied = new();
    private DispatcherTimer? _delayTimer;
    private InputMeter? _inputMeter;
    private SurroundEngine? _surround;

    private void InitFeatures()
    {
        foreach (var r in Config.RememberedRoutes) RememberedRoutes.Add(r);
        foreach (var s in Config.Scenes)
        {
            s.PropertyChanged += (_, _) => { Config.Scenes = Scenes.ToList(); ScheduleSave(); };
            Scenes.Add(s);
        }
        SelectedScene = Scenes.FirstOrDefault();
        Scenes.CollectionChanged += (_, _) => { Config.Scenes = Scenes.ToList(); ScheduleSave(); RaiseScenes(); };

        _inputMeter = new InputMeter(Devices);
        _delayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _delayTimer.Tick += (_, _) => { _delayTimer.Stop(); if (IsMirrorRunning) StartMirror(); };

        LoadSurroundConfig();
        RefreshInputs();

        ForgetRouteCommand = new RelayCommand(o => { if (o is RememberedRoute r) ForgetRoute(r); });
        SaveSceneCommand = new RelayCommand(SaveNewScene);
        ApplySceneCommand = new RelayCommand(o => { if ((o as Scene ?? SelectedScene) is { } s) ApplyScene(s); });
        UpdateSceneCommand = new RelayCommand(o => { if ((o as Scene ?? SelectedScene) is { } s) UpdateScene(s); });
        DeleteSceneCommand = new RelayCommand(o =>
        {
            if ((o as Scene ?? SelectedScene) is not { } s) return;
            Scenes.Remove(s);
            SelectedScene = Scenes.FirstOrDefault();
        });
        SetDefaultInputCommand = new RelayCommand(o =>
        {
            if (o is not DeviceItem d) return;
            StatusText = Routing.SetDefaultInput(d.Id) ? $"Default microphone is now {d.Name}." : "Could not switch the default microphone.";
            RefreshInputs();
        });
        StartSurroundCommand = new RelayCommand(() => { _surroundRetried = false; StartSurround(); });
        StopSurroundCommand = new RelayCommand(StopSurround);
        TestSurroundPositionCommand = new RelayCommand(o => { if (o is SurroundAssignment a) TestPosition(a); });
        ApplyHotkeysCommand = new RelayCommand(ApplyHotkeys);
        CheckUpdatesCommand = new RelayCommand(async () => await CheckUpdates(manual: true));
        ClearAppOverridesCommand = new RelayCommand(ClearAppOverrides);
        ExportSettingsCommand = new RelayCommand(ExportSettings);
        ImportSettingsCommand = new RelayCommand(ImportSettings);
        OpenUpdateCommand = new RelayCommand(() =>
        {
            try { Process.Start(new ProcessStartInfo(UpdateUrl) { UseShellExecute = true }); } catch { }
        });

        if (Config.CheckForUpdates)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            t.Tick += async (_, _) => { t.Stop(); await CheckUpdates(manual: false); };
            t.Start();
        }
    }

    public ICommand ForgetRouteCommand { get; private set; } = null!;
    public ICommand SaveSceneCommand { get; private set; } = null!;
    public ICommand ApplySceneCommand { get; private set; } = null!;
    public ICommand UpdateSceneCommand { get; private set; } = null!;
    public ICommand DeleteSceneCommand { get; private set; } = null!;
    public ICommand SetDefaultInputCommand { get; private set; } = null!;
    public ICommand StartSurroundCommand { get; private set; } = null!;
    public ICommand StopSurroundCommand { get; private set; } = null!;
    public ICommand TestSurroundPositionCommand { get; private set; } = null!;
    public ICommand ApplyHotkeysCommand { get; private set; } = null!;
    public ICommand CheckUpdatesCommand { get; private set; } = null!;
    public ICommand OpenUpdateCommand { get; private set; } = null!;
    public ICommand ClearAppOverridesCommand { get; private set; } = null!;
    public ICommand ExportSettingsCommand { get; private set; } = null!;
    public ICommand ImportSettingsCommand { get; private set; } = null!;

    /// <summary>Set by App: exit (restoring audio) and start a fresh copy, e.g. after importing settings.</summary>
    public Action? RestartAction { get; set; }

    private void OnTabChanged()
    {
        if (SelectedTab == TabBrowser && _windowVisible) _ = RefreshMedia();
        if (_inputMeter == null) return;
        if (SelectedTab == TabMics && _windowVisible) _inputMeter.Start(InputList.Select(i => i.Id));
        else if (_inputMeter.Running) { _inputMeter.Stop(); foreach (var i in InputList) i.Peak = 0; }
    }

    /// <summary>Device id that still exists, re-matched by name if Windows gave the device a new id. "" if gone.
    /// A name only counts when exactly one device has it: two identical USB devices must not be swapped.</summary>
    private string ResolveDevice(string id, string name)
    {
        if (string.IsNullOrEmpty(id)) return "";
        if (DeviceList.Any(d => d.Id == id) || InputList.Any(d => d.Id == id)) return id;
        if (string.IsNullOrEmpty(name)) return "";
        var outs = DeviceList.Where(d => d.Name == name).ToList();
        if (outs.Count == 1) return outs[0].Id;
        var ins = InputList.Where(d => d.Name == name).ToList();
        return outs.Count == 0 && ins.Count == 1 ? ins[0].Id : "";
    }

    private void HookDeviceItem(DeviceItem item)
    {
        item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DeviceItem.IsMirrorTarget)) Raise(nameof(MirrorNeedsStart)); };
        item.UserBalanceChanged += i => Devices.SetBalance(i.Id, i.Balance);
        item.UserMirrorDelayChanged += i =>
        {
            Config.MirrorDelays[i.Id] = i.MirrorDelayMs;
            ScheduleSave();
            if (i.IsMirrorTarget && IsMirrorRunning) { _delayTimer?.Stop(); _delayTimer?.Start(); }
        };
        if (Config.MirrorDelays.TryGetValue(item.Id, out var ms)) item.SetMirrorDelaySilently(ms);
    }

    private Dictionary<string, int> MirrorDelays() => DeviceList.Where(d => d.MirrorDelayMs > 0).ToDictionary(d => d.Id, d => d.MirrorDelayMs);

    // ================================ 1. remembered routes ================================

    public ObservableCollection<RememberedRoute> RememberedRoutes { get; } = new();
    public bool HasRememberedRoutes => RememberedRoutes.Count > 0;

    public bool RememberRoutes
    {
        get => Config.RememberRoutes;
        set { if (Config.RememberRoutes == value) return; Config.RememberRoutes = value; Raise(); ScheduleSave(); }
    }

    private void SyncRememberedToConfig()
    {
        Config.RememberedRoutes = RememberedRoutes.ToList();
        Raise(nameof(HasRememberedRoutes));
        ScheduleSave();
    }

    /// <summary>Called after the user picks a device for an app on the Applications tab.</summary>
    private void Remember(SessionItem s, string target)
    {
        if (!Config.RememberRoutes || s.IsSystemSounds || string.IsNullOrEmpty(s.ExePath)) return;
        _rememberApplied.Add(s.Pid);
        var existing = RememberedRoutes.FirstOrDefault(r => ProcessUtil.SamePath(r.ExePath, s.ExePath));
        int at = existing != null ? RememberedRoutes.IndexOf(existing) : RememberedRoutes.Count;
        if (existing != null) RememberedRoutes.Remove(existing);
        // "System default" forgets the device, but a remembered volume stays.
        if (!string.IsNullOrEmpty(target) || existing?.Volume != null)
            RememberedRoutes.Insert(at, new RememberedRoute
            {
                ExePath = s.ExePath, AppName = s.Name, Volume = existing?.Volume,
                DeviceId = target, DeviceName = string.IsNullOrEmpty(target) ? "" : NameOfDevice(target)
            });
        SyncRememberedToConfig();
    }

    // ---- remembered app volume (saved 0.6 s after the slider stops, not on every step of the drag) ----

    private readonly Dictionary<string, SessionItem> _volumeToRemember = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _volumeTimer;

    private void RememberVolumeSoon(SessionItem s)
    {
        if (!Config.RememberRoutes || s.IsSystemSounds || string.IsNullOrEmpty(s.ExePath)) return;
        _volumeToRemember[s.ExePath] = s;
        if (_volumeTimer == null)
        {
            _volumeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            _volumeTimer.Tick += (_, _) => { _volumeTimer.Stop(); FlushRememberedVolumes(); };
        }
        _volumeTimer.Stop(); _volumeTimer.Start();
    }

    private void FlushRememberedVolumes()
    {
        foreach (var s in _volumeToRemember.Values)
        {
            var existing = RememberedRoutes.FirstOrDefault(r => ProcessUtil.SamePath(r.ExePath, s.ExePath));
            var entry = existing?.Clone() ?? new RememberedRoute { ExePath = s.ExePath, AppName = s.Name };
            entry.Volume = Math.Round(s.Volume);
            if (existing != null) RememberedRoutes[RememberedRoutes.IndexOf(existing)] = entry;
            else RememberedRoutes.Add(entry);
        }
        _volumeToRemember.Clear();
        SyncRememberedToConfig();
    }

    private void ForgetRoute(RememberedRoute r)
    {
        RememberedRoutes.Remove(r);
        SyncRememberedToConfig();
        StatusText = $"{r.AppName} will no longer be moved to {r.DeviceName} automatically.";
    }

    /// <summary>New audio session without a launch rule: apply its remembered device and volume, once per process.</summary>
    private void ApplyRemembered(SessionItem s)
    {
        if (!Config.RememberRoutes || s.IsSystemSounds || string.IsNullOrEmpty(s.ExePath)) return;
        var r = RememberedRoutes.FirstOrDefault(x => ProcessUtil.SamePath(x.ExePath, s.ExePath));
        if (r == null || !_rememberApplied.Add(s.Pid)) return;

        if (r.Volume is double vol)
        {
            // Through the property, so the engine applies it to this session (and every session of the same app).
            foreach (var x in Sessions.Where(x => x.Pid == s.Pid && Math.Abs(x.Volume - vol) >= 1).ToList())
            {
                x.UserVolumeChanged -= RememberVolumeSoon;   // applying it isn't a new choice to remember
                x.Volume = vol;
                x.UserVolumeChanged += RememberVolumeSoon;
            }
        }

        string id = ResolveDevice(r.DeviceId, r.DeviceName);
        if (id.Length == 0) return;
        if (r.DeviceId != id) { r.DeviceId = id; SyncRememberedToConfig(); }
        if (s.TargetDeviceId == id) return;
        if (Routing.RouteProcess(s.Pid, s.ExePath, id))
        {
            SessionSvc.ReflectRoute(s.Pid, id);
            StatusText = $"{s.Name} -> {NameOfDevice(id)} (remembered).";
        }
    }

    // ================================ 2. scenes ================================

    public ObservableCollection<Scene> Scenes { get; } = new();

    private Scene? _selectedScene;
    public Scene? SelectedScene { get => _selectedScene; set => Set(ref _selectedScene, value); }

    private string _newSceneName = "";
    public string NewSceneName { get => _newSceneName; set => Set(ref _newSceneName, value); }

    public bool HasScenes => Scenes.Count > 0;
    private void RaiseScenes() => Raise(nameof(HasScenes));

    private Scene Capture(Scene s)
    {
        string outId = Devices.GetDefaultId(), inId = Devices.GetDefaultInputId();
        s.DefaultOutputId = outId; s.DefaultOutputName = outId.Length > 0 ? NameOfDevice(outId) : "";
        s.DefaultInputId = inId; s.DefaultInputName = InputList.FirstOrDefault(i => i.Id == inId)?.Name ?? "";

        // remembered routes + whatever is routed right now
        var routes = RememberedRoutes.Select(r => r.Clone()).ToList();
        foreach (var x in Sessions.Where(x => !x.IsSystemSounds && x.ExePath.Length > 0 && x.TargetDeviceId.Length > 0))
            if (!routes.Any(r => ProcessUtil.SamePath(r.ExePath, x.ExePath)))
                routes.Add(new RememberedRoute { ExePath = x.ExePath, AppName = x.Name, DeviceId = x.TargetDeviceId, DeviceName = NameOfDevice(x.TargetDeviceId) });
        s.Routes = routes;

        s.Mirrors = Mirror.Snapshot().Select(m => new SceneMirror
        {
            SourceId = m.Source, SourceName = NameOfDevice(m.Source),
            TargetIds = m.Targets.ToList(), TargetNames = m.Targets.Select(NameOfDevice).ToList(),
            BufferMs = m.BufferMs, Delays = m.Delays.ToDictionary(k => k.Key, v => v.Value)
        }).ToList();
        s.Touch();
        return s;
    }

    private void SaveNewScene()
    {
        string name = string.IsNullOrWhiteSpace(NewSceneName) ? $"Scene {Scenes.Count + 1}" : NewSceneName.Trim();
        var s = Capture(new Scene { Name = name });
        s.PropertyChanged += (_, _) => { Config.Scenes = Scenes.ToList(); ScheduleSave(); };
        Scenes.Add(s);
        SelectedScene = s;
        NewSceneName = "";
        MarkActive(s);
        StatusText = $"Saved scene \"{name}\".";
    }

    private void UpdateScene(Scene s)
    {
        Capture(s);
        Config.Scenes = Scenes.ToList(); ScheduleSave();
        MarkActive(s);
        StatusText = $"Scene \"{s.Name}\" updated from the current setup.";
    }

    private void MarkActive(Scene? active) { foreach (var x in Scenes) x.IsActive = x == active; }

    public void ApplyScene(Scene s)
    {
        int problems = 0;
        string outId = ResolveDevice(s.DefaultOutputId, s.DefaultOutputName);
        if (outId.Length > 0 && outId != Devices.GetDefaultId() && !Routing.SetSystemDefault(outId)) problems++;
        string inId = ResolveDevice(s.DefaultInputId, s.DefaultInputName);
        if (inId.Length > 0 && inId != Devices.GetDefaultInputId() && !Routing.SetDefaultInput(inId)) problems++;

        // the scene's routes become the remembered routes; running apps move now
        RememberedRoutes.Clear();
        foreach (var r in s.Routes)
        {
            var c = r.Clone();
            c.DeviceId = ResolveDevice(r.DeviceId, r.DeviceName);
            if (c.DeviceId.Length > 0 || c.Volume != null) RememberedRoutes.Add(c);
        }
        SyncRememberedToConfig();
        if (Routing.PerAppAvailable)
        {
            foreach (var x in Sessions.Where(x => !x.IsSystemSounds && x.ExePath.Length > 0).GroupBy(x => x.Pid).Select(g => g.First()).ToList())
            {
                var rr = RememberedRoutes.FirstOrDefault(r => ProcessUtil.SamePath(r.ExePath, x.ExePath));
                if (rr?.Volume is double sv && Math.Abs(x.Volume - sv) >= 1) x.Volume = sv;
                string target = rr?.DeviceId ?? "";
                if (x.TargetDeviceId == target) continue;
                if (Routing.RouteProcess(x.Pid, x.ExePath, target)) SessionSvc.ReflectRoute(x.Pid, target); else problems++;
                _rememberApplied.Add(x.Pid);
            }
        }

        Mirror.StopAll();
        foreach (var m in s.Mirrors)
        {
            string src = ResolveDevice(m.SourceId, m.SourceName);
            var targets = m.TargetIds.Select((t, i) => ResolveDevice(t, i < m.TargetNames.Count ? m.TargetNames[i] : "")).Where(t => t.Length > 0).ToList();
            if (src.Length > 0 && targets.Count > 0) Mirror.StartOrUpdate(src, targets, m.BufferMs, m.Delays);
            else problems++;
        }
        RaiseMirrorState();
        RefreshDevices();
        RefreshInputs();
        MarkActive(s);
        string msg = problems == 0 ? $"Scene \"{s.Name}\" applied." : $"Scene \"{s.Name}\" applied, but {problems} part(s) couldn't be (a device may be missing).";
        StatusText = msg;
        Notify?.Invoke(msg);
    }

    public void NextScene()
    {
        if (Scenes.Count == 0) { Notify?.Invoke("No scenes saved yet (Scenes tab)."); return; }
        int i = Scenes.ToList().FindIndex(s => s.IsActive);
        ApplyScene(Scenes[(i + 1) % Scenes.Count]);
    }

    // ================================ 3. hotkeys ================================

    public UI.HotkeyService? Hotkeys { get; set; }

    private string _hotkeyStatus = "";
    public string HotkeyStatus { get => _hotkeyStatus; set => Set(ref _hotkeyStatus, value); }

    public bool HotkeysEnabled { get => Config.HotkeysEnabled; set { Config.HotkeysEnabled = value; Raise(); ScheduleSave(); ApplyHotkeys(); } }
    public string HotkeyMute { get => Config.HotkeyMute; set { Config.HotkeyMute = value ?? ""; Raise(); } }
    public string HotkeyMicMute { get => Config.HotkeyMicMute; set { Config.HotkeyMicMute = value ?? ""; Raise(); } }
    public string HotkeyNextOutput { get => Config.HotkeyNextOutput; set { Config.HotkeyNextOutput = value ?? ""; Raise(); } }
    public string HotkeyNextScene { get => Config.HotkeyNextScene; set { Config.HotkeyNextScene = value ?? ""; Raise(); } }
    public string HotkeyShow { get => Config.HotkeyShow; set { Config.HotkeyShow = value ?? ""; Raise(); } }

    public void ApplyHotkeys()
    {
        ScheduleSave();
        if (Hotkeys == null) return;
        if (!Config.HotkeysEnabled) { Hotkeys.Clear(); HotkeyStatus = "Hotkeys are off."; return; }
        var problems = Hotkeys.Apply(new[]
        {
            ("mute", Config.HotkeyMute), ("micmute", Config.HotkeyMicMute), ("nextout", Config.HotkeyNextOutput),
            ("nextscene", Config.HotkeyNextScene), ("show", Config.HotkeyShow)
        });
        HotkeyStatus = problems.Count == 0 ? "Hotkeys are active, even while AudioRouter is in the tray." : string.Join(". ", problems) + ".";
    }

    public void OnHotkey(string action)
    {
        try { RunHotkey(action); }
        catch (Exception ex) { StatusText = "That shortcut failed: " + ex.Message; Notify?.Invoke(StatusText); }
    }

    private void RunHotkey(string action)
    {
        switch (action)
        {
            case "mute":
                IsMasterMuted = !IsMasterMuted;
                Notify?.Invoke(IsMasterMuted ? "Sound muted" : "Sound on");
                break;
            case "micmute":
                ToggleMicMute();
                break;
            case "nextout":
                NextOutput();
                break;
            case "nextscene":
                NextScene();
                break;
            case "show":
                ShowWindowAction?.Invoke();
                break;
        }
    }

    public void NextOutput()
    {
        if (DeviceList.Count == 0) return;
        int i = DeviceList.ToList().FindIndex(d => d.IsDefault);
        var next = DeviceList[(i + 1) % DeviceList.Count];
        bool ok = Routing.SetSystemDefault(next.Id);
        RefreshDevices();
        string msg = ok ? $"Output: {next.Name}" : "Could not switch the default output.";
        StatusText = msg;
        Notify?.Invoke(msg);
    }

    public void SetOutput(string id)
    {
        var d = DeviceList.FirstOrDefault(x => x.Id == id);
        if (d == null) return;
        StatusText = Routing.SetSystemDefault(id) ? $"Default output is now {d.Name}." : "Could not switch default device on this system.";
        RefreshDevices();
    }

    // ================================ 4. microphones ================================

    public ObservableCollection<DeviceItem> InputList { get; } = new();
    public bool HasInputs => InputList.Count > 0;

    public void RefreshInputs()
    {
        var devs = Devices.RefreshInputs();
        string defId = Devices.GetDefaultInputId();
        var ids = devs.Select(d => d.ID).ToHashSet();
        foreach (var gone in InputList.Where(i => !ids.Contains(i.Id)).ToList()) InputList.Remove(gone);
        foreach (var d in devs)
        {
            var item = InputList.FirstOrDefault(i => i.Id == d.ID);
            if (item == null)
            {
                item = new DeviceItem { Id = d.ID };
                item.UserVolumeChanged += i => Devices.SetVolume(i.Id, i.Volume);
                item.UserMuteChanged += i => Devices.SetMute(i.Id, i.IsMuted);
                InputList.Add(item);
            }
            item.Name = DeviceService.NameOf(d);
            item.IsDefault = d.ID == defId;
            if (Devices.TryReadVolume(d, out var v, out var m)) item.SetFromEngine(v, m);
        }
        Raise(nameof(HasInputs));
        if (_inputMeter?.Running == true) _inputMeter.Start(InputList.Select(i => i.Id));
    }

    private void TickInputs()
    {
        foreach (var i in InputList)
            if (Devices.Get(i.Id) is { } dev)
            {
                if (_inputMeter?.Running == true) i.Peak = Math.Sqrt(Devices.ReadPeak(dev));
            }
    }

    private void SyncInputVolumes()
    {
        foreach (var i in InputList)
            if (Devices.Get(i.Id) is { } dev && Devices.TryReadVolume(dev, out var v, out var m)) i.SetFromEngine(v, m);
    }

    public void ToggleMicMute()
    {
        var mic = InputList.FirstOrDefault(i => i.IsDefault);
        if (mic == null) { Notify?.Invoke("No microphone found."); return; }
        mic.IsMuted = !mic.IsMuted;
        string msg = mic.IsMuted ? $"Microphone muted ({mic.Name})" : $"Microphone on ({mic.Name})";
        StatusText = msg;
        Notify?.Invoke(msg);
    }

    // ================================ 7. settings, startup, updates ================================

    public bool StartWithWindows
    {
        get => UI.StartupService.IsEnabled;
        set
        {
            if (!UI.StartupService.Set(value)) StatusText = "Couldn't change the Windows startup entry.";
            else StatusText = value ? "AudioRouter will start (in the tray) when you sign in to Windows." : "AudioRouter won't start with Windows.";
            Raise();
        }
    }

    public bool CloseToTray { get => Config.CloseToTray; set { Config.CloseToTray = value; Raise(); ScheduleSave(); } }
    public bool CheckForUpdates { get => Config.CheckForUpdates; set { Config.CheckForUpdates = value; Raise(); ScheduleSave(); } }

    private string _updateStatus = "";
    public string UpdateStatus { get => _updateStatus; set => Set(ref _updateStatus, value); }
    private bool _updateAvailable;
    public bool UpdateAvailable { get => _updateAvailable; set => Set(ref _updateAvailable, value); }
    public string UpdateUrl { get; private set; } = $"https://github.com/{AppInfo.Repo}/releases";

    private async Task CheckUpdates(bool manual)
    {
        if (manual) UpdateStatus = "Checking...";
        var r = await UI.UpdateChecker.CheckAsync();
        UpdateUrl = r.Url;
        UpdateAvailable = r.Newer;
        if (manual || r.Newer) UpdateStatus = r.Message;
        if (r.Newer) Notify?.Invoke(r.Message);
    }

    // ================================ settings: overrides, export / import ================================

    /// <summary>Same as Windows' "Reset sound devices and volumes for all apps": removes every app's device override,
    /// including apps that aren't running (AudioRouter can only reach running apps one by one).</summary>
    private void ClearAppOverrides()
    {
        var ok = System.Windows.MessageBox.Show(
            "Remove the output device override of every app, including apps that aren't running?\n\n" +
            "All apps go back to the Windows default output. Remembered routes stay and are applied again when each app opens audio.",
            "AudioRouter", System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Question);
        if (ok != System.Windows.MessageBoxResult.OK) return;
        if (!Routing.ClearAllAppOverrides()) { StatusText = "Couldn't clear the app overrides on this Windows build."; return; }
        _rememberApplied.Clear();
        foreach (var x in Sessions.ToList()) SessionSvc.ReflectRoute(x.Pid, "");
        StatusText = "Every app now follows the Windows default output.";
    }

    private void ExportSettings()
    {
        SaveNow();
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export AudioRouter settings", Filter = "AudioRouter settings|*.json",
            FileName = $"AudioRouter settings {DateTime.Now:yyyy-MM-dd}.json"
        };
        if (dlg.ShowDialog() != true) return;
        StatusText = Config.SaveTo(dlg.FileName) ? $"Settings exported to {Path.GetFileName(dlg.FileName)}." : "Couldn't write that file.";
    }

    private void ImportSettings()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Import AudioRouter settings", Filter = "AudioRouter settings|*.json|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        var imported = AppConfig.TryRead(dlg.FileName);
        if (imported == null) { StatusText = "That file isn't an AudioRouter settings file."; return; }
        var ok = System.Windows.MessageBox.Show(
            $"Replace all current settings (profiles, scenes, remembered routes, hotkeys, surround) with {Path.GetFileName(dlg.FileName)}?\n\n" +
            "AudioRouter restores audio, then restarts with the imported settings. The current settings are kept as config.json.bak.",
            "AudioRouter", System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Question);
        if (ok != System.Windows.MessageBoxResult.OK) return;
        imported.BridgeToken = Config.BridgeToken;   // the token belongs to this install: keep the extension connected
        _importing = imported;
        RestartAction?.Invoke();
    }

    private AppConfig? _importing;

    // ================================ 8. surround ================================

    public ObservableCollection<SurroundAssignment> SurroundAssignments { get; } = new();
    /// <summary>Devices for the surround position dropdowns; "" = not used.</summary>
    public ObservableCollection<DeviceChoice> SurroundChoices { get; } = new();
    public Array SurroundSides { get; } = Enum.GetValues(typeof(SurroundSide));

    private DeviceItem? _surroundSource;
    public DeviceItem? SurroundSource
    {
        get => _surroundSource;
        set
        {
            if (!Set(ref _surroundSource, value)) return;
            Config.Surround.SourceId = value?.Id ?? "";
            Config.Surround.SourceName = value?.Name ?? "";
            ScheduleSave();
            UpdateSurroundSourceInfo();
        }
    }

    public bool SurroundUpmix
    {
        get => Config.Surround.Upmix;
        set { Config.Surround.Upmix = value; Raise(); ScheduleSave(); }
    }

    public int SurroundBuffer
    {
        get => Config.Surround.BufferMs;
        set { Config.Surround.BufferMs = value; Raise(); ScheduleSave(); }
    }

    public bool IsSurroundRunning => _surround != null;

    private string _surroundStatus = "Surround is off.";
    public string SurroundStatus { get => _surroundStatus; set => Set(ref _surroundStatus, value); }

    private string _surroundSourceInfo = "";
    public string SurroundSourceInfo { get => _surroundSourceInfo; set => Set(ref _surroundSourceInfo, value); }

    private void LoadSurroundConfig()
    {
        var cfg = Config.Surround;
        foreach (SurroundPosition p in Enum.GetValues(typeof(SurroundPosition)))
        {
            var a = cfg.Assignments.FirstOrDefault(x => x.Position == p);
            if (a == null) { a = new SurroundAssignment { Position = p, Side = SurroundAssignment.DefaultSide(p) }; cfg.Assignments.Add(a); }
            a.PropertyChanged += (_, _) =>
            {
                a.DeviceName = a.DeviceId.Length > 0 ? NameOfDevice(a.DeviceId) : "";
                ScheduleSave();
            };
            SurroundAssignments.Add(a);
        }
        cfg.Assignments = SurroundAssignments.ToList();
        RefreshSurroundChoices();
        string src = ResolveDevice(cfg.SourceId, cfg.SourceName);
        _surroundSource = DeviceList.FirstOrDefault(d => d.Id == src) ?? DeviceList.FirstOrDefault(d => d.IsDefault);
        UpdateSurroundSourceInfo();
    }

    private void RefreshSurroundChoices()
    {
        if (SurroundChoices.Count == 0) SurroundChoices.Add(new DeviceChoice("", "Not used"));
        var ids = DeviceList.Select(d => d.Id).ToHashSet();
        foreach (var c in SurroundChoices.Where(c => c.Id != "" && !ids.Contains(c.Id)).ToList()) SurroundChoices.Remove(c);
        foreach (var d in DeviceList)
        {
            var existing = SurroundChoices.FirstOrDefault(c => c.Id == d.Id);
            if (existing == null) SurroundChoices.Add(new DeviceChoice(d.Id, d.Name));
            else if (existing.Name != d.Name) SurroundChoices[SurroundChoices.IndexOf(existing)] = new DeviceChoice(d.Id, d.Name);
        }
        foreach (var a in SurroundAssignments)
        {
            string id = ResolveDevice(a.DeviceId, a.DeviceName);
            if (id != a.DeviceId && id.Length > 0) a.DeviceId = id;
        }
    }

    private void UpdateSurroundSourceInfo()
    {
        if (SurroundSource == null) { SurroundSourceInfo = "Choose the device whose sound should be spread out."; return; }
        int n = Tester.GetLayout(SurroundSource.Id).Count;
        SurroundSourceInfo = n switch
        {
            <= 2 => $"{SurroundSource.Name} is {(n == 1 ? "mono" : "stereo")}. With \"Create surround from stereo\" on, center, subwoofer, rear and side are made from the stereo mix.",
            _ => $"{SurroundSource.Name} has {n} channels, so real surround channels from games and movies are passed through."
        };
    }

    private void StartSurround()
    {
        StopSurround(quiet: true);
        if (SurroundSource == null) { SurroundStatus = "Choose a source device."; return; }
        var feeds = SurroundAssignments
            .Where(a => a.DeviceId.Length > 0 && a.DeviceId != SurroundSource.Id && DeviceList.Any(d => d.Id == a.DeviceId))
            .Select(a => new SurroundFeed(a.Position, a.DeviceId, a.Side, a.DelayMs, a.GainPercent)).ToList();
        if (feeds.Count == 0)
        {
            SurroundStatus = "Assign at least one speaker position to a device other than the source (the source already plays the fronts).";
            return;
        }
        var mirrors = Mirror.Snapshot().Select(m => (m.Source, (IEnumerable<string>)m.Targets));
        if (RouteGraph.WouldLoop(SurroundSource.Id, feeds.Select(f => f.TargetId).Distinct(), mirrors))
        {
            SurroundStatus = "Not started: a running mirror would send the surround speakers back into the source (a feedback loop). Stop that mirror first.";
            StatusText = SurroundStatus;
            return;
        }
        var engine = new SurroundEngine(Devices);
        engine.Faulted += msg => _ui.InvokeAsync(() => SurroundStatus = msg);
        engine.CaptureLost += () => _ui.InvokeAsync(() => OnSurroundCaptureLost(engine));
        try
        {
            engine.Start(SurroundSource.Id, SurroundUpmix, SurroundBuffer, feeds);
            _surround = engine;
            int devices = engine.TargetIds.Count;
            SurroundStatus = $"Surround on: {feeds.Count} position(s) on {devices} extra device(s), from {SurroundSource.Name}.";
        }
        catch (Exception ex)
        {
            engine.Dispose();
            SurroundStatus = "Surround couldn't start: " + ex.Message;
        }
        Raise(nameof(IsSurroundRunning));
        StatusText = SurroundStatus;
    }

    private void StopSurround() => StopSurround(quiet: false);

    private bool _surroundRetried;

    /// <summary>The surround source stopped delivering audio (format change, exclusive-mode app). Restart once.</summary>
    private void OnSurroundCaptureLost(SurroundEngine engine)
    {
        if (_surround != engine) return;
        StopSurround(quiet: true);
        if (_surroundRetried) { SurroundStatus = "Surround stopped: the source device stopped sending audio. Press Start to try again."; return; }
        _surroundRetried = true;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (_, _) => { t.Stop(); if (!_disposed) StartSurround(); };
        t.Start();
    }

    // ================================ mirror / surround health ================================

    private readonly HashSet<string> _mirrorRetried = new();

    /// <summary>A mirror's capture died. Rebuild it once; a second failure stops it for good.</summary>
    private void OnMirrorCaptureLost(string sourceId)
    {
        if (!Mirror.IsRunning(sourceId)) return;
        if (!_mirrorRetried.Add(sourceId))
        {
            Mirror.Stop(sourceId);
            MirrorStatus = $"Mirror from {NameOfDevice(sourceId)} stopped: the device stopped sending audio. Press Start to try again.";
            StatusText = MirrorStatus;
            RaiseMirrorState();
            return;
        }
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (_, _) => { t.Stop(); if (!_disposed && Mirror.Restart(sourceId)) MirrorStatus = "Mirror restarted after the source device hiccuped."; RaiseMirrorState(); };
        t.Start();
    }

    private string _mirrorHealth = "";
    /// <summary>"Buffer 52 ms, no dropouts" for the running mirror of the selected source.</summary>
    public string MirrorHealth { get => _mirrorHealth; private set => Set(ref _mirrorHealth, value); }

    private string _surroundHealth = "";
    public string SurroundHealth { get => _surroundHealth; private set => Set(ref _surroundHealth, value); }

    private static string HealthText((int LatencyMs, long Dropouts) h) =>
        $"Buffer {h.LatencyMs} ms, " + (h.Dropouts == 0 ? "no dropouts" : h.Dropouts == 1 ? "1 dropout" : $"{h.Dropouts} dropouts") + " since start";

    private void UpdateEngineHealth()
    {
        MirrorHealth = MirrorSource != null && Mirror.HealthOf(MirrorSource.Id) is { } mh ? HealthText(mh) : "";
        SurroundHealth = _surround != null ? HealthText(_surround.Health) : "";
    }

    private void StopSurround(bool quiet)
    {
        if (_surround == null) return;
        try { _surround.Dispose(); } catch { }
        _surround = null;
        Raise(nameof(IsSurroundRunning));
        if (!quiet) SurroundStatus = "Surround is off.";
    }

    private void TestPosition(SurroundAssignment a)
    {
        string id = a.DeviceId.Length > 0 ? a.DeviceId : SurroundSource?.Id ?? "";
        if (id.Length == 0) return;
        var layout = Tester.GetLayout(id);
        var chans = layout.Count < 2 ? new[] { 0 } : a.Side switch
        {
            SurroundSide.Left => new[] { 0 }, SurroundSide.Right => new[] { 1 }, _ => new[] { 0, 1 }
        };
        bool ok = Tester.PlayChannels(id, chans, false, false, TestSignal.Chime, 0.6, null);
        SurroundStatus = ok ? $"Testing {a.PositionName} on {NameOfDevice(id)} ({a.Side.ToString().ToLowerInvariant()})." : "Could not play on that device.";
    }

    /// <summary>After a hot-plug: restart surround with the devices that are still there.</summary>
    private void SurroundHotplug()
    {
        RefreshSurroundChoices();
        if (_surround == null) return;
        bool sourceGone = SurroundSource == null || DeviceList.All(d => d.Id != SurroundSource.Id);
        bool targetGone = _surround.TargetIds.Any(t => DeviceList.All(d => d.Id != t));
        if (sourceGone) { StopSurround(); SurroundStatus = "The surround source was removed; surround stopped."; }
        else if (targetGone) StartSurround();
    }

    private void DisposeFeatures()
    {
        try { StopSurround(quiet: true); } catch { }
        try { _inputMeter?.Dispose(); } catch { }
        try { Hotkeys?.Dispose(); } catch { }
    }
}
