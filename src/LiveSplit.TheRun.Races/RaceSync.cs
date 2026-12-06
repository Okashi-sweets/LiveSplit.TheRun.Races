using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LiveSplit.TheRun.Races;

internal enum RaceDetailStatus { Available, Missing, Unavailable }

internal sealed class RaceDetail(RaceDetailStatus status, JsonElement data = default)
{
    internal RaceDetailStatus Status { get; } = status;
    internal JsonElement Data { get; } = data;
}

internal sealed class RaceSyncUpdate(RaceDetail detail = null, RaceMessage message = null, RaceMessage[] buffered = null, bool online = false)
{
    internal RaceDetail Detail { get; } = detail;
    internal RaceMessage Message { get; } = message;
    internal RaceMessage[] Buffered { get; } = buffered ?? [];
    internal bool Online { get; } = online;
}

internal sealed class RaceSync(HttpClient client, Func<Uri, CancellationToken, Task<WebSocket>> connect)
{
    internal static RaceSync Shared { get; } = new(RaceDirectory.PublicHttp, ConnectAsync);
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private const int MaxBufferedBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(9);

#if LOCAL_RACE_TEST
    internal static Uri DetailUri(string id) => new(LocalRaceTest.Http + "/" + Uri.EscapeDataString(id));
    internal static Uri SocketUri(string id) => new(LocalRaceTest.WebSocket + "/?race=" + Uri.EscapeDataString(id));
#else
    internal static Uri DetailUri(string id) => new("https://races.therun.gg/" + Uri.EscapeDataString(id));
    internal static Uri SocketUri(string id) => new("wss://ws.therun.gg/?race=" + Uri.EscapeDataString(id));
#endif

    internal async Task<RaceDetail> GetDetailAsync(string id, CancellationToken token)
    {
#if RACE_DIAGNOSTIC
        var latency = Stopwatch.StartNew();
#endif
        try
        {
            using var response = await client.GetAsync(DetailUri(id), token).ConfigureAwait(false);
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("HTTP", "RaceDetail", $"race={RaceDiagnosticLog.Id(id)} code={(int)response.StatusCode} elapsed_ms={latency.Elapsed.TotalMilliseconds:F3} retry_after_ms={RaceDiagnosticLog.RetryAfterMs(response.Headers.RetryAfter):F3}");
#endif
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound)
            {
                return ParseDetail(response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false), id);
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("HTTP.RaceDetail", error, latency.Elapsed.TotalMilliseconds);
#endif
        }
        return new RaceDetail(RaceDetailStatus.Unavailable);
    }

    internal static RaceDetail ParseDetail(HttpStatusCode status, string body, string id)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { return new RaceDetail(RaceDetailStatus.Unavailable); }
            if (status == HttpStatusCode.NotFound && RaceEntry.ReadString(root, "error") == "No results")
            {
                return new RaceDetail(RaceDetailStatus.Missing);
            }
            if (status == HttpStatusCode.OK && root.TryGetProperty("result", out var race) && race.ValueKind == JsonValueKind.Object &&
                RaceEntry.ReadString(race, "raceId") == id)
            {
                var phase = RaceEntry.ReadString(race, "status");
                if (phase is "finished" or "aborted" || (RaceState.IsRaceStatus(phase) && HasCompleteRoster(race, id)))
                {
                    return new RaceDetail(RaceDetailStatus.Available, race.Clone());
                }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("HTTP.RaceDetailParse", error);
#endif
        }
        return new RaceDetail(RaceDetailStatus.Unavailable);
    }

    private static bool HasCompleteRoster(JsonElement race, string id)
    {
        if (!race.TryGetProperty("participants", out var roster) || roster.ValueKind != JsonValueKind.Array) { return false; }
        foreach (var item in roster.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(RaceEntry.ReadString(item, "user")) ||
                !RaceState.IsParticipantStatus(RaceEntry.ReadString(item, "status"))) { return false; }
            var raceId = RaceEntry.ReadString(item, "raceId");
            if (raceId != null && raceId != id) { return false; }
        }
        return true;
    }

    internal async Task RunAsync(string id, Action<RaceSyncUpdate> publish, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        TimeSpan retryDetailAt = TimeSpan.Zero;
        int detailFailures = 0;
        int connectionFailures = 0;
        bool receivedSnapshot = false;

        async Task<RaceDetail> Fetch(CancellationToken cancellation)
        {
            var wait = retryDetailAt - elapsed.Elapsed;
            if (wait > TimeSpan.Zero) { await Task.Delay(wait, cancellation).ConfigureAwait(false); }
            var detail = await GetDetailAsync(id, cancellation).ConfigureAwait(false);
            if (detail.Status == RaceDetailStatus.Unavailable)
            {
                retryDetailAt = elapsed.Elapsed + Backoff(detailFailures++);
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("HTTP", "RaceDetailRetry", $"race={RaceDiagnosticLog.Id(id)} wait_ms={(retryDetailAt - elapsed.Elapsed).TotalMilliseconds:F3}");
#endif
            }
            else
            {
                detailFailures = 0;
                retryDetailAt = TimeSpan.Zero;
            }
            return detail;
        }

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var socket = await TryConnectAsync(id, token).ConfigureAwait(false);
                if (socket == null)
                {
                    // Startup restoration can still resolve an ended or missing race when WS is down.
                    if (!receivedSnapshot && elapsed.Elapsed >= retryDetailAt)
                    {
                        var detail = await Fetch(token).ConfigureAwait(false);
                        if (detail.Status != RaceDetailStatus.Unavailable)
                        {
                            publish(new RaceSyncUpdate(detail));
                            if (detail.Status == RaceDetailStatus.Missing) { return; }
                            receivedSnapshot = true;
                        }
                    }
                }
                else
                {
                    var connectedAt = elapsed.Elapsed;
#if RACE_DIAGNOSTIC
                    RaceDiagnosticLog.Write("WebSocket", "Connected", $"race={RaceDiagnosticLog.Id(id)} attempt={connectionFailures + 1} restored={receivedSnapshot}");
#endif
                    using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var gate = new object();
                    var pending = new List<RaceMessage>();
                    int bufferedBytes = 0;
                    bool synchronized = false;
                    bool missing = false;
                    void OnMessage(RaceMessage update)
                    {
                        lock (gate)
                        {
                            if (!synchronized)
                            {
                                bufferedBytes += update.Size;
                                if (bufferedBytes > MaxBufferedBytes) { throw new InvalidDataException("The race event buffer is full."); }
                                pending.Add(update);
                                // Once disconnected from a known race, reconcile against a fresh detail
                                // before publishing frames that could cancel or end the old view.
                                if (receivedSnapshot) { return; }
                            }
                            publish(new RaceSyncUpdate(message: update));
                        }
                    }

                    var reader = ReadAsync(socket, id, OnMessage, connection.Token);
                    var heartbeat = HeartbeatAsync(socket, connection.Token
#if RACE_DIAGNOSTIC
                        , id
#endif
                    );
                    Task<RaceDetail> restoring = null;
                    try
                    {
                        while (!reader.IsCompleted && !heartbeat.IsCompleted)
                        {
                            restoring = Fetch(connection.Token);
                            var finished = await Task.WhenAny(reader, heartbeat, restoring).ConfigureAwait(false);
                            if (finished != restoring) { break; }
                            var detail = await restoring.ConfigureAwait(false);
                            if (detail.Status == RaceDetailStatus.Unavailable) { continue; }
                            if (reader.IsCompleted || heartbeat.IsCompleted) { break; }
                            lock (gate)
                            {
                                publish(new RaceSyncUpdate(detail, buffered: pending.ToArray(), online: true));
                                synchronized = true;
                                pending.Clear();
                            }
                            missing = detail.Status == RaceDetailStatus.Missing;
                            receivedSnapshot = !missing;
                            if (!missing) { await Task.WhenAny(reader, heartbeat).ConfigureAwait(false); }
                            break;
                        }
                    }
                    finally
                    {
                        connection.Cancel();
                        socket.Abort();
                        await ObserveEnd(reader).ConfigureAwait(false);
                        await ObserveEnd(heartbeat).ConfigureAwait(false);
                        if (restoring != null) { await ObserveEnd(restoring).ConfigureAwait(false); }
#if RACE_DIAGNOSTIC
                        RaceDiagnosticLog.Write("WebSocket", "Disconnected", $"race={RaceDiagnosticLog.Id(id)} canceled={token.IsCancellationRequested} elapsed_ms={(elapsed.Elapsed - connectedAt).TotalMilliseconds:F3}");
#endif
                    }
                    if (missing) { return; }
                    if (synchronized && elapsed.Elapsed - connectedAt >= TimeSpan.FromSeconds(30)) { connectionFailures = 0; }
                    if (!token.IsCancellationRequested) { publish(new RaceSyncUpdate()); }
                }

                var reconnectDelay = Backoff(connectionFailures++);
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("WebSocket", "ReconnectWaiting", $"race={RaceDiagnosticLog.Id(id)} wait_ms={reconnectDelay.TotalMilliseconds:F3}");
#endif
                await Task.Delay(reconnectDelay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal static TimeSpan Backoff(int failures) => TimeSpan.FromSeconds(failures switch
    {
        0 => 1, 1 => 2, 2 => 4, 3 => 8, 4 => 10, 5 => 20, 6 => 40, _ => 60
    });

    private async Task<WebSocket> TryConnectAsync(string id, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
#if RACE_DIAGNOSTIC
        RaceDiagnosticLog.Write("WebSocket", "Connecting", $"race={RaceDiagnosticLog.Id(id)}");
        var latency = Stopwatch.StartNew();
#endif
        try { return await connect(SocketUri(id), timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is WebSocketException or HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("WebSocket.Connect", error, latency.Elapsed.TotalMilliseconds);
#endif
            return null;
        }
    }

    private static async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken token)
    {
        var socket = new ClientWebSocket();
#if LOCAL_RACE_TEST
        socket.Options.Proxy = new WebProxy();
#endif
        socket.Options.KeepAliveInterval = TimeSpan.Zero;
        try
        {
            await socket.ConnectAsync(uri, token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task ReadAsync(WebSocket socket, string id, Action<RaceMessage> publish, CancellationToken token)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            message.SetLength(0);
            bool tooLarge = false;
            WebSocketReceiveResult received;
            do
            {
                received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close)
                {
#if RACE_DIAGNOSTIC
                    RaceDiagnosticLog.Write("WebSocket", "PeerClosed", $"race={RaceDiagnosticLog.Id(id)} code={received.CloseStatus}");
#endif
                    return;
                }
                if (received.MessageType != WebSocketMessageType.Text) { continue; }
                tooLarge |= message.Length + received.Count > MaxMessageBytes;
                if (!tooLarge) { message.Write(buffer, 0, received.Count); }
            } while (!received.EndOfMessage);

            if (!tooLarge && received.MessageType == WebSocketMessageType.Text &&
                RaceMessage.Parse(message.GetBuffer().AsMemory(0, (int)message.Length), id) is { } update)
            {
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("WebSocket", "Received", $"race={RaceDiagnosticLog.Id(id)} type={(update.IsRace ? "raceUpdate" : "participantUpdate")}");
#endif
                publish(update);
            }
#if RACE_DIAGNOSTIC
            else if (tooLarge || received.MessageType != WebSocketMessageType.Text)
            {
                RaceDiagnosticLog.Write("WebSocket", "Ignored", $"race={RaceDiagnosticLog.Id(id)} reason={(tooLarge ? "too_large" : "not_text")}");
            }
#endif
        }
    }

    private static async Task HeartbeatAsync(WebSocket socket, CancellationToken token
#if RACE_DIAGNOSTIC
        , string id
#endif
    )
    {
        while (socket.State == WebSocketState.Open)
        {
            await Task.Delay(HeartbeatInterval, token).ConfigureAwait(false);
            await socket.SendAsync(new ArraySegment<byte>(Array.Empty<byte>()), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("WebSocket", "Heartbeat", $"race={RaceDiagnosticLog.Id(id)}");
#endif
        }
    }

    private static async Task ObserveEnd(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception error) when (error is WebSocketException or HttpRequestException or IOException or InvalidDataException or
            OperationCanceledException or InvalidOperationException)
        {
#if RACE_DIAGNOSTIC
            if (error is not OperationCanceledException) { RaceDiagnosticLog.Error("Race.ConnectionTask", error); }
#endif
        }
    }
}
