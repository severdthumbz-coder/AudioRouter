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
    private long _userAt = long.MinValue / 2;   // Environment.TickCount64 of the last change the user made here

    /// <summary>True for 1.5 s after the user moved a slider or toggled mute, so engine polling doesn't yank it back.</summary>
    public bool UserIsAdjusting => Environment.TickCount64 - _userAt < 1500;
    private void MarkUser() => _userAt = Environment.TickCount64;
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

    /// <summary>Windows says this session's stream is running (a paused or moved-away session is not).</summary>
    public bool IsPlaying { get; set; }

    private bool _isShown = true;
    /// <summary>False for a leftover session on a device the app has moved away from: its row is hidden.</summary>
    public bool IsShown { get => _isShown; set => Set(ref _isShown, value); }

    public string PidText => IsSystemSounds ? "system" : $"PID {Pid}";

    public double Volume
    {
        get => _volume;
        set { if (Set(ref _volume, value) && !_updating) { MarkUser(); UserVolumeChanged?.Invoke(this); } }
    }

    public bool IsMuted
    {
        get => _muted;
        set { if (Set(ref _muted, value) && !_updating) { MarkUser(); UserMuteChanged?.Invoke(this); } }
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
            if (!UserIsAdjusting) { Volume = volume; IsMuted = muted; }   // the user is dragging: their value wins
            if (targetId != null) TargetDeviceId = targetId;
            if (deviceName != null) DeviceName = deviceName;
        }
        finally { _updating = false; }
    }
}
