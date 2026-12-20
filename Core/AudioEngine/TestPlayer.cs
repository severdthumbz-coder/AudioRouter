using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioRouter.Core.AudioEngine;

/// <summary>Plays the built-in chime (or a chosen .wav/.mp3) to one device or a group of devices.</summary>
public sealed class TestPlayer : IDisposable
{
    private sealed class Playback : IDisposable
    {
        public WasapiOut? Out;
        public MMDevice? Device;
        public IDisposable? Source;
        public void Dispose()
        {
            try { Out?.Stop(); } catch { }
            try { Out?.Dispose(); } catch { }
            try { Source?.Dispose(); } catch { }
            try { Device?.Dispose(); } catch { }
        }
    }

    private readonly DeviceService _devices;
    private readonly List<Playback> _active = new();

    public TestPlayer(DeviceService devices) => _devices = devices;

    /// <summary>Plays to every id ("" resolves to the current default). Returns the number of devices that started.</summary>
    public int Play(IEnumerable<string> deviceIds, string? filePath)
    {
        Stop();
        int started = 0;
        foreach (var raw in deviceIds.Distinct())
        {
            string id = string.IsNullOrEmpty(raw) ? _devices.GetDefaultId() : raw;
            if (string.IsNullOrEmpty(id)) continue;

            var pb = new Playback();
            try
            {
                pb.Device = _devices.OpenDevice(id);
                ISampleProvider src;
                if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                {
                    var reader = new AudioFileReader(filePath);   // wav/mp3/etc. via Media Foundation
                    pb.Source = reader;
                    src = reader;
                }
                else src = new ChimeProvider();

                pb.Out = new WasapiOut(pb.Device, AudioClientShareMode.Shared, true, 80);
                pb.Out.Init(OutputChain.ForDevice(src, pb.Device));
                pb.Out.PlaybackStopped += (_, _) => Finish(pb);
                pb.Out.Play();
                _active.Add(pb);
                started++;
            }
            catch { pb.Dispose(); }
        }
        return started;
    }

    private void Finish(Playback pb)
    {
        lock (_active) { _active.Remove(pb); }
        pb.Dispose();
    }

    public void Stop()
    {
        Playback[] copy;
        lock (_active) { copy = _active.ToArray(); _active.Clear(); }
        foreach (var p in copy) p.Dispose();
    }

    public void Dispose() => Stop();
}
