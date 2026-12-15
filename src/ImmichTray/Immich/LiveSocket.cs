using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ImmichTray.Immich;

public enum LiveState { Off, Connecting, Connected, Refused, Down }

/// <summary>
/// Immich's live connection (Socket.IO at /api/socket.io), used only to hear "something changed"
/// right away. Immich only accepts API keys with All access here; with any other key it refuses
/// once and this stays off until the key changes, and the regular checks carry on.
///
/// Socket.IO is spoken by hand over a WebSocket: Engine.IO v4 packets ('0' open, '2' ping, '3' pong,
/// '4' message) carrying Socket.IO packets ('0' connect, '1' disconnect, '2' event, '4' error).
/// </summary>
public sealed class LiveSocket : IDisposable
{
    private static readonly HashSet<string> ChangeEvents = new(StringComparer.Ordinal)
    {
        "on_upload_success", "on_asset_update", "on_asset_delete", "on_asset_trash", "on_asset_restore",
        "on_asset_hidden", "on_asset_stack_update", "on_person_thumbnail",
    };

    private readonly Uri _uri;
    private readonly string _apiKey;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    /// <summary>Immich announced a change (event name).</summary>
    public event Action<string>? Changed;
    /// <summary>Connected (again): anything sent while it was down was missed.</summary>
    public event Action? Connected;
    public event Action<LiveState>? StateChanged;

    public LiveState State { get; private set; } = LiveState.Off;

    /// <summary>How long to wait before asking again after Immich refused the key.</summary>
    public TimeSpan RefusedRetry { get; set; } = TimeSpan.FromMinutes(10);

    public LiveSocket(string apiBaseUrl, string apiKey)
    {
        // http://host:port/api -> ws://host:port/api/socket.io/?EIO=4&transport=websocket
        var b = new UriBuilder(apiBaseUrl.TrimEnd('/') + "/socket.io/")
        {
            Scheme = apiBaseUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Query = "EIO=4&transport=websocket",
        };
        _uri = b.Uri;
        _apiKey = apiKey;
    }

    public void Start() => _loop ??= Task.Run(() => RunAsync(_cts.Token));

    public void Dispose()
    {
        // Don't wait for the loop: this can run on the UI thread. It ends on its own once canceled.
        _cts.Cancel();
    }

    private void SetState(LiveState s)
    {
        if (State == s) return;
        State = s;
        try { StateChanged?.Invoke(s); } catch (Exception ex) { Log.Warn("Live state handler failed", ex); }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(5);
        var loggedDown = false;
        var loggedRefused = false;
        while (!ct.IsCancellationRequested)
        {
            SetState(LiveState.Connecting);
            Outcome outcome;
            try
            {
                outcome = await SessionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (!loggedDown) Log.Info($"Live updates not connected ({ex.GetBaseException().Message}); retrying, quick checks continue");
                loggedDown = true;
                outcome = Outcome.Dropped;
            }

            if (outcome == Outcome.Refused)
            {
                if (!loggedRefused)
                    Log.Info("Live updates: Immich refused this API key (it needs All access). Using 15-second checks instead.");
                loggedRefused = true;
                SetState(LiveState.Refused);
                // The key's permissions can be changed in Immich without changing the key, so ask again now and then.
                try { await Task.Delay(RefusedRetry, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            if (outcome == Outcome.WasConnected)
            {
                delay = TimeSpan.FromSeconds(5);
                loggedDown = false;
                Log.Info("Live updates disconnected, reconnecting");
            }
            SetState(LiveState.Down);
            try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            delay = TimeSpan.FromSeconds(Math.Min(120, delay.TotalSeconds * 2));
        }
        SetState(LiveState.Off);
    }

    private enum Outcome { Dropped, WasConnected, Refused }

    private async Task<Outcome> SessionAsync(CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("x-api-key", _apiKey);
        ws.Options.SetRequestHeader("User-Agent", "ImmichTray/" + AppInfo.Version);
        ws.Options.KeepAliveInterval = TimeSpan.Zero; // Engine.IO has its own ping
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(_uri, connectCts.Token).ConfigureAwait(false);
        }

        var silence = TimeSpan.FromSeconds(60); // replaced by the server's ping interval + timeout
        var refused = false;
        var buffer = new byte[16 * 1024];
        var text = new StringBuilder();
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (true)
            {
                text.Clear();
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    readCts.CancelAfter(silence);
                    try
                    {
                        WebSocketReceiveResult r;
                        do
                        {
                            r = await ws.ReceiveAsync(buffer, readCts.Token).ConfigureAwait(false);
                            if (r.MessageType == WebSocketMessageType.Close) return End();
                            text.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
                        } while (!r.EndOfMessage);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return End(); // no ping from the server for too long
                    }
                }

                var packet = text.ToString();
                if (packet.Length == 0) continue;
                switch (packet[0])
                {
                    case '0': // Engine.IO open: {"sid":..,"pingInterval":25000,"pingTimeout":20000}
                        try
                        {
                            using var doc = JsonDocument.Parse(packet.AsMemory(1));
                            silence = TimeSpan.FromMilliseconds(doc.RootElement.GetProperty("pingInterval").GetInt32() +
                                                                doc.RootElement.GetProperty("pingTimeout").GetInt32() + 5000);
                        }
                        catch { }
                        await SendAsync(ws, "40", ct).ConfigureAwait(false); // join the default namespace
                        break;
                    case '1': // Engine.IO close
                        return End();
                    case '2': // ping
                        await SendAsync(ws, "3", ct).ConfigureAwait(false);
                        break;
                    case '4' when packet.Length > 1:
                        switch (packet[1])
                        {
                            case '0':
                                // Namespace joined. Immich checks the key just after and, if it doesn't like
                                // it, sends "error: unauthorized" and disconnects. Nothing is sent on success,
                                // so the connection counts as good after a few quiet seconds.
                                _ = ConfirmAfterQuietAsync(sessionCts.Token);
                                break;
                            case '1': // disconnected by the server
                                return refused ? Outcome.Refused : End();
                            case '4': // connect error
                                return Outcome.Refused;
                            case '2':
                                if (OnEvent(packet[2..])) refused = true;
                                break;
                        }
                        break;
                }
            }
        }
        finally
        {
            sessionCts.Cancel();
        }

        Outcome End() => State == LiveState.Connected ? Outcome.WasConnected : Outcome.Dropped;
    }

    private async Task ConfirmAfterQuietAsync(CancellationToken session)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(3), session).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (State == LiveState.Connected) return;
        Log.Info("Live updates connected");
        SetState(LiveState.Connected);
        try { Connected?.Invoke(); } catch (Exception ex) { Log.Warn("Live connect handler failed", ex); }
    }

    /// <summary>Handles a Socket.IO event (["name", ...args]). Returns true if it says the key was refused.</summary>
    private bool OnEvent(string json)
    {
        string? name;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0) return false;
            name = root[0].GetString();
            if (name == "error") return true;
        }
        catch { return false; }
        if (name != null && ChangeEvents.Contains(name))
        {
            try { Changed?.Invoke(name); } catch (Exception ex) { Log.Warn("Live change handler failed", ex); }
        }
        return false;
    }

    private static Task SendAsync(ClientWebSocket ws, string packet, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(packet), WebSocketMessageType.Text, true, ct);
}
