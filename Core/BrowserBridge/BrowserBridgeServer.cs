using System.Net;
using System.Net.Sockets;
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
/// Built on a plain TcpListener (not HttpListener/http.sys), so it needs no admin rights or URL reservation.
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

    private const int MaxConnections = 8;
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(5);

    private readonly string _token;
    private readonly int _port;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly Dictionary<string, Conn> _conns = new();
    private readonly object _gate = new();
    private int _pending;   // sockets that connected but haven't authenticated yet

    public string Status { get; private set; } = "stopped";

    /// <summary>Raised on a background thread whenever the merged tab list or sink list changes.</summary>
    public event Action? Changed;

    public BrowserBridgeServer(int port, string token) { _port = port; _token = token; }

    public void Start()
    {
        try
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
            Status = $"listening on ws://127.0.0.1:{_port}/ws";
            _ = Task.Run(() => AcceptLoop(_cts.Token));
        }
        catch (Exception ex)
        {
            Status = "bridge unavailable: " + (ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }
                ? $"port {_port} is already used by another program (change it in config.json)" : ex.Message);
        }
    }

    public IReadOnlyList<BridgeTab> Tabs { get { lock (_gate) return _conns.Values.SelectMany(c => c.Tabs).ToList(); } }
    public IReadOnlyList<string> Sinks { get { lock (_gate) return _conns.Values.SelectMany(c => c.Sinks).Distinct().ToList(); } }
    public int ConnectionCount { get { lock (_gate) return _conns.Count; } }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            bool tooMany;
            lock (_gate) tooMany = _conns.Count + _pending >= MaxConnections;
            if (tooMany) { client.Dispose(); continue; }
            _ = Task.Run(() => Handle(client, ct));
        }
    }

    /// <summary>Reads the HTTP upgrade request and answers it: 101 for a WebSocket upgrade to /ws from an extension
    /// origin, 403 for anything else. True when the socket may continue.</summary>
    private static async Task<bool> Handshake(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[8192];
        int len = 0;
        while (true)
        {
            int n = await stream.ReadAsync(buf.AsMemory(len, buf.Length - len), ct);
            if (n <= 0) return false;
            len += n;
            if (Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n")) break;
            if (len == buf.Length) return false;   // headers too large
        }

        var lines = Encoding.ASCII.GetString(buf, 0, len).Split("\r\n");
        var first = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int c = line.IndexOf(':');
            if (c > 0) headers[line[..c].Trim()] = line[(c + 1)..].Trim();
        }

        string origin = headers.GetValueOrDefault("Origin") ?? "";
        bool extOrigin = origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                      || origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase);
        bool upgrade = first.Length >= 2 && first[0] == "GET" && first[1] == "/ws"
                    && headers.GetValueOrDefault("Upgrade")?.Equals("websocket", StringComparison.OrdinalIgnoreCase) == true
                    && headers.ContainsKey("Sec-WebSocket-Key");
        if (!upgrade || !extOrigin)
        {
            var deny = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(deny, ct);
            return false;
        }

        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
            headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var ok = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                                         $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
        await stream.WriteAsync(ok, ct);
        return true;
    }

    private async Task Handle(TcpClient client, CancellationToken ct)
    {
        Interlocked.Increment(ref _pending);
        bool pendingCounted = true;
        void Authed() { if (pendingCounted) { pendingCounted = false; Interlocked.Decrement(ref _pending); } }

        Conn? conn = null;
        using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        authCts.CancelAfter(AuthTimeout);   // an unauthenticated socket gets 5 s, then it's dropped
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                if (!await Handshake(stream, authCts.Token)) return;

                using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));
                conn = new Conn { Socket = socket };
                bool authed = false;
                var buf = new byte[64 * 1024];

                while (conn.Socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var sb = new StringBuilder();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await conn.Socket.ReceiveAsync(new ArraySegment<byte>(buf), authed ? ct : authCts.Token);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                        if (sb.Length > (authed ? 1_000_000 : 4_096)) return;
                    } while (!r.EndOfMessage);

                    using var doc = JsonDocument.Parse(sb.ToString());
                    var root = doc.RootElement;
                    string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";

                    if (!authed)
                    {
                        if (type != "hello" || !TokenOk(root.TryGetProperty("token", out var tk) ? tk.GetString() ?? "" : ""))
                        {
                            await conn.Socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "bad token", CancellationToken.None);
                            return;
                        }
                        authed = true;
                        Authed();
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
                        {
                            if (!e.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out int id)) continue;
                            list.Add(new BridgeTab(conn.Id, conn.Browser, id,
                                e.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "",
                                e.TryGetProperty("audible", out var a) && a.ValueKind == JsonValueKind.True,
                                e.TryGetProperty("muted", out var m) && m.ValueKind == JsonValueKind.True,
                                e.TryGetProperty("captured", out var c) && c.ValueKind == JsonValueKind.True,
                                e.TryGetProperty("sink", out var s) ? s.GetString() ?? "" : ""));
                        }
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
        }
        catch { /* client went away, sent garbage, or never authenticated in time */ }
        finally
        {
            Authed();
            if (conn != null) lock (_gate) _conns.Remove(conn.Id);
            Changed?.Invoke();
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
        try { _listener?.Stop(); } catch { }
        lock (_gate)
        {
            foreach (var c in _conns.Values) { try { c.Socket.Abort(); } catch { } }
            _conns.Clear();
        }
    }
}
