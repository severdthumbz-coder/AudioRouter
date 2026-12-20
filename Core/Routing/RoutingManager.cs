using System.Text.Json;
using AudioRouter.Core.AudioEngine;
using AudioRouter.Models;

namespace AudioRouter.Core.Routing;

internal sealed class Journal
{
    public Dictionary<string, string> PerApp { get; set; } = new();       // pid -> original persisted id ("" = none)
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
    private readonly Dictionary<uint, string> _originalPerApp = new();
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

    public string? GetRoute(uint pid) => _perApp.Get(pid);

    public bool RouteProcess(uint pid, string deviceId)
    {
        if (!_perApp.Available) return false;
        if (!_originalPerApp.ContainsKey(pid))
        {
            _originalPerApp[pid] = _perApp.Get(pid) ?? "";   // remember what the user had before us
            WriteJournal();
        }
        return _perApp.Set(pid, deviceId);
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
        foreach (var kv in _originalPerApp.ToList())
        {
            try { _perApp.Set(kv.Key, kv.Value); } catch { }
        }
        _originalPerApp.Clear();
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
        DeleteJournal();
    }

    // ---- journal -----------------------------------------------------------------------------------

    private void WriteJournal()
    {
        try
        {
            var j = new Journal
            {
                PerApp = _originalPerApp.ToDictionary(k => k.Key.ToString(), v => v.Value),
                Defaults = _defaultsChanged ? _originalDefaults.ToDictionary(k => k.Key.ToString(), v => v.Value) : null,
                InputDefaults = _inputDefaultsChanged ? _originalInputDefaults.ToDictionary(k => k.Key.ToString(), v => v.Value) : null
            };
            File.WriteAllText(JournalPath, JsonSerializer.Serialize(j));
        }
        catch { }
    }

    private static void DeleteJournal()
    {
        try { if (File.Exists(JournalPath)) File.Delete(JournalPath); } catch { }
    }

    private void RecoverFromJournal()
    {
        try
        {
            if (!File.Exists(JournalPath)) return;
            var j = JsonSerializer.Deserialize<Journal>(File.ReadAllText(JournalPath));
            if (j != null)
            {
                foreach (var kv in j.PerApp)
                    if (uint.TryParse(kv.Key, out var pid)) { try { _perApp.Set(pid, kv.Value); } catch { } }
                foreach (var defaults in new[] { j.Defaults, j.InputDefaults })
                    if (defaults != null)
                        foreach (var kv in defaults)
                            if (int.TryParse(kv.Key, out var role) && !string.IsNullOrEmpty(kv.Value)) { try { _system.SetDefault(kv.Value, role); } catch { } }
            }
        }
        catch { }
        finally { DeleteJournal(); }
    }
}
