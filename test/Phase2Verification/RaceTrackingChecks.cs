using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LiveSplit.Model;
using LiveSplit.TheRun.Races;
using LiveSplit.UI;
using LiveSplit.UI.Components;
using LiveSplit.View;

internal static partial class Program
{
    private const string TrackingId = "fixture-race";
    private const string Runner = "FixtureRunner";
    private const string JoinFields = "\"user\":\"FixtureRunner\",\"status\":\"joined\"";

    private static string Detail(string phase = "pending", string roster = "[]") =>
        $"{{\"result\":{{\"raceId\":\"{TrackingId}\",\"customName\":\"Fixture Race\",\"status\":\"{phase}\",\"startTime\":null,\"participants\":{roster}}}}}";

    private static string Event(string type, string fields, string id = TrackingId) =>
        $"{{\"type\":\"{type}\",\"data\":{{\"raceId\":\"{id}\",{fields}}}}}";

    private static void RaceTrackingChecks()
    {
        Assert(RaceSession.RaceIdFromPage($"https://therun.gg/races/{TrackingId}?from=test") == TrackingId, "official race path is detected");
        foreach (var path in new[] { "https://therun.gg/races/create", "https://therun.gg/races/finished", "https://therun.gg/races/stats",
                     "https://therun.gg/races/all-races", "https://other.example/races/fixture-race", "https://therun.gg/races/fixture-race/stats" })
        {
            Assert(RaceSession.RaceIdFromPage(path) == null, "only individual races can open a subscription");
        }
        Assert(RaceSync.ParseDetail(HttpStatusCode.NotFound, "{\"error\":\"No results\"}", TrackingId).Status == RaceDetailStatus.Missing &&
            RaceSync.ParseDetail(HttpStatusCode.NotFound, "<html>gateway</html>", TrackingId).Status == RaceDetailStatus.Unavailable,
            "only an official missing race is definitive");
        Assert(RaceSync.ParseDetail(HttpStatusCode.OK, Detail(roster: "null"), TrackingId).Status == RaceDetailStatus.Unavailable,
            "a malformed active roster cannot clear participation");
        Assert(Enumerable.Range(0, 9).Select(i => (int)RaceSync.Backoff(i).TotalSeconds).SequenceEqual(new[] { 1, 2, 4, 8, 10, 20, 40, 60, 60 }),
            "backoff follows the specified sequence and caps extended outages");
        var state = new RaceState(TrackingId);
        state.Replace(RaceSync.ParseDetail(HttpStatusCode.OK, Detail(roster: $"[{{{JoinFields},\"liveData\":{{\"currentSplitIndex\":1,\"streaming\":false}}}}]"), TrackingId).Data);
        state.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event("participantUpdate", "\"user\":\"FixtureRunner\",\"liveData\":{\"streaming\":true}")), TrackingId));
        state.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event("raceUpdate", "\"status\":\"starting\",\"participants\":[],\"startTime\":\"2030-01-01T00:00:00Z\"")), TrackingId));
        Assert(state.Participants.Count == 1 && state.Participants[Runner].SplitIndex == 1,
            "partial race and live data retain existing ranking fields");
        var before = state.StandingsVersion;
        state.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event("participantUpdate", "\"user\":\"FixtureRunner\",\"liveData\":{\"runPercentageTime\":0.9}")), TrackingId));
        Assert(state.StandingsVersion == before, "display-only progress does not invalidate standings");
        state.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event("participantUpdate", "\"user\":\"FixtureRunner\",\"liveData\":null")), TrackingId));
        Assert(!state.Participants[Runner].HasLiveData && state.Participants[Runner].SplitIndex == null,
            "explicit null clears the live data");
        state.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event("raceUpdate", "\"status\":\"pending\",\"startTime\":null")), TrackingId));
        Assert(state.StartTime == null, "countdown cancellation clears the time");
        foreach (var payload in new[] { "{bad", Event("message", "\"message\":\"ignored\""), Event("raceUpdate", "\"status\":\"finished\"", "another-race") })
        {
            Assert(RaceMessage.Parse(Encoding.UTF8.GetBytes(payload), TrackingId) == null, "ignore invalid, unused or unrelated events");
        }
    }

    private static void VerifyRaceUpdateOrdering()
    {
        var state = new RaceState(TrackingId);
        var display = new RaceDisplay();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var first = now.AddSeconds(30);
        var next = now.AddSeconds(10);
        void Update(string fields) =>
            state.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event("raceUpdate", fields)), TrackingId));
        void Start(DateTimeOffset time) => Update($"\"status\":\"starting\",\"startTime\":\"{time:O}\"");
        void Snapshot(string phase) =>
            state.Replace(RaceSync.ParseDetail(HttpStatusCode.OK, Detail(phase, $"[{{{JoinFields}}}]"), TrackingId).Data);

        Snapshot("pending");
        Start(first);
        Update("\"status\":\"pending\",\"startTime\":null");
        Assert(state.Status == "pending" && state.StartTime == null, "a pre-start cancellation returns to pending");
        Start(next);
        Start(next);
        Assert(state.Status == "starting" && state.StartTime == next, "a new, earlier schedule and a duplicate are handled");

        Update("\"status\":\"progress\"");
        state.Apply(RaceMessage.Parse(Encoding.UTF8.GetBytes(Event("participantUpdate",
            $"\"user\":\"{Runner}\",\"liveData\":{{\"startedAt\":{next.ToUnixTimeMilliseconds()}}}")), TrackingId));
        Start(next);
        Assert(state.Status == "progress" && state.StartTime == next &&
            display.GetInformation(state, Runner, true, now.AddMinutes(1)) == ("Place", "1st / 1 (1)"), "a delayed starting event cannot roll back progress or rank");
        Update("\"status\":\"pending\",\"startTime\":null");
        Assert(state.Status == "progress" && state.StartTime == next, "a delayed cancellation cannot clear the start of an active race");

        foreach (var terminal in new[] { "finished", "aborted" })
        {
            Snapshot("progress");
            Update($"\"status\":\"{terminal}\"");
            Start(first);
            Update("\"status\":\"progress\"");
            Assert(state.Status == terminal, "a terminal state cannot be reopened by queued frames");
        }

        Snapshot("starting");
        Assert(state.Status == "starting", "a fresh HTTP snapshot remains authoritative");
        Start(now.AddSeconds(-1));
        var expired = new RaceDisplay();
        Assert(expired.GetInformation(state, Runner, true, now) == ("Status", "Starting"), "an expired initial schedule shows neither a countdown nor GO");
    }

    private static async Task VerifyReconnectBuffer()
    {
        using var httpFixture = new TrackingHttp();
        using var http = new HttpClient(httpFixture);
        var sockets = new TrackingSockets();
        var sync = new RaceSync(http, sockets.Connect);
        httpFixture.Enqueue(Response(HttpStatusCode.OK, Detail("progress")));
        _ = httpFixture.HoldNext();
        httpFixture.Enqueue(Response(HttpStatusCode.OK, Detail("progress")));
        var updates = new ConcurrentQueue<RaceSyncUpdate>();
        using var lifetime = new CancellationTokenSource();
        var work = sync.RunAsync(TrackingId, updates.Enqueue, lifetime.Token);
        try
        {
            await WaitUntil(() => updates.Any(x => x.Online), "initial snapshot is accepted");
            sockets.Latest.Disconnect();
            await WaitUntil(() => sockets.Count == 2 && httpFixture.DetailCalls == 2, "reconnect blocks on an outstanding snapshot");
            var pending = sockets.Latest;
            pending.Message(Event("participantUpdate", JoinFields));
            var payload = Event("raceUpdate", "\"metadata\":\"" + new string('x', 3 * 1024 * 1024) + "\"");
            for (int i = 0; i < 3; i++) { pending.Message(payload); }
            await WaitUntil(() => updates.Count(x => x.Online) == 2, "buffer overflow releases the connection and retries the snapshot", 10000);
            Assert(sockets.Count == 3 && sockets.MaximumActive == 1 && updates.All(x => x.Message == null),
                "frames from an unsynchronized reconnect are not published into the old view");
        }
        finally
        {
            lifetime.Cancel();
            await work;
        }
    }

    private static async Task VerifyRaceTracking(TimerForm host)
    {
        using var fixture = new TrackingHttp();
        using var http = new HttpClient(fixture);
        var sockets = new TrackingSockets();
        var sync = new RaceSync(http, sockets.Connect);
        var path = Path.Combine(Environment.CurrentDirectory, "fixture-tracking.json");
        var storage = new RaceTrackingStore(path);
        storage.Save(null);
        var settings = new TheRunSettings();
        settings.Account.SetUsername(Runner);
        var now = TimeSpan.Zero;
        var directory = new RaceDirectory(http, () => now);
        using var owner = new Form();
        owner.Show(host);
        var session = new RaceSession(sync, storage);
        var provider = new TheRunRaceProvider(owner, settings, session, directory, new TimerModel { CurrentState = host.CurrentState });
        provider.RefreshRacesListAsync();
        await WaitUntil(() => provider.GetRaces().Any(), "the public menu loads normally");
        Assert(fixture.DetailCalls == 0 && sockets.Count == 0, "startup without a saved race sends no detail or socket request");

        var initial = fixture.HoldNext();
        using var page = new AccountSite().Open(owner, null, AccountAction.Browse, RaceSession.RaceOverview);
        page.RacePageChanged += session.ObservePage;
        var browser = (await WaitForView(page)).CoreWebView2;
        await WaitUntil(() => browser.Source == RaceSession.RaceOverview.AbsoluteUri, "the synthetic overview loaded");
        Assert(sockets.Count == 0, "the overview does not subscribe");
        await Complete(browser.ExecuteScriptAsync($"history.pushState({{}}, '', '/races/{TrackingId}'); true"));
        await WaitUntil(() => sockets.Count == 1 && fixture.DetailCalls == 1, "SPA navigation starts the race socket and detail");
        Assert(session.Information == ("", "") && storage.Load() == null, "viewing is not participation");
        var first = sockets.Latest;
        first.Message(Event("participantUpdate", JoinFields), fragmented: true);
        await WaitUntil(() => session.State?.StatusOf(Runner) == "joined", "the fragmented join event was reassembled");
        initial.SetResult(Response(HttpStatusCode.OK, Detail()));
        await WaitUntil(() => session.Information == ("Status", "Not Ready"), "late initial HTTP cannot overwrite the received join");
        Assert(storage.Load()?.Id == TrackingId && storage.Load()?.Username == Runner, "participation is immediately persisted");
        Assert(provider.GetRaces().Single().GameName == "Open Current Race", "menu switches to the current race");

        now = TimeSpan.FromSeconds(31);
        provider.RefreshRacesListAsync();
        Assert(fixture.ListCalls == 1, "refreshing while joined does not call the active list");
        first.Message(Event("participantUpdate", "\"user\":\"Second\",\"status\":\"joined\""));
        first.Message(Event("participantUpdate", "\"user\":\"Second\",\"status\":\"ready\""));
        first.Message(Event("participantUpdate", "\"user\":\"Second\",\"status\":\"unjoined\""));
        foreach (var change in new[] { ("ready", "Ready"), ("joined", "Not Ready") })
        {
            first.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"{change.Item1}\""));
            await WaitUntil(() => session.Information.Value == change.Item2, $"shows {change.Item2}");
        }
        var start = RaceTimerSynchronization.Now.AddSeconds(2);
        first.Message(Event("raceUpdate", $"\"status\":\"starting\",\"startTime\":\"{start:O}\""));
        await WaitUntil(() => session.Information.Name == "Starting in", "starting uses the server start time");
        using (var row = new RaceInformationComponent(session))
        {
            row.Update(null, host.CurrentState, 300, 60, LayoutMode.Vertical);
            Assert(row.InformationName == "Starting in" && row.VerticalHeight == 31, "the layout shows the countdown without resizing the row");
            row.Update(null, host.CurrentState, 300, 60, LayoutMode.Horizontal);
            Assert(row.InformationName == "Starting in" && RendersText(host, row, LayoutMode.Horizontal), "horizontal layout renders an active countdown");
            await WaitUntil(() => session.Information.Value == "GO!", "the synchronized start shows GO");
            row.Update(null, host.CurrentState, 300, 60, LayoutMode.Vertical);
            Assert(row.InformationValue == "GO!" && row.VerticalHeight == 31 && host.CurrentState.CurrentPhase == LiveSplit.Model.TimerPhase.NotRunning,
                "GO changes the text with synchronization off and the row size stays fixed");
        }
        first.Message(Event("raceUpdate", "\"status\":\"progress\""));
        using (var row = new RaceInformationComponent(session))
        {
            var entry = new LayoutComponent(Dll, row);
            host.Layout.LayoutComponents.Add(entry);
            try
            {
                await WaitUntil(() =>
                {
                    row.Update(null, host.CurrentState, 300, 60, LayoutMode.Horizontal);
                    return row.InformationValue == "Awaiting Live Data";
                }, "a newly added row evaluates the current progress");
                Assert(row.HorizontalWidth >= TextRenderer.MeasureText(row.InformationValue, host.CurrentState.LayoutSettings.TextFont).Width,
                    "horizontal layout reserves space for the new label");
            }
            finally { host.Layout.LayoutComponents.Remove(entry); }
        }
        string runStart = $"\"startedAt\":{start.ToUnixTimeMilliseconds()}";
        first.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"liveData\":{{{runStart}}}"));
        foreach (var change in new[] { ("started", "1st / 1 (1)", "null"), ("finished", "Unconfirmed", "20000"),
                     ("confirmed", "1st / 1 (1)", "20000"), ("abandoned", "DNF", "null"), ("started", "1st / 1 (1)", "null") })
        {
            first.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"{change.Item1}\",\"finalTime\":{change.Item3}"));
            await WaitUntil(() => session.State.StatusOf(Runner) == change.Item1 && session.Information.Value == change.Item2, $"shows {change.Item2}");
        }
        using (var row = new RaceInformationComponent(session))
        {
            foreach (var mode in new[] { LayoutMode.Vertical, LayoutMode.Horizontal })
            {
                row.Update(null, host.CurrentState, 300, 60, mode);
                Assert(row.InformationName == "Place" && row.InformationValue == "1st / 1 (1)" && RendersText(host, row, mode),
                    "both layouts render the ordinal place");
            }
            Assert(row.HorizontalWidth >= TextRenderer.MeasureText("999th / 999 (999)", host.CurrentState.LayoutSettings.TextFont).Width,
                "horizontal layout reserves room for the suffix");
        }
        Assert(session.State.Participants.Count == 1 && sockets.Count == 1 && storage.Load() != null, "participant changes and undo keep the race tracked");
        first.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"liveData\":{{\"totalSplits\":8,\"estimatedFinishTime\":180000}}"));
        first.Message(Event("participantUpdate", "\"user\":\"Second\",\"status\":\"started\""));
        await WaitUntil(() => session.Information == ("Place", "1st / 1 (2)"),
            "an active opponent without live data remains in the full roster");
        first.Message(Event("participantUpdate", $"\"user\":\"Second\",\"liveData\":{{{runStart},\"totalSplits\":8,\"estimatedFinishTime\":160000}}"));
        await WaitUntil(() => session.Information == ("Place", "2nd / 2 (2)"), "positions update after a runner joins");
        first.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"liveData\":{{\"estimatedFinishTime\":150000}}"));
        await WaitUntil(() => session.Information.Value == "1st / 2 (2)", "updated estimates change the order");
        first.Message(Event("participantUpdate", "\"user\":\"Second\",\"status\":\"unjoined\""));
        await WaitUntil(() => session.Information.Value == "1st / 1 (1)", "exited runner leaves the denominator");

        page.Close();
        Assert(first.State == WebSocketState.Open && storage.Load() != null, "closing the page while joined keeps syncing");

        var resync = fixture.HoldNext();
        first.Disconnect();
        await WaitUntil(() => session.Information.Value == "Reconnecting", "disconnect keeps the stored race with reconnecting display");
        await WaitUntil(() => sockets.Count == 2 && fixture.DetailCalls == 2, "reconnect opens one socket and requests a fresh snapshot");
        Assert(first.State != WebSocketState.Open && sockets.MaximumActive == 1, "old socket is released before reconnect");
        sockets.Latest.Message(Event("raceUpdate", $"\"status\":\"starting\",\"startTime\":\"{start:O}\""));
        resync.SetResult(Response(HttpStatusCode.OK, Detail("progress", $"[{{{JoinFields},\"liveData\":{{{runStart}}}}}]")
            .Replace("\"startTime\":null", $"\"startTime\":\"{start:O}\"")));
        await WaitUntil(() => session.Information.Value == "1st / 1 (1)", "reconnect resynchronizes with standings");
        Assert(session.State.Status == "progress", "a frame competing with reconnect cannot overwrite a progressing snapshot");
        sockets.Latest.Message(Event("raceUpdate", "\"status\":\"finished\""));
        await WaitUntil(() => session.Information == ("", "") && fixture.ListCalls == 2 && storage.Load() == null, "whole race finish clears state and resumes the public list");

        // Join arrived too late for the socket, but a bounded close check can still recover it.
        fixture.Enqueue(Response(HttpStatusCode.OK, Detail()));
        fixture.Enqueue(Response(HttpStatusCode.OK, Detail(roster: $"[{{{JoinFields}}}]")));
        using var closingPage = new RaceWindow(new Uri("about:blank"));
        session.ObservePage(closingPage, TrackingId);
        await WaitUntil(() => sockets.Count == 3 && session.IsOnline, "the next guest observation initializes");
        session.ObservePage(closingPage, null);
        await WaitUntil(() => storage.Load() != null && session.Information.Value == "Not Ready", "one detail check catches a join just before close");
        sockets.Latest.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"unjoined\""));
        await WaitUntil(() => storage.Load() == null && session.Information == ("", ""), "an explicit exit clears the race");

        storage.Save(new TrackedRace(TrackingId, Runner));
        using var startup = new Form();
        startup.Show(host);
        var restored = new RaceSession(sync, storage);
        var failing = fixture.HoldNext();
        var restoredProvider = new TheRunRaceProvider(startup, settings, restored, directory);
        restoredProvider.RefreshRacesListAsync();
        Assert(restored.Information.Value == "Reconnecting" && fixture.ListCalls == 2, "saved race restoration runs before the public directory");
        await WaitUntil(() => sockets.Count == 4 && fixture.DetailCalls == 5, "restore reopens the tracked race");
        fixture.Enqueue(Response(HttpStatusCode.OK, Detail(roster: $"[{{{JoinFields}}}]")));
        failing.SetResult(Response(HttpStatusCode.ServiceUnavailable, ""));
        Assert(storage.Load() != null, "a transient outage keeps the persisted race");
        await WaitUntil(() => restored.Information.Value == "Not Ready" && fixture.DetailCalls == 6, "restore retries HTTP and confirms participation");
        settings.Account.SetUsername("AnotherAccount");
        await WaitUntil(() => storage.Load() == null && restored.Information == ("", ""), "account switch releases the previous race");
        startup.Close();

        storage.Save(new TrackedRace(TrackingId, "AnotherAccount"));
        fixture.Enqueue(Response(HttpStatusCode.NotFound, "{\"error\":\"No results\"}"));
        using var missingHost = new Form();
        missingHost.Show(host);
        var missing = new RaceSession(sync, storage);
        missing.Attach(missingHost, settings.Account, () => { });
        await WaitUntil(() => storage.Load() == null && missing.Information == ("", ""), "definite missing race clears restoration");
        missingHost.Close();

        storage.Save(new TrackedRace(TrackingId, "AnotherAccount"));
        settings.Account.SetUsername(null);
        using var guestHost = new Form();
        guestHost.Show(host);
        var guest = new RaceSession(sync, storage);
        var socketCount = sockets.Count;
        guest.Attach(guestHost, settings.Account, () => { });
        Assert(guest.State == null && guest.Information == ("", "") && storage.Load() == null && sockets.Count == socketCount,
            "a missing registered username cannot restore a saved race");
        await VerifyFinalResultLifetime(host);
    }

    private static async Task VerifyFinalResultLifetime(TimerForm host)
    {
        const string confirmed = "[{\"user\":\"FixtureRunner\",\"status\":\"confirmed\",\"finalTime\":7000}," +
            "{\"user\":\"opponent\",\"status\":\"confirmed\",\"finalTime\":3000}]";
        const string abandoned = "[{\"user\":\"FixtureRunner\",\"status\":\"abandoned\"}," +
            "{\"user\":\"opponent\",\"status\":\"confirmed\",\"finalTime\":3000}]";
        var settings = new TheRunSettings();
        settings.Account.SetUsername(Runner);
        using var fixture = new TrackingHttp();
        using var http = new HttpClient(fixture);
        var sockets = new TrackingSockets();
        var store = new RaceTrackingStore(Path.GetFullPath("final-result-tracking.json"));
        var session = new RaceSession(new RaceSync(http, sockets.Connect), store);
        using var owner = new Form();
        owner.Show(host);
        using var page = new RaceWindow(new Uri("about:blank"));
        var native = new TimerModel { CurrentState = host.CurrentState };
        void FinalizeRace(string fields) => sockets.Latest.Message(Event("raceUpdate", "\"status\":\"finished\"," + fields));
        async Task Follow(string roster, string phase = "progress")
        {
            fixture.Enqueue(Response(HttpStatusCode.OK, Detail(phase, roster)));
            session.ObservePage(page, TrackingId);
            await WaitUntil(() => session.IsOnline && store.Load() != null, "participant joins the result fixture");
        }
        async Task Result(string value)
        {
            await WaitUntil(() => session.State == null && store.Load() == null &&
                sockets.Latest.State != WebSocketState.Open, "result remains after closing the race connection");
            Assert(session.Information == ("Result", value) && session.CurrentMenu == null, "final result survives tracking teardown");
        }

        store.Save(new TrackedRace(TrackingId, Runner));
        fixture.Enqueue(Response(HttpStatusCode.OK,
            "{\"result\":{\"raceId\":\"fixture-race\",\"status\":\"finished\",\"participantCount\":5," +
            "\"results\":[{\"name\":\"FixtureRunner\",\"status\":\"finished\",\"position\":2}]}}"));
        session.Attach(owner, settings.Account, null, host.CurrentState);
        await Result("2nd / 5");
        native.Start();
        Assert(session.Information == ("", ""), "a new native attempt clears the retained result");

        await Follow(abandoned);
        native.Reset(false);
        Assert(session.Information == ("Result", "DNF") && store.Load() != null, "Reset during the race leaves personal DNF tracking active");
        native.Start();
        FinalizeRace("\"participantCount\":2");
        await Result("DNF");
        native.Reset(false);
        Assert(session.Information == ("", ""), "Reset after the finish clears retained DNF");

        await Follow(confirmed);
        FinalizeRace("\"participantCount\":2");
        await Result("2nd / 2");

        fixture.Enqueue(Response(HttpStatusCode.OK, Detail()));
        session.ObservePage(page, TrackingId);
        await WaitUntil(() => session.IsOnline, "viewing subscribes to a race");
        Assert(session.Information == ("Result", "2nd / 2"), "viewing leaves the old result visible");
        sockets.Latest.Message(Event("participantUpdate", JoinFields));
        await WaitUntil(() => store.Load() != null && session.Information == ("Status", "Not Ready"), "joining replaces the retained result");
        sockets.Latest.Message(Event("raceUpdate", "\"status\":\"aborted\""));
        await WaitUntil(() => session.State == null && session.Information == ("", ""), "abort leaves no final result");

        await Follow(confirmed);
        FinalizeRace("\"participantCount\":3");
        await WaitUntil(() => session.State == null && session.Information == ("", ""), "an incomplete roster does not qualify for a final rank");
        await Follow(confirmed);
        FinalizeRace("\"participantCount\":2,\"results\":[{\"name\":\"FixtureRunner\",\"status\":\"confirmed\",\"position\":1}]");
        await Result("1st / 2");
        settings.Account.SetUsername(null);
        Assert(session.Information == ("", ""), "logging out clears a retained result");
        settings.Account.SetUsername(Runner);
        await Follow(confirmed);
        FinalizeRace("\"participantCount\":2");
        await Result("2nd / 2");
        session.Disable(owner);
        Assert(session.Information == ("", ""), "disabling clears a retained result");
        host.CurrentState.Run.HasChanged = false;
    }

    private static HttpResponseMessage Response(HttpStatusCode code, string content) => new(code) { Content = new StringContent(content) };

    private static async Task VerifyTrackingRestart(TimerForm host, bool restoring)
    {
        var path = Path.Combine(Environment.CurrentDirectory, "fixture-process-tracking.json");
        var store = new RaceTrackingStore(path);
        if (!restoring) { store.Save(null); }
        Assert((store.Load()?.Id == TrackingId) == restoring, "the second process receives the saved race from disk");
        using var fixture = new TrackingHttp();
        using var http = new HttpClient(fixture);
        var sockets = new TrackingSockets();
        var session = new RaceSession(new RaceSync(http, sockets.Connect), store);
        var settings = new TheRunSettings();
        settings.Account.SetUsername(Runner);
        fixture.Enqueue(Response(HttpStatusCode.OK, Detail(roster: $"[{{{JoinFields}}}]")));
        session.Attach(host, settings.Account, () => { });
        using var page = new RaceWindow(new Uri("about:blank"));
        if (!restoring) { session.ObservePage(page, TrackingId); }
        await WaitUntil(() => session.Information.Value == "Not Ready" && store.Load()?.Id == TrackingId,
            "the dedicated connection confirmed participation");
        Assert(sockets.Count == 1 && fixture.DetailCalls == 1, "one race connection and one snapshot in this process");
        if (restoring)
        {
            sockets.Latest.Message(Event("raceUpdate", "\"status\":\"aborted\""));
            await WaitUntil(() => store.Load() == null && session.Information == ("", ""), "a restored race stops on server abort");
        }
    }

    private sealed class TrackingHttp : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Task<HttpResponseMessage>> details = new();
        internal int ListCalls;
        internal int DetailCalls;

        internal TaskCompletionSource<HttpResponseMessage> HoldNext()
        {
            var result = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            details.Enqueue(result.Task);
            return result;
        }

        internal void Enqueue(HttpResponseMessage response) => details.Enqueue(Task.FromResult(response));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert(request.Method == HttpMethod.Get && request.RequestUri.Host == "races.therun.gg" && request.RequestUri.Query.Length == 0 &&
                request.Headers.Authorization == null && !request.Headers.Contains("Cookie"), "race reads send no credentials");
            if (request.RequestUri.AbsolutePath == "/active")
            {
                Interlocked.Increment(ref ListCalls);
                return Response(HttpStatusCode.OK, "{\"result\":[{\"raceId\":\"fixture-race\",\"status\":\"pending\",\"visible\":true}]}");
            }
            Assert(request.RequestUri == RaceSync.DetailUri(TrackingId), "the fixture fetches only the observed race");
            Interlocked.Increment(ref DetailCalls);
            if (!details.TryDequeue(out var result)) { return Response(HttpStatusCode.ServiceUnavailable, ""); }
            if (await Task.WhenAny(result, Task.Delay(Timeout.Infinite, cancellationToken)) != result) { cancellationToken.ThrowIfCancellationRequested(); }
            return await result;
        }
    }

    private sealed class TrackingSockets
    {
        private readonly ConcurrentQueue<TrackingSocket> sockets = new();
        private int active;
        internal int Count => sockets.Count;
        internal TrackingSocket Latest => sockets.Last();
        internal int MaximumActive { get; private set; }

        internal Task<WebSocket> Connect(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert(uri == new Uri($"wss://ws.therun.gg/?race={TrackingId}"), "subscribe to one race with the official URL");
            MaximumActive = Math.Max(MaximumActive, Interlocked.Increment(ref active));
            var socket = new TrackingSocket(() => Interlocked.Decrement(ref active));
            sockets.Enqueue(socket);
            return Task.FromResult<WebSocket>(socket);
        }
    }

    private sealed class TrackingSocket(Action disposed) : WebSocket
    {
        private readonly ConcurrentQueue<(ArraySegment<byte> Bytes, WebSocketMessageType Type, bool End)> frames = new();
        private readonly SemaphoreSlim available = new(0);
        private volatile WebSocketState state = WebSocketState.Open;
        public override WebSocketState State => state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string CloseStatusDescription => null;
        public override string SubProtocol => null;

        internal void Message(string json, bool fragmented = false)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            for (int offset = 0; offset < bytes.Length;)
            {
                var length = Math.Min(fragmented && offset == 0 ? 9 : 8192, bytes.Length - offset);
                Push(new ArraySegment<byte>(bytes, offset, length), WebSocketMessageType.Text, offset + length == bytes.Length);
                offset += length;
            }
        }
        internal void Disconnect() => Push(new ArraySegment<byte>(Array.Empty<byte>()), WebSocketMessageType.Close, true);
        private void Push(ArraySegment<byte> bytes, WebSocketMessageType type, bool end)
        {
            frames.Enqueue((bytes, type, end));
            available.Release();
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            await available.WaitAsync(cancellationToken);
            frames.TryDequeue(out var frame);
            Array.Copy(frame.Bytes.Array, frame.Bytes.Offset, buffer.Array, buffer.Offset, frame.Bytes.Count);
            return new WebSocketReceiveResult(frame.Bytes.Count, frame.Type, frame.End);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Abort() => state = WebSocketState.Aborted;
        public override void Dispose() { state = WebSocketState.Closed; disposed(); }
    }
}
