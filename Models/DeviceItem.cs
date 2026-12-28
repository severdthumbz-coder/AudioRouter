namespace AudioRouter.Models;

/// <summary>One active render endpoint (speakers, headphones, HDMI, Bluetooth, virtual cable...).</summary>
public sealed class DeviceItem : ObservableObject
{
    private string _name = "";
    private double _volume;
    private bool _muted;
    private bool _isDefault;
    private double _peak;
    private bool _isMirrorTarget;
    private bool _updating;
    private long _userAt = long.MinValue / 2;   // Environment.TickCount64 of the last change the user made here

    /// <summary>True for 1.5 s after the user moved a slider or toggled mute, so engine polling doesn't yank it back.</summary>
    public bool UserIsAdjusting => Environment.TickCount64 - _userAt < 1500;
    private void MarkUser() => _userAt = Environment.TickCount64;
    private double _balance;
    private bool _hasBalance;
    private int _mirrorDelayMs;

    public string Id { get; init; } = "";

    public string Name { get => _name; set => Set(ref _name, value); }
    /// <summary>What screen readers announce for a dropdown entry.</summary>
    public override string ToString() => Name;
    public bool IsDefault { get => _isDefault; set => Set(ref _isDefault, value); }
    public double Peak { get => _peak; set => Set(ref _peak, value); }

    /// <summary>Checked in the Mirror panel as an extra playback target.</summary>
    public bool IsMirrorTarget { get => _isMirrorTarget; set => Set(ref _isMirrorTarget, value); }

    private bool _isMirrorSource;
    /// <summary>Selected as the Mirror source, so it can't also be a target.</summary>
    public bool IsMirrorSource
    {
        get => _isMirrorSource;
        set { if (Set(ref _isMirrorSource, value) && value) IsMirrorTarget = false; }
    }

    /// <summary>0..100. Writes to the endpoint only when changed by the user.</summary>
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

    /// <summary>-100 (left only) .. 0 (centered) .. +100 (right only). Stereo or wider devices only.</summary>
    public double Balance
    {
        get => _balance;
        set { if (Set(ref _balance, value) && !_updating) { MarkUser(); UserBalanceChanged?.Invoke(this); } }
    }
    public bool HasBalance { get => _hasBalance; set => Set(ref _hasBalance, value); }

    /// <summary>Extra delay (ms) when this device is a mirror target, to line it up with slower devices.</summary>
    public int MirrorDelayMs
    {
        get => _mirrorDelayMs;
        set { if (Set(ref _mirrorDelayMs, Math.Clamp(value, 0, 500)) && !_updating) UserMirrorDelayChanged?.Invoke(this); }
    }

    public event Action<DeviceItem>? UserBalanceChanged;
    public event Action<DeviceItem>? UserMirrorDelayChanged;
    public event Action<DeviceItem>? UserVolumeChanged;
    public event Action<DeviceItem>? UserMuteChanged;

    /// <summary>Update from the engine without echoing back to the endpoint.</summary>
    public void SetFromEngine(double volume, bool muted, double? balance = null)
    {
        _updating = true;
        try
        {
            HasBalance = balance != null;
            if (UserIsAdjusting) return;   // the user is dragging: their value wins
            Volume = volume; IsMuted = muted;
            if (balance != null) Balance = balance.Value;
        }
        finally { _updating = false; }
    }

    public void SetMirrorDelaySilently(int ms)
    {
        _updating = true;
        try { MirrorDelayMs = ms; } finally { _updating = false; }
    }
}

/// <summary>Entry of the "Target Output Device" dropdowns. Id == "" means "System default".</summary>
public sealed record DeviceChoice(string Id, string Name)
{
    public override string ToString() => Name;
}
