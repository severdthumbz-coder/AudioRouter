using System.Reflection;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace AudioRouter.Core.AudioEngine;

/// <summary>One speaker position of a device's mix format (index = interleaved channel number).</summary>
public sealed record SpeakerChannel(int Index, string Name, string Short, bool IsLfe);

/// <summary>Reads which speakers a device has from its shared-mode mix format (WAVEFORMATEXTENSIBLE channel mask).</summary>
public static class SpeakerLayout
{
    // KSAUDIO_SPEAKER_* bits, in the order channels are interleaved.
    private static readonly (int Bit, string Name, string Short)[] Bits =
    {
        (0x1, "Front left", "FL"), (0x2, "Front right", "FR"), (0x4, "Center", "C"), (0x8, "Subwoofer (LFE)", "LFE"),
        (0x10, "Rear left", "RL"), (0x20, "Rear right", "RR"), (0x40, "Front left of center", "FLC"),
        (0x80, "Front right of center", "FRC"), (0x100, "Rear center", "RC"), (0x200, "Side left", "SL"),
        (0x400, "Side right", "SR"), (0x800, "Top center", "TC"), (0x1000, "Top front left", "TFL"),
        (0x2000, "Top front center", "TFC"), (0x4000, "Top front right", "TFR"), (0x8000, "Top rear left", "TRL"),
        (0x10000, "Top rear center", "TRC"), (0x20000, "Top rear right", "TRR"),
    };

    public static IReadOnlyList<SpeakerChannel> From(WaveFormat mix)
    {
        int channels = mix.Channels;
        int mask = ReadMask(mix);
        if (mask == 0) mask = DefaultMask(channels);

        var list = new List<SpeakerChannel>();
        foreach (var (bit, name, sh) in Bits)
        {
            if (list.Count == channels) break;
            if ((mask & bit) != 0) list.Add(new SpeakerChannel(list.Count, name, sh, bit == 0x8));
        }
        while (list.Count < channels) list.Add(new SpeakerChannel(list.Count, $"Channel {list.Count + 1}", $"Ch{list.Count + 1}", false));

        if (channels == 1) list[0] = new SpeakerChannel(0, "Mono", "M", false);
        return list;
    }

    private static int ReadMask(WaveFormat mix)
    {
        if (mix is not WaveFormatExtensible) return 0;
        try
        {
            var f = typeof(WaveFormatExtensible).GetField("dwChannelMask", BindingFlags.Instance | BindingFlags.NonPublic);
            return f?.GetValue(mix) is int m ? m : 0;
        }
        catch { return 0; }
    }

    private static int DefaultMask(int channels) => channels switch
    {
        1 => 0x4, 2 => 0x3, 3 => 0x7, 4 => 0x33, 5 => 0x37, 6 => 0x3F, 7 => 0x13F, 8 => 0x63F,
        _ => (int)((1L << Math.Min(channels, 18)) - 1)
    };
}

public enum TestSignal { Chime, Tone, PinkNoise }

/// <summary>
/// Generates a test signal directly in the device's mix format, so each speaker can be addressed on its own.
/// Together: every selected channel plays at once. One by one: each selected channel plays in turn.
/// The subwoofer (LFE) channel always gets a low 60 Hz tone, because subwoofers filter out higher notes.
/// </summary>
public sealed class ChannelTestProvider : IWaveProvider
{
    private const double SegmentSeconds = 1.1, TogetherSeconds = 3.3;

    private readonly int _rate, _channels;
    private readonly int[] _selected;
    private readonly bool[] _lfe;
    private readonly bool _sequence, _repeat;
    private readonly TestSignal _signal;
    private readonly float _level;
    private readonly long _segLen, _total;
    private readonly Random _rng = new();
    private readonly double[] _pink = new double[7];
    private long _pos;
    private int _lastReported = int.MinValue;

    /// <summary>Raised on the audio thread: one-by-one mode, the channel index now sounding; both modes, -1 when finished.</summary>
    public event Action<int>? ChannelChanged;

    public WaveFormat WaveFormat { get; }

    public ChannelTestProvider(WaveFormat mix, IReadOnlyList<SpeakerChannel> layout, IEnumerable<int> selected,
                               bool oneByOne, bool repeat, TestSignal signal, double level)
    {
        bool float32 = mix.BitsPerSample == 32 &&
                       (mix.Encoding == WaveFormatEncoding.IeeeFloat || mix is WaveFormatExtensible);
        WaveFormat = float32 ? mix : WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels);
        _rate = mix.SampleRate;
        _channels = mix.Channels;
        _selected = selected.Where(i => i >= 0 && i < _channels).Distinct().OrderBy(i => i).ToArray();
        _lfe = new bool[_channels];
        foreach (var c in layout) if (c.Index < _channels) _lfe[c.Index] = c.IsLfe;
        _sequence = oneByOne;
        _repeat = repeat;
        _signal = signal;
        _level = (float)Math.Clamp(level, 0, 1);
        _segLen = (long)(_rate * (oneByOne ? SegmentSeconds : TogetherSeconds));
        _total = oneByOne ? _segLen * Math.Max(1, _selected.Length) : _segLen;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (_selected.Length == 0) return 0;
        var span = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count - count % (4 * _channels)));
        int frames = span.Length / _channels, written = 0;

        for (int fr = 0; fr < frames; fr++)
        {
            if (_pos >= _total)
            {
                if (!_repeat) break;
                _pos = 0;
            }
            int seg = (int)(_pos / _segLen);
            double t = (_pos % _segLen) / (double)_rate;
            int active = _sequence ? _selected[seg] : -1;
            if (_sequence) Report(active);

            double main = Sample(t, low: false), low = Sample(t, low: true);
            var frame = span.Slice(fr * _channels, _channels);
            frame.Clear();
            if (_sequence) frame[active] = (float)((_lfe[active] ? low : main) * _level);
            else foreach (int ch in _selected) frame[ch] = (float)((_lfe[ch] ? low : main) * _level);

            _pos++;
            written++;
        }
        if (written == 0) Report(-1);
        return written * _channels * 4;
    }

    private void Report(int ch)
    {
        if (ch == _lastReported) return;
        _lastReported = ch;
        try { ChannelChanged?.Invoke(ch); } catch { }
    }

    /// <summary>Mono test signal at time t within the current segment, roughly -10 dBFS peak before the level.</summary>
    private double Sample(double t, bool low)
    {
        double segSeconds = _segLen / (double)_rate;
        double fade = Math.Min(1.0, t / 0.01) * Math.Min(1.0, (segSeconds - t) / 0.03);   // no clicks
        if (low) return Math.Sin(2 * Math.PI * 60 * t) * 0.3 * fade;

        switch (_signal)
        {
            case TestSignal.Tone:
                return Math.Sin(2 * Math.PI * 440 * t) * 0.3 * fade;
            case TestSignal.PinkNoise:
                return Math.Clamp(Pink() * 0.75, -0.9, 0.9) * fade;
            default:
            {
                // repeating chime every 0.55 s
                double p = t % 0.55;
                double env = Math.Min(1.0, p / 0.008) * Math.Exp(-p * 5.5);
                return (Math.Sin(2 * Math.PI * 1046.5 * p) + 0.25 * Math.Sin(4 * Math.PI * 1046.5 * p)) * env * 0.32 * fade;
            }
        }
    }

    // Paul Kellet's economy pink-noise filter.
    private double Pink()
    {
        double w = _rng.NextDouble() * 2 - 1;
        _pink[0] = 0.99886 * _pink[0] + w * 0.0555179;
        _pink[1] = 0.99332 * _pink[1] + w * 0.0750759;
        _pink[2] = 0.96900 * _pink[2] + w * 0.1538520;
        _pink[3] = 0.86650 * _pink[3] + w * 0.3104856;
        _pink[4] = 0.55000 * _pink[4] + w * 0.5329522;
        _pink[5] = -0.7616 * _pink[5] - w * 0.0168980;
        double v = _pink[0] + _pink[1] + _pink[2] + _pink[3] + _pink[4] + _pink[5] + _pink[6] + w * 0.5362;
        _pink[6] = w * 0.115926;
        return v * 0.11;
    }
}
