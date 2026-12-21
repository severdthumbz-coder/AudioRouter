using NAudio.Wave;

namespace AudioRouter.Core.AudioEngine;

/// <summary>
/// Plays the frames queued in a <see cref="BufferedWaveProvider"/> very slightly faster or slower (at most 0.2%)
/// so the queue stays near its target level. Two sound cards never run at exactly the same clock: without this a
/// target that runs fast keeps running dry (clicks) and one that runs slow keeps piling up latency.
/// Linear interpolation; a 0.2% speed change is far below what anyone can hear.
/// </summary>
public sealed class DriftCompensator : ISampleProvider
{
    private const double MaxDeviation = 0.002;

    private readonly BufferedWaveProvider _buffer;
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _bytesPerFrame;
    private readonly Func<int> _targetBytes;
    private readonly float[] _last;
    private float[] _in = Array.Empty<float>();
    private double _phase;
    private double _ratio = 1.0;
    private long _underruns;

    /// <param name="targetBytes">Queue level to aim for, in bytes (read on the audio thread, may change).</param>
    public DriftCompensator(BufferedWaveProvider buffer, Func<int> targetBytes)
    {
        if (buffer.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat || buffer.WaveFormat.BitsPerSample != 32)
            throw new ArgumentException("DriftCompensator needs a 32-bit float buffer.", nameof(buffer));
        _buffer = buffer;
        _source = buffer.ToSampleProvider();
        _channels = buffer.WaveFormat.Channels;
        _bytesPerFrame = buffer.WaveFormat.BlockAlign;
        _targetBytes = targetBytes;
        _last = new float[_channels];
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    /// <summary>How often the queue ran dry while audio was flowing (each one is an audible gap).</summary>
    public long Underruns => Interlocked.Read(ref _underruns);

    /// <summary>Current playback speed, 1.0 = exact.</summary>
    public double Ratio => _ratio;

    public int Read(float[] buffer, int offset, int count)
    {
        int outFrames = count / _channels;
        if (outFrames == 0) return 0;

        // Steer the speed by how far the queue is from its target, smoothed so it never wobbles audibly.
        int fill = _buffer.BufferedBytes;
        int target = Math.Max(_bytesPerFrame, _targetBytes());
        double error = (fill - target) / (double)target;
        double wanted = 1.0 + Math.Clamp(error * 0.004, -MaxDeviation, MaxDeviation);
        _ratio += 0.05 * (wanted - _ratio);

        double r = _ratio;
        int needed = (int)Math.Floor(_phase + (outFrames - 1) * r) + 1;
        int neededBytes = needed * _bytesPerFrame;
        if (fill > 0 && fill < neededBytes) Interlocked.Increment(ref _underruns);   // ran dry mid-stream

        int inSamples = needed * _channels;
        if (_in.Length < inSamples) _in = new float[inSamples];
        int got = _source.Read(_in, 0, inSamples);   // ReadFully pads with silence
        if (got < inSamples) Array.Clear(_in, got, inSamples - got);

        for (int j = 0; j < outFrames; j++)
        {
            double t = _phase + j * r;
            int idx = (int)t;
            float frac = (float)(t - idx);
            int bBase = idx * _channels;            // x[idx + 1] = _in[idx]
            int aBase = (idx - 1) * _channels;      // x[idx]     = _in[idx - 1], x[0] = _last
            int o = offset + j * _channels;
            for (int c = 0; c < _channels; c++)
            {
                float a = idx == 0 ? _last[c] : _in[aBase + c];
                float b = _in[bBase + c];
                buffer[o + c] = a + (b - a) * frac;
            }
        }

        Array.Copy(_in, (needed - 1) * _channels, _last, 0, _channels);
        _phase = Math.Max(0, _phase + outFrames * r - needed);
        return outFrames * _channels;
    }
}
