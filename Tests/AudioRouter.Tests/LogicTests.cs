using AudioRouter.Core.AudioEngine;
using AudioRouter.Core.Routing;
using AudioRouter.Models;
using AudioRouter.UI;
using NAudio.Wave;

namespace AudioRouter.Tests;

public class RouteGraphTests
{
    private static (string, IEnumerable<string>) R(string s, params string[] t) => (s, t);

    [Fact]
    public void Direct_loop_is_found() =>
        Assert.True(RouteGraph.WouldLoop("B", new[] { "A" }, new[] { R("A", "B") }));

    [Fact]
    public void Loop_through_two_hops_is_found() =>
        Assert.True(RouteGraph.WouldLoop("C", new[] { "A" }, new[] { R("A", "B"), R("B", "C") }));

    [Fact]
    public void Separate_chains_are_fine() =>
        Assert.False(RouteGraph.WouldLoop("C", new[] { "D" }, new[] { R("A", "B") }));

    [Fact]
    public void Nothing_running_is_fine() =>
        Assert.False(RouteGraph.WouldLoop("A", new[] { "B", "C" }, Array.Empty<(string, IEnumerable<string>)>()));
}

public class HotkeyParseTests
{
    [Theory]
    [InlineData("Ctrl+Alt+M")]
    [InlineData("ctrl + shift + 5")]
    [InlineData("Win+F9")]
    public void Valid_shortcuts_parse(string text) => Assert.True(HotkeyService.TryParse(text, out _, out _));

    [Theory]
    [InlineData("M")]            // no modifier
    [InlineData("Shift+M")]      // Shift alone is too easy to hit
    [InlineData("Ctrl+Alt")]     // no key
    [InlineData("Ctrl+Banana")]
    public void Invalid_shortcuts_are_refused(string text) => Assert.False(HotkeyService.TryParse(text, out _, out _));
}

public class PersistedIdTests
{
    [Fact]
    public void Round_trip()
    {
        const string id = "{0.0.0.00000000}.{6a1b2c3d-0000-4000-8000-123456789abc}";
        string persisted = PerAppRouting.ToPersistedId(id);
        Assert.StartsWith(@"\\?\SWD#MMDEVAPI#", persisted);
        Assert.Equal(id, PerAppRouting.FromPersistedId(persisted));
    }

    [Fact]
    public void Empty_means_follow_default() => Assert.Equal("", PerAppRouting.ToPersistedId(""));

    // The exact string matters: with any other interface GUID Windows refuses every device with E_INVALIDARG.
    [Theory]
    [InlineData("{0.0.0.00000000}.{6a1b2c3d-0000-4000-8000-123456789abc}")]
    [InlineData("{0.0.0.00000000}.{6a1b2c3d-0000-4000-8000-123456789abc}#{e6327cad-dcec-4949-ae8a-991e976a79d2}")]
    public void Uses_the_windows_render_interface_guid(string id) => Assert.Equal(
        @"\\?\SWD#MMDEVAPI#{0.0.0.00000000}.{6a1b2c3d-0000-4000-8000-123456789abc}#{e6327cad-dcec-4949-ae8a-991e976a79d2}",
        PerAppRouting.ToPersistedId(id));
}

public class ShownRowsTests
{
    private static SessionItem S(uint pid, bool playing, bool shown = true) => new() { Pid = pid, IsPlaying = playing, IsShown = shown };

    private static bool[] Shown(params SessionItem[] s)
    {
        SessionService.UpdateShownRows(s);
        return s.Select(x => x.IsShown).ToArray();
    }

    [Fact]
    public void App_that_moved_shows_only_where_it_plays() =>
        Assert.Equal(new[] { false, true, true }, Shown(S(1, false), S(1, true, shown: false), S(2, false)));

    [Fact]
    public void Paused_app_keeps_the_row_it_had() =>
        Assert.Equal(new[] { true, false }, Shown(S(1, false), S(1, false, shown: false)));

    [Fact]
    public void App_playing_on_two_devices_keeps_both() =>
        Assert.Equal(new[] { true, true }, Shown(S(1, true), S(1, true)));
}

public class MirrorSourceTests
{
    [Fact]
    public void Source_cannot_stay_a_target()
    {
        var d = new DeviceItem { IsMirrorTarget = true };
        d.IsMirrorSource = true;
        Assert.False(d.IsMirrorTarget);
    }
}

public class SpeakerLayoutTests
{
    [Fact]
    public void Stereo_is_front_left_and_right()
    {
        var layout = SpeakerLayout.From(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        Assert.Equal(new[] { "FL", "FR" }, layout.Select(c => c.Short));
    }

    [Fact]
    public void Six_channels_default_to_5_1()
    {
        var layout = SpeakerLayout.From(WaveFormat.CreateIeeeFloatWaveFormat(48000, 6));
        Assert.Equal(new[] { "FL", "FR", "C", "LFE", "RL", "RR" }, layout.Select(c => c.Short));
        Assert.True(layout[3].IsLfe);
    }
}

public class DriftCompensatorTests
{
    private static BufferedWaveProvider Buffer(int ms)
    {
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var b = new BufferedWaveProvider(fmt) { BufferDuration = TimeSpan.FromSeconds(2), ReadFully = true };
        var samples = new float[48 * ms * 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = (float)Math.Sin(i * 0.01);
        var bytes = new byte[samples.Length * 4];
        System.Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        b.AddSamples(bytes, 0, bytes.Length);
        return b;
    }

    [Fact]
    public void Fills_the_requested_count_with_finite_samples()
    {
        var comp = new DriftCompensator(Buffer(200), () => 48 * 8 * 50);
        var outBuf = new float[960];
        Assert.Equal(960, comp.Read(outBuf, 0, outBuf.Length));
        Assert.All(outBuf, x => Assert.True(float.IsFinite(x) && Math.Abs(x) <= 1.0001f));
    }

    [Fact]
    public void Speeds_up_when_too_much_is_queued_and_never_beyond_0_2_percent()
    {
        var buffer = Buffer(1000);
        var comp = new DriftCompensator(buffer, () => 48 * 8 * 50);   // target 50 ms, 1000 ms queued
        var outBuf = new float[960];
        for (int i = 0; i < 30; i++) comp.Read(outBuf, 0, outBuf.Length);
        Assert.True(comp.Ratio > 1.0);
        Assert.True(comp.Ratio <= 1.002 + 1e-9);
    }

    [Fact]
    public void Counts_a_dropout_when_the_queue_runs_dry_mid_stream()
    {
        var comp = new DriftCompensator(Buffer(5), () => 48 * 8 * 50);   // only 5 ms queued
        var outBuf = new float[48 * 2 * 20];                             // ask for 20 ms
        comp.Read(outBuf, 0, outBuf.Length);
        Assert.Equal(1, comp.Underruns);
    }
}

public class ConfigTests
{
    [Fact]
    public void Save_and_read_back()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ar-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "config.json");
            var cfg = new AppConfig { BufferMs = 100, Theme = "Light" };
            cfg.RememberedRoutes.Add(new RememberedRoute { ExePath = @"C:\x\app.exe", AppName = "App", Volume = 40 });
            Assert.True(cfg.SaveTo(path, keepBackup: true));
            Assert.True(cfg.SaveTo(path, keepBackup: true));   // second save goes through Replace and leaves a .bak
            Assert.True(File.Exists(path + ".bak"));
            Assert.False(File.Exists(path + ".tmp"));

            var back = AppConfig.TryRead(path)!;
            Assert.Equal(100, back.BufferMs);
            Assert.Equal("Light", back.Theme);
            Assert.Equal(40, back.RememberedRoutes.Single().Volume);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_broken_file_reads_as_null()
    {
        string path = Path.GetTempFileName();
        File.WriteAllText(path, "{ \"BufferMs\": 5");
        try { Assert.Null(AppConfig.TryRead(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Remembered_route_summary()
    {
        Assert.Equal("always plays on Headphones at 40% volume",
            new RememberedRoute { DeviceId = "x", DeviceName = "Headphones", Volume = 40 }.Summary);
        Assert.Equal("always starts at 40% volume", new RememberedRoute { Volume = 40 }.Summary);
    }
}
