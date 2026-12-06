using System;
using System.Globalization;

namespace LiveSplit.TheRun.Races;

internal sealed class RaceDisplay
{
    private static readonly string[] IsoFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd"];
    private static readonly TimeSpan GoDuration = TimeSpan.FromSeconds(1);
    private const long RotationTicks = 3 * TimeSpan.TicksPerSecond;
    private DateTimeOffset? goAt;
    private DateTimeOffset? lastLaunched;
    private bool goShown;
    private int connectionRevision;
    private long rankVersion = -1;
    private string rankUser;
    private string position;
    private bool awaitingOwnData;
    private long printedHundredths = -1;
    private string remainingText;
    private string rotation;
    private DateTimeOffset rotationStart;

    internal (string Name, string Value) GetInformation(RaceState race, string username, bool online, DateTimeOffset now,
        int revision = 0)
    {
        var phase = race.Status;
        var participant = race.StatusOf(username);
        var startTime = race.StartTime;
        var nextRotation = !online || race.Ended ? null : participant == "finished" ? "finished" :
            phase == "pending" && participant is "joined" or "ready" ? participant : null;
        if (nextRotation != rotation || now < rotationStart)
        {
            rotation = nextRotation;
            rotationStart = now;
        }
        bool canShowStart = online && (phase is "starting" or "progress") && participant != null &&
            participant is not ("abandoned" or "finished");

        if (goAt.HasValue && (!canShowStart || goAt != startTime || now - goAt.Value >= GoDuration || revision != connectionRevision))
        {
            RetireStart(now);
        }
        connectionRevision = revision;
        if (canShowStart && !goAt.HasValue && phase == "starting" && startTime > now &&
            (!lastLaunched.HasValue || startTime > lastLaunched))
        {
            goAt = startTime;
        }
        else if (canShowStart && !goAt.HasValue && startTime is { } elapsed && elapsed <= now &&
            (!lastLaunched.HasValue || elapsed > lastLaunched))
        {
            lastLaunched = elapsed;
        }

        if (phase is "finished" or "aborted") { return (string.Empty, string.Empty); }
        if (!online) { return ("Status", "Reconnecting"); }
        if (participant == null) { return (string.Empty, string.Empty); }
        if (participant == "abandoned") { return ("Result", "DNF"); }
        if (participant == "finished")
        {
            RefreshPosition(race, username, completed: true);
            return position != null && RotationItem(now, 2) == 1 ? ("Place", position) : ("Status", "Unconfirmed");
        }

        if (goAt is { } scheduled)
        {
            var sinceStart = now - scheduled;
            if (sinceStart >= TimeSpan.Zero && sinceStart < GoDuration)
            {
                goShown = true;
                return (string.Empty, "GO!");
            }
            if (sinceStart >= GoDuration || goShown) { RetireStart(now); }
        }

        if (phase == "starting")
        {
            return startTime is { } planned && planned > now && (!lastLaunched.HasValue || planned > lastLaunched)
                ? ("Starting in", FormatRemaining(planned - now)) : ("Status", "Starting");
        }
        if (phase == "progress" || participant == "confirmed")
        {
            RefreshPosition(race, username, participant == "confirmed");
            if (awaitingOwnData)
            {
                return ("Status", now - startTime >= TimeSpan.FromSeconds(10) ? "Not Connected" : "Awaiting Live Data");
            }
            return position != null ? ("Place", position) : ("Status", "Confirmed");
        }
        if (rotation != null)
        {
            var planned = race.StartMethod == "datetime" ? race.WillStartAt : null;
            switch (RotationItem(now, planned.HasValue ? 3 : 2))
            {
                case 1: return ("Participants", race.ParticipantOrder.Count.ToString(CultureInfo.InvariantCulture));
                case 2: return ("Countdown at", planned.Value.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.InvariantCulture));
            }
        }
        return ("Status", participant == "ready" ? "Ready" : "Not Ready");
    }

    private long RotationItem(DateTimeOffset now, int items) => (now - rotationStart).Ticks / RotationTicks % items;

    private void RefreshPosition(RaceState race, string username, bool completed)
    {
        if (rankVersion == race.StandingsVersion && rankUser == username) { return; }
        rankVersion = race.StandingsVersion;
        rankUser = username;
        position = null;
        var cutoff = race.StartTime?.ToUnixTimeMilliseconds() - RaceStandings.EarlyWindowMilliseconds;
        awaitingOwnData = !completed && !(race.Participants[username].StartedAt >= cutoff);
        if (awaitingOwnData)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("Ranking", "AwaitingOwnData",
                $"race={RaceDiagnosticLog.Id(race.Id)} started_at={race.Participants[username].StartedAt} early_cutoff={cutoff}");
#endif
            return;
        }
        var standings = RaceStandings.Calculate(race, username, onlyComparable: true);
        if (standings.Place is { } place)
        {
            position = RaceStandings.FormatPlace(place, standings.Count, race.ParticipantOrder.Count);
        }
    }

    private void RetireStart(DateTimeOffset now)
    {
        if (goAt.HasValue && (goShown || goAt <= now) && (!lastLaunched.HasValue || goAt > lastLaunched))
        {
            lastLaunched = goAt;
        }
        goAt = null;
        goShown = false;
    }

    private string FormatRemaining(TimeSpan remaining)
    {
        long hundredths = remaining.Ticks / (TimeSpan.TicksPerSecond / 100);
        if (hundredths == printedHundredths) { return remainingText; }
        long seconds = hundredths / 100;
        long fraction = hundredths % 100;
        remainingText = seconds < 60
            ? FormattableString.Invariant($"{seconds}.{fraction:00}")
            : FormattableString.Invariant($"{seconds / 60}:{seconds % 60:00}.{fraction:00}");
        printedHundredths = hundredths;
        return remainingText;
    }

    internal static DateTimeOffset? ParseTime(string value) =>
        DateTimeOffset.TryParseExact(value, IsoFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;
}
