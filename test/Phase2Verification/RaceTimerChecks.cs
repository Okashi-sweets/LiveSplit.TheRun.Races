using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using LiveSplit.Model;
using LiveSplit.Model.RunSavers;
using LiveSplit.TheRun.Races;
using LiveSplit.View;

internal static partial class Program
{
    private static async Task VerifyTimerSynchronization(TimerForm host)
    {
        var timer = host.CurrentState;
        host.Settings.HotkeyProfiles[timer.CurrentHotkeyProfile].DoubleTapPrevention = false;
        host.Settings.WarnOnReset = false;
        Assert(!host.Layout.LayoutComponents.Any(item => item.Path == Dll), "the timer fixture runs without the race information component");

        VerifyTimerOnlyReset(timer);
        var originalOffset = TimeSpan.FromSeconds(-3);
        var splitsPath = LoadTimerFixtureRun(host, "timer-fixture.lss", originalOffset);
        BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        host.ContextMenuStrip.Show(host, new Point(5, 5));
        host.ContextMenuStrip.Close();
        var controls = ((ToolStripMenuItem)host.ContextMenuStrip.Items["controlMenuItem"]).DropDownItems;

        using var fixture = new TrackingHttp();
        using var http = new HttpClient(fixture);
        var sockets = new TrackingSockets();
        var raceSync = new RaceSync(http, sockets.Connect);
        var store = new RaceTrackingStore(Path.GetFullPath("timer-fixture-tracking.json"));
        store.Save(new TrackedRace(TrackingId, Runner));
        var account = new TheRunSettings().Account;
        account.SetUsername(Runner);
        var session = new RaceSession(raceSync, store);
        Action updateMenu = () => { };
        void Configure(bool enabled) => session.Attach(host, account, updateMenu, timer, enabled);
        bool IsRunning() => timer.CurrentPhase == TimerPhase.Running;
        string Snapshot(string phase, string status, DateTimeOffset? target) =>
            $"{{\"result\":{{\"raceId\":\"{TrackingId}\",\"status\":\"{phase}\",\"countdownSeconds\":30,\"startTime\":{(target is { } x ? $"\"{x:O}\"" : "null")},\"participants\":[{{\"user\":\"{Runner}\",\"status\":\"{status}\"}}]}}}}";
        void RaceEvent(string fields) => sockets.Latest.Message(Event("raceUpdate", fields));
        void Schedule(DateTimeOffset target, int seconds = 30) =>
            RaceEvent($"\"status\":\"starting\",\"startTime\":\"{target:O}\",\"countdownSeconds\":{seconds}");
        async Task Pending()
        {
            RaceEvent("\"status\":\"pending\",\"startTime\":null");
            await WaitUntil(() => session.State.Status == "pending", "server countdown cancellation was applied");
        }

        int starts = 0;
        int resets = 0;
        TimeSpan observedStartTime = TimeSpan.Zero;
        TimeSpan? nativePauseAtStart = null;
        TimeSpan offsetDuringStart = TimeSpan.Zero;
        TimeSpan startError = TimeSpan.Zero;
        var deadline = default(DateTimeOffset);
        timer.OnStart += (_, _) =>
        {
            starts++;
            observedStartTime = timer.CurrentTime.RealTime.Value;
            nativePauseAtStart = timer.PauseTime;
            offsetDuringStart = timer.Run.Offset;
            startError = observedStartTime - (RaceTimerSynchronization.Now - deadline);
        };
        timer.OnReset += (_, _) => resets++;

        fixture.Enqueue(Response(HttpStatusCode.OK, Snapshot("pending", "ready", null)));
        Configure(false);
        await WaitUntil(() => session.IsOnline && session.State.Status == "pending", "ready race was restored");
        Assert(timer.Run.Offset == originalOffset && timer.CurrentPhase == TimerPhase.NotRunning, "joined Ready preserves the original saved offset");
        Schedule(RaceTimerSynchronization.Now.AddSeconds(12));
        await WaitUntil(() => session.State.Status == "starting", "OFF received countdown");
        Assert(starts == 0 && timer.Run.Offset == originalOffset, "OFF starts nothing and preserves the saved offset");
        Console.WriteLine("Timer fixture verified opt-in and Ready.");
        await Pending();
        Configure(true);
        Assert(starts == 0 && timer.Run.Offset == TimeSpan.FromSeconds(-30), "ready in pending sets only the waiting offset");

        var beforeAttemptCount = timer.Run.AttemptCount;
        var beforeHistory = timer.Run.AttemptHistory.Count;
        var beforeBestSegment = timer.Run[0].BestSegmentTime;
        var beforePB = timer.Run[0].PersonalBestSplitTime;
        deadline = RaceTimerSynchronization.Now.AddSeconds(29.75);
        Schedule(deadline);
        await WaitUntil(IsRunning, "ready starts the standard timer from the remaining time");
        Assert(observedStartTime > TimeSpan.FromSeconds(-29.75) && observedStartTime < TimeSpan.FromSeconds(-28.5) &&
            startError.Duration() < TimeSpan.FromMilliseconds(40) && nativePauseAtStart == null &&
            offsetDuringStart != originalOffset && (observedStartTime - offsetDuringStart).Duration() < TimeSpan.FromMilliseconds(40),
            "OnStart sees the Real Time initialized by the remaining standard offset");
        var nativeStart = timer.StartTime;
        Schedule(deadline);
        await Task.Delay(75);
        Assert(starts == 1 && timer.StartTime == nativeStart, "duplicate events leave the existing attempt untouched");

        var save = typeof(TimerForm).GetMethod("SaveSplits", privateInstance);
        Assert((bool)save.Invoke(host, new object[] { false }), "native Save Splits succeeds during a synchronized countdown");
        var saveAsPath = Path.GetFullPath("timer-fixture-copy.lss");
        timer.Run.FilePath = saveAsPath;
        Assert((bool)save.Invoke(host, new object[] { false }), "the save path used by Save Splits As succeeds during countdown");
        foreach (string path in new[] { splitsPath, saveAsPath })
        {
            var document = new XmlDocument();
            document.Load(path);
            Assert(TimeSpan.Parse(document.SelectSingleNode("/Run/Offset").InnerText) == offsetDuringStart,
                "native saves write the active negative offset");
        }
        await Pending();
        Assert(IsRunning() && resets == 0 && timer.Run.AttemptCount == beforeAttemptCount + 1 &&
            timer.Run.AttemptHistory.Count == beforeHistory && timer.Run[0].BestSegmentTime.Equals(beforeBestSegment) &&
            timer.Run[0].PersonalBestSplitTime.Equals(beforePB), "cancel emits no Reset and leaves attempt and records intact");
        controls["resetMenuItem"].PerformClick();
        Assert(!IsRunning() && resets == 1 && timer.Run.Offset == TimeSpan.FromSeconds(-30),
            "manual Reset after cancellation restores the waiting offset");
        Console.WriteLine("Timer fixture verified native Start, both save paths and countdown cancellation.");

        Schedule(deadline);
        await WaitUntil(() => session.State.Status == "starting", "stale repeat was received");
        Assert(starts == 1, "canceled timestamp cannot restart");
        await Pending();
        deadline = RaceTimerSynchronization.Now.AddSeconds(10);
        Schedule(deadline, 10);
        await WaitUntil(IsRunning, "a new shorter countdown can start");
        controls["resetMenuItem"].PerformClick();
        Assert(timer.CurrentPhase == TimerPhase.NotRunning && timer.Run.Offset == originalOffset, "native Reset restores the original offset during an active countdown");
        Schedule(deadline, 10);
        await Task.Delay(75);
        Assert(starts == 2 && !IsRunning(), "manual reset cannot restart the same countdown");
        controls["splitMenuItem"].PerformClick();
        Assert(starts == 3 && IsRunning() && timer.Run.Offset == originalOffset, "a manual restart uses the restored offset");
        await Pending();
        controls["resetMenuItem"].PerformClick();

        controls["splitMenuItem"].PerformClick();
        int manualStart = starts;
        deadline = RaceTimerSynchronization.Now.AddSeconds(60);
        Schedule(deadline, 60);
        await WaitUntil(() => session.State.Status == "starting", "manual timer received countdown");
        await Pending();
        Assert(IsRunning() && starts == manualStart, "a manual attempt survives countdown notifications and cancellation");
        controls["resetMenuItem"].PerformClick();

        sockets.Latest.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"joined\""));
        await WaitUntil(() => session.Information.Value == "Not Ready", "ready was removed");
        deadline = RaceTimerSynchronization.Now.AddSeconds(5);
        Schedule(deadline, 10);
        await WaitUntil(() => session.State.Status == "starting", "countdown arrived before participation was ready");
        Assert(!IsRunning(), "an unready participant does not start");
        await Pending();
        deadline = RaceTimerSynchronization.Now.AddSeconds(5);
        Schedule(deadline, -1);
        await WaitUntil(() => session.State.Status == "starting", "invalid room setting was received");
        sockets.Latest.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"ready\""));
        await WaitUntil(() => session.State.StatusOf(Runner) == "ready", "participant is ready again");
        Assert(!IsRunning(), "negative countdown setting cannot start the timer");
        await Pending();
        deadline = RaceTimerSynchronization.Now.AddDays(1);
        Schedule(deadline, 30);
        await WaitUntil(() => session.State.StartTime == deadline, "the out-of-window deadline was received");
        Assert(!IsRunning(), "a far-future deadline cannot start a native attempt");
        await Pending();
        deadline = RaceTimerSynchronization.Now.AddSeconds(-1);
        Schedule(deadline, 0);
        await WaitUntil(() => session.State.Status == "starting", "expired zero-second event was received");
        Assert(!IsRunning(), "an expired event cannot start the timer");
        await Pending();

        deadline = RaceTimerSynchronization.Now.AddMilliseconds(650);
        Schedule(deadline, 0);
        await WaitUntil(IsRunning, "a zero-second setting with a future server timestamp remains valid");
        var zero = timer.StartTimeWithOffset;
        await WaitUntil(() => timer.CurrentTime.RealTime >= TimeSpan.Zero, "the standard clock crosses zero");
        var crossingError = (RaceTimerSynchronization.Now - deadline - timer.CurrentTime.RealTime.Value).Duration();
        Assert(crossingError < TimeSpan.FromMilliseconds(40), "zero crossing is aligned to the server timestamp");
        Console.WriteLine($"Fixture wall-clock alignment error {crossingError.TotalMilliseconds:F2} ms.");
        await Pending();
        Assert(IsRunning() && timer.StartTimeWithOffset == zero, "late cancellation and service state changes leave the clock running");
        var autoSplitter = new TimerModel { CurrentState = timer };
        autoSplitter.InitializeGameTime();
        timer.LoadingTimes = TimeSpan.FromMilliseconds(200);
        var recorded = timer.CurrentTime;
        Assert(recorded.RealTime - recorded.GameTime == TimeSpan.FromMilliseconds(200),
            "the stock auto-splitter API can exclude load time after a synchronized start");
        timer.IsGameTimePaused = true;
        var pausedGameTime = timer.CurrentTime.GameTime;
        await Task.Delay(30);
        Assert(timer.CurrentTime.GameTime == pausedGameTime && timer.CurrentTime.RealTime > recorded.RealTime,
            "pausing Game Time leaves the synchronized Real Time running");
        timer.IsGameTimePaused = false;
        autoSplitter.Split();
        Assert(timer.CurrentPhase == TimerPhase.Ended, "a standard auto-splitter Split finishes the synchronized attempt");
        autoSplitter.UndoSplit();
        Assert(IsRunning(), "a standard Undo Split reopens the synchronized attempt");
        autoSplitter.Reset(false);
        Assert(!IsRunning(), "a standard auto-splitter Reset stops the synchronized attempt");

        var next = fixture.HoldNext();
        sockets.Latest.Disconnect();
        await WaitUntil(() => !session.IsOnline && session.Information.Value == "Reconnecting", "disconnected state is shown");
        deadline = RaceTimerSynchronization.Now.AddSeconds(10);
        await WaitUntil(() => sockets.Count == 2 && fixture.DetailCalls == 2, "reconnect requests a fresh state");
        Assert(!IsRunning(), "no countdown starts during an outage");
        next.SetResult(Response(HttpStatusCode.OK, Snapshot("starting", "ready", deadline)));
        await WaitUntil(IsRunning, "a fresh starting snapshot can resume synchronization before zero");
        autoSplitter.InitializeGameTime();
        timer.LoadingTimes = TimeSpan.FromMilliseconds(250);
        var beforeDisable = timer.CurrentTime;
        var runningZero = timer.AdjustedStartTime;
        Configure(false);
        await Pending();
        var afterDisable = timer.CurrentTime;
        Assert(IsRunning() && timer.Run.Offset == originalOffset && timer.AdjustedStartTime == runningZero &&
            afterDisable.RealTime > beforeDisable.RealTime && afterDisable.GameTime > beforeDisable.GameTime &&
            afterDisable.RealTime - afterDisable.GameTime == TimeSpan.FromMilliseconds(250),
            "turning OFF restores the offset without altering the current Real Time or initialized Game Time");
        controls["resetMenuItem"].PerformClick();
        Configure(true);
        var afterStart = fixture.HoldNext();
        sockets.Latest.Disconnect();
        await WaitUntil(() => !session.IsOnline, "second outage is visible");
        afterStart.SetResult(Response(HttpStatusCode.OK, Snapshot("progress", "ready", RaceTimerSynchronization.Now.AddSeconds(-10))));
        await WaitUntil(() => session.IsOnline && session.State.Status == "progress", "an already-started race can be restored");
        deadline = RaceTimerSynchronization.Now.AddSeconds(10);
        Schedule(deadline);
        var liveStart = RaceTimerSynchronization.Now.AddSeconds(-10).ToUnixTimeMilliseconds();
        sockets.Latest.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"started\",\"liveData\":{{\"startedAt\":{liveStart}}}"));
        await WaitUntil(() => session.State.StatusOf(Runner) == "started", "the marker after the out-of-order start was received");
        Assert(session.State.Status == "progress" && session.Information == ("Place", "1st / 1 (1)") &&
            !IsRunning() && timer.Run.Offset == originalOffset, "after progress, old updates preserve rank and leave the timer alone");
        RaceEvent("\"status\":\"finished\"");
        await WaitUntil(() => session.Information == ("", ""), "race-wide completion clears the shared race state");
        Assert(timer.Run.Offset == originalOffset && !IsRunning() && sockets.MaximumActive == 1,
            "cleanup preserves the splits and uses one race subscription");
        VerifyOffsetOwnership(host);
        await VerifyCollectorTiming(timer);
        timer.Run.HasChanged = false;
        host.Layout.HasChanged = false;
    }

    private static void VerifyTimerOnlyReset(LiveSplitState timer)
    {
        using var sync = new RaceTimerSynchronization(timer);
        var run = timer.Run;
        var original = run.Offset;
        var race = new RaceState("timer-only");
        var now = RaceTimerSynchronization.Now;
        using var snapshot = JsonDocument.Parse($$"""
            {"status":"starting","startTime":"{{now.AddSeconds(15):O}}","countdownSeconds":15,"participants":[{"user":"{{Runner}}","status":"ready"}]}
            """);
        race.Replace(snapshot.RootElement);
        Assert(sync.Observe(race, Runner, now: now), "timer-only LiveSplit accepts the countdown");
        sync.StartIfEligible(race, Runner, now);
        var applied = run.Offset;
        new TimerModel { CurrentState = timer }.Reset(false);
        Assert(timer.Run != run && applied == TimeSpan.FromSeconds(-15) && run.Offset == original && timer.Run.Offset == original &&
            !sync.Observe(race, Runner, now: now), "timer-only Reset restores the original on the copied Run and cannot restart the same countdown");
        sync.Release();
        Assert(timer.Run.Offset == original, "release preserves the timer-only Run's restored offset");
    }

    private static string LoadTimerFixtureRun(TimerForm host, string filename, TimeSpan offset)
    {
        var path = Path.GetFullPath(filename);
        host.CurrentState.Run.Offset = offset;
        using (var stream = File.Create(path)) { new XMLRunSaver().Save(host.CurrentState.Run, stream); }
        host.CurrentState.Run.HasChanged = false;
        host.Layout.HasChanged = false;
        typeof(TimerForm).GetMethod("OpenRunFromFile", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(host, new object[] { path });
        Assert(host.CurrentState.Run.FilePath == path && host.CurrentState.Run.Offset == offset,
            "LiveSplit loaded test splits with their original offset");
        return path;
    }

    private static void VerifyOffsetOwnership(TimerForm host)
    {
        var timer = host.CurrentState;
        using var sync = new RaceTimerSynchronization(timer);
        var run = timer.Run;
        var original = run.Offset;
        var race = new RaceState("offset-fixture");
        var wallClock = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        void Snapshot(string phase, int seconds, DateTimeOffset? start = null, string participant = "ready", string method = null)
        {
            using var data = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                status = phase, countdownSeconds = seconds, startTime = start,
                startMethod = method, willStartAt = wallClock.AddSeconds(-1),
                participants = new[] { new { user = Runner, status = participant } }
            }));
            race.Replace(data.RootElement);
        }

        var waiting = TimeSpan.FromSeconds(-15);
        var edited = TimeSpan.FromSeconds(7);
        foreach (var initial in new[] { TimeSpan.Zero, waiting })
        {
            run.Offset = initial;
            Snapshot("pending", 15, participant: "joined");
            sync.Observe(race, Runner);
            Assert(run.Offset == waiting, "joining shows the fifteen-second waiting offset");

            run.Offset = edited;
            Snapshot("pending", 10, participant: "joined");
            sync.Observe(race, Runner);
            Assert(run.Offset == edited, "waiting updates preserve the user's offset even if joining did not change it");

            Snapshot("starting", 15, wallClock.AddSeconds(15));
            Assert(!sync.Observe(race, Runner, now: wallClock), "a user-edited offset prevents a new automatic start");
            sync.StartIfEligible(race, Runner, wallClock);
            Assert(run.Offset == edited && timer.CurrentPhase == TimerPhase.NotRunning,
                "starting updates neither replace the user's offset nor start the timer");

            sync.Release();
            Assert(run.Offset == edited, "leaving the race preserves the user's offset");
        }

        run.Offset = TimeSpan.Zero;
        Snapshot("pending", 15);
        sync.Observe(race, Runner);
        WithDialog<RunEditorDialog>(() => typeof(TimerForm).GetMethod("EditSplits", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(host, null), editor => Click(editor, "Cancel"));
        var clone = timer.Run;
        Assert(clone != run && run.AutoSplitterSettings != null && ReferenceEquals(clone.AutoSplitterSettings, run.AutoSplitterSettings),
            "stock Edit Splits Cancel clones the run and shares the original settings node");
        Snapshot("starting", 15, wallClock.AddSeconds(14));
        Assert(sync.Observe(race, Runner, now: wallClock), "a confirmed clone can still synchronize");
        sync.StartIfEligible(race, Runner, wallClock);
        Assert(clone.Offset == TimeSpan.FromSeconds(-14), "the clone advances from the waiting to the adjusted offset");
        sync.Release();
        Assert(run.Offset == TimeSpan.Zero && clone.Offset == TimeSpan.Zero, "both runs restore the original offset");
        new TimerModel { CurrentState = timer }.Reset(false);
        timer.Run = run;

        Snapshot("pending", 15);
        sync.Observe(race, Runner);
        var reloaded = (IRun)run.Clone();
        reloaded.AutoSplitterSettings = (XmlElement)run.AutoSplitterSettings.CloneNode(true);
        timer.Run = reloaded;
        timer.CallRunManuallyModified();
        sync.Release();
        Assert(run.Offset == TimeSpan.Zero && reloaded.Offset == waiting,
            "a reloaded splits file with the same path and offset keeps its own value");
        timer.Run = run;

        Snapshot("pending", 15);
        sync.Observe(race, Runner);
        var next = (IRun)run.Clone();
        next.Offset = TimeSpan.FromSeconds(9);
        timer.Run = next;
        sync.Release();
        Assert(run.Offset == TimeSpan.Zero && next.Offset == TimeSpan.FromSeconds(9), "restore targets the old Run without copying its offset");
        sync.Observe(race, Runner);
        Assert(next.Offset == TimeSpan.FromSeconds(-15), "the replacement Run gets its own waiting offset");
        Snapshot("pending", 61);
        sync.Observe(race, Runner);
        Assert(next.Offset == TimeSpan.FromSeconds(9), "a room above the countdown limit clears the waiting offset");
        timer.Run = run;

        Snapshot("pending", 15);
        sync.Observe(race, Runner);
        Snapshot("starting", 15, wallClock.AddSeconds(-1));
        Assert(!sync.Observe(race, Runner, now: wallClock) && run.Offset == TimeSpan.Zero,
            "an expired schedule clears the stopped waiting offset");

        wallClock = wallClock.AddMinutes(1);
        var adjusted = wallClock.AddSeconds(3);
        var scheduled = wallClock.AddSeconds(15);
        Snapshot("starting", 15, scheduled);
        Assert(sync.Observe(race, Runner, now: adjusted), "the corrected clock permits the scheduled start");
        sync.StartIfEligible(race, Runner, adjusted);
        var zero = timer.StartTimeWithOffset;
        Assert(run.Offset == TimeSpan.FromSeconds(-12) &&
            (timer.CurrentTime.RealTime.Value + TimeSpan.FromSeconds(12)).Duration() < TimeSpan.FromMilliseconds(40),
            "a three-second clock correction is included in the remaining standard offset");
        var afterClockChange = scheduled.AddSeconds(4);
        Assert(!sync.Observe(race, Runner, now: afterClockChange), "a clock change cannot start a second attempt");
        sync.StartIfEligible(race, Runner, afterClockChange);
        Assert(timer.StartTimeWithOffset == zero && run.Offset == TimeSpan.FromSeconds(-12),
            "the running timer keeps its monotonic origin across a clock change");
        sync.Release();
        Assert(run.Offset == TimeSpan.Zero && timer.StartTimeWithOffset == zero, "release restores zero without retiming the attempt");
        new TimerModel { CurrentState = timer }.Reset(false);
        foreach (var method in new[] { "everyone-ready", "moderator", "datetime" })
        {
            wallClock = wallClock.AddMinutes(1);
            Snapshot("pending", 15, method: method);
            Assert(!sync.Observe(race, Runner, now: wallClock) && timer.CurrentPhase == TimerPhase.NotRunning,
                "the elapsed display schedule does not start the timer");
            Snapshot("starting", 15, wallClock.AddSeconds(15), method: method);
            Assert(sync.Observe(race, Runner, now: wallClock), "server starting is eligible for " + method);
            sync.StartIfEligible(race, Runner, wallClock);
            Assert(timer.CurrentPhase == TimerPhase.Running && timer.Run.Offset == waiting &&
                !sync.Observe(race, Runner, now: wallClock), "server starting uses the same timer path for " + method);
            new TimerModel { CurrentState = timer }.Reset(false);
        }
        run.Offset = original;
        Console.WriteLine("OFFSET-PROBE user edit, Run replacement, limit, fixed clock correction and monotonic start passed.");
    }

    private static async Task VerifyCollectorTiming(LiveSplitState timer)
    {
        var countdown = TimeSpan.FromSeconds(15);
        var tolerance = TimeSpan.FromMilliseconds(100);
        var savedOffset = timer.Run.Offset;
        var savedMethod = timer.CurrentTimingMethod;
        timer.Run.Add(new Segment("Finish"));
        timer.CurrentTimingMethod = TimingMethod.RealTime;
        var native = new TimerModel { CurrentState = timer };
        using var sync = new RaceTimerSynchronization(timer);
        foreach (var (label, offset, synchronized) in new[]
        {
            ("stock", -countdown, false),
            ("sync-negative-offset", savedOffset, true),
            ("sync-positive-offset", -savedOffset, true)
        })
        {
            timer.Run.Offset = offset;
            int starts = 0, resets = 0, splits = 0;
            Time startTime = default;
            TimeSpan startDuration = default;
            AtomicDateTime attemptStarted = default;
            TimeSpan? splitTime = null;
            void Started(object sender, EventArgs args)
            {
                starts++;
                startTime = timer.CurrentTime;
                startDuration = timer.CurrentAttemptDuration;
                attemptStarted = timer.AttemptStarted;
            }
            void Reset(object sender, TimerPhase phase) => resets++;
            void Split(object sender, EventArgs args)
            {
                splits++;
                splitTime = timer.CurrentTime[timer.CurrentTimingMethod];
            }
            timer.OnStart += Started;
            timer.OnReset += Reset;
            timer.OnSplit += Split;
            try
            {
                var scheduled = RaceTimerSynchronization.Now + countdown;
                if (synchronized)
                {
                    var race = new RaceState(label);
                    using var snapshot = JsonDocument.Parse($$"""
                        {"raceId":"{{label}}","status":"starting","startTime":"{{scheduled:O}}","countdownSeconds":15,
                        "participants":[{"user":"{{Runner}}","status":"ready"}]}
                        """);
                    race.Replace(snapshot.RootElement);
                    Assert(sync.Observe(race, Runner), $"{label} accepts the countdown");
                    sync.StartIfEligible(race, Runner);
                }
                else { native.Start(); }
                var applied = timer.Run.Offset;
                Assert(starts == 1 && timer.CurrentPhase == TimerPhase.Running &&
                    (startTime.RealTime.Value + countdown).Duration() < tolerance &&
                    startDuration >= TimeSpan.Zero && startDuration < tolerance && startTime.GameTime == null &&
                    (attemptStarted.Time.ToUniversalTime() - (scheduled - countdown).UtcDateTime).Duration() < tolerance &&
                    (applied + countdown).Duration() < tolerance,
                    $"{label} exposes negative Real Time, zero attempt duration and uninitialized Game Time at OnStart");
                var zero = timer.StartTimeWithOffset;
                var expectedZero = RaceTimerSynchronization.Now - timer.CurrentTime.RealTime.Value;
                Assert((expectedZero - scheduled).Duration() < tolerance, $"{label} targets the scheduled zero");
                await WaitUntil(() => timer.CurrentTime.RealTime >= TimeSpan.Zero, $"{label} crosses zero", 17000);
                Assert(starts == 1 && splits == 0 && resets == 0 && timer.StartTimeWithOffset == zero &&
                    timer.AttemptStarted.Time == attemptStarted.Time, $"{label} crosses zero without timer events or timestamp changes");

                await Task.Delay(80);
                var firstExpected = TimeStamp.Now - zero;
                native.Split();
                var firstSplit = timer.Run[0].SplitTime.RealTime;
                Assert(splits == 1 && timer.CurrentPhase == TimerPhase.Running && splitTime.HasValue &&
                    (splitTime.Value - firstExpected).Duration() < tolerance && firstSplit > TimeSpan.Zero &&
                    (firstSplit.Value - firstExpected).Duration() < tolerance && splitTime >= firstSplit,
                    $"{label} first split excludes the countdown");
                var first = firstSplit.Value;
                await Task.Delay(80);
                var finishExpected = TimeStamp.Now - zero;
                native.Split();
                var finishDuration = timer.CurrentAttemptDuration;
                var clockChanged = attemptStarted.SyncedWithAtomicClock != timer.AttemptEnded.SyncedWithAtomicClock;
                Console.WriteLine(FormattableString.Invariant(
                    $"COLLECTOR-PROBE {label} original_ms={offset.TotalMilliseconds:F0} offset_ms={applied.TotalMilliseconds:F3} start_ms={startTime.RealTime.Value.TotalMilliseconds:F3} duration_ms={startDuration.TotalMilliseconds:F3} first_ms={first.TotalMilliseconds:F3} finish_ms={splitTime?.TotalMilliseconds:F3} finish_duration_ms={finishDuration.TotalMilliseconds:F3} atomic_at_start={attemptStarted.SyncedWithAtomicClock} atomic_clock_changed={clockChanged}"));
                Assert(splits == 2 && starts == 1 && resets == 0 && timer.CurrentPhase == TimerPhase.Ended && splitTime > first &&
                    (splitTime.Value - finishExpected).Duration() < tolerance && timer.Run.Last().SplitTime.RealTime == splitTime &&
                    finishDuration == timer.AttemptEnded - attemptStarted && timer.Run.Offset == applied,
                    $"{label} finished Real Time excludes the countdown and currentDuration follows the native attempt timestamps");
                // LiveSplit can switch its attempt clock to NTP during the countdown.
                Assert(clockChanged || (finishDuration - splitTime.Value - countdown).Duration() < tolerance,
                    $"{label} attempt duration includes the countdown on a stable clock");
            }
            finally
            {
                timer.OnStart -= Started;
                timer.OnReset -= Reset;
                timer.OnSplit -= Split;
                native.Reset(false);
                Assert(timer.Run.Offset == offset, $"{label} native Reset leaves the original Offset");
            }
        }
        timer.Run.RemoveAt(timer.Run.Count - 1);
        timer.Run.Offset = savedOffset;
        timer.CurrentTimingMethod = savedMethod;
    }
}
