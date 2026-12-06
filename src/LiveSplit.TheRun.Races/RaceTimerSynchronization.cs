using System;
using System.Collections.Generic;
using LiveSplit.Model;

namespace LiveSplit.TheRun.Races;

internal sealed class RaceTimerSynchronization : IDisposable
{
    private static readonly TimeSpan MaxCountdown = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);
    private readonly TimerModel model;
    private readonly Action clearResult;
    private readonly HashSet<DateTimeOffset> handledStarts = new();
    private string raceId;
    private DateTimeOffset? observedStart;
    private bool handledCountdown;
    private bool raceBegun;
    private TimeSpan? pendingOffset;
    private (IRun Run, TimeSpan Original, TimeSpan Applied)? offset;
#if RACE_DIAGNOSTIC
    private (string Reason, DateTimeOffset? Schedule) lastSkip;
#endif

    internal RaceTimerSynchronization(LiveSplitState state, Action clearResult = null)
    {
        this.clearResult = clearResult;
        model = new TimerModel { CurrentState = state };
        state.OnStart += OnStart;
        state.OnReset += OnReset;
        state.RunManuallyModified += OnRunManuallyModified;
    }

    internal LiveSplitState State => model.CurrentState;
    internal static DateTimeOffset Now => new(TimeStamp.CurrentDateTime.Time);

    internal bool Observe(RaceState race, string username, bool enabled = true, DateTimeOffset? now = null)
    {
        if (raceId != race.Id)
        {
            Release();
            raceId = race.Id;
            observedStart = null;
            handledStarts.Clear();
            handledCountdown = false;
            raceBegun = false;
#if RACE_DIAGNOSTIC
            lastSkip = default;
#endif
        }

        if (race.Status == "progress") { raceBegun = true; }
        pendingOffset = null;
        var status = race.StatusOf(username);
        var countdown = race.CountdownDuration;
        if (!raceBegun && race.Status == "pending")
        {
            if (observedStart is { } canceled)
            {
                handledStarts.Add(canceled);
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("Sync", "Canceled", $"race={RaceDiagnosticLog.Id(raceId)} scheduled_utc={canceled:O} {RaceDiagnosticLog.Clock(canceled)}");
#endif
            }
            observedStart = null;
            handledCountdown = false;
            if (enabled)
            {
                pendingOffset = (status is "joined" or "ready") && countdown <= MaxCountdown ? -countdown : null;
                if (State.CurrentPhase == TimerPhase.NotRunning) { ApplyPendingOffset(); }
            }
            return false;
        }
        if (raceBegun || race.Status != "starting")
        {
#if RACE_DIAGNOSTIC
            if (race.Status == "starting") { LogSkip("race_already_started", race.StartTime); }
#endif
            RestoreStoppedOffset();
            return false;
        }

        var remaining = Remaining(race, now ?? Now);
        observedStart = remaining.HasValue ? race.StartTime : null;
        if (observedStart is not { } scheduled || remaining <= TimeSpan.Zero)
        {
#if RACE_DIAGNOSTIC
            LogSkip(remaining.HasValue ? "expired" : "missing_or_invalid_countdown", race.StartTime);
#endif
            if (observedStart.HasValue) { handledStarts.Add(observedStart.Value); }
            RestoreStoppedOffset();
            return false;
        }
        if (State.CurrentPhase != TimerPhase.NotRunning)
        {
            MarkStarted(scheduled);
#if RACE_DIAGNOSTIC
            LogSkip("timer_running", scheduled);
#endif
        }

        if (!enabled || handledCountdown || handledStarts.Contains(scheduled))
        {
#if RACE_DIAGNOSTIC
            if (State.CurrentPhase == TimerPhase.NotRunning) { LogSkip(!enabled ? "disabled" : "already_handled", scheduled); }
#endif
            return false;
        }
        if (status == "joined") { ApplyOffset(-countdown.Value); }
        if (status != "ready" || State.Run is not { Count: > 0 } run)
        {
#if RACE_DIAGNOSTIC
            LogSkip(status != "ready" ? "participant_not_ready" : "no_segments", scheduled);
#endif
            return false;
        }
        if (offset is { } saved && ReferenceEquals(run, saved.Run) && run.Offset != saved.Applied)
        {
#if RACE_DIAGNOSTIC
            LogSkip("offset_edited", scheduled);
            LogOffsetHeld("ChangeSkipped", saved, run);
#endif
            return false;
        }
        return true;
    }

    internal void StartIfEligible(RaceState race, string username, DateTimeOffset? now = null)
    {
        if (raceBegun || race.Id != raceId || race.Status != "starting" || observedStart is not { } scheduled ||
            race.StartTime != scheduled || handledCountdown || handledStarts.Contains(scheduled) || race.StatusOf(username) != "ready")
        {
#if RACE_DIAGNOSTIC
            LogSkip("queued_eligibility_changed", race.StartTime);
#endif
            return;
        }

#if RACE_DIAGNOSTIC
        var systemUtc = DateTime.UtcNow;
        var corrected = TimeStamp.CurrentDateTime;
        var calculatedAt = now ?? new DateTimeOffset(corrected.Time);
#else
        var calculatedAt = now ?? Now;
#endif
        if (Remaining(race, calculatedAt) is not { } remaining || remaining <= TimeSpan.Zero)
        {
#if RACE_DIAGNOSTIC
            LogSkip("queued_expired_or_invalid", scheduled);
#endif
            return;
        }

#if RACE_DIAGNOSTIC
        var before = State.Run?.Offset;
        var hadOriginal = offset is { } prior && ReferenceEquals(prior.Run, State.Run);
        if (!ApplyOffset(-remaining, logApplied: false))
#else
        if (!ApplyOffset(-remaining))
#endif
        {
#if RACE_DIAGNOSTIC
            LogSkip("offset_not_applied", scheduled);
#endif
            return;
        }

        MarkStarted(scheduled);
        model.Start();
#if RACE_DIAGNOSTIC
        try
        {
            var realTime = State.CurrentTime.RealTime;
            LogOffsetApplied(before.GetValueOrDefault(), !hadOriginal);
            RaceDiagnosticLog.Write("Sync", "AutoStart",
                $"race={RaceDiagnosticLog.Id(raceId)} reason=ready_before_deadline scheduled_utc={scheduled:O} calculated_utc={calculatedAt:O} remaining_ms={remaining.TotalMilliseconds:F3} real_ms={realTime?.TotalMilliseconds:F3} {RaceDiagnosticLog.Clock(scheduled, corrected, systemUtc)}");
        }
        catch (Exception error) { RaceDiagnosticLog.Error("Sync.AutoStartRead", error); }
#endif
    }

    private static TimeSpan? Remaining(RaceState race, DateTimeOffset now)
    {
        var remaining = race.StartTime - now;
        return race.CountdownDuration <= MaxCountdown && remaining <= race.CountdownDuration + StartTolerance ? remaining : null;
    }

    private bool ApplyOffset(TimeSpan value
#if RACE_DIAGNOSTIC
        , bool logApplied = true
#endif
    )
    {
        if (State.CurrentPhase != TimerPhase.NotRunning || State.Run is not { Count: > 0 } run) { return false; }
        ReconcileRun();
        if (offset is { } saved && run.Offset != saved.Applied)
        {
#if RACE_DIAGNOSTIC
            LogOffsetHeld("ChangeSkipped", saved, run);
#endif
            return false;
        }
#if RACE_DIAGNOSTIC
        var before = run.Offset;
        var first = !offset.HasValue;
#endif
        offset = (run, offset?.Original ?? run.Offset, value);
        if (run.Offset != value)
        {
            run.Offset = value;
        }
#if RACE_DIAGNOSTIC
        if (logApplied && (first || before != value)) { LogOffsetApplied(before, first); }
#endif
        return true;
    }

    private void RestoreOffset()
    {
        ReconcileRun();
        RestoreOwnedOffset();
    }

    private void ReconcileRun(bool timerReset = false)
    {
        if (offset is not { } saved || State.Run is not { } run || ReferenceEquals(saved.Run, run)) { return; }

        // Edit Splits Cancel clones the Run and shares its settings XML. Loading splits parses a new XML node.
        bool clone = saved.Run.AutoSplitterSettings is { } settings && ReferenceEquals(settings, run.AutoSplitterSettings) &&
            string.Equals(saved.Run.FilePath, run.FilePath, StringComparison.OrdinalIgnoreCase);
        // The stock Timer Only Reset handler replaces the empty run and copies its current offset before this event reaches us.
        bool timerOnlyCopy = timerReset && State.Form != null && IsTimerOnlyRun(saved.Run) && IsTimerOnlyRun(run) &&
            run.AttemptCount == 0 && run.Offset == saved.Run.Offset;
#if RACE_DIAGNOSTIC
        RaceDiagnosticLog.Write("Offset", "RunChanged", $"race={RaceDiagnosticLog.Id(raceId)} current_ms={run.Offset.TotalMilliseconds:F3} clone={clone} timer_only_reset={timerOnlyCopy}");
#endif
        RestoreOwnedOffset();
        offset = clone || timerOnlyCopy ? (run, saved.Original, saved.Applied) : null;
    }

    private static bool IsTimerOnlyRun(IRun run) => run.GetType() == typeof(Run) && run.Count == 1 &&
        string.IsNullOrEmpty(run.FilePath) && string.IsNullOrEmpty(run.GameName) && string.IsNullOrEmpty(run.CategoryName) &&
        string.IsNullOrEmpty(run[0].Name);

    private void RestoreOwnedOffset()
    {
        if (offset is { } saved && saved.Run.Offset == saved.Applied)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("Offset", "Restored", $"race={RaceDiagnosticLog.Id(raceId)} before_ms={saved.Applied.TotalMilliseconds:F3} restored_ms={saved.Original.TotalMilliseconds:F3} current_run={ReferenceEquals(saved.Run, State.Run)}");
#endif
            saved.Run.Offset = saved.Original;
            offset = null;
        }
#if RACE_DIAGNOSTIC
        else if (offset is { } edited) { LogOffsetHeld("RestoreSkipped", edited, State.Run); }
#endif
    }

    private void ApplyPendingOffset()
    {
        if (pendingOffset is { } waiting) { ApplyOffset(waiting); }
        else { RestoreOffset(); }
    }

    internal void Disconnect()
    {
        pendingOffset = null;
        RestoreStoppedOffset();
    }

    private void RestoreStoppedOffset()
    {
        if (State.CurrentPhase == TimerPhase.NotRunning) { RestoreOffset(); }
    }

    internal void Release()
    {
        pendingOffset = null;
        RestoreOffset();
        offset = null;
    }

    private void MarkStarted(DateTimeOffset scheduled)
    {
        handledCountdown = true;
        handledStarts.Add(scheduled);
    }

    private void OnStart(object sender, EventArgs e)
    {
        clearResult?.Invoke();
        if (observedStart is { } scheduled) { MarkStarted(scheduled); }
    }

    private void OnReset(object sender, TimerPhase phase)
    {
        clearResult?.Invoke();
        ReconcileRun(timerReset: true);
        ApplyPendingOffset();
    }

    private void OnRunManuallyModified(object sender, EventArgs e) => ReconcileRun();

#if RACE_DIAGNOSTIC
    private (string Action, TimeSpan Current, bool CurrentRun) lastOffsetSkip;

    private void LogSkip(string reason, DateTimeOffset? schedule)
    {
        if (lastSkip == (reason, schedule)) { return; }
        lastSkip = (reason, schedule);
        RaceDiagnosticLog.Write("Sync", "AutoStartSkipped",
            $"race={RaceDiagnosticLog.Id(raceId)} reason={reason} scheduled_utc={schedule:O} {RaceDiagnosticLog.Clock(schedule)}");
    }

    private void LogOffsetApplied(TimeSpan before, bool first)
    {
        if (offset is not { } saved) { return; }
        lastOffsetSkip = default;
        RaceDiagnosticLog.Write("Offset", "Applied",
            $"race={RaceDiagnosticLog.Id(raceId)} before_ms={before.TotalMilliseconds:F3} applied_ms={saved.Applied.TotalMilliseconds:F3} original_ms={saved.Original.TotalMilliseconds:F3} original_recorded={first}");
    }

    private void LogOffsetHeld(string action, (IRun Run, TimeSpan Original, TimeSpan Applied) saved, IRun current)
    {
        var actual = saved.Run.Offset;
        var isCurrent = ReferenceEquals(saved.Run, current);
        if (lastOffsetSkip == (action, actual, isCurrent)) { return; }
        lastOffsetSkip = (action, actual, isCurrent);
        RaceDiagnosticLog.Write("Offset", action,
            $"race={RaceDiagnosticLog.Id(raceId)} reason=user_edit actual_ms={actual.TotalMilliseconds:F3} applied_ms={saved.Applied.TotalMilliseconds:F3} original_ms={saved.Original.TotalMilliseconds:F3} current_run={isCurrent}");
    }
#endif

    public void Dispose()
    {
        Release();
        State.OnStart -= OnStart;
        State.OnReset -= OnReset;
        State.RunManuallyModified -= OnRunManuallyModified;
    }
}
