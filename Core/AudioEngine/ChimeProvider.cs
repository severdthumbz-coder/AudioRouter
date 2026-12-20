using NAudio.Wave;

namespace AudioRouter.Core.AudioEngine;

/// <summary>Synthesised test chime: LEFT note, RIGHT note, then CENTER (both channels). 44.1 kHz stereo float.</summary>
public sealed class ChimeProvider : ISampleProvider
{
    private const int Rate = 44100;
    private const double SegmentSeconds = 0.55;
    private static readonly double[] Freqs = { 880.0, 1174.66, 1318.51 };
    private readonly long _segLen = (long)(Rate * SegmentSeconds);
    private long _pos;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);

    public int Read(float[] buffer, int offset, int count)
    {
        long total = _segLen * 3;
        int written = 0;
        while (written + 1 < count && _pos < total)
        {
            int seg = (int)(_pos / _segLen);
            double t = (_pos % _segLen) / (double)Rate;
            double f = Freqs[seg];
            double env = Math.Min(1.0, t / 0.008) * Math.Exp(-t * 5.5);
            double s = (Math.Sin(2 * Math.PI * f * t) + 0.25 * Math.Sin(4 * Math.PI * f * t)) * env * 0.28;
            buffer[offset + written++] = seg == 1 ? 0f : (float)s;   // left
            buffer[offset + written++] = seg == 0 ? 0f : (float)s;   // right
            _pos++;
        }
        return written;
    }
}
