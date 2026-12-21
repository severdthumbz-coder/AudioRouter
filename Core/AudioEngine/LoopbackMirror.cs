using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioRouter.Core.AudioEngine;

/// <summary>
/// WASAPI loopback capture of ONE source endpoint, forwarded in real time to any number of extra endpoints.
/// (Core Audio gives a stream exactly one endpoint, so duplication = capture + replay.)
/// </summary>
public sealed class MirrorSession : IDisposable
{
    private sealed class Output
    {
        public string Id = "";
        public MMDevice Device = null!;
        public BufferedWaveProvider Buffer = null!;
        public DriftCompensator Comp = null!;
        public WasapiOut Out = null!;
        public int DelayMs;
        public int DelayBytes;
    }

    private readonly DeviceService _devices;
    private MMDevice? _srcDevice;
    private WasapiLoopbackCapture? _capture;
    private volatile Output[] _outputs = Array.Empty<Output>();
    private int _bufferMs;
    private int _bytesPerMs;
    private int _blockAlign = 8;
    private readonly byte[] _discard = new byte[64 * 1024];

    public string SourceId { get; private set; } = "";
    public int BufferMs => _bufferMs;
    public IReadOnlyList<string> TargetIds => _outputs.Select(o => o.Id).ToList();
    public IReadOnlyDictionary<string, int> Delays => _outputs.ToDictionary(o => o.Id, o => o.DelayMs);

    /// <summary>Raised (any thread) when capture or a target dies, e.g. the device was unplugged.</summary>
    public event Action<MirrorSession, string>? Faulted;
    /// <summary>Raised (any thread) when the loopback capture itself stopped with an error: nothing is mirrored any more.</summary>
    public event Action<MirrorSession>? CaptureLost;

    /// <summary>Average queued audio per target (ms) and the total number of dropouts since start.</summary>
    public (int LatencyMs, long Dropouts) Health
    {
        get
        {
            var outs = _outputs;
            if (outs.Length == 0) return (0, 0);
            int ms = (int)outs.Average(o => o.Buffer.BufferedBytes / (double)_bytesPerMs) ;
            return (ms, outs.Sum(o => o.Comp.Underruns));
        }
    }

    public MirrorSession(DeviceService devices) => _devices = devices;

    /// <param name="delays">Optional extra delay per target id (ms, 0-500), e.g. to line up wired speakers with Bluetooth ones.</param>
    public void Start(string sourceId, IEnumerable<string> targetIds, int bufferMs, IReadOnlyDictionary<string, int>? delays = null)
    {
        SourceId = sourceId;
        _bufferMs = Math.Clamp(bufferMs, 10, 500);

        _srcDevice = _devices.OpenDevice(sourceId);
        _capture = new WasapiLoopbackCapture(_srcDevice);
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(_capture.WaveFormat.SampleRate, _capture.WaveFormat.Channels);
        _blockAlign = fmt.BlockAlign;
        _bytesPerMs = Math.Max(1, fmt.AverageBytesPerSecond / 1000);

        var outs = new List<Output>();
        foreach (var tid in targetIds.Distinct().Where(t => t != sourceId))
        {
            int delay = delays != null && delays.TryGetValue(tid, out var dm) ? Math.Clamp(dm, 0, 500) : 0;
            var o = new Output { Id = tid, DelayMs = delay, DelayBytes = Align(delay * fmt.AverageBytesPerSecond / 1000) };
            try
            {
                o.Device = _devices.OpenDevice(tid);
                o.Buffer = new BufferedWaveProvider(fmt)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(Math.Max(300, _bufferMs * 6) + delay * 2),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true               // underrun => silence instead of stopping
                };
                o.Out = new WasapiOut(o.Device, AudioClientShareMode.Shared, true, _bufferMs);
                int targetBytes = o.DelayBytes + _bufferMs * _bytesPerMs;
                o.Comp = new DriftCompensator(o.Buffer, () => targetBytes);
                o.Out.Init(OutputChain.ForDevice(o.Comp, o.Device));
                if (o.DelayBytes > 0) o.Buffer.AddSamples(new byte[o.DelayBytes], 0, o.DelayBytes);   // the delay = silence queued up front
                var captured = o;
                o.Out.PlaybackStopped += (_, e) =>
                {
                    if (e.Exception != null) DropOutput(captured, "target error: " + e.Exception.Message);
                };
                outs.Add(o);
            }
            catch (Exception ex)
            {
                try { o.Out?.Dispose(); } catch { }
                try { o.Device?.Dispose(); } catch { }
                Faulted?.Invoke(this, $"Could not open target device: {ex.Message}");
            }
        }
        _outputs = outs.ToArray();

        _capture.DataAvailable += OnData;
        _capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception == null) return;
            Faulted?.Invoke(this, "capture stopped: " + e.Exception.Message);
            CaptureLost?.Invoke(this);
        };

        foreach (var o in _outputs) o.Out.Play();
        _capture.StartRecording();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var outs = _outputs;
        foreach (var o in outs)
        {
            try
            {
                o.Buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                // The drift compensator keeps each queue near its target. This is only the safety net for big jumps
                // (a device that stalled for a moment): drop the backlog but keep the delay.
                int target = o.DelayBytes + _bufferMs * _bytesPerMs;
                int cap = target + (_bufferMs * 4 + 100) * _bytesPerMs;
                int buffered = o.Buffer.BufferedBytes;
                if (buffered > cap) Discard(o.Buffer, Align(buffered - target));
            }
            catch { }
        }
    }

    private int Align(int bytes) => bytes - bytes % _blockAlign;

    /// <summary>Drops the oldest bytes. Never asks for more than is buffered, so ReadFully's silence padding doesn't matter.</summary>
    private void Discard(BufferedWaveProvider b, int bytes)
    {
        while (bytes > 0)
        {
            int n = b.Read(_discard, 0, Math.Min(bytes, _discard.Length));
            if (n <= 0) break;
            bytes -= n;
        }
    }

    private void DropOutput(Output o, string reason)
    {
        _outputs = _outputs.Where(x => x != o).ToArray();
        try { o.Out.Dispose(); } catch { }
        try { o.Device.Dispose(); } catch { }
        Faulted?.Invoke(this, reason);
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

/// <summary>Owns all running mirrors (one per source endpoint) and guards against feedback loops.</summary>
public sealed class MirrorManager : IDisposable
{
    private readonly DeviceService _devices;
    private readonly Dictionary<string, MirrorSession> _sessions = new();

    public event Action<string>? Status;
    /// <summary>Raised (any thread) with the source id when a mirror's capture died. Call <see cref="Restart"/> on the UI thread.</summary>
    public event Action<string>? CaptureLost;

    /// <summary>Other running source -> target links (Surround), so a mirror can't close a feedback loop with them.</summary>
    public Func<IEnumerable<(string Source, IEnumerable<string> Targets)>>? OtherRoutes { get; set; }

    public MirrorManager(DeviceService devices) => _devices = devices;

    /// <summary>Health of the mirror from <paramref name="sourceId"/>, null when it isn't running.</summary>
    public (int LatencyMs, long Dropouts)? HealthOf(string sourceId) =>
        _sessions.TryGetValue(sourceId, out var s) ? s.Health : null;

    public bool IsRunning(string sourceId) => _sessions.ContainsKey(sourceId);
    public IEnumerable<string> Sources => _sessions.Keys.ToList();

    /// <summary>Running mirrors (for scenes): source, targets, buffer and per-target delays.</summary>
    public IReadOnlyList<(string Source, IReadOnlyList<string> Targets, int BufferMs, IReadOnlyDictionary<string, int> Delays)> Snapshot() =>
        _sessions.Values.Select(s => (s.SourceId, s.TargetIds, s.BufferMs, s.Delays)).ToList();

    public IReadOnlyDictionary<string, int>? DelaysFor(string sourceId) =>
        _sessions.TryGetValue(sourceId, out var s) ? s.Delays : null;

    public void StartOrUpdate(string sourceId, IEnumerable<string> targets, int bufferMs, IReadOnlyDictionary<string, int>? delays = null)
    {
        Stop(sourceId);

        // A device may not be both a mirror source and a mirror target of another session (feedback loop).
        var blockedTargets = new HashSet<string>(_sessions.Keys) { sourceId };
        var list = targets.Where(t => !blockedTargets.Contains(t)).ToList();
        if (_sessions.Values.SelectMany(s => s.TargetIds).Contains(sourceId))
        {
            Status?.Invoke("That device is already a mirror target; it can't also be a source (feedback loop).");
            return;
        }
        if (list.Count == 0) { Status?.Invoke("Pick at least one target different from the source."); return; }

        var running = _sessions.Values.Select(x => (x.SourceId, (IEnumerable<string>)x.TargetIds))
            .Concat(OtherRoutes?.Invoke() ?? Enumerable.Empty<(string, IEnumerable<string>)>());
        if (RouteGraph.WouldLoop(sourceId, list, running))
        {
            Status?.Invoke("Not started: that would feed audio back into itself through Surround or another mirror.");
            return;
        }

        var s = new MirrorSession(_devices);
        s.Faulted += (_, msg) => Status?.Invoke(msg);
        s.CaptureLost += x => CaptureLost?.Invoke(x.SourceId);
        try
        {
            s.Start(sourceId, list, bufferMs, delays);
            if (s.TargetIds.Count == 0) { s.Dispose(); Status?.Invoke("Mirror failed: none of the target devices could be opened."); return; }
            _sessions[sourceId] = s;
            Status?.Invoke($"Mirroring to {s.TargetIds.Count} device(s), {bufferMs} ms buffer.");
        }
        catch (Exception ex)
        {
            s.Dispose();
            Status?.Invoke("Mirror failed: " + ex.Message);
        }
    }

    /// <summary>Rebuilds a mirror whose capture died (same targets, buffer and delays). False if it can't be.</summary>
    public bool Restart(string sourceId)
    {
        if (!_sessions.TryGetValue(sourceId, out var s)) return false;
        var targets = s.TargetIds; int buffer = s.BufferMs; var delays = s.Delays;
        Stop(sourceId);
        StartOrUpdate(sourceId, targets, buffer, delays);
        return IsRunning(sourceId);
    }

    public void Stop(string sourceId)
    {
        if (_sessions.Remove(sourceId, out var s)) s.Dispose();
    }

    public void StopAll()
    {
        foreach (var s in _sessions.Values) s.Dispose();
        _sessions.Clear();
    }

    /// <summary>After a hot-plug: stop mirrors whose source vanished, rebuild ones that lost a target.</summary>
    public void Prune(ISet<string> activeIds, int bufferMs)
    {
        foreach (var src in _sessions.Keys.ToList())
        {
            var s = _sessions[src];
            if (!activeIds.Contains(src)) { Stop(src); Status?.Invoke("Mirror source was removed; mirroring stopped."); continue; }
            var alive = s.TargetIds.Where(activeIds.Contains).ToList();
            if (alive.Count != s.TargetIds.Count)
            {
                var delays = s.Delays;
                Stop(src);
                if (alive.Count > 0) StartOrUpdate(src, alive, bufferMs, delays);
                else Status?.Invoke("All mirror targets were removed; mirroring stopped.");
            }
        }
    }

    public void Dispose() => StopAll();
}
