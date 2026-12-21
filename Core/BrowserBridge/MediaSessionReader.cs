using AudioRouter.Models;
using Windows.Media.Control;

namespace AudioRouter.Core.BrowserBridge;

/// <summary>
/// Reads System Media Transport Controls sessions. Chromium browsers publish media sessions (title / artist / state)
/// for playing tabs, which gives a human-readable "what is playing" list without any extension.
/// </summary>
public static class MediaSessionReader
{
    private static GlobalSystemMediaTransportControlsSessionManager? _manager;

    public static async Task<List<MediaSessionItem>> ReadAsync()
    {
        var result = new List<MediaSessionItem>();
        try
        {
            // One manager for the app's lifetime: RequestAsync is a cross-process call, too costly to repeat every refresh.
            var mgr = _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            foreach (var s in mgr.GetSessions())
            {
                string title = "", artist = "";
                try
                {
                    var props = await s.TryGetMediaPropertiesAsync();
                    title = props.Title ?? ""; artist = props.Artist ?? "";
                }
                catch { }
                result.Add(new MediaSessionItem
                {
                    AppId = s.SourceAppUserModelId,
                    Title = title,
                    Artist = artist,
                    Status = s.GetPlaybackInfo()?.PlaybackStatus.ToString() ?? ""
                });
            }
        }
        catch { _manager = null; /* SMTC unavailable (very old build / service not running); ask again next time */ }
        return result;
    }
}
