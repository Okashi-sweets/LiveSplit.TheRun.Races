#if RACE_DIAGNOSTIC
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using LiveSplit.Model;

namespace LiveSplit.TheRun.Races;

internal sealed class RaceDiagnosticState
{
    private static readonly HashSet<string> LiveFields = new(StringComparer.Ordinal)
    {
        "runPercentageSplits", "runPercentageTime", "currentSplitIndex", "totalSplits", "currentTime",
        "gameTime", "startedAt", "splitStartedAt", "currentSplitName", "currentPrediction", "streaming",
        "delta", "runFinished", "bestPossibleTime", "estimatedFinishTime", "splitPredictions", "timeToNextSplit"
    };

    private (string Phase, DateTimeOffset? Start, TimeSpan? Countdown) prior;
    private (string Status, bool Live, double? Started, double? SplitStarted, double? Split, double? Total,
        double? Time, double? Estimate, double? Final) self;

    internal void Observe(RaceState race, string username, JsonElement payload, string source, bool roster, bool unjoined = false)
    {
        var state = (race.Status, race.StartTime, race.CountdownDuration);
        if (prior != state)
        {
            var canceled = prior.Phase == "starting" && state.Status == "pending";
            var changed = prior.Start.HasValue && state.StartTime.HasValue && prior.Start != state.StartTime;
            RaceDiagnosticLog.Write("Race", "State",
                $"race={RaceDiagnosticLog.Id(race.Id)} previous={prior.Phase} status={state.Status} countdown_s={state.CountdownDuration?.TotalSeconds} start_utc={state.StartTime:O} previous_start_utc={prior.Start:O} canceled={canceled} rescheduled={changed} {RaceDiagnosticLog.Clock(state.StartTime)}");
            prior = state;
        }

        RaceParticipant participant = null;
        if (username != null) { race.Participants.TryGetValue(username, out participant); }
        if (username != null && payload.ValueKind == JsonValueKind.Object)
        {
            if (roster)
            {
                var participants = Property(payload, "participants");
                if (participants.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in participants.EnumerateArray())
                    {
                        LogSelfPayload(race.Id, row, username, source, participant);
                    }
                }
            }
            else { LogSelfPayload(race.Id, payload, username, source, participant); }
        }
        var next = (Status: participant?.Status ?? (unjoined ? "unjoined" : null), Live: participant?.HasLiveData == true,
            Started: participant?.StartedAt, SplitStarted: participant?.SplitStartedAt, Split: participant?.SplitIndex,
            Total: participant?.TotalSplits, Time: participant?.CurrentTime, Estimate: participant?.Estimate,
            Final: participant?.DiagnosticFinalTime);
        if (self != next)
        {
            RaceDiagnosticLog.Write("Race", "Self",
                $"race={RaceDiagnosticLog.Id(race.Id)} previous={self.Status} status={next.Status} live={next.Live} started_at={next.Started} split_started_at={next.SplitStarted} split_index={next.Split} total_splits={next.Total} current_ms={next.Time} estimate_ms={next.Estimate} final_ms={next.Final} {RaceDiagnosticLog.Clock(state.StartTime)}");
            self = next;
        }
    }

    private static void LogSelfPayload(string raceId, JsonElement row, string username, string source, RaceParticipant participant)
    {
        if (row.ValueKind != JsonValueKind.Object || RaceEntry.ReadString(row, "user") != username) { return; }
        var status = RaceEntry.ReadString(row, "status");
        var live = Property(row, "liveData");
        var started = Property(live, "startedAt");
        var splitStarted = Property(live, "splitStartedAt");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        int unknown = 0;
        if (live.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in live.EnumerateObject())
            {
                var name = RaceState.FieldName(field);
                // Unknown property names can contain private data.
                if (LiveFields.Contains(name)) { fields.Add(name); }
                else { unknown++; }
            }
        }

        var parsed = RaceParticipant.ParseStartedAt(started);
        var parseResult = started.ValueKind switch
        {
            JsonValueKind.Undefined => "missing",
            JsonValueKind.Null => "null",
            _ => parsed.HasValue ? "ok" : "rejected"
        };
        RaceDiagnosticLog.Write("Race", "SelfLivePayload",
            $"race={RaceDiagnosticLog.Id(raceId)} source={source} status={(RaceState.IsParticipantStatus(status) ? status : Kind(Property(row, "status")))} status_effective={participant?.Status ?? "-"} live_kind={Kind(live)} live_fields=[{string.Join(",", fields)}] unknown_fields={unknown} started_at_kind={Kind(started)} started_at_raw={TimestampValue(started)} started_at_parse={parseResult} started_at_parsed={parsed?.ToString("R", CultureInfo.InvariantCulture) ?? "null"} started_at_effective={participant?.StartedAt?.ToString("R", CultureInfo.InvariantCulture) ?? "null"} split_started_at_kind={Kind(splitStarted)} split_started_at_raw={TimestampValue(splitStarted)}");
    }

    private static JsonElement Property(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? value : default;

    private static string Kind(JsonElement value) =>
        value.ValueKind == JsonValueKind.Undefined ? "Missing" : value.ValueKind.ToString();

    private static string TimestampValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) { return "null"; }
        if (value.ValueKind == JsonValueKind.Number)
        {
            var number = value.GetRawText();
            return number.Length <= 40 ? number : "<oversize>";
        }
        var text = RaceEntry.ReadStringValue(value);
        if (text != null && text.Length <= 40 &&
            ((text.Length is 10 or 13 && text.All(c => c is >= '0' and <= '9')) ||
             (text.All(c => c is >= '0' and <= '9' or '-' or '+' or ':' or '.' or 'T' or 'Z') && RaceDisplay.ParseTime(text).HasValue)))
        {
            return "\"" + text + "\"";
        }
        return value.ValueKind == JsonValueKind.String ? "<redacted>" : "-";
    }
}

internal sealed class RaceDiagnosticTimer
{
    private readonly LiveSplitState state;
    private readonly Func<DateTimeOffset?> scheduled;

    internal RaceDiagnosticTimer(LiveSplitState state, Func<DateTimeOffset?> scheduled)
    {
        this.state = state;
        this.scheduled = scheduled;
        state.OnStart += Started;
        state.OnSplit += Split;
        state.OnReset += Reset;
        state.OnSkipSplit += Skipped;
        state.OnUndoSplit += Undone;
        state.OnPause += Paused;
        state.OnResume += Resumed;
        state.OnUndoAllPauses += PausesUndone;
    }

    private void Started(object sender, EventArgs e) => Capture("Start");
    private void Split(object sender, EventArgs e) => Capture("Split");
    private void Reset(object sender, TimerPhase phase) => Capture("Reset", phase);
    private void Skipped(object sender, EventArgs e) => Capture("SkipSplit");
    private void Undone(object sender, EventArgs e) => Capture("UndoSplit");
    private void Paused(object sender, EventArgs e) => Capture("Pause");
    private void Resumed(object sender, EventArgs e) => Capture("Resume");
    private void PausesUndone(object sender, EventArgs e) => Capture("UndoAllPauses");

    private void Capture(string name, TimerPhase? previousPhase = null)
    {
        try
        {
            var time = state.CurrentTime;
            var started = state.AttemptStarted.Time;
            DateTime? attemptStart = started == default ? null : started;
            RaceDiagnosticLog.Write("Timer", name,
                $"phase={state.CurrentPhase} previous_phase={previousPhase} real_ms={time.RealTime?.TotalMilliseconds:F3} game_ms={time.GameTime?.TotalMilliseconds:F3} attempt_started_utc={attemptStart:O} attempt_duration_ms={state.CurrentAttemptDuration.TotalMilliseconds:F3} split_index={state.CurrentSplitIndex} offset_ms={state.Run?.Offset.TotalMilliseconds:F3} attempts={state.Run?.AttemptCount} method={state.CurrentTimingMethod} game_initialized={state.IsGameTimeInitialized} game_paused={state.IsGameTimePaused} {RaceDiagnosticLog.Clock(scheduled())}");
        }
        catch (Exception error)
        {
            RaceDiagnosticLog.Error("Timer." + name, error);
        }
    }

    internal void Detach()
    {
        state.OnStart -= Started;
        state.OnSplit -= Split;
        state.OnReset -= Reset;
        state.OnSkipSplit -= Skipped;
        state.OnUndoSplit -= Undone;
        state.OnPause -= Paused;
        state.OnResume -= Resumed;
        state.OnUndoAllPauses -= PausesUndone;
    }
}
#endif
