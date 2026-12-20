using System.Windows.Media;
using NAudio.CoreAudioApi;

namespace AudioRouter.Models;

/// <summary>One audio session (an app producing, or able to produce, sound on a device).</summary>
public sealed class SessionItem : ObservableObject
{
    private string _name = "";
    private double _volume;
    private bool _muted;
    private double _peak;
    private string _targetDeviceId = "";
    private bool _updating;
    private string _deviceName = "";

    public string Key { get; init; } = "";
    public uint Pid { get; init; }
    public string ExePath { get; init; } = "";
    public bool IsBrowser { get; init; }
    public bool IsSystemSounds { get; init; }
    public ImageSource? Icon { get; set; }

    /// <summary>Live COM handle, owned by the SessionService.</summary>
    public AudioSessionControl? Control { get; set; }
    public string SourceDeviceId { get; set; } = "";

    public string Name { get => _name; set => Set(ref _name, value); }
    public string DeviceName { get => _deviceName; set => Set(ref _deviceName, value); }
    public double Peak { get => _peak; set { if (Set(ref _peak, value)) Raise(nameof(IsMakingSound)); } }
    public bool IsMakingSound => _peak > 0.01;
    public string PidText => IsSystemSounds ? "system" : $"PID {Pid}";

    public double Volume
    {
        get => _volume;
        set { if (Set(ref _volume, value) && !_updating) UserVolumeChanged?.Invoke(this); }
    }

    public bool IsMuted
    {
        get => _muted;
        set { if (Set(ref _muted, value) && !_updating) UserMuteChanged?.Invoke(this); }
    }

    /// <summary>Selected route. "" = follow the system default.</summary>
    public string TargetDeviceId
    {
        get => _targetDeviceId;
        set
        {
            if (value == null) { Raise(); return; }   // ComboBox lost its item during a hot-plug rebuild: keep the real route
            if (Set(ref _targetDeviceId, value) && !_updating) UserRouteChanged?.Invoke(this);
        }
    }

    public event Action<SessionItem>? UserVolumeChanged;
    public event Action<SessionItem>? UserMuteChanged;
    public event Action<SessionItem>? UserRouteChanged;

    public void SetFromEngine(double volume, bool muted, string? targetId = null, string? deviceName = null)
    {
        _updating = true;
        try
        {
            Volume = volume; IsMuted = muted;
            if (targetId != null) TargetDeviceId = targetId;
            if (deviceName != null) DeviceName = deviceName;
        }
        finally { _updating = false; }
    }
}
