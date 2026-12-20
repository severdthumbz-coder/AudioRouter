using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AudioRouter.Core.BrowserBridge;

/// <summary>Snapshot of one tab as reported by the companion extension.</summary>
public sealed record BridgeTab(string ConnectionId, string Browser, int TabId, string Title, bool Audible, bool Muted, bool Captured, string Sink);

/// <summary>
/// Tiny loopback-only WebSocket server (127.0.0.1) the Chrome/Edge extension connects to.
/// Hardened because ANY web page can try to open ws://127.0.0.1: we require an extension Origin and a shared secret token.
/// </summary>
public sealed class BrowserBridgeServer : IDisposable
{
    private sealed class Conn
    {
        public string Id = Guid.NewGuid().ToString("N")[..8];
        public WebSocket Socket = null!;
        public string Browser = "browser";
        public List<BridgeTab> Tabs = new();
        public List<string> Sinks = new();
        public readonly SemaphoreSlim SendLock = new(1, 1);
    }

    private readonly string _token;
    private readonly int _port;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly Dictionary<string, Conn> _conns = new();
    private readonly object _gate = new();

    public string Status { get; private set; } = "stopped";

    /// <summary>Raised on a background thread whenever the merged tab list or sink list changes.</summary>
    public event Action? Changed;

    public BrowserBridgeServer(int port, string token) { _port = port; _token = token; }

    public void Start()
    {
        try
        {
            _cts = new CancellationTokenSource();
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _listener.Start();
            Status = $"listening on ws://127.0.0.1:{_port}/ws";
            _ = Task.Run(() => AcceptLoop(_cts.Token));
        }
        catch (Exception ex)
        {
            Status = "bridge unavailable: " + ex.Message;
        }
    }

    public IReadOnlyList<BridgeTab> Tabs { get { lock (_gate) return _conns.Values.SelectMany(c => c.Tabs).ToList(); } }
    public IReadOnlyList<string> Sinks { get { lock (_gate) return _conns.Values.SelectMany(c => c.Sinks).Distinct().ToList(); } }
    public int ConnectionCount { get { lock (_gate) return _conns.Count; } }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => Handle(ctx, ct));
        }
    }

    private async Task Handle(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            string origin = ctx.Request.Headers["Origin"] ?? "";
            bool extOrigin = origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                          || origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase);
            if (!ctx.Request.IsWebSocketRequest || ctx.Request.Url?.AbsolutePath != "/ws" || !extOrigin)
            {
                ctx.Response.StatusCode = 403; ctx.Response.Close(); return;
            }

            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            var conn = new Conn { Socket = wsCtx.WebSocket };
            bool authed = false;
            var buf = new byte[64 * 1024];

            while (conn.Socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var sb = new StringBuilder();
                WebSocketReceiveResult r;
                do
                {
                    r = await conn.Socket.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                    if (r.MessageType == WebSocketMessageType.Close) goto Done;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                    if (sb.Length > 1_000_000) goto Done;
                } while (!r.EndOfMessage);

                using (var doc = JsonDocument.Parse(sb.ToString()))
                {
                    var root = doc.RootElement;
                    string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";

                    if (!authed)
                    {
                        if (type != "hello" || !TokenOk(root.TryGetProperty("token", out var tk) ? tk.GetString() ?? "" : ""))
                        {
                            await conn.Socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "bad token", ct);
                            goto Done;
                        }
                        authed = true;
                        conn.Browser = root.TryGetProperty("browser", out var b) ? b.GetString() ?? "browser" : "browser";
                        lock (_gate) _conns[conn.Id] = conn;
                        await Send(conn, new { type = "welcome" });
                        Changed?.Invoke();
                        continue;
                    }

                    if (type == "tabs" && root.TryGetProperty("tabs", out var arr))
                    {
                        var list = new List<BridgeTab>();
                        foreach (var e in arr.EnumerateArray())
                            list.Add(new BridgeTab(conn.Id, conn.Browser,
                                e.GetProperty("id").GetInt32(),
                                e.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "",
                                e.TryGetProperty("audible", out var a) && a.GetBoolean(),
                                e.TryGetProperty("muted", out var m) && m.GetBoolean(),
                                e.TryGetProperty("captured", out var c) && c.GetBoolean(),
                                e.TryGetProperty("sink", out var s) ? s.GetString() ?? "" : ""));
                        lock (_gate) conn.Tabs = list;
                        Changed?.Invoke();
                    }
                    else if (type == "sinks" && root.TryGetProperty("labels", out var lab))
                    {
                        lock (_gate) conn.Sinks = lab.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                        Changed?.Invoke();
                    }
                }
            }
        Done:;
        }
        catch { /* client went away */ }
        finally
        {
            lock (_gate)
            {
                var gone = _conns.Where(kv => kv.Value.Socket.State != WebSocketState.Open).Select(kv => kv.Key).ToList();
                foreach (var g in gone) _conns.Remove(g);
            }
            Changed?.Invoke();
            try { ctx.Response.Close(); } catch { }
        }
    }

    private bool TokenOk(string supplied)
    {
        var a = Encoding.UTF8.GetBytes(supplied);
        var b = Encoding.UTF8.GetBytes(_token);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static async Task Send(Conn c, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await c.SendLock.WaitAsync();
        try { if (c.Socket.State == WebSocketState.Open) await c.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { c.SendLock.Release(); }
    }

    private Conn? Find(string id) { lock (_gate) return _conns.TryGetValue(id, out var c) ? c : null; }

    public Task SetTabMuted(string connectionId, int tabId, bool muted) =>
        Find(connectionId) is { } c ? Send(c, new { type = "setMuted", tabId, muted }) : Task.CompletedTask;

    /// <summary>Asks the extension to replay a captured tab through the audio device whose label matches.</summary>
    public Task SetTabSink(string connectionId, int tabId, string deviceLabel) =>
        Find(connectionId) is { } c ? Send(c, new { type = "setSink", tabId, label = deviceLabel }) : Task.CompletedTask;

    public Task ReleaseTab(string connectionId, int tabId) =>
        Find(connectionId) is { } c ? Send(c, new { type = "release", tabId }) : Task.CompletedTask;

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Close(); } catch { }
        lock (_gate)
        {
            foreach (var c in _conns.Values) { try { c.Socket.Abort(); } catch { } }
            _conns.Clear();
        }
    }
}
