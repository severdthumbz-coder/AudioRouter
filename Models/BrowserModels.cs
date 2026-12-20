namespace AudioRouter.Models;

/// <summary>A browser tab reported by the companion extension.</summary>
public sealed class BrowserTabItem : ObservableObject
{
    private string _title = "";
    private bool _audible;
    private bool _muted;
    private bool _captured;
    private string _sink = "";

    public string ConnectionId { get; init; } = "";
    public string Browser { get; init; } = "";
    public int TabId { get; init; }

    public string Title { get => _title; set => Set(ref _title, value); }
    public bool Audible { get => _audible; set => Set(ref _audible, value); }
    public bool Muted { get => _muted; set => Set(ref _muted, value); }
    /// <summary>True when the extension captured this tab and replays it through its own sink.</summary>
    public bool Captured { get => _captured; set => Set(ref _captured, value); }
    public string Sink { get => _sink; set => Set(ref _sink, value); }
}

/// <summary>A System Media Transport Controls session (Edge/Chrome publish one per media-playing tab).</summary>
public sealed class MediaSessionItem
{
    public string AppId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Status { get; init; } = "";
}
