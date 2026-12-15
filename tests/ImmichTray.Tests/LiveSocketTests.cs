using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using ImmichTray.Immich;

namespace ImmichTray.Tests;

/// <summary>Talks to a tiny fake of Immich's Socket.IO endpoint.</summary>
public class LiveSocketTests
{
    private sealed class FakeSocketServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string BaseUrl { get; }
        public string? SeenKey { get; private set; }
        public string? SeenPath { get; private set; }

        public FakeSocketServer(Func<WebSocket, Task> session)
        {
            var port = FreePort();
            BaseUrl = $"http://localhost:{port}/api";
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); } catch { return; }
                    SeenKey = ctx.Request.Headers["x-api-key"];
                    SeenPath = ctx.Request.Url!.PathAndQuery;
                    var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                    _ = Task.Run(async () => { try { await session(ws); } catch { } });
                }
            });
        }

        public void Dispose() => _listener.Close();

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }
    }

    private static Task Send(WebSocket ws, string s) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Text, true, default);

    private static async Task<string> Receive(WebSocket ws)
    {
        var buf = new byte[4096];
        var r = await ws.ReceiveAsync(buf, default);
        return Encoding.UTF8.GetString(buf, 0, r.Count);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(100);
        Assert.True(condition());
    }

    [Fact]
    public async Task ConnectsAndPassesOnUploads()
    {
        var joined = new TaskCompletionSource<string>();
        using var server = new FakeSocketServer(async ws =>
        {
            await Send(ws, """0{"sid":"s1","pingInterval":25000,"pingTimeout":20000,"maxPayload":1000000}""");
            joined.TrySetResult(await Receive(ws));
            await Send(ws, """40{"sid":"n1"}""");
            await Task.Delay(3500); // longer than the quiet period that marks it connected
            await Send(ws, "2");
            Assert.Equal("3", await Receive(ws));
            await Send(ws, """42["on_upload_success",{"id":"a1"}]""");
            await Send(ws, """42["on_server_version",{}]""");
            await Task.Delay(10_000);
        });

        using var live = new LiveSocket(server.BaseUrl, "secret-key");
        var events = new List<string>();
        var connected = 0;
        live.Changed += e => { lock (events) events.Add(e); };
        live.Connected += () => Interlocked.Increment(ref connected);
        live.Start();

        Assert.Equal("40", await joined.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await Until(() => { lock (events) return events.Count > 0; });
        Assert.Equal(LiveState.Connected, live.State);
        Assert.Equal(1, connected);
        lock (events) Assert.Equal(new[] { "on_upload_success" }, events);
        Assert.Equal("secret-key", server.SeenKey);
        Assert.StartsWith("/api/socket.io/?EIO=4&transport=websocket", server.SeenPath);
    }

    [Fact]
    public async Task KeyWithoutAllAccessIsRefused()
    {
        var sessions = 0;
        using var server = new FakeSocketServer(async ws =>
        {
            Interlocked.Increment(ref sessions);
            await Send(ws, """0{"sid":"s1","pingInterval":25000,"pingTimeout":20000}""");
            await Receive(ws);
            // What Immich does with a key that lacks All access.
            await Send(ws, """40{"sid":"n1"}""");
            await Send(ws, """42["error","unauthorized"]""");
            await Send(ws, "41");
            await Task.Delay(2000);
        });

        using var live = new LiveSocket(server.BaseUrl, "limited-key");
        live.Start();
        await Until(() => live.State == LiveState.Refused);
        await Task.Delay(1500);
        Assert.Equal(LiveState.Refused, live.State);
        Assert.Equal(1, sessions);
    }

    [Fact]
    public async Task RefusedKeyIsAskedAgainLater()
    {
        // The key's permissions can be raised to All in Immich without the key changing.
        var sessions = 0;
        using var server = new FakeSocketServer(async ws =>
        {
            var n = Interlocked.Increment(ref sessions);
            await Send(ws, """0{"sid":"s1","pingInterval":25000,"pingTimeout":20000}""");
            await Receive(ws);
            await Send(ws, """40{"sid":"n1"}""");
            if (n == 1)
            {
                await Send(ws, """42["error","unauthorized"]""");
                await Send(ws, "41");
            }
            await Task.Delay(10_000);
        });

        using var live = new LiveSocket(server.BaseUrl, "key") { RefusedRetry = TimeSpan.FromSeconds(1) };
        live.Start();
        await Until(() => live.State == LiveState.Connected);
        Assert.Equal(2, sessions);
    }
}
