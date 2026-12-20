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
    private Dictionary<string, MMDevice> _inputs = new();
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

    /// <summary>Re-reads the active capture endpoints (microphones, line-in, virtual cable outputs).</summary>
    public IReadOnlyList<MMDevice> RefreshInputs()
    {
        lock (_gate)
        {
            var next = new Dictionary<string, MMDevice>();
            foreach (var d in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                if (_inputs.TryGetValue(d.ID, out var existing)) { next[d.ID] = existing; d.Dispose(); }
                else next[d.ID] = d;
            }
            foreach (var kv in _inputs)
                if (!next.ContainsKey(kv.Key)) { try { kv.Value.Dispose(); } catch { } }
            _inputs = next;
            return next.Values.ToList();
        }
    }

    public IReadOnlyList<MMDevice> Inputs { get { lock (_gate) return _inputs.Values.ToList(); } }

    /// <summary>A render or capture endpoint we already hold.</summary>
    public MMDevice? Get(string id)
    {
        lock (_gate) return _devices.TryGetValue(id, out var d) ? d : _inputs.TryGetValue(id, out var i) ? i : null;
    }

    /// <summary>A fresh MMDevice the caller owns and must dispose (used by playback / capture).</summary>
    public MMDevice OpenDevice(string id) => _enumerator.GetDevice(id);

    public static string NameOf(MMDevice d)
    {
        try { return d.FriendlyName; } catch { return d.ID; }
    }

    public string GetDefaultInputId(Role role = Role.Communications)
    {
        try
        {
            using var d = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
            return d.ID;
        }
        catch { return ""; }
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

    /// <summary>Left/right balance -100..100 from the first two channel levels; null for mono devices.</summary>
    public double? ReadBalance(MMDevice d)
    {
        try
        {
            var ch = d.AudioEndpointVolume.Channels;
            if (ch.Count < 2) return null;
            float l = ch[0].VolumeLevelScalar, r = ch[1].VolumeLevelScalar;
            if (Math.Abs(l - r) < 0.0005f || Math.Max(l, r) <= 0) return 0;
            return Math.Round(l < r ? (1 - l / r) * 100 : -(1 - r / l) * 100);
        }
        catch { return null; }
    }

    /// <summary>Sets the balance by scaling the quieter of the two front channels; the louder one keeps the current level.</summary>
    public void SetBalance(string id, double balance)
    {
        try
        {
            if (Get(id) is not { } d) return;
            var v = d.AudioEndpointVolume;
            var ch = v.Channels;
            if (ch.Count < 2) return;
            float m = Math.Max(ch[0].VolumeLevelScalar, ch[1].VolumeLevelScalar);
            if (m <= 0) m = v.MasterVolumeLevelScalar;
            float b = (float)Math.Clamp(balance / 100.0, -1, 1);
            ch[0].VolumeLevelScalar = m * (b > 0 ? 1 - b : 1);
            ch[1].VolumeLevelScalar = m * (b < 0 ? 1 + b : 1);
        }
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
        DevicesChanged?.Invoke();
    }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { /* very chatty; ignored */ }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
        lock (_gate)
        {
            foreach (var d in _devices.Values.Concat(_inputs.Values)) { try { d.Dispose(); } catch { } }
            _devices.Clear();
            _inputs.Clear();
        }
        _enumerator.Dispose();
    }
}
