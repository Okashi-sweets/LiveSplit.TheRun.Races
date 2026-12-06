using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

internal sealed record Command(string Action, string? Room, string? User, string? Status, int? Value, bool? Flag,
    string? Name, int? Split, int? Total, double? Time, double? Estimate, double? FinalTime, bool? Team);

internal sealed record LiveRun(long StartedAt, int CurrentSplitIndex, int TotalSplits, double CurrentTime, double? EstimatedFinishTime);

internal sealed record Runner(string User, string Status, DateTimeOffset JoinedAtDate,
    double? FinalTime = null, DateTimeOffset? AbandondedAtDate = null, LiveRun? LiveData = null);

internal sealed class RaceLab
{
    private const string Player = "TestRunner";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Users = [Player, "Aster", "Birch", "Cedar"];
    private readonly object gate = new();
    private readonly Dictionary<string, Room> rooms = new(StringComparer.Ordinal);
    private readonly List<Peer> peers = [];
    private readonly Queue<string> log = new();
    private readonly CancellationToken stopping;
    private (string RaceId, byte[] Frame)? lastEvent;
    private int serial = 1;
    private int httpCount, accepts, departures, denied, heartbeats, events, deliveries;
    private int nextHttpStatus, nextHttpDelay, nextEventDelay;
    private bool blockConnections, emptyList;

    internal RaceLab(CancellationToken stopping)
    {
        this.stopping = stopping;
        rooms.Add("test1", new Room("test1", "Local practice"));
    }

    internal object Inspect()
    {
        lock (gate)
        {
            return new
            {
                player = Player, users = Users, now = DateTimeOffset.UtcNow, rooms = rooms.Values.Select(x => x.Snapshot()).ToArray(),
                httpCount, sockets = peers.Count, accepts, departures, denied, heartbeats, events, deliveries,
                blockConnections, emptyList, nextHttpStatus, nextHttpDelay, nextEventDelay, log = log.Reverse().ToArray()
            };
        }
    }

    internal async Task<IResult> Read(string route, string? token = null)
    {
        int delay;
        IResult response;
        lock (gate)
        {
            httpCount++;
            delay = nextHttpDelay;
            nextHttpDelay = 0;
            int forced = nextHttpStatus;
            nextHttpStatus = 0;
            if (forced == 503 || forced == 500) { response = Results.StatusCode(forced); }
            else if (forced == 404) { response = Results.Json(new { error = "No results" }, statusCode: 404); }
            else if (route == "active")
            {
                response = Results.Json(new { result = emptyList ? [] : rooms.Values.Select(x => x.Snapshot()).ToArray() });
            }
            else if (route == "session")
            {
                response = token == "phase65-fictional-runner" ? Results.Json(new { result = new { data = new { username = Player } } }) :
                    Results.Unauthorized();
            }
            else
            {
                response = rooms.TryGetValue(route, out var race) ? Results.Json(new { result = race.Snapshot() }) :
                    Results.Json(new { error = "No results" }, statusCode: 404);
            }
            Log($"GET /{route} ({forced}, delay {delay} ms)");
        }
        if (delay > 0) { await Task.Delay(delay, stopping); }
        return response;
    }

    internal IResult Apply(Command cmd)
    {
        lock (gate)
        {
            if (cmd.Action == "create")
            {
                var id = $"test{++serial}";
                var name = string.IsNullOrWhiteSpace(cmd.Name) ? "Local practice" : cmd.Name.Trim();
                if (name.Length > 100) { return Invalid("Name is limited to 100 characters."); }
                rooms.Add(id, new Room(id, name) { Visible = cmd.Flag != false, IsTeamRace = cmd.Team == true });
                return Results.Json(new { id });
            }
            switch (cmd.Action)
            {
                case "disconnect":
                    blockConnections = true;
                    foreach (var peer in peers) { peer.Socket.Abort(); }
                    Log("Disconnected sockets and blocked reconnects");
                    return Results.Ok();
                case "reconnect":
                    blockConnections = false;
                    Log("Reconnects allowed");
                    return Results.Ok();
                case "delay-event":
                    nextEventDelay = Math.Clamp(cmd.Value ?? 500, 0, 90_000);
                    Log($"Next event delay armed: {nextEventDelay} ms");
                    return Results.Ok();
                case "delay-http":
                    nextHttpDelay = Math.Clamp(cmd.Value ?? 500, 0, 90_000);
                    Log($"Next API delay armed: {nextHttpDelay} ms");
                    return Results.Ok();
                case "fail-http":
                    nextHttpStatus = cmd.Value is 404 or 500 or 503 ? cmd.Value.Value : 500;
                    Log($"Next API status armed: {nextHttpStatus}");
                    return Results.Ok();
                case "empty-list":
                    emptyList = cmd.Flag ?? !emptyList;
                    return Results.Ok();
                case "duplicate":
                    if (lastEvent is not { } last) { return Invalid("No event has been emitted."); }
                    Emit(last.RaceId, last.Frame, "duplicate");
                    return Results.Ok();
            }
            if (!rooms.TryGetValue(cmd.Room ?? "", out var room)) { return Invalid("Select a room."); }
            switch (cmd.Action)
            {
                case "reset":
                    room.Status = "aborted";
                    room.EndTime = DateTimeOffset.UtcNow;
                    PublishRace(room);
                    var reset = new Room($"test{++serial}", room.Name) { Visible = room.Visible, IsTeamRace = room.IsTeamRace };
                    rooms.Remove(room.Id);
                    rooms.Add(reset.Id, reset);
                    return Results.Json(new { id = reset.Id });
                case "remove":
                    rooms.Remove(room.Id);
                    foreach (var peer in peers.Where(x => x.RaceId == room.Id)) { peer.Socket.Abort(); }
                    break;
                case "countdown":
                    if (room.Status != "pending" || cmd.Value is not (0 or >= 3 and <= 60)) { return Invalid("Set 3–60 seconds or boundary 0 while pending."); }
                    room.CountdownSeconds = cmd.Value.Value;
                    PublishRace(room);
                    break;
                case "auto-start":
                    room.AutoStart = cmd.Flag == true;
                    TryAutoStart(room);
                    break;
                case "start":
                    if (room.Status != "pending") { return Invalid("Only a pending race can start."); }
                    Start(room);
                    break;
                case "cancel":
                    if (room.Status != "starting" || room.StartTime <= DateTimeOffset.UtcNow) { return Invalid("No upcoming countdown to cancel."); }
                    room.StartTime = null;
                    room.Status = "pending";
                    room.AutoStart = false;
                    PublishRace(room);
                    break;
                case "progress":
                    room.StartTime = DateTimeOffset.UtcNow;
                    BeginRace(room);
                    break;
                case "finish":
                case "abort":
                    room.Status = cmd.Action == "finish" ? "finished" : "aborted";
                    room.EndTime = DateTimeOffset.UtcNow;
                    PublishRace(room);
                    break;
                case "participant":
                    return ChangeParticipant(room, cmd);
                case "unknown":
                    Emit(room.Id, JsonSerializer.SerializeToUtf8Bytes(new { type = "unknownFixture", data = new { raceId = room.Id } }), "unknown");
                    break;
                case "invalid":
                    Emit(room.Id, "{invalid"u8.ToArray(), "invalid JSON");
                    break;
                case "message":
                    Send(room.Id, "message", new { raceId = room.Id, message = "Fixture message" });
                    break;
                default:
                    return Invalid("Unknown control action.");
            }
            return Results.Ok();
        }
    }

    private IResult ChangeParticipant(Room room, Command command)
    {
        string user = command.User ?? Player;
        if (!Users.Contains(user, StringComparer.Ordinal)) { return Invalid("Unknown fictional participant."); }
        room.Participants.TryGetValue(user, out var old);
        string? status = command.Status switch
        {
            "undo-finish" => "started",
            "undo-confirm" => "finished",
            "undo-abandon" => room.Status == "progress" ? "started" : "joined",
            _ => command.Status ?? old?.Status
        };
        if (status is not ("joined" or "ready" or "started" or "finished" or "confirmed" or "abandoned" or "unjoined"))
        {
            return Invalid("Unknown participant status.");
        }
        var now = DateTimeOffset.UtcNow;
        if (status == "unjoined")
        {
            room.Participants.Remove(user);
            Participant(room, new Runner(user, status, old?.JoinedAtDate ?? now));
        }
        else
        {
            var live = old?.LiveData;
            if (command.Split.HasValue || command.Total.HasValue || command.Time.HasValue || command.Estimate.HasValue)
            {
                live = new LiveRun(live?.StartedAt ?? (room.StartTime ?? now).ToUnixTimeMilliseconds(),
                    command.Split ?? live?.CurrentSplitIndex ?? 0, command.Total ?? live?.TotalSplits ?? 8,
                    command.Time ?? live?.CurrentTime ?? 0, command.Estimate == 0 ? null : command.Estimate ?? live?.EstimatedFinishTime);
            }
            double? final = status is "finished" or "confirmed" ?
                command.FinalTime ?? old?.FinalTime ?? Math.Max(1, live?.CurrentTime ?? 80000) : null;
            var runner = new Runner(user, status, old?.JoinedAtDate ?? now, final, status == "abandoned" ? now : null, live);
            room.Participants[user] = runner;
            Participant(room, runner);
        }
        PublishRace(room);
        TryAutoStart(room);
        return Results.Ok();
    }

    private void TryAutoStart(Room room)
    {
        if (room.AutoStart && room.Status == "pending" && room.Participants.Count > 0 &&
            room.Participants.Values.All(x => x.Status == "ready")) { Start(room); }
    }

    private void Start(Room room)
    {
        var start = DateTimeOffset.UtcNow.AddSeconds(room.CountdownSeconds);
        room.StartTime = start;
        room.Status = "starting";
        PublishRace(room);
        _ = Advance(room, start);
    }

    private async Task Advance(Room room, DateTimeOffset start)
    {
        try
        {
            var delay = start - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero) { await Task.Delay(delay, stopping); }
            lock (gate)
            {
                if (rooms.GetValueOrDefault(room.Id) == room && room.Status == "starting" && room.StartTime == start) { BeginRace(room); }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    private void BeginRace(Room room)
    {
        room.Status = "progress";
        foreach (var runner in room.Participants.Values.Where(x => x.Status == "ready").ToArray())
        {
            room.Participants[runner.User] = runner with { Status = "started" };
        }
        PublishRace(room);
        foreach (var runner in room.Participants.Values.Where(x => x.Status == "started")) { Participant(room, runner); }
    }

    private void PublishRace(Room room) => Send(room.Id, "raceUpdate", new
    {
        raceId = room.Id, room.Status, room.StartTime, room.EndTime, room.CountdownSeconds, room.Visible,
        participantCount = room.Participants.Count, readyParticipantCount = room.Participants.Values.Count(x => x.Status == "ready")
    });
    private void Participant(Room room, Runner runner) => Send(room.Id, "participantUpdate", new
    {
        raceId = room.Id, runner.User, runner.Status, runner.JoinedAtDate, runner.FinalTime, runner.AbandondedAtDate, runner.LiveData
    });
    private void Send(string id, string type, object data) =>
        Emit(id, JsonSerializer.SerializeToUtf8Bytes(new { type, data }, Json), type);

    private void Emit(string id, byte[] frame, string label)
    {
        lastEvent = (id, frame);
        var delay = nextEventDelay;
        nextEventDelay = 0;
        if (delay == 0) { Deliver(id, frame, label); }
        else
        {
            Log($"Scheduling {label} for {id} in {delay} ms");
            _ = DeliverLater(id, frame, label, delay);
        }
    }
    private async Task DeliverLater(string id, byte[] frame, string label, int delay)
    {
        try
        {
            await Task.Delay(delay, stopping);
            lock (gate) { Deliver(id, frame, label); }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }
    private void Deliver(string id, byte[] frame, string label)
    {
        events++;
        foreach (var peer in peers.Where(x => x.RaceId == id))
        {
            if (peer.Messages.Writer.TryWrite(frame)) { deliveries++; }
            else { peer.Socket.Abort(); }
        }
        Log($"{label} → {id}");
    }

    internal async Task Subscribe(HttpContext context)
    {
        string id = context.Request.Query["race"].ToString();
        lock (gate)
        {
            // A missing room may still accept its socket. The following HTTP detail provides the authoritative 404.
            if (blockConnections || id.Length == 0 || id.Length > 128)
            {
                denied++;
                Log($"WS refused ({id})");
                context.Response.StatusCode = 503;
                return;
            }
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var peer = new Peer(id, socket);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted);
        lock (gate)
        {
            if (blockConnections) { denied++; socket.Abort(); return; }
            peers.Add(peer);
            accepts++;
            Log($"WS connect {id}", console: true);
        }
        var writer = WriteMessages(peer, lifetime.Token);
        var reader = ReadMessages(peer, lifetime.Token);
        try { await Task.WhenAny(writer, reader); }
        finally
        {
            lifetime.Cancel();
            socket.Abort();
            await Task.WhenAll(writer, reader);
            lock (gate)
            {
                peers.Remove(peer);
                departures++;
                Log($"WS close {id}", console: true);
            }
        }
    }

    private static async Task WriteMessages(Peer peer, CancellationToken token)
    {
        try
        {
            await foreach (var bytes in peer.Messages.Reader.ReadAllAsync(token))
            {
                await peer.Socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException) { }
    }
    private async Task ReadMessages(Peer peer, CancellationToken token)
    {
        var buffer = new byte[1024];
        bool fragmented = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var frame = await peer.Socket.ReceiveAsync(buffer.AsMemory(), token);
                if (frame.MessageType == WebSocketMessageType.Close) { return; }
                if (frame.MessageType == WebSocketMessageType.Text && frame.EndOfMessage && frame.Count == 0 && !fragmented)
                {
                    lock (gate)
                    {
                        heartbeats++;
                        Log($"WS heartbeat {peer.RaceId} after {DateTimeOffset.UtcNow - peer.ConnectedAt:g}", console: true);
                    }
                }
                fragmented = !frame.EndOfMessage;
            }
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException) { }
    }
    private static IResult Invalid(string message) => Results.BadRequest(new { error = message });
    private void Log(string message, bool console = false)
    {
        var line = $"{DateTimeOffset.UtcNow:O} {message}";
        log.Enqueue(line);
        if (log.Count > 120) { log.Dequeue(); }
        if (console) { Console.WriteLine(line); }
    }

    private sealed class Peer(string id, WebSocket socket)
    {
        internal string RaceId { get; } = id;
        internal WebSocket Socket { get; } = socket;
        internal DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;
        internal Channel<byte[]> Messages { get; } = Channel.CreateBounded<byte[]>(128);
    }

    private sealed class Room(string id, string name)
    {
        internal string Id { get; } = id;
        internal string Name { get; } = name;
        internal bool Visible { get; set; } = true;
        internal bool AutoStart { get; set; }
        internal bool IsTeamRace { get; set; }
        internal string Status { get; set; } = "pending";
        internal DateTimeOffset? StartTime { get; set; }
        internal DateTimeOffset? EndTime { get; set; }
        internal int CountdownSeconds { get; set; } = 30;
        internal Dictionary<string, Runner> Participants { get; } = new()
        {
            ["Aster"] = new Runner("Aster", "joined", DateTimeOffset.UtcNow.AddSeconds(-2)),
            ["Birch"] = new Runner("Birch", "joined", DateTimeOffset.UtcNow.AddSeconds(-1))
        };
        internal object Snapshot() => new
        {
            raceId = Id, customName = Name, game = "Local Practice Game", displayGame = "Local Practice Game",
            category = "Any%", displayCategory = "Any%", Status, Visible, CountdownSeconds, AutoStart, StartTime, EndTime, IsTeamRace,
            participantCount = Participants.Count, readyParticipantCount = Participants.Values.Count(x => x.Status == "ready"),
            participants = Participants.Values.ToArray()
        };
    }
}
