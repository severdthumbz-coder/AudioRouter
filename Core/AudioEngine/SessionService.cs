using System.Collections.ObjectModel;
using AudioRouter.Models;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace AudioRouter.Core.AudioEngine;

/// <summary>
/// Walks <c>IAudioSessionManager2</c> of every active render device and keeps an observable list of sessions
/// with live peak meters. All members must be used from the UI thread.
/// </summary>
public sealed class SessionService
{
    private readonly DeviceService _devices;
    private readonly Func<uint, string?> _getPersistedRoute;   // pid -> persisted endpoint id ("" = default, null = unknown)
    private readonly Dictionary<string, SessionItem> _byKey = new();

    public ObservableCollection<SessionItem> Sessions { get; } = new();

    /// <summary>A session we haven't seen before (used by launcher rules to route as soon as audio exists).</summary>
    public event Action<SessionItem>? SessionAppeared;
    public event Action<SessionItem, string>? RouteRequested;
    /// <summary>Raised (COM thread) when Windows reports a new audio session on any device: refresh soon.</summary>
    public event Action? SessionCreated;

    private readonly HashSet<string> _watchedDevices = new();

    public SessionService(DeviceService devices, Func<uint, string?> getPersistedRoute)
    {
        _devices = devices;
        _getPersistedRoute = getPersistedRoute;
    }

    public void Refresh()
    {
        var seen = new HashSet<string>();
        var routes = new Dictionary<uint, string?>();   // the Windows mixer or another tool can change an app's route
        string defaultId = _devices.GetDefaultId();

        foreach (var dev in _devices.Devices)
        {
            AudioSessionManager mgr;
            SessionCollection col;
            string devId;
            try { devId = dev.ID; mgr = dev.AudioSessionManager; mgr.RefreshSessions(); col = mgr.Sessions; }
            catch { continue; }
            if (_watchedDevices.Add(devId))
            {
                try { mgr.OnSessionCreated += (_, _) => SessionCreated?.Invoke(); } catch { }
            }

            string devName = DeviceService.NameOf(dev);
            int count;
            try { count = col.Count; } catch { continue; }

            for (int i = 0; i < count; i++)
            {
                AudioSessionControl s;
                try { s = col[i]; } catch { continue; }
                bool keep = false;   // the collection hands out a fresh wrapper each time: release the ones we don't keep
                try
                {
                    if (s.State == AudioSessionState.AudioSessionStateExpired) continue;

                    string key = devId + "|" + s.GetSessionInstanceIdentifier;
                    seen.Add(key);

                    if (_byKey.TryGetValue(key, out var existing))
                    {
                        // refresh volatile fields (skipped while the user is dragging this row's slider)
                        existing.IsPlaying = s.State == AudioSessionState.AudioSessionStateActive;
                        string? route = null;
                        if (!existing.IsSystemSounds && !routes.TryGetValue(existing.Pid, out route))
                            routes[existing.Pid] = route = _getPersistedRoute(existing.Pid);
                        existing.SetFromEngine(Math.Round(s.SimpleAudioVolume.Volume * 100), s.SimpleAudioVolume.Mute, route, devName);
                        continue;
                    }

                    var item = Build(s, dev, devName, key, defaultId);
                    item.IsPlaying = s.State == AudioSessionState.AudioSessionStateActive;
                    keep = true;
                    _byKey[key] = item;
                    Sessions.Add(item);
                    SessionAppeared?.Invoke(item);
                }
                catch { /* session vanished between enumeration and read */ }
                finally { if (!keep) { try { s.Dispose(); } catch { } } }
            }
        }

        foreach (var key in _byKey.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            var item = _byKey[key];
            _byKey.Remove(key);
            Sessions.Remove(item);
            try { item.Control?.Dispose(); } catch { }
        }
        UpdateShownRows(Sessions);
    }

    /// <summary>Windows keeps an app's old session around after it moves to another device. Shows an app only where it is
    /// playing; while it is silent, the row that was showing stays.</summary>
    public static void UpdateShownRows(IEnumerable<SessionItem> sessions)
    {
        foreach (var app in sessions.Where(x => !x.IsSystemSounds).GroupBy(x => x.Pid))
        {
            var rows = app.ToList();
            bool playing = rows.Any(x => x.IsPlaying);
            var keep = playing ? null : rows.LastOrDefault(x => x.IsShown) ?? rows[^1];
            foreach (var x in rows) x.IsShown = playing ? x.IsPlaying : x == keep;
        }
    }

    private SessionItem Build(AudioSessionControl s, MMDevice dev, string devName, string key, string defaultId)
    {
        uint pid = s.GetProcessID;
        bool system = s.IsSystemSoundsSession;
        string path = system ? "" : ProcessUtil.GetImagePath(pid);

        string name = s.DisplayName;
        if (system) name = "System Sounds";
        else if (string.IsNullOrWhiteSpace(name) || name.StartsWith("@")) name = ProcessUtil.GetFriendlyName(pid, path);

        // Where is this app routed right now? "" = follows the system default.
        string? persisted = system ? "" : _getPersistedRoute(pid);
        string target = persisted ?? (dev.ID == defaultId ? "" : dev.ID);

        var item = new SessionItem
        {
            Key = key,
            Pid = pid,
            ExePath = path,
            IsBrowser = ProcessUtil.IsBrowser(path),
            IsSystemSounds = system,
            Icon = ProcessUtil.GetIcon(path),
            Control = s,
            SourceDeviceId = dev.ID,
            Name = name,
        };
        item.SetFromEngine(Math.Round(s.SimpleAudioVolume.Volume * 100), s.SimpleAudioVolume.Mute, target, devName);

        item.UserVolumeChanged += i => { try { i.Control!.SimpleAudioVolume.Volume = (float)(i.Volume / 100.0); } catch { } };
        item.UserMuteChanged += i => { try { i.Control!.SimpleAudioVolume.Mute = i.IsMuted; } catch { } };
        item.UserRouteChanged += i => RouteRequested?.Invoke(i, i.TargetDeviceId);
        return item;
    }

    /// <summary>Cheap: only reads peak values. Call at ~15-20 Hz.</summary>
    public void UpdateMeters()
    {
        foreach (var s in Sessions)
        {
            try { s.Peak = Math.Sqrt(s.Control?.AudioMeterInformation.MasterPeakValue ?? 0); }
            catch { s.Peak = 0; }
        }
    }

    /// <summary>Update the dropdown of all sessions of a pid after a route change (without re-triggering a route).</summary>
    public void ReflectRoute(uint pid, string targetId)
    {
        foreach (var s in Sessions.Where(x => x.Pid == pid))
            s.SetFromEngine(s.Volume, s.IsMuted, targetId);
    }

    public void Clear()
    {
        foreach (var s in Sessions) { try { s.Control?.Dispose(); } catch { } }
        Sessions.Clear();
        _byKey.Clear();
    }
}
