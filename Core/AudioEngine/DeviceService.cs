using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace AudioRouter.Core.AudioEngine;

/// <summary>
/// Enumerates render endpoints, reads/writes volume + mute and forwards hot-plug notifications
/// (<see cref="IMMNotificationClient"/>). Notifications arrive on COM threads; consumers must marshal.
/// </summary>
public sealed class DeviceService : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly object _gate = new();
    private Dictionary<string, MMDevice> _devices = new();
    private bool _disposed;

    /// <summary>Raised (any thread) when a device is added/removed/changes state or the default changes.</summary>
    public event Action? DevicesChanged;

    public DeviceService()
    {
        _enumerator.RegisterEndpointNotificationCallback(this);
    }

    // ---- enumeration ------------------------------------------------------------------------

    /// <summary>Re-reads the active render endpoints. Existing MMDevice objects are kept so live session handles stay valid.</summary>
    public IReadOnlyList<MMDevice> Refresh()
    {
        lock (_gate)
        {
            var next = new Dictionary<string, MMDevice>();
            foreach (var d in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                if (_devices.TryGetValue(d.ID, out var existing)) { next[d.ID] = existing; d.Dispose(); }
                else next[d.ID] = d;
            }
            foreach (var kv in _devices)
                if (!next.ContainsKey(kv.Key)) { try { kv.Value.Dispose(); } catch { } }
            _devices = next;
            return next.Values.ToList();
        }
    }

    public IReadOnlyList<MMDevice> Devices { get { lock (_gate) return _devices.Values.ToList(); } }

    public MMDevice? Get(string id)
    {
        lock (_gate) return _devices.TryGetValue(id, out var d) ? d : null;
    }

    /// <summary>A fresh MMDevice the caller owns and must dispose (used by playback / capture).</summary>
    public MMDevice OpenDevice(string id) => _enumerator.GetDevice(id);

    public static string NameOf(MMDevice d)
    {
        try { return d.FriendlyName; } catch { return d.ID; }
    }

    public string GetDefaultId(Role role = Role.Multimedia)
    {
        try
        {
            using var d = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
            return d.ID;
        }
        catch { return ""; }
    }

    // ---- volume / mute / meter ---------------------------------------------------------------

    public bool TryReadVolume(MMDevice d, out double volume, out bool muted)
    {
        try
        {
            var v = d.AudioEndpointVolume;
            volume = Math.Round(v.MasterVolumeLevelScalar * 100.0);
            muted = v.Mute;
            return true;
        }
        catch { volume = 0; muted = false; return false; }
    }

    public void SetVolume(string id, double percent)
    {
        try { if (Get(id) is { } d) d.AudioEndpointVolume.MasterVolumeLevelScalar = (float)Math.Clamp(percent / 100.0, 0, 1); }
        catch { }
    }

    public void SetMute(string id, bool mute)
    {
        try { if (Get(id) is { } d) d.AudioEndpointVolume.Mute = mute; }
        catch { }
    }

    public double ReadPeak(MMDevice d)
    {
        try { return d.AudioMeterInformation.MasterPeakValue; } catch { return 0; }
    }

    /// <summary>Mute state of the Windows default output (master mute).</summary>
    public bool GetMasterMute()
    {
        try
        {
            using var d = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return d.AudioEndpointVolume.Mute;
        }
        catch { return false; }
    }

    public bool SetMasterMute(bool mute)
    {
        try
        {
            using var d = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            d.AudioEndpointVolume.Mute = mute;
            return true;
        }
        catch { return false; }
    }

    // ---- IMMNotificationClient (COM thread) --------------------------------------------------

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => DevicesChanged?.Invoke();
    public void OnDeviceAdded(string pwstrDeviceId) => DevicesChanged?.Invoke();
    public void OnDeviceRemoved(string deviceId) => DevicesChanged?.Invoke();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render) DevicesChanged?.Invoke();
    }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { /* very chatty; ignored */ }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
        lock (_gate)
        {
            foreach (var d in _devices.Values) { try { d.Dispose(); } catch { } }
            _devices.Clear();
        }
        _enumerator.Dispose();
    }
}
