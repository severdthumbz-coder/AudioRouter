using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AudioRouter.Core.AudioEngine;

/// <summary>Adapts any float sample source to an endpoint's shared-mode mix format (rate + channel count).</summary>
public static class OutputChain
{
    public static IWaveProvider ForDevice(ISampleProvider source, MMDevice device)
    {
        var mix = device.AudioClient.MixFormat;
        ISampleProvider sp = source;

        if (sp.WaveFormat.SampleRate != mix.SampleRate)
            sp = new WdlResamplingSampleProvider(sp, mix.SampleRate);

        int inCh = sp.WaveFormat.Channels, outCh = mix.Channels;
        if (inCh != outCh)
        {
            if (inCh == 2 && outCh == 1)
            {
                sp = new StereoToMonoSampleProvider(sp) { LeftVolume = 0.5f, RightVolume = 0.5f };
            }
            else
            {
                // mono -> N : duplicate; stereo -> N>2 : map L/R onto the first two channels.
                var mux = new MultiplexingSampleProvider(new[] { sp }, outCh);
                if (inCh == 1) for (int o = 0; o < outCh; o++) mux.ConnectInputToOutput(0, o);
                else { mux.ConnectInputToOutput(0, 0); if (outCh > 1) mux.ConnectInputToOutput(1, 1); }
                sp = mux;
            }
        }
        return sp.ToWaveProvider();
    }
}
