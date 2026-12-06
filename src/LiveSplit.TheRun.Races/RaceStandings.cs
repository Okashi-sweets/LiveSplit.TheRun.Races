using System;
using System.Linq;
using System.Text.Json;
#if RACE_DIAGNOSTIC
using System.Collections.Generic;
#endif

namespace LiveSplit.TheRun.Races;

// Comparison rules adapted from TheRun's sort-race-participants.ts, MIT (see THIRD-PARTY-NOTICES.txt).
internal static class RaceStandings
{
    internal const int EarlyWindowMilliseconds = 60000;

    internal static string FormatOrdinal(int place)
    {
        var suffix = place % 100 is 11 or 12 or 13 ? "th" : (place % 10) switch
        {
            1 => "st", 2 => "nd", 3 => "rd", _ => "th"
        };
        return FormattableString.Invariant($"{place}{suffix}");
    }

    internal static string FormatPlace(int place, int count, int total) =>
        FormattableString.Invariant($"{FormatOrdinal(place)} / {count} ({total})");

    internal static string FinalResult(RaceState race, string username, JsonElement terminal)
    {
        if (race.Status != "finished") { return null; }
        var total = race.NumEntrants;
        if (terminal.ValueKind == JsonValueKind.Object &&
            terminal.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in results.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || RaceEntry.ReadString(row, "name") != username) { continue; }
                var status = RaceEntry.ReadString(row, "status");
                if (status == "abandoned") { return "DNF"; }
                if (status is "finished" or "confirmed" && row.TryGetProperty("position", out var value) &&
                    value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int place) && place > 0 && place <= total)
                {
                    return FormattableString.Invariant($"{FormatOrdinal(place)} / {total}");
                }
            }
        }
        if (race.StatusOf(username) == "abandoned") { return "DNF"; }
        if (race.StatusOf(username) != "confirmed" || race.Participants.Count != total ||
            race.Participants.Values.Any(entry => entry.Status != "abandoned" && (entry.Status != "confirmed" || !entry.FinalTime.HasValue)))
        {
            return null;
        }
        var ranking = Calculate(race, username, onlyComparable: true);
        return ranking.Place is { } rank && ranking.Count == total ? FormattableString.Invariant($"{FormatOrdinal(rank)} / {total}") : null;
    }

    internal static (string[] Order, int? Place, int Count) Calculate(RaceState race, string username, bool onlyComparable = false)
    {
        var entries = new Entry[race.ParticipantOrder.Count];
        var earlyCutoff = race.StartTime?.ToUnixTimeMilliseconds() - EarlyWindowMilliseconds;
        bool is602 = race.Category?.Contains("602") == true;
        int ownIndex = -1;
#if RACE_DIAGNOSTIC
        var diagnostic = onlyComparable ? new RankDiagnostic() : null;
#endif
        for (int i = 0; i < entries.Length; i++)
        {
            var user = race.ParticipantOrder[i];
            var participant = race.Participants[user];
            entries[i] = new Entry(user, participant, earlyCutoff);
#if RACE_DIAGNOSTIC
            diagnostic?.Observe(participant);
#endif
            if (user == username) { ownIndex = i; }
        }

        // V8 treats unavailable comparisons as ties. For the tracked runner, require enough data for a place.
        bool knowPlace = ownIndex >= 0 && !entries[ownIndex].Abandoned && entries[ownIndex].HasResultData;
        if (onlyComparable && !knowPlace)
        {
#if RACE_DIAGNOSTIC
            diagnostic?.Write(race, null, 0);
#endif
            return ([], null, 0);
        }
        int count = entries.Length;
        if (knowPlace)
        {
            var own = entries[ownIndex];
            int included = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                bool comparable = i == ownIndex || entry.HasResultData &&
                    (!onlyComparable || entry.FinalTime.HasValue || entry.Abandoned || entry.CurrentRun) &&
                    Compare(own, entry, is602).HasValue;
                if (onlyComparable)
                {
                    if (comparable)
                    {
                        entries[included++] = entry;
#if RACE_DIAGNOSTIC
                        diagnostic?.Include(i == ownIndex, entry);
#endif
                    }
                }
                else if (!comparable)
                {
                    knowPlace = false;
                    break;
                }
            }
            if (onlyComparable) { count = included; }
        }

        if (count > 1) { Sort(entries, new Entry[count], 0, count, is602); }
        int? place = null;
        for (int i = 0; knowPlace && i < count; i++)
        {
            if (entries[i].User != username) { continue; }
            place = i + 1;
            break;
        }
#if RACE_DIAGNOSTIC
        diagnostic?.Write(race, place, count);
#endif
        return (onlyComparable ? [] : Array.ConvertAll(entries, entry => entry.User), place, count);
    }

#if RACE_DIAGNOSTIC
    private sealed class RankDiagnostic
    {
        private readonly Dictionary<string, int> statuses = new(StringComparer.Ordinal);
        private int live, own, finalTime, abandoned, currentRun;

        internal void Observe(RaceParticipant participant)
        {
            var status = participant.Status ?? "unknown";
            statuses.TryGetValue(status, out var count);
            statuses[status] = count + 1;
            if (participant.HasLiveData) { live++; }
        }

        internal void Include(bool isOwn, Entry entry)
        {
            if (isOwn) { own++; }
            else if (entry.FinalTime.HasValue) { finalTime++; }
            else if (entry.Abandoned) { abandoned++; }
            else if (entry.CurrentRun) { currentRun++; }
        }

        internal void Write(RaceState race, int? place, int count)
        {
            var total = race.ParticipantOrder.Count;
            var position = place is { } rank ? $"\"{FormatPlace(rank, count, total)}\"" : "none";
            RaceDiagnosticLog.Write("Ranking", "Calculated",
                $"race={RaceDiagnosticLog.Id(race.Id)} total={total} statuses=[{string.Join(",", statuses.Select(status => FormattableString.Invariant($"{status.Key}:{status.Value}")))}] live={live} comparable={count} included_self={own} included_final_time={finalTime} included_abandoned={abandoned} included_current_run={currentRun} position={position}");
        }
    }
#endif

    // Pairwise comparisons with mixed split counts can cycle. Merge sort keeps ties stable without
    // relying on the transitive-comparator contract of Array.Sort or replacing the official rules.
    private static void Sort(Entry[] values, Entry[] work, int start, int end, bool is602)
    {
        if (end - start < 2) { return; }
        int middle = start + (end - start) / 2;
        Sort(values, work, start, middle, is602);
        Sort(values, work, middle, end, is602);
        int left = start;
        int right = middle;
        for (int i = start; i < end; i++)
        {
            if (left < middle && (right == end || (Compare(values[left], values[right], is602) ?? 0) <= 0))
            {
                work[i] = values[left++];
            }
            else { work[i] = values[right++]; }
        }
        Array.Copy(work, start, values, start, end - start);
    }

    private static int? Compare(Entry a, Entry b, bool is602)
    {
        if (a.FinalTime.HasValue || b.FinalTime.HasValue)
        {
            if (!a.FinalTime.HasValue) { return 1; }
            if (!b.FinalTime.HasValue) { return -1; }
            return CompareNumbers(a.FinalTime, b.FinalTime);
        }
        if (a.Abandoned || b.Abandoned)
        {
            if (a.Abandoned != b.Abandoned) { return a.Abandoned ? 1 : -1; }
            return CompareNumbers(b.AbandonedAt, a.AbandonedAt);
        }
        if (!a.HasLiveData && !b.HasLiveData) { return CompareNumbers(a.JoinedAt, b.JoinedAt); }
        if (a.HasLiveData != b.HasLiveData) { return a.HasLiveData ? -1 : 1; }

        // The official comparator returns +1 in both directions when both runs are early.
        if (a.Early && b.Early) { return 0; }
        if (a.Early || b.Early) { return a.Early ? 1 : -1; }

        if (is602)
        {
            bool shortA = a.TotalSplits < 400;
            bool shortB = b.TotalSplits < 400;
            if (shortA && shortB) { return string.CompareOrdinal(a.User, b.User); }
            if (shortA != shortB) { return shortA ? 1 : -1; }
        }

        if (a.Estimate.HasValue && b.Estimate.HasValue) { return CompareNumbers(a.Estimate, b.Estimate); }
        if (a.TotalSplits == b.TotalSplits)
        {
            var split = CompareNumbers(b.SplitIndex, a.SplitIndex);
            return split == 0 ? CompareNumbers(a.CurrentTime, b.CurrentTime) : split;
        }
        if (a.Estimate.HasValue != b.Estimate.HasValue) { return a.Estimate.HasValue ? -1 : 1; }
        return CompareNumbers(a.JoinedAt, b.JoinedAt);
    }

    private static int? CompareNumbers(double? first, double? second) =>
        first.HasValue && second.HasValue ? first.Value.CompareTo(second.Value) : (int?)null;

    private readonly struct Entry
    {
        internal Entry(string user, RaceParticipant participant, long? earlyCutoff)
        {
            User = user;
            FinalTime = participant.FinalTime;
            AbandonedAt = participant.AbandonedAt;
            JoinedAt = participant.JoinedAt;
            string status = participant.Status;
            Abandoned = status == "abandoned";
            HasResultData = status != null && (status is not ("finished" or "confirmed") || FinalTime.HasValue);
            HasLiveData = participant.HasLiveData;
            Early = participant.StartedAt < earlyCutoff;
            CurrentRun = participant.StartedAt >= earlyCutoff;
            TotalSplits = participant.TotalSplits;
            SplitIndex = participant.SplitIndex;
            CurrentTime = participant.CurrentTime;
            Estimate = participant.Estimate;
        }

        internal string User { get; }
        internal bool Abandoned { get; }
        internal bool HasResultData { get; }
        internal bool HasLiveData { get; }
        internal bool Early { get; }
        internal bool CurrentRun { get; }
        internal double? FinalTime { get; }
        internal double? AbandonedAt { get; }
        internal double? JoinedAt { get; }
        internal double? TotalSplits { get; }
        internal double? SplitIndex { get; }
        internal double? CurrentTime { get; }
        internal double? Estimate { get; }
    }
}
