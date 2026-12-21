using System.ComponentModel;
using System.Windows.Threading;
using AudioRouter.Core.AudioEngine;
using AudioRouter.Core.BrowserBridge;
using AudioRouter.Core.Routing;
using AudioRouter.Models;

namespace AudioRouter.UI.ViewModels;

/// <summary>Channel test tab: play chosen speaker channels of one device.</summary>
public sealed partial class MainViewModel
{
    // ---- channel test -------------------------------------------------------------------------------

    /// <summary>Index of the Channel test tab in MainWindow.xaml.</summary>
    public const int ChannelTestTab = TabChannel;

    private void LoadChannels()
    {
        _channelRun++;
        TestChannels.Clear();
        if (ChannelTestDevice == null) { ChannelLayoutText = "No output device."; return; }

        var layout = Tester.GetLayout(ChannelTestDevice.Id);
        foreach (var c in layout)
            TestChannels.Add(new ChannelItem { Index = c.Index, Name = c.Name, Short = c.Short, IsLfe = c.IsLfe, IsSelected = true });

        ChannelLayoutText = layout.Count switch
        {
            0 => "Could not read this device's channels.",
            1 => "Mono (1 channel)",
            2 => "Stereo (2 channels). Center plays on both speakers at once (phantom center).",
            6 => "5.1 surround (6 channels)",
            8 => "7.1 surround (8 channels)",
            var n => $"{n} channels"
        };
    }

    private void ApplyChannelPreset(string preset)
    {
        bool hasCenter = TestChannels.Any(c => c.Short == "C");
        foreach (var c in TestChannels)
        {
            c.IsSelected = preset switch
            {
                "Left" => c.Short is "FL" or "M",
                "Right" => c.Short is "FR" or "M",
                // a real center speaker if there is one, otherwise both front speakers (phantom center)
                "Center" => hasCenter ? c.Short is "C" : c.Short is "FL" or "FR" or "M",
                "All" => true,
                _ => false
            };
        }
    }

    private void PlayChannels(bool oneByOne)
    {
        var device = ChannelTestDevice;
        var picked = TestChannels.Where(c => c.IsSelected).ToList();
        if (device == null) { ChannelStatus = "Choose a device first."; return; }
        if (picked.Count == 0) { ChannelStatus = "Tick at least one channel (or use a preset)."; return; }

        int run = ++_channelRun;
        foreach (var c in TestChannels) c.IsPlaying = false;

        void OnChannel(int ch) => _ui.InvokeAsync(() =>
        {
            if (run != _channelRun) return;
            if (ch < 0)
            {
                foreach (var c in TestChannels) c.IsPlaying = false;
                ChannelStatus = "Channel test finished.";
                return;
            }
            foreach (var c in TestChannels) c.IsPlaying = oneByOne ? c.Index == ch : c.IsSelected;
            var now = TestChannels.FirstOrDefault(c => c.Index == ch);
            ChannelStatus = oneByOne && now != null ? $"Now playing: {now.Name}" : $"Playing {picked.Count} channel(s) together";
        });

        bool ok = Tester.PlayChannels(device.Id, picked.Select(c => c.Index), oneByOne, ChannelRepeat,
                                      (TestSignal)SelectedSignal, ChannelLevel / 100.0, OnChannel);
        if (!ok) { ChannelStatus = "Could not start playback on that device."; return; }
        if (!oneByOne)
        {
            foreach (var c in picked) c.IsPlaying = true;
            ChannelStatus = "Playing together: " + string.Join(" + ", picked.Select(c => c.Short));
        }
        else ChannelStatus = "Playing each channel in turn...";
        StatusText = $"Channel test on {device.Name}.";
    }
}
