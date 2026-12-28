using System.Text.Json;
using AudioRouter.Core.AudioEngine;
using AudioRouter.Models;

namespace AudioRouter.Core.Routing;

internal sealed class Journal
{
    /// <summary>Old journals (1.0.0.5 and earlier): pid -> original. Ignored on recovery: after a crash or reboot those
    /// process ids can belong to unrelated programs.</summary>
    public Dictionary<string, string>? PerApp { get; set; }
    /// <summary>exe path -> original persisted endpoint ("" = none). Windows keeps per-app devices by program, not by pid.</summary>
    public Dictionary<string, string> PerExe { get; set; } = new();
    public Dictionary<string, string>? Defaults { get; set; }              // role -> original default id
    public Dictionary<string, string>? InputDefaults { get; set; }         // role -> original default microphone id
}

/// <summary>A launch rule: when a session of this exe shows up, pin it to <see cref="TargetId"/>.</summary>
public sealed record RoutingRule(string ExePath, string TargetId, IReadOnlyList<string> ExtraIds, bool Mirror, int BufferMs);

/// <summary>
/// Single owner of every change this app makes to Windows routing, so everything can be undone:
///  - the original system default endpoints (3 roles)
///  - the original per-app endpoint of every process we pinned
/// A journal next to the exe survives a hard kill/power loss and is replayed on the next start.
/// </summary>
public sealed class RoutingManager
{
    private readonly DeviceService _devices;
    private readonly PerAppRouting _perApp = new();
    private readonly SystemDefaultSwitcher _system = new();
    // Windows stores an app's device override by program (exe), so originals are kept by exe path too.
    private readonly Dictionary<string, string> _originalByExe = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<uint>> _pidsByExe = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Originals of apps that were closed when we restored them. Put back the next time the app opens audio.</summary>
    private readonly Dictionary<string, string> _pendingRestore = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _originalDefaults = new();
    private readonly Dictionary<int, string> _originalInputDefaults = new();
    private bool _inputDefaultsChanged;
    private readonly List<RoutingRule> _rules = new();
    private readonly HashSet<uint> _ruleRouted = new();
    private bool _defaultsChanged;

    private static string JournalPath => Path.Combine(AppConfig.BaseDir, "routing-restore.json");

    public bool PerAppAvailable => _perApp.Available;
    public bool SystemSwitchAvailable => _system.Available;
    public string PerAppVariant => _perApp.Variant;
    public IReadOnlyList<RoutingRule> Rules => _rules;

    public RoutingManager(DeviceService devices)
    {
        _devices = devices;
        RecoverFromJournal();                       // undo leftovers from a crashed previous run FIRST
        for (int r = 0; r < 3; r++) _originalDefaults[r] = _devices.GetDefaultId((NAudio.CoreAudioApi.Role)r);
        for (int r = 0; r < 3; r++) _originalInputDefaults[r] = _devices.GetDefaultInputId((NAudio.CoreAudioApi.Role)r);
    }

    // ---- per-app ----------------------------------------------------------------------------------

    /// <summary>Where this process is routed: "" = follows the default, null = unknown. When Windows won't answer for
    /// the process itself (a browser's sandboxed audio process), falls back to what we set for its program.</summary>
    public string? GetRoute(uint pid)
    {
        string? r = _perApp.Get(pid);
        if (!string.IsNullOrEmpty(r) || _targetByExe.Count == 0) return r;
        string exe = ProcessUtil.GetImagePath(pid);
        return exe.Length > 0 && _targetByExe.TryGetValue(exe, out var t) ? t : r;
    }

    /// <summary>exe path -> device we last routed it to this run ("" entries are removed).</summary>
    private readonly Dictionary<string, string> _targetByExe = new(StringComparer.OrdinalIgnoreCase);

    private void NoteTarget(string exePath, string deviceId)
    {
        if (string.IsNullOrEmpty(exePath)) return;
        if (string.IsNullOrEmpty(deviceId)) _targetByExe.Remove(exePath); else _targetByExe[exePath] = deviceId;
    }

    private readonly HashSet<string> _cannotIntroduce = new();

    private static string KeyOf(uint pid, string exePath) => exePath.Length > 0 ? exePath : "pid:" + pid;

    /// <summary>The pid still belongs to the program we routed (not exited, not reused by another program).</summary>
    private static bool StillRuns(uint pid, string key) =>
        key.StartsWith("pid:", StringComparison.Ordinal)
            ? ProcessUtil.GetImagePath(pid).Length > 0
            : ProcessUtil.SamePath(ProcessUtil.GetImagePath(pid), key);

    public bool RouteProcess(uint pid, string exePath, string deviceId)
    {
        if (!_perApp.Available) return false;
        string key = KeyOf(pid, exePath ?? "");
        _pendingRestore.Remove(key);   // we're about to record its current state as the original anyway
        if (!_originalByExe.ContainsKey(key))
        {
            _originalByExe[key] = _perApp.Get(pid) ?? "";   // remember what the user had before us
            WriteJournal();
        }
        if (!_pidsByExe.TryGetValue(key, out var pids)) _pidsByExe[key] = pids = new();
        pids.Add(pid);
        LastRouteError = 0;
        LastRouteUsedPid = pid;
        if (deviceId.Length > 0 && _system.Available && !SystemDefaultSwitcher.HasBeenDefault(deviceId) && !_cannotIntroduce.Contains(deviceId))
        {
            bool done = _system.Introduce(deviceId, r => _devices.GetDefaultId((NAudio.CoreAudioApi.Role)r));
            if (!SystemDefaultSwitcher.HasBeenDefault(deviceId)) _cannotIntroduce.Add(deviceId);   // didn't take: don't blip on every pick
            LogRoute($"'{deviceId}' had not been a default output since it connected: made it the default briefly and switched back ({(done ? "ok" : "failed")})");
        }
        if (_perApp.Set(pid, deviceId))
        {
            NoteTarget(exePath ?? "", deviceId);
            LogRoute($"pid {pid} ({exePath}) -> '{deviceId}': ok, Windows now reports '{_perApp.Get(pid) ?? "?"}'");
            return true;
        }
        int firstError = _perApp.LastError;
        LogRoute($"pid {pid} ({exePath}) -> '{deviceId}': 0x{firstError:X8}");

        // Windows keeps an app's device per program, so any process of the same exe can carry the setting. Browsers
        // play sound from a sandboxed helper process that Windows can refuse; their main process is accepted.
        foreach (uint other in SiblingPids(pid, exePath ?? ""))
        {
            if (_perApp.Set(other, deviceId))
            {
                NoteTarget(exePath ?? "", deviceId);
                LogRoute($"  retried through pid {other}: ok, Windows now reports '{_perApp.Get(pid) ?? "?"}' for pid {pid}");
                pids.Add(other);
                LastRouteUsedPid = other;
                return true;
            }
            LogRoute($"  retried through pid {other}: 0x{_perApp.LastError:X8}");
        }
        LastRouteError = firstError;
        return false;
    }

    /// <summary>HRESULT of the last failed <see cref="RouteProcess"/>, 0 after a success.</summary>
    public int LastRouteError { get; private set; }
    /// <summary>The process that took the last successful route (can differ from the session's own pid).</summary>
    public uint LastRouteUsedPid { get; private set; }

    /// <summary>Other running processes of the same program, oldest first (a browser's main process starts first).</summary>
    private static IEnumerable<uint> SiblingPids(uint pid, string exePath)
    {
        if (exePath.Length == 0) return Array.Empty<uint>();
        var found = new List<(uint Pid, DateTime Start)>();
        System.Diagnostics.Process[] procs;
        try { procs = System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)); }
        catch { return Array.Empty<uint>(); }
        foreach (var p in procs)
        {
            try
            {
                uint id = (uint)p.Id;
                if (id == pid || !ProcessUtil.SamePath(ProcessUtil.GetImagePath(id), exePath)) continue;
                DateTime start;
                try { start = p.StartTime; } catch { start = DateTime.MaxValue; }
                found.Add((id, start));
            }
            catch { }
            finally { p.Dispose(); }
        }
        return found.OrderBy(f => f.Start).Take(8).Select(f => f.Pid).ToList();
    }

    private static void LogRoute(string line)
    {
        try
        {
            string path = Path.Combine(AppConfig.BaseDir, "routing.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 256 * 1024) info.Delete();
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}\n");
        }
        catch { }
    }

    /// <summary>Call first when a new session appears: puts back an app we couldn't restore while it was closed.</summary>
    public bool RestorePending(uint pid, string exePath, out string restoredTo)
    {
        restoredTo = "";
        if (string.IsNullOrEmpty(exePath) || !_pendingRestore.Remove(exePath, out var original)) return false;
        restoredTo = original;
        bool ok = _perApp.Set(pid, original);
        if (ok) NoteTarget(exePath, original);
        else _pendingRestore[exePath] = original;   // try again next time
        WriteOrDeleteJournal();
        return ok;
    }

    /// <summary>Apps waiting to be put back when they next open audio.</summary>
    public int PendingRestoreCount => _pendingRestore.Count;

    /// <summary>Removes every app's device override in Windows, running or not, and forgets what is pending.</summary>
    public bool ClearAllAppOverrides()
    {
        if (!_perApp.ClearAll()) return false;
        _targetByExe.Clear();
        _originalByExe.Clear();
        _pidsByExe.Clear();
        _pendingRestore.Clear();
        WriteOrDeleteJournal();
        return true;
    }

    // ---- launch rules ------------------------------------------------------------------------------

    public void AddRule(RoutingRule rule)
    {
        _rules.RemoveAll(r => ProcessUtil.SamePath(r.ExePath, rule.ExePath));
        _rules.Add(rule);
    }

    public RoutingRule? MatchRule(string exePath) =>
        _rules.FirstOrDefault(r => ProcessUtil.SamePath(r.ExePath, exePath));

    public bool MarkRuleRouted(uint pid) => _ruleRouted.Add(pid);

    // ---- system default ----------------------------------------------------------------------------

    public bool SetSystemDefault(string deviceId)
    {
        if (!_system.Available) return false;
        _defaultsChanged = true;
        WriteJournal();
        return _system.SetDefaultAllRoles(deviceId);
    }

    /// <summary>Makes a capture device the default microphone (all roles). Restored like the output default.</summary>
    public bool SetDefaultInput(string deviceId)
    {
        if (!_system.Available) return false;
        _inputDefaultsChanged = true;
        WriteJournal();
        return _system.SetDefaultAllRoles(deviceId);
    }

    // ---- restore -----------------------------------------------------------------------------------

    /// <summary>Puts every default and per-app route back the way we found it. Safe to call repeatedly.</summary>
    public void ResetAll()
    {
        foreach (var (key, original) in _originalByExe.ToList())
        {
            bool done = false;
            if (_pidsByExe.TryGetValue(key, out var pids))
                foreach (var pid in pids)
                {
                    try { if (StillRuns(pid, key) && _perApp.Set(pid, original)) { done = true; break; } } catch { }
                }
            // A closed app can't be reached by pid: keep its original and put it back when it opens audio again.
            if (!done && !key.StartsWith("pid:", StringComparison.Ordinal)) _pendingRestore[key] = original;
        }
        _originalByExe.Clear();
        _pidsByExe.Clear();
        _targetByExe.Clear();
        _rules.Clear();
        _ruleRouted.Clear();

        if (_defaultsChanged)
        {
            foreach (var kv in _originalDefaults)
                if (!string.IsNullOrEmpty(kv.Value)) { try { _system.SetDefault(kv.Value, kv.Key); } catch { } }
            _defaultsChanged = false;
        }
        if (_inputDefaultsChanged)
        {
            foreach (var kv in _originalInputDefaults)
                if (!string.IsNullOrEmpty(kv.Value)) { try { _system.SetDefault(kv.Value, kv.Key); } catch { } }
            _inputDefaultsChanged = false;
        }
        WriteOrDeleteJournal();
    }

    // ---- journal -----------------------------------------------------------------------------------

    private void WriteOrDeleteJournal()
    {
        if (_originalByExe.Count == 0 && _pendingRestore.Count == 0 && !_defaultsChanged && !_inputDefaultsChanged) DeleteJournal();
        else WriteJournal();
    }

    private void WriteJournal()
    {
        try
        {
            var perExe = new Dictionary<string, string>(_pendingRestore, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _originalByExe.Where(k => !k.Key.StartsWith("pid:", StringComparison.Ordinal))) perExe[kv.Key] = kv.Value;
            var j = new Journal
            {
                PerExe = perExe,
                Defaults = _defaultsChanged ? _originalDefaults.ToDictionary(k => k.Key.ToString(), v => v.Value) : null,
                InputDefaults = _inputDefaultsChanged ? _originalInputDefaults.ToDictionary(k => k.Key.ToString(), v => v.Value) : null
            };
            string tmp = JournalPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(j));
            File.Move(tmp, JournalPath, overwrite: true);
        }
        catch { }
    }

    private static void DeleteJournal()
    {
        try { if (File.Exists(JournalPath)) File.Delete(JournalPath); } catch { }
    }

    /// <summary>Undo what a crashed or killed previous run left behind. Running apps are fixed at their next session;
    /// default devices are put back right away.</summary>
    private void RecoverFromJournal()
    {
        try
        {
            if (!File.Exists(JournalPath)) return;
            var j = JsonSerializer.Deserialize<Journal>(File.ReadAllText(JournalPath));
            if (j != null)
            {
                foreach (var kv in j.PerExe ?? new()) if (kv.Key.Length > 0) _pendingRestore[kv.Key] = kv.Value ?? "";
                foreach (var defaults in new[] { j.Defaults, j.InputDefaults })
                    if (defaults != null)
                        foreach (var kv in defaults)
                            if (int.TryParse(kv.Key, out var role) && !string.IsNullOrEmpty(kv.Value)) { try { _system.SetDefault(kv.Value, role); } catch { } }
            }
        }
        catch { }
        finally { WriteOrDeleteJournal(); }
    }
}
