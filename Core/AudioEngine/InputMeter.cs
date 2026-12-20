using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioRouter.Core.AudioEngine;

/// <summary>
/// Windows only reports a microphone's level while something is recording from it, so while the Microphones tab
/// is open each input gets a silent capture stream (data is thrown away). Windows may show its "microphone in use"
/// indicator during that time; it disappears when the tab is left.
/// </summary>
public sealed class InputMeter : IDisposable
{
    private readonly DeviceService _devices;
    private readonly Dictionary<string, (MMDevice Device, WasapiCapture Capture)> _open = new();

    public InputMeter(DeviceService devices) => _devices = devices;

    public bool Running { get; private set; }

    public void Start(IEnumerable<string> ids)
    {
        Running = true;
        var want = ids.ToHashSet();
        foreach (var id in _open.Keys.Where(k => !want.Contains(k)).ToList()) Close(id);
        foreach (var id in want.Where(i => !_open.ContainsKey(i)))
        {
            MMDevice? d = null;
            try
            {
                d = _devices.OpenDevice(id);
                var c = new WasapiCapture(d, true, 100);
                c.DataAvailable += (_, _) => { };
                c.StartRecording();
                _open[id] = (d, c);
            }
            catch { try { d?.Dispose(); } catch { } }
        }
    }

    public void Stop()
    {
        Running = false;
        foreach (var id in _open.Keys.ToList()) Close(id);
    }

    private void Close(string id)
    {
        if (!_open.Remove(id, out var x)) return;
        try { x.Capture.StopRecording(); } catch { }
        try { x.Capture.Dispose(); } catch { }
        try { x.Device.Dispose(); } catch { }
    }

    public void Dispose() => Stop();
}
