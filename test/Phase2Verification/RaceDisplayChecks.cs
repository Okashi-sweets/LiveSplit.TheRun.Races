using System;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LiveSplit.TheRun.Races;

internal static partial class Program
{
    private static void RaceDisplayChecks()
    {
        foreach (var (place, text) in new[] { (1, "1st"), (2, "2nd"), (3, "3rd"), (4, "4th"), (11, "11th"),
            (12, "12th"), (13, "13th"), (21, "21st"), (22, "22nd"), (23, "23rd"), (111, "111th") })
        {
            Assert(RaceStandings.FormatOrdinal(place) == text, "English ordinal " + text);
        }

        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("StandingsFixtures.json"))
        using (var fixtures = JsonDocument.Parse(stream))
        {
            int checkedCases = 0;
            foreach (var fixture in fixtures.RootElement.EnumerateArray())
            {
                var state = new RaceState(TrackingId);
                state.Replace(fixture.GetProperty("race").Clone());
                var actual = RaceStandings.Calculate(state, fixture.GetProperty("user").GetString());
                var expected = fixture.GetProperty("order").EnumerateArray().Select(u => u.GetString());
                var expectedPlace = fixture.GetProperty("place");
                Assert(actual.Order.SequenceEqual(expected) && actual.Place ==
                    (expectedPlace.ValueKind == JsonValueKind.Null ? (int?)null : expectedPlace.GetInt32()),
                    fixture.GetProperty("name").GetString());
                if (fixture.TryGetProperty("officialOrder", out _))
                {
                    VerifyRenderFrequency(fixture.GetProperty("race"), expected);
                }
                checkedCases++;
            }
            Console.WriteLine($"C# standings verified {checkedCases} shared fixtures.");
        }

        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        Assert(RaceDisplay.ParseTime("2026-12-01T09:01:25.320+09:00") == RaceDisplay.ParseTime("2026-12-01T00:01:25.320Z") &&
            RaceDisplay.ParseTime("2026-12-01T09:01:25.320+0900") == now.AddSeconds(85.32), "ISO offsets represent the same UTC instant");
        Assert(RaceDisplay.ParseTime("2026-12-01T09:01+09:00") == now.AddMinutes(1), "minute-precision ISO timestamps are supported");
        Assert(RaceDisplay.ParseTime("01/12/2026 12:00:00") == null, "localized and ambiguous timestamps are ignored");

        var race = new RaceState(TrackingId);
        var display = new RaceDisplay();
        void RaceChange(string fields) => race.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event("raceUpdate", fields)), TrackingId));
        void ParticipantChange(string fields) => race.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event("participantUpdate", fields)), TrackingId));
        ParticipantChange($"\"user\":\"{Runner}\",\"status\":\"ready\",\"joinedAtDate\":\"2026-12-01T00:00:00Z\"");
        RaceChange("\"status\":\"starting\",\"startTime\":\"2026-12-01T09:01:25.320+09:00\"");
        var scheduled = now.AddSeconds(85.32);
        Assert(display.GetInformation(race, Runner, true, now) == ("Starting in", "1:25.32"), "countdown uses total minutes and hundredths");
        Assert(display.GetInformation(race, Runner, true, now.AddSeconds(80)) == ("Starting in", "5.32"), "delayed update uses remaining wall time");
        Assert(display.GetInformation(race, Runner, true, scheduled.AddSeconds(-60)) == ("Starting in", "1:00.00") &&
            display.GetInformation(race, Runner, true, scheduled.AddTicks(-1)) == ("Starting in", "0.00"), "minute boundary and unrounded GO threshold");
        Assert(display.GetInformation(race, Runner, true, scheduled) == ("", "GO!") &&
            display.GetInformation(race, Runner, true, scheduled.AddMilliseconds(999)) == ("", "GO!"), "GO begins at schedule and lasts one second");
        Assert(display.GetInformation(race, Runner, true, scheduled.AddSeconds(1)) == ("Status", "Starting"), "wait for progress after GO expires");
        _ = display.GetInformation(race, Runner, true, scheduled.AddSeconds(-2));
        Assert(display.GetInformation(race, Runner, true, scheduled.AddMilliseconds(100)) == ("Status", "Starting"), "an old time cannot show GO again after rollback");

        var revised = now.AddSeconds(120);
        RaceChange($"\"startTime\":\"{revised:O}\"");
        Assert(display.GetInformation(race, Runner, true, now.AddSeconds(100)) == ("Starting in", "20.00"), "server rescheduling immediately replaces the countdown");
        RaceChange("\"status\":\"pending\",\"startTime\":null");
        Assert(display.GetInformation(race, Runner, true, revised) == ("Status", "Ready"), "countdown cancellation restores Ready");
        RaceChange("\"status\":\"starting\",\"startTime\":\"invalid\"");
        Assert(display.GetInformation(race, Runner, true, now) == ("Status", "Starting"), "invalid start time has no numeric countdown");

        RaceChange($"\"status\":\"starting\",\"startTime\":\"{revised:O}\"");
        _ = display.GetInformation(race, Runner, true, revised.AddSeconds(-2));
        Assert(display.GetInformation(race, Runner, false, revised) == ("Status", "Reconnecting"), "disconnect suppresses countdown and GO");
        RaceChange("\"status\":\"progress\"");
        ParticipantChange($"\"user\":\"{Runner}\",\"liveData\":{{\"startedAt\":{revised.AddSeconds(-30).ToUnixTimeMilliseconds()}}}");
        Assert(display.GetInformation(race, Runner, true, revised.AddMilliseconds(250)) == ("Place", "1st / 1 (1)"), "late reconnect shows position and skips GO");
        var lateStart = new RaceDisplay();
        race = new RaceState(TrackingId);
        ParticipantChange($"\"user\":\"{Runner}\",\"status\":\"ready\"");
        RaceChange($"\"status\":\"starting\",\"startTime\":\"{revised:O}\"");
        Assert(lateStart.GetInformation(race, Runner, true, revised.AddMilliseconds(250)) == ("Status", "Starting"), "late starting snapshot cannot arm GO");

        var transition = new RaceDisplay();
        _ = transition.GetInformation(race, Runner, true, revised.AddSeconds(-1));
        RaceChange("\"status\":\"progress\"");
        Assert(transition.GetInformation(race, Runner, true, revised.AddMilliseconds(100)) == ("", "GO!") &&
            transition.GetInformation(race, Runner, true, revised.AddSeconds(1)) == ("Status", "Awaiting Live Data"),
            "live progress preserves the GO window before waiting for data");
        ParticipantChange($"\"user\":\"{Runner}\",\"liveData\":{{\"startedAt\":{revised.AddSeconds(-61).ToUnixTimeMilliseconds()}}}");
        Assert(transition.GetInformation(race, Runner, true, revised.AddMilliseconds(9999)) == ("Status", "Awaiting Live Data") &&
            transition.GetInformation(race, Runner, true, revised.AddSeconds(10)) == ("Status", "Not Connected"),
            "a previous run does not count, and missing data changes at ten seconds without an event");
        ParticipantChange($"\"user\":\"{Runner}\",\"liveData\":{{\"startedAt\":\"{revised.AddSeconds(-60).ToUnixTimeMilliseconds()}\",\"estimatedFinishTime\":3000}}");
        var ranked = transition.GetInformation(race, Runner, true, revised.AddSeconds(11));
        Assert(ranked == ("Place", "1st / 1 (1)") &&
            ReferenceEquals(ranked.Value, transition.GetInformation(race, Runner, true, revised.AddSeconds(12)).Value),
            "a delayed run at the negative countdown boundary restores and caches rank");

        ParticipantChange("\"user\":\"opponent\",\"liveData\":{}");
        Assert(transition.GetInformation(race, Runner, true, revised.AddSeconds(2)) == ("Place", "1st / 1 (2)"),
            "a partial participant without status counts only toward the total");
        ParticipantChange("\"user\":\"opponent\",\"status\":\"confirmed\"");
        Assert(transition.GetInformation(race, Runner, true, revised.AddSeconds(3)) == ("Place", "1st / 1 (2)"),
            "an incomplete finish counts only toward the total");
        ParticipantChange("\"user\":\"opponent\",\"finalTime\":1000");
        Assert(transition.GetInformation(race, Runner, true, revised.AddSeconds(4)) == ("Place", "2nd / 2 (2)"), "complete opponent result restores the rank");
        ParticipantChange("\"user\":\"opponent\",\"status\":\"abandoned\",\"finalTime\":null");
        Assert(transition.GetInformation(race, Runner, true, revised.AddSeconds(4)) == ("Place", "1st / 2 (2)"),
            "an abandoned opponent does not need live data");

        ParticipantChange($"\"user\":\"{Runner}\",\"status\":\"confirmed\"");
        Assert(transition.GetInformation(race, Runner, true, revised.AddSeconds(5)) == ("Status", "Confirmed"), "missing final time has no fabricated position");
        ParticipantChange($"\"user\":\"{Runner}\",\"status\":\"abandoned\"");
        Assert(transition.GetInformation(race, Runner, true, revised.AddSeconds(6)) == ("Result", "DNF"), "personal DNF takes priority over standings");
        RaceChange("\"status\":\"finished\"");
        Assert(transition.GetInformation(race, Runner, true, revised.AddSeconds(7)) == ("", ""), "race-wide end clears the row immediately");

        VerifyDisplayRotation(now);
        VerifyStartedAtSnapshot();
        VerifyPartialStandings(now);
    }

    private static void VerifyDisplayRotation(DateTimeOffset now)
    {
        var race = new RaceState(TrackingId);
        var display = new RaceDisplay();
        void Change(string type, string fields) =>
            race.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event(type, fields)), TrackingId));
        (string Name, string Value) At(int seconds) => display.GetInformation(race, Runner, true, now.AddSeconds(seconds));
        var planned = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        Change("raceUpdate", $"\"status\":\"pending\",\"participantCount\":5,\"startMethod\":\"datetime\",\"willStartAt\":\"{planned:O}\"");
        Change("participantUpdate", JoinFields);
        foreach (var user in new[] { "a", "b", "c", "d" })
        {
            Change("participantUpdate", $"\"user\":\"{user}\",\"status\":\"joined\"");
        }
        Assert(At(0) == ("Status", "Not Ready") && At(3) == ("Participants", "5") &&
            At(6) == ("Countdown at", planned.ToLocalTime().ToString("MM/dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)) &&
            At(9) == ("Status", "Not Ready"), "pending datetime rotates three rows using local time");
        Change("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"ready\"");
        Assert(At(10) == ("Status", "Ready") && At(13) == ("Participants", "5"), "ready restarts the rotation from status");
        Change("participantUpdate", "\"user\":\"d\",\"status\":\"unjoined\"");
        Assert(At(14) == ("Participants", "4"), "pending roster count updates without a new server aggregate");
        Change("raceUpdate", "\"willStartAt\":\"invalid\"");
        Assert(At(16) == ("Status", "Ready"), "invalid scheduled time is skipped");
        Change("raceUpdate", $"\"startMethod\":\"moderator\",\"willStartAt\":\"{planned:O}\"");
        Assert(At(22) == ("Status", "Ready"), "manual start does not show a scheduled time");

        Change("raceUpdate", $"\"status\":\"progress\",\"startTime\":\"{now:O}\"");
        Change("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"finished\"");
        Assert(At(23) == ("Status", "Unconfirmed") && At(26) == ("Status", "Unconfirmed"), "an unconfirmed run without a time has no rank");
        Change("participantUpdate", $"\"user\":\"{Runner}\",\"finalTime\":3000");
        var place = At(26);
        Assert(place == ("Place", "1st / 1 (4)") && At(29) == ("Status", "Unconfirmed") &&
            ReferenceEquals(place.Value, At(32).Value), "unconfirmed time alternates with the cached rank");
        Change("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"confirmed\"");
        Assert(At(33).Value == "1st / 1 (4)" && At(36).Value == "1st / 1 (4)", "confirmed status shows rank continuously");
        Change("participantUpdate", "\"user\":\"opponent\",\"status\":\"confirmed\",\"finalTime\":1000");
        Assert(At(37) == ("Place", "2nd / 2 (5)"), "confirmed rank stays provisional until the race ends");
    }

    private static void VerifyStartedAtSnapshot()
    {
        var race = new RaceState(TrackingId);
        var savedCulture = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            foreach (var (field, expected) in new (string, double?)[]
            {
                ("\"startedAt\":\"1700000000123\",", 1700000000123),
                ("\"startedAt\":1700000000123,", 1700000000123),
                ("\"startedAt\":\"123.25\",", 123.25),
                ("\"startedAt\":null,", null), ("\"startedAt\":\"bad\",", null),
                ("\"startedAt\":\"NaN\",", null), ("\"startedAt\":\"Infinity\",", null),
                ("\"startedAt\":\"1,25\",", null), ("\"startedAt\":true,", null), ("", null)
            })
            {
                var detail = RaceSync.ParseDetail(System.Net.HttpStatusCode.OK,
                    Detail("progress", $"[{{{JoinFields},\"liveData\":{{{field}\"currentTime\":\"123.25\"}}}}]"), TrackingId);
                race.Replace(detail.Data);
                var own = race.Participants[Runner];
                Assert(own.StartedAt == expected && own.CurrentTime == null, "only startedAt accepts invariant numeric strings: " + field);
            }
        }
        finally { System.Threading.Thread.CurrentThread.CurrentCulture = savedCulture; }
    }

    private static void VerifyPartialStandings(DateTimeOffset start)
    {
        var race = new RaceState(TrackingId);
        var display = new RaceDisplay();
        void Apply(string type, string fields) =>
            race.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event(type, fields)), TrackingId));
        void Update(string user, string fields) => Apply("participantUpdate", $"\"user\":\"{user}\",{fields}");
        void Run(string user, int estimate, DateTimeOffset began) =>
            Update(user, $"\"liveData\":{{\"startedAt\":{began.ToUnixTimeMilliseconds()},\"totalSplits\":8,\"estimatedFinishTime\":{estimate}}}");
        (string Name, string Value) Read() => display.GetInformation(race, Runner, true, start.AddSeconds(20));

        Apply("raceUpdate", $"\"status\":\"progress\",\"startTime\":\"{start:O}\"");
        foreach (string user in new[] { Runner, "a", "b", "c", "d", "e", "f", "g" })
        {
            Update(user, "\"status\":\"started\"");
        }
        Run(Runner, 3000, start);
        Assert(Read() == ("Place", "1st / 1 (8)"), "only the tracked runner currently has data");

        Update("a", "\"status\":\"confirmed\",\"finalTime\":2500");
        Update("b", "\"status\":\"abandoned\"");
        Run("c", 4000, start);
        Run("d", 5000, start);
        Run("e", 1000, start.AddSeconds(-61));
        Update("f", $"\"liveData\":{{\"startedAt\":{start.ToUnixTimeMilliseconds()},\"totalSplits\":8}}");
        Assert(Read() == ("Place", "2nd / 5 (8)"),
            "finished and abandoned runners count, while stale and incomparable live data are excluded");

        Run("e", 4500, start);
        Update("f", "\"liveData\":{\"estimatedFinishTime\":4700}");
        Run("g", 5500, start);
        var all = Read();
        Assert(all == ("Place", "2nd / 8 (8)") && ReferenceEquals(all.Value, Read().Value),
            "late live data restores the full field and repeated draws reuse the result");

        Update("f", "\"liveData\":null");
        Assert(Read() == ("Place", "2nd / 7 (8)"), "clearing live data removes a runner from the ranked subset");
        Update("f", "\"status\":\"unjoined\"");
        Assert(Read() == ("Place", "2nd / 7 (7)"), "leaving removes the runner from the full roster");
    }

    private static void VerifyRenderFrequency(JsonElement fixture, System.Collections.Generic.IEnumerable<string> expected)
    {
        var frequentlyDrawn = new RaceState(TrackingId);
        var newlyDrawn = new RaceState(TrackingId);
        frequentlyDrawn.Replace(fixture);
        newlyDrawn.Replace(fixture);
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var display = new RaceDisplay();
        var firstDraw = new RaceDisplay();
        void Apply(string type, string fields)
        {
            var message = RaceMessage.Parse(Encoding.UTF8.GetBytes(Event(type, fields)), TrackingId);
            frequentlyDrawn.Apply(message);
            newlyDrawn.Apply(message);
        }

        Apply("raceUpdate", $"\"status\":\"progress\",\"startTime\":\"{start:O}\"");
        foreach (string user in newlyDrawn.ParticipantOrder)
        {
            Apply("participantUpdate", $"\"user\":\"{user}\",\"liveData\":{{\"startedAt\":{start.ToUnixTimeMilliseconds()}}}");
        }
        foreach (int estimate in new[] { 50000, 10000, 18000 })
        {
            Apply("participantUpdate", $"\"user\":\"b\",\"liveData\":{{\"estimatedFinishTime\":{estimate}}}");
            _ = display.GetInformation(frequentlyDrawn, "a", true, start.AddSeconds(10));
        }
        Assert(display.GetInformation(frequentlyDrawn, "a", true, start.AddSeconds(10)) ==
            firstDraw.GetInformation(newlyDrawn, "a", true, start.AddSeconds(10)) &&
            RaceStandings.Calculate(frequentlyDrawn, "a").Order.SequenceEqual(expected),
            "display frequency cannot reorder the non-transitive comparison input");
    }
}
