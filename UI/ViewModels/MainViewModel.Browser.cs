using System.ComponentModel;
using System.Windows.Threading;
using AudioRouter.Core.AudioEngine;
using AudioRouter.Core.BrowserBridge;
using AudioRouter.Core.Routing;
using AudioRouter.Models;

namespace AudioRouter.UI.ViewModels;

/// <summary>Browser tab: tabs reported by the companion extension and Windows media sessions.</summary>
public sealed partial class MainViewModel
{
    // ---- browser ----------------------------------------------------------------------------------------

    private void SyncBrowser()
    {
        if (Bridge == null) return;
        _syncingTabs = true;
        try
        {
            var incoming = Bridge.Tabs;
            string K(string c, int t) => c + ":" + t;
            var keys = incoming.Select(t => K(t.ConnectionId, t.TabId)).ToHashSet();
            foreach (var gone in BrowserTabs.Where(t => !keys.Contains(K(t.ConnectionId, t.TabId))).ToList()) BrowserTabs.Remove(gone);

            foreach (var t in incoming)
            {
                var item = BrowserTabs.FirstOrDefault(x => x.ConnectionId == t.ConnectionId && x.TabId == t.TabId);
                if (item == null)
                {
                    item = new BrowserTabItem { ConnectionId = t.ConnectionId, TabId = t.TabId, Browser = t.Browser };
                    item.PropertyChanged += OnTabPropertyChanged;
                    BrowserTabs.Add(item);
                }
                item.Title = t.Title; item.Audible = t.Audible; item.Muted = t.Muted; item.Captured = t.Captured; item.Sink = t.Sink;
            }

            var sinks = Bridge.Sinks;
            foreach (var s in BrowserSinks.Where(s => !sinks.Contains(s)).ToList()) BrowserSinks.Remove(s);
            foreach (var s in sinks) if (!BrowserSinks.Contains(s)) BrowserSinks.Add(s);
        }
        finally { _syncingTabs = false; }
        Raise(nameof(BridgeStatus));
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncingTabs || e.PropertyName != nameof(BrowserTabItem.Sink)) return;
        if (sender is BrowserTabItem t && t.Captured && !string.IsNullOrEmpty(t.Sink) && Bridge != null)
            _ = Bridge.SetTabSink(t.ConnectionId, t.TabId, t.Sink);
    }

    private async Task RefreshMedia()
    {
        if (_mediaBusy || _disposed) return;
        _mediaBusy = true;
        try
        {
            var list = await MediaSessionReader.ReadAsync();
            MediaSessions.Clear();
            foreach (var m in list) MediaSessions.Add(m);
        }
        catch { }
        finally { _mediaBusy = false; }
    }
}
