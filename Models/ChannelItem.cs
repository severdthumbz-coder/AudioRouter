namespace AudioRouter.Models;

/// <summary>One speaker channel of the device chosen on the Channel test tab.</summary>
public sealed class ChannelItem : ObservableObject
{
    private bool _isSelected, _isPlaying;

    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string Short { get; init; } = "";
    public bool IsLfe { get; init; }

    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    /// <summary>Lit while this channel is sounding.</summary>
    public bool IsPlaying { get => _isPlaying; set => Set(ref _isPlaying, value); }
}
