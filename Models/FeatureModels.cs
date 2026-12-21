namespace AudioRouter.Models;

/// <summary>"This app always plays on that device": re-applied whenever the app opens audio (while AudioRouter runs).</summary>
public sealed class RememberedRoute
{
    public string ExePath { get; set; } = "";
    public string AppName { get; set; } = "";
    public string DeviceId { get; set; } = "";
    /// <summary>Kept so the route can be re-matched by name if Windows gives the device a new id.</summary>
    public string DeviceName { get; set; } = "";
    /// <summary>App volume 0-100 to restore when the app opens audio; null = leave it alone.</summary>
    public double? Volume { get; set; }

    /// <summary>"always plays on Headphones at 40% volume" for the Applications tab.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (DeviceId.Length > 0) parts.Add("always plays on " + (DeviceName.Length > 0 ? DeviceName : "its chosen device"));
            if (Volume is double v) parts.Add((parts.Count == 0 ? "always starts at " : "at ") + $"{v:0}% volume");
            return string.Join(" ", parts);
        }
    }

    public RememberedRoute Clone() => (RememberedRoute)MemberwiseClone();
}

/// <summary>One running mirror, as saved in a scene.</summary>
public sealed class SceneMirror
{
    public string SourceId { get; set; } = "";
    public string SourceName { get; set; } = "";
    public List<string> TargetIds { get; set; } = new();
    public List<string> TargetNames { get; set; } = new();
    public int BufferMs { get; set; } = 50;
    public Dictionary<string, int> Delays { get; set; } = new();
}

/// <summary>A saved whole setup: default devices, app routes and mirrors.</summary>
public sealed class Scene : ObservableObject
{
    private string _name = "New scene";
    private bool _isActive;

    public string Name { get => _name; set { if (Set(ref _name, value)) Raise(nameof(Summary)); } }
    public string DefaultOutputId { get; set; } = "";
    public string DefaultOutputName { get; set; } = "";
    public string DefaultInputId { get; set; } = "";
    public string DefaultInputName { get; set; } = "";
    public List<RememberedRoute> Routes { get; set; } = new();
    public List<SceneMirror> Mirrors { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (DefaultOutputName.Length > 0) parts.Add("Output: " + DefaultOutputName);
            if (DefaultInputName.Length > 0) parts.Add("Mic: " + DefaultInputName);
            parts.Add(Routes.Count == 1 ? "1 app route" : $"{Routes.Count} app routes");
            parts.Add(Mirrors.Count == 1 ? "1 mirror" : $"{Mirrors.Count} mirrors");
            return string.Join("  ·  ", parts);
        }
    }

    public void Touch() => Raise(nameof(Summary));
}

/// <summary>Speaker positions of the Surround tab, in display order.</summary>
public enum SurroundPosition { FrontLeft, FrontRight, Center, Subwoofer, RearLeft, RearRight, SideLeft, SideRight }

/// <summary>Which speaker(s) of the assigned device play a surround position.</summary>
public enum SurroundSide { Left, Right, Both }

/// <summary>One surround position and the device (and side of it) that plays it.</summary>
public sealed class SurroundAssignment : ObservableObject
{
    private string _deviceId = "";
    private SurroundSide _side;
    private int _delayMs;
    private int _gain = 100;

    public SurroundPosition Position { get; set; }

    /// <summary>"" = not used.</summary>
    public string DeviceId { get => _deviceId; set => Set(ref _deviceId, value ?? ""); }
    public string DeviceName { get; set; } = "";
    public SurroundSide Side { get => _side; set => Set(ref _side, value); }
    public int DelayMs { get => _delayMs; set => Set(ref _delayMs, Math.Clamp(value, 0, 500)); }
    public int GainPercent { get => _gain; set => Set(ref _gain, Math.Clamp(value, 0, 150)); }

    [System.Text.Json.Serialization.JsonIgnore]
    public string PositionName => Position switch
    {
        SurroundPosition.FrontLeft => "Front left",
        SurroundPosition.FrontRight => "Front right",
        SurroundPosition.Center => "Center",
        SurroundPosition.Subwoofer => "Subwoofer",
        SurroundPosition.RearLeft => "Rear left",
        SurroundPosition.RearRight => "Rear right",
        SurroundPosition.SideLeft => "Side left",
        _ => "Side right"
    };

    public static SurroundSide DefaultSide(SurroundPosition p) => p switch
    {
        SurroundPosition.FrontLeft or SurroundPosition.RearLeft or SurroundPosition.SideLeft => SurroundSide.Left,
        SurroundPosition.FrontRight or SurroundPosition.RearRight or SurroundPosition.SideRight => SurroundSide.Right,
        _ => SurroundSide.Both
    };
}

public sealed class SurroundConfig
{
    public string SourceId { get; set; } = "";
    public string SourceName { get; set; } = "";
    public bool Upmix { get; set; } = true;
    public int BufferMs { get; set; } = 50;
    public List<SurroundAssignment> Assignments { get; set; } = new();
}
