using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace LiveSplit.TheRun.Races;

internal sealed class RaceState(string id)
{
    private readonly Dictionary<string, RaceParticipant> participants = new(StringComparer.Ordinal);
    private readonly List<string> participantOrder = new();
    private string customName;
    private string name;
    private string displayGame;
    private string game;
    private int? participantCount;

    internal string Id { get; } = id;
    internal string Status { get; private set; }
    internal string Category { get; private set; }
    internal DateTimeOffset? StartTime { get; private set; }
    internal string StartMethod { get; private set; }
    internal DateTimeOffset? WillStartAt { get; private set; }
    internal TimeSpan? CountdownDuration { get; private set; }
    internal long StandingsVersion { get; private set; }
    internal bool Ended => Status is "finished" or "aborted";
    internal string Name => customName ?? name ?? displayGame ?? game ?? Id;
    internal int NumEntrants => participantCount ?? participants.Count;
    internal IReadOnlyDictionary<string, RaceParticipant> Participants => participants;
    internal IReadOnlyList<string> ParticipantOrder => participantOrder;

    internal string StatusOf(string username) => username != null && participants.TryGetValue(username, out var participant)
        ? participant.Status : null;

    internal void Replace(JsonElement snapshot)
    {
        // A finished detail can carry results without a roster.
        if (RaceEntry.ReadString(snapshot, "status") == "finished" &&
            (!snapshot.TryGetProperty("participants", out var roster) || roster.ValueKind != JsonValueKind.Array))
        {
            ApplyRace(snapshot);
            return;
        }
        participants.Clear();
        participantOrder.Clear();
        Status = Category = customName = name = displayGame = game = null;
        participantCount = null;
        StartTime = WillStartAt = null;
        StartMethod = null;
        CountdownDuration = null;
        StandingsVersion++;
        ApplyRace(snapshot);
    }

    internal void Apply(RaceMessage update)
    {
        if (Ended)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("Race", "UpdateIgnored", $"race={RaceDiagnosticLog.Id(Id)} reason=ended");
#endif
            return;
        }
        if (update.IsRace)
        {
            var next = RaceEntry.ReadString(update.Data, "status");
            // A socket frame has no revision. Pre-start frames contradict a running race.
            if (Status == "progress" && next is "starting" or "pending")
            {
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("Race", "UpdateIgnored", $"race={RaceDiagnosticLog.Id(Id)} reason=prestart_after_progress status={next}");
#endif
                return;
            }
            ApplyRace(update.Data);
        }
        else { ApplyParticipant(update.Data); }
    }

    private void ApplyRace(JsonElement data)
    {
        foreach (var field in data.EnumerateObject())
        {
            var value = field.Value;
            switch (FieldName(field))
            {
                case "participants" when value.ValueKind == JsonValueKind.Array:
                    foreach (var participant in value.EnumerateArray()) { ApplyParticipant(participant); }
                    break;
                case "status" when RaceEntry.ReadStringValue(value) is { } status && IsRaceStatus(status):
                    Status = status;
                    break;
                case "startTime":
                    var start = RaceDisplay.ParseTime(RaceEntry.ReadStringValue(value));
                    if (StartTime != start) { StandingsVersion++; }
                    StartTime = start;
                    break;
                case "startMethod": StartMethod = RaceEntry.ReadStringValue(value); break;
                case "willStartAt": WillStartAt = RaceDisplay.ParseTime(RaceEntry.ReadStringValue(value)); break;
                case "category":
                    var category = RaceEntry.ReadStringValue(value);
                    if (Category != category) { StandingsVersion++; }
                    Category = category;
                    break;
                case "countdownSeconds": CountdownDuration = ParseCountdown(value); break;
                case "participantCount":
                    participantCount = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count)
                        ? Math.Max(0, count) : (int?)null;
                    break;
                case "customName": customName = ReadName(value); break;
                case "name": name = ReadName(value); break;
                case "displayGame": displayGame = ReadName(value); break;
                case "game": game = ReadName(value); break;
            }
        }
    }

    private static TimeSpan? ParseCountdown(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double seconds) ||
            seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return null;
        }
        try { return TimeSpan.FromSeconds(seconds); }
        catch (OverflowException) { return null; }
    }

    private void ApplyParticipant(JsonElement update)
    {
        if (update.ValueKind != JsonValueKind.Object) { return; }
        var user = RaceEntry.ReadString(update, "user");
        var status = RaceEntry.ReadString(update, "status");
        var race = RaceEntry.ReadString(update, "raceId");
        if (string.IsNullOrWhiteSpace(user) || (race != null && race != Id)) { return; }
        if (status == "unjoined")
        {
            if (participants.Remove(user))
            {
                participantOrder.Remove(user);
                StandingsVersion++;
            }
            return;
        }
        if (!participants.TryGetValue(user, out var participant))
        {
            participant = new RaceParticipant();
            participants.Add(user, participant);
            participantOrder.Add(user);
            StandingsVersion++;
        }
        if (participant.Apply(update)) { StandingsVersion++; }
    }

    internal static bool IsRaceStatus(string status) => status is "pending" or "starting" or "progress" or "finished" or "aborted";
    internal static bool IsParticipantStatus(string status) => status is "joined" or "ready" or "started" or "finished" or "confirmed" or "abandoned" or "unjoined";

    private static string ReadName(JsonElement value)
    {
        var text = RaceEntry.ReadStringValue(value);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    internal static string FieldName(JsonProperty field)
    {
        try { return field.Name; }
        catch (InvalidOperationException) { return null; }
    }
}

internal sealed class RaceParticipant
{
    internal string Status { get; private set; }
    internal bool HasLiveData { get; private set; }
    internal double? FinalTime { get; private set; }
    internal double? AbandonedAt { get; private set; }
    internal double? JoinedAt { get; private set; }
    internal double? StartedAt { get; private set; }
    internal double? TotalSplits { get; private set; }
    internal double? SplitIndex { get; private set; }
    internal double? CurrentTime { get; private set; }
    internal double? Estimate { get; private set; }
#if RACE_DIAGNOSTIC
    internal double? SplitStartedAt { get; private set; }
    internal double? DiagnosticFinalTime { get; private set; }
#endif

    internal bool Apply(JsonElement update)
    {
        var previous = RankingFields();
        foreach (var field in update.EnumerateObject())
        {
            var value = field.Value;
            switch (RaceState.FieldName(field))
            {
                case "status" when RaceEntry.ReadStringValue(value) is { } status && RaceState.IsParticipantStatus(status):
                    Status = status;
                    break;
                case "finalTime":
                    var finalTime = Number(value);
#if RACE_DIAGNOSTIC
                    DiagnosticFinalTime = finalTime;
#endif
                    FinalTime = Nonzero(finalTime);
                    break;
                case "joinedAtDate": JoinedAt = Timestamp(value); break;
                case "abandondedAtDate": AbandonedAt = Timestamp(value); break;
                case "liveData" when value.ValueKind == JsonValueKind.Null:
                    HasLiveData = false;
                    StartedAt = SplitIndex = TotalSplits = CurrentTime = Estimate = null;
#if RACE_DIAGNOSTIC
                    SplitStartedAt = null;
#endif
                    break;
                case "liveData" when value.ValueKind == JsonValueKind.Object:
                    HasLiveData = true;
                    foreach (var liveField in value.EnumerateObject())
                    {
                        var liveValue = liveField.Value;
                        switch (RaceState.FieldName(liveField))
                        {
                            case "startedAt": StartedAt = ParseStartedAt(liveValue); break;
                            case "currentSplitIndex": SplitIndex = Number(liveValue); break;
                            case "totalSplits": TotalSplits = Number(liveValue); break;
                            case "currentTime": CurrentTime = Number(liveValue); break;
                            case "estimatedFinishTime": Estimate = Nonzero(Number(liveValue)); break;
#if RACE_DIAGNOSTIC
                            case "splitStartedAt": SplitStartedAt = Number(liveValue); break;
#endif
                        }
                    }
                    break;
            }
        }
        return previous != RankingFields();
    }

    private (string, bool, double?, double?, double?, double?, double?, double?, double?, double?) RankingFields() =>
        (Status, HasLiveData, FinalTime, AbandonedAt, JoinedAt, StartedAt, TotalSplits, SplitIndex, CurrentTime, Estimate);

    private static double? Number(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) ? Finite(number) : null;

    internal static double? ParseStartedAt(JsonElement value) =>
        RaceEntry.ReadStringValue(value) is { } text && text.IndexOf('\0') < 0 &&
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
            ? Finite(number) : Number(value);

    private static double? Finite(double number) => !double.IsNaN(number) && !double.IsInfinity(number) ? number : (double?)null;

    private static double? Nonzero(double? value) => value == 0 ? null : value;

    // JavaScript's Date(null) is the Unix epoch. An absent field keeps the previous value.
    private static double? Timestamp(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? 0 : RaceDisplay.ParseTime(RaceEntry.ReadStringValue(value))?.ToUnixTimeMilliseconds();
}

internal sealed class RaceMessage(bool isRace, JsonElement data, int size)
{
    internal bool IsRace { get; } = isRace;
    internal JsonElement Data { get; } = data;
    internal int Size { get; } = size;

    internal static RaceMessage Parse(ReadOnlyMemory<byte> body, string raceId)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                RaceEntry.ReadString(data, "raceId") != raceId)
            {
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("WebSocket", "Ignored", $"race={RaceDiagnosticLog.Id(raceId)} reason=invalid_envelope_or_race");
#endif
                return null;
            }
            var type = RaceEntry.ReadString(root, "type");
            if (type == "raceUpdate" || (type == "participantUpdate" && !string.IsNullOrWhiteSpace(RaceEntry.ReadString(data, "user"))))
            {
                return new RaceMessage(type == "raceUpdate", data.Clone(), body.Length);
            }
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("WebSocket", "Ignored", $"race={RaceDiagnosticLog.Id(raceId)} reason={(type == "participantUpdate" ? "missing_participant" : "unknown_type")}");
#endif
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("WebSocket.InvalidFrame", error);
#endif
        }
        return null;
    }
}
