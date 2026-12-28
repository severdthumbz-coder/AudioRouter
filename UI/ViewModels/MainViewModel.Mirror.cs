using System.ComponentModel;
using System.Windows.Threading;
using AudioRouter.Core.AudioEngine;
using AudioRouter.Core.BrowserBridge;
using AudioRouter.Core.Routing;
using AudioRouter.Models;

namespace AudioRouter.UI.ViewModels;

/// <summary>Mirror tab: start/stop mirroring the selected source to the ticked devices.</summary>
public sealed partial class MainViewModel
{
    // ---- mirror -------------------------------------------------------------------------------------

    private void RaiseMirrorState() { Raise(nameof(IsMirrorRunning)); Raise(nameof(MirrorNeedsStart)); }

    private void StartMirror()
    {
        if (MirrorSource == null) { MirrorStatus = "Choose a source device."; return; }
        var targets = DeviceList.Where(d => d.IsMirrorTarget && d.Id != MirrorSource.Id).Select(d => d.Id).ToList();
        Mirror.StartOrUpdate(MirrorSource.Id, targets, SelectedBuffer, MirrorDelays());
        RaiseMirrorState();
    }
}
