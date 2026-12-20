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

    public event Action<DeviceItem>? UserVolumeChanged;
    public event Action<DeviceItem>? UserMuteChanged;

    /// <summary>Update from the engine without echoing back to the endpoint.</summary>
    public void SetFromEngine(double volume, bool muted)
    {
        _updating = true;
        try { Volume = volume; IsMuted = muted; }
        finally { _updating = false; }
    }
}

/// <summary>Entry of the "Target Output Device" dropdowns. Id == "" means "System default".</summary>
public sealed record DeviceChoice(string Id, string Name)
{
    public override string ToString() => Name;
}
