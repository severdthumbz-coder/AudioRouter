using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioRouter.Models;

/// <summary>A saved "launch this exe and route it here" profile.</summary>
public sealed class AppProfile : ObservableObject
{
    private string _name = "New profile";
    private string _exePath = "";
    private string _arguments = "";
    private string _targetDeviceId = "";
    private string _targetDeviceName = "";
    private bool _alsoMirror;
    private int _bufferMs = 50;

    public string Name { get => _name; set => Set(ref _name, value); }
    public string ExePath { get => _exePath; set => Set(ref _exePath, value); }
    public string Arguments { get => _arguments; set => Set(ref _arguments, value); }

    /// <summary>Primary output. "" = system default.</summary>
    public string TargetDeviceId { get => _targetDeviceId; set => Set(ref _targetDeviceId, value); }
    /// <summary>Remembered so the profile can be re-matched by name if the endpoint id changes.</summary>
    public string TargetDeviceName { get => _targetDeviceName; set => Set(ref _targetDeviceName, value); }

    /// <summary>When true the primary device is mirrored to <see cref="ExtraDeviceIds"/> while the app runs.</summary>
    public bool AlsoMirror { get => _alsoMirror; set => Set(ref _alsoMirror, value); }
    public List<string> ExtraDeviceIds { get; set; } = new();
    public int BufferMs { get => _bufferMs; set => Set(ref _bufferMs, value); }
}

public sealed class AppConfig
{
    public int BufferMs { get; set; } = 50;
    public bool CloseToTray { get; set; } = true;
    /// <summary>"Dark", "Light" or "System".</summary>
    public string Theme { get; set; } = "Dark";
    /// <summary>Guided tour, ⓘ hints and the legend button (Onboarding kit).</summary>
    public bool ShowOnboardingHelpers { get; set; } = true;
    /// <summary>True once the first-run tour was finished or skipped.</summary>
    public bool HasSeenTour { get; set; } = false;
    public bool BridgeEnabled { get; set; } = true;
    public int BridgePort { get; set; } = 47820;
    public string BridgeToken { get; set; } = "";
    public string? TestFilePath { get; set; }
    public List<AppProfile> Profiles { get; set; } = new();

    // ---- 1.0.0.4 features ----
    /// <summary>Re-apply each app's chosen device whenever it opens audio.</summary>
    public bool RememberRoutes { get; set; } = true;
    public List<RememberedRoute> RememberedRoutes { get; set; } = new();
    public List<Scene> Scenes { get; set; } = new();
    /// <summary>Mirror target delay in ms, by device id.</summary>
    public Dictionary<string, int> MirrorDelays { get; set; } = new();
    public SurroundConfig Surround { get; set; } = new();
    public bool CheckForUpdates { get; set; } = true;
    public bool HotkeysEnabled { get; set; } = true;
    public string HotkeyMute { get; set; } = "Ctrl+Alt+M";
    public string HotkeyMicMute { get; set; } = "Ctrl+Alt+K";
    public string HotkeyNextOutput { get; set; } = "Ctrl+Alt+O";
    public string HotkeyNextScene { get; set; } = "Ctrl+Alt+S";
    public string HotkeyShow { get; set; } = "Ctrl+Alt+A";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>Everything lives next to the exe, never in %AppData%.</summary>
    public static string BaseDir =>
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    public static string ConfigPath => Path.Combine(BaseDir, "config.json");

    public static AppConfig Load()
    {
        var cfg = TryRead(ConfigPath);
        if (cfg == null && File.Exists(ConfigPath))
        {
            // Keep the unreadable file for the user instead of overwriting it, then fall back to the last good copy.
            try { File.Copy(ConfigPath, $"{ConfigPath}.broken-{DateTime.Now:yyyyMMdd-HHmmss}"); } catch { }
            cfg = TryRead(ConfigPath + ".bak");
            LoadedFromBackup = cfg != null;
        }
        cfg ??= new AppConfig();

        if (string.IsNullOrWhiteSpace(cfg.BridgeToken))
        {
            cfg.BridgeToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            cfg.Save();
        }
        return cfg;
    }

    /// <summary>True when config.json was unreadable at start and the settings came from config.json.bak.</summary>
    [JsonIgnore] public static bool LoadedFromBackup { get; private set; }

    /// <summary>Reads a config file; null if it is missing or isn't valid AudioRouter settings.</summary>
    public static AppConfig? TryRead(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Json) : null; }
        catch { return null; }
    }

    /// <summary>Writes to a temp file first and swaps it in, keeping the previous file as config.json.bak,
    /// so a crash or power loss mid-save can never leave a half-written config.</summary>
    public void Save() => SaveTo(ConfigPath, keepBackup: true);

    public bool SaveTo(string path, bool keepBackup = false)
    {
        string tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            if (!File.Exists(path)) { File.Move(tmp, path); return true; }
            if (!keepBackup) { File.Move(tmp, path, overwrite: true); return true; }
            try { File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true); }
            catch (IOException)
            {
                // Some USB sticks and network drives don't support Replace: copy over instead.
                File.Copy(path, path + ".bak", overwrite: true);
                File.Move(tmp, path, overwrite: true);
            }
            return true;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;   // read-only location: running portable from a locked folder
        }
    }
}
