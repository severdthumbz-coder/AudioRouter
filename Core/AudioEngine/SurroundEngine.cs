using AudioRouter.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioRouter.Core.AudioEngine;

/// <summary>What one surround position is sent to.</summary>
public sealed record SurroundFeed(SurroundPosition Position, string TargetId, SurroundSide Side, int DelayMs, int GainPercent);

/// <summary>
/// Builds a surround system out of several separate devices. Everything playing on the SOURCE device is captured
/// (WASAPI loopback), split into speaker positions (front, center, subwoofer, rear, side) and each position is
/// played on the device and side the user picked, with its own delay and level.
/// A stereo source can be upmixed: center = L+R, subwoofer = low-passed L+R, rear/side = the L-R difference
/// (the "ambience" part of a stereo mix). The source device keeps playing normally, so it usually acts as the fronts.
/// </summary>
public sealed class SurroundEngine : IDisposable
{
    private const int Positions = 8;

    private sealed class Feed
    {
        public int Pos;
        public SurroundSide Side;
        public float Gain;
        public float[] Ring = new float[1];
        public int RingPos;
    }

    private sealed class Output
    {
        public string Id = "";
        public MMDevice Device = null!;
        public BufferedWaveProvider Buffer = null!;
        public DriftCompensator Comp = null!;
        public WasapiOut Out = null!;
        public Feed[] Feeds = Array.Empty<Feed>();
        public float[] Mix = Array.Empty<float>();
        public byte[] Bytes = Array.Empty<byte>();
    }

    private readonly DeviceService _devices;
    private MMDevice? _srcDevice;
    private WasapiLoopbackCapture? _capture;
    private volatile Output[] _outputs = Array.Empty<Output>();
    private int _channels, _bufferMs, _bytesPerMs;
    private bool _upmix;
    private readonly int[] _map = Enumerable.Repeat(-1, 18).ToArray();   // speaker short-name slot -> source channel
    private float[] _virtual = Array.Empty<float>();
    private float _lfeState, _lfeA;
    private readonly byte[] _discard = new byte[64 * 1024];

    public string SourceId { get; private set; } = "";
    public int SourceChannels => _channels;
    public IReadOnlyList<string> TargetIds => _outputs.Select(o => o.Id).ToList();

    /// <summary>Raised (any thread) when capture or a target dies.</summary>
    public event Action<string>? Faulted;
    /// <summary>Raised (any thread) when the loopback capture stopped with an error: surround is silent now.</summary>
    public event Action? CaptureLost;

    /// <summary>Average queued audio per speaker device (ms) and the total number of dropouts since start.</summary>
    public (int LatencyMs, long Dropouts) Health
    {
        get
        {
            var outs = _outputs;
            if (outs.Length == 0) return (0, 0);
            return ((int)outs.Average(o => o.Buffer.BufferedBytes / (double)_bytesPerMs), outs.Sum(o => o.Comp.Underruns));
        }
    }

    public SurroundEngine(DeviceService devices) => _devices = devices;

    public void Start(string sourceId, bool upmix, int bufferMs, IEnumerable<SurroundFeed> feeds)
    {
        SourceId = sourceId;
        _upmix = upmix;
        _bufferMs = Math.Clamp(bufferMs, 10, 500);

        _srcDevice = _devices.OpenDevice(sourceId);
        _capture = new WasapiLoopbackCapture(_srcDevice);
        var cf = _capture.WaveFormat;
        if (cf.BitsPerSample != 32 || (cf.Encoding != WaveFormatEncoding.IeeeFloat && cf is not WaveFormatExtensible))
            throw new InvalidOperationException("the source device doesn't use a 32-bit float mix format");
        _channels = cf.Channels;
        _lfeA = (float)Math.Exp(-2 * Math.PI * 120.0 / cf.SampleRate);

        foreach (var c in SpeakerLayout.From(cf))
        {
            int slot = Slot(c.Short);
            if (slot >= 0 && _map[slot] < 0) _map[slot] = c.Index;
        }
        if (_channels == 1) _map[Slot("FL")] = _map[Slot("FR")] = 0;

        var stereo = WaveFormat.CreateIeeeFloatWaveFormat(cf.SampleRate, 2);
        _bytesPerMs = Math.Max(1, stereo.AverageBytesPerSecond / 1000);

        var outs = new List<Output>();
        foreach (var group in feeds.Where(f => f.TargetId.Length > 0 && f.TargetId != sourceId).GroupBy(f => f.TargetId))
        {
            var o = new Output { Id = group.Key };
            try
            {
                o.Device = _devices.OpenDevice(group.Key);
                o.Feeds = group.Select(f => new Feed
                {
                    Pos = (int)f.Position,
                    Side = f.Side,
                    Gain = Math.Clamp(f.GainPercent, 0, 150) / 100f,
                    Ring = new float[Math.Max(1, cf.SampleRate * Math.Clamp(f.DelayMs, 0, 500) / 1000)]
                }).ToArray();
                o.Buffer = new BufferedWaveProvider(stereo)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(Math.Max(300, _bufferMs * 6)),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true
                };
                o.Out = new WasapiOut(o.Device, AudioClientShareMode.Shared, true, _bufferMs);
                int targetBytes = _bufferMs * _bytesPerMs;
                o.Comp = new DriftCompensator(o.Buffer, () => targetBytes);
                o.Out.Init(OutputChain.ForDevice(o.Comp, o.Device));
                var captured = o;
                o.Out.PlaybackStopped += (_, e) => { if (e.Exception != null) Drop(captured, "a surround speaker stopped: " + e.Exception.Message); };
                outs.Add(o);
            }
            catch (Exception ex)
            {
                try { o.Out?.Dispose(); } catch { }
                try { o.Device?.Dispose(); } catch { }
                Faulted?.Invoke($"Could not open a surround device: {ex.Message}");
            }
        }
        _outputs = outs.ToArray();
        if (_outputs.Length == 0) throw new InvalidOperationException("no speaker positions are assigned to a device other than the source");

        _capture.DataAvailable += OnData;
        _capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception == null) return;
            Faulted?.Invoke("surround capture stopped: " + e.Exception.Message);
            CaptureLost?.Invoke();
        };
        foreach (var o in _outputs) o.Out.Play();
        _capture.StartRecording();
    }

    private static int Slot(string shortName) => shortName switch
    {
        "FL" => 0, "FR" => 1, "C" => 2, "LFE" => 3, "RL" => 4, "RR" => 5, "SL" => 6, "SR" => 7, _ => -1
    };

    private void OnData(object? sender, WaveInEventArgs e)
    {
        try
        {
            int frames = e.BytesRecorded / (4 * _channels);
            if (frames == 0) return;
            var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, frames * 4 * _channels));
            if (_virtual.Length < frames * Positions) _virtual = new float[frames * Positions];
            Split(src, frames);

            foreach (var o in _outputs)
            {
                if (o.Mix.Length < frames * 2) { o.Mix = new float[frames * 2]; o.Bytes = new byte[frames * 8]; }
                Array.Clear(o.Mix, 0, frames * 2);
                foreach (var f in o.Feeds)
                {
                    for (int i = 0; i < frames; i++)
                    {
                        float x = _virtual[i * Positions + f.Pos] * f.Gain;
                        // delay line: write now, read the sample from Ring.Length frames ago
                        float y = f.Ring[f.RingPos];
                        f.Ring[f.RingPos] = x;
                        if (++f.RingPos == f.Ring.Length) f.RingPos = 0;
                        if (f.Ring.Length == 1) y = x;
                        if (f.Side != SurroundSide.Right) o.Mix[i * 2] += y;
                        if (f.Side != SurroundSide.Left) o.Mix[i * 2 + 1] += y;
                    }
                }
                for (int i = 0; i < frames * 2; i++) o.Mix[i] = Math.Clamp(o.Mix[i], -1f, 1f);
                Buffer.BlockCopy(o.Mix, 0, o.Bytes, 0, frames * 8);
                o.Buffer.AddSamples(o.Bytes, 0, frames * 8);

                int target = _bufferMs * _bytesPerMs;
                int cap = target + (_bufferMs * 4 + 100) * _bytesPerMs;   // safety net; drift is handled by Comp
                int buffered = o.Buffer.BufferedBytes;
                if (buffered > cap) Discard(o.Buffer, (buffered - target) / 8 * 8);
            }
        }
        catch { }
    }

    /// <summary>Source frames -> 8 positions per frame (FL FR C LFE RL RR SL SR), upmixing what the source lacks.</summary>
    private void Split(ReadOnlySpan<float> src, int frames)
    {
        int fl = _map[0], fr = _map[1], c = _map[2], lfe = _map[3], rl = _map[4], rr = _map[5], sl = _map[6], sr = _map[7];
        for (int i = 0; i < frames; i++)
        {
            int b = i * _channels;
            float L = fl >= 0 ? src[b + fl] : 0, R = fr >= 0 ? src[b + fr] : 0;
            float mid = 0.5f * (L + R), side = 0.5f * (L - R);
            _lfeState = (1 - _lfeA) * mid + _lfeA * _lfeState;

            float rearL = rl >= 0 ? src[b + rl] : sl >= 0 ? src[b + sl] : _upmix ? side : 0;
            float rearR = rr >= 0 ? src[b + rr] : sr >= 0 ? src[b + sr] : _upmix ? -side : 0;
            float sideL = sl >= 0 ? src[b + sl] : rl >= 0 ? src[b + rl] : _upmix ? side : 0;
            float sideR = sr >= 0 ? src[b + sr] : rr >= 0 ? src[b + rr] : _upmix ? -side : 0;

            int v = i * Positions;
            _virtual[v + 0] = L;
            _virtual[v + 1] = R;
            _virtual[v + 2] = c >= 0 ? src[b + c] : _upmix ? mid : 0;
            _virtual[v + 3] = lfe >= 0 ? src[b + lfe] : _upmix ? _lfeState : 0;
            _virtual[v + 4] = rearL;
            _virtual[v + 5] = rearR;
            _virtual[v + 6] = sideL;
            _virtual[v + 7] = sideR;
        }
    }

    private void Discard(BufferedWaveProvider b, int bytes)
    {
        while (bytes > 0)
        {
            int n = b.Read(_discard, 0, Math.Min(bytes, _discard.Length));
            if (n <= 0) break;
            bytes -= n;
        }
    }

    private void Drop(Output o, string reason)
    {
        _outputs = _outputs.Where(x => x != o).ToArray();
        try { o.Out.Dispose(); } catch { }
        try { o.Device.Dispose(); } catch { }
        Faulted?.Invoke(reason);
    }

    public void Dispose()
    {
        try { if (_capture != null) { _capture.DataAvailable -= OnData; _capture.StopRecording(); } } catch { }
        foreach (var o in _outputs)
        {
            try { o.Out.Stop(); } catch { }
            try { o.Out.Dispose(); } catch { }
            try { o.Device.Dispose(); } catch { }
        }
        _outputs = Array.Empty<Output>();
        try { _capture?.Dispose(); } catch { }
        try { _srcDevice?.Dispose(); } catch { }
    }
}
