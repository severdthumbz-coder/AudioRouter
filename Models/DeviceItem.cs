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
    private double _balance;
    private bool _hasBalance;
    private int _mirrorDelayMs;

    public string Id { get; init; } = "";

    public string Name { get => _name; set => Set(ref _name, value); }
    public bool IsDefault { get => _isDefault; set => Set(ref _isDefault, value); }
    public double Peak { get => _peak; set => Set(ref _peak, value); }

    /// <summary>Checked in the Mirror panel as an extra playback target.</summary>
    public bool IsMirrorTarget { get => _isMirrorTarget; set => Set(ref _isMirrorTarget, value); }

    /// <summary>0..100. Writes to the endpoint only when changed by the user.</summary>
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

    /// <summary>-100 (left only) .. 0 (centered) .. +100 (right only). Stereo or wider devices only.</summary>
    public double Balance
    {
        get => _balance;
        set { if (Set(ref _balance, value) && !_updating) UserBalanceChanged?.Invoke(this); }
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
            Volume = volume; IsMuted = muted;
            HasBalance = balance != null;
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
