#if LOCAL_RACE_TEST
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LiveSplit.Model;
using LiveSplit.TheRun.Races;
using LiveSplit.UI;
using LiveSplit.UI.Components;
using LiveSplit.UI.LayoutSavers;
using LiveSplit.View;
using Microsoft.Web.WebView2.Core;
using NativeTimer = LiveSplit.UI.Components.Timer;

internal static partial class Program
{
    private const string LocalRunner = "TestRunner";
    private static readonly HttpClient Loopback = new(new HttpClientHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false })
    {
        BaseAddress = new Uri(LocalRaceTest.Http),
        Timeout = TimeSpan.FromSeconds(12)
    };

    private static async Task<JsonElement> LocalRead(string path)
    {
        using var response = await Loopback.GetAsync(path);
        response.EnsureSuccessStatusCode();
        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return data.RootElement.Clone();
    }

    private static async Task<string> LocalCommand(object command)
    {
        using var body = new StringContent(JsonSerializer.Serialize(command), Encoding.UTF8, "application/json");
        using var response = await Loopback.PostAsync("/control", body);
        var payload = await response.Content.ReadAsStringAsync();
        Assert(response.IsSuccessStatusCode, $"local control failed: {response.StatusCode} {payload}");
        if (string.IsNullOrEmpty(payload)) { return null; }
        using var data = JsonDocument.Parse(payload);
        return data.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
    }

    private static async Task ProfileLocal(string label, CoreWebView2Environment environment = null)
    {
        using var process = Process.GetCurrentProcess();
        var start = await LocalRead("/state");
        var before = process.TotalProcessorTime;
        var elapsed = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(3));
        process.Refresh();
        var after = await LocalRead("/state");
        var webProcesses = environment?.GetProcessInfos()
            .Select(info => info.ProcessId).Distinct().ToArray() ?? Array.Empty<int>();
        long webWorkingSet = 0;
        foreach (int pid in webProcesses)
        {
            try
            {
                using var child = Process.GetProcessById(pid);
                webWorkingSet += child.WorkingSet64;
            }
            catch (ArgumentException) { } // A browser subprocess can exit after the snapshot.
            catch (InvalidOperationException) { }
        }
        var record = new
        {
            label, seconds = elapsed.Elapsed.TotalSeconds,
            cpuPercent = (process.TotalProcessorTime - before).TotalSeconds / elapsed.Elapsed.TotalSeconds / Environment.ProcessorCount * 100,
            workingSetMiB = process.WorkingSet64 / (1024d * 1024),
            webProcessCount = webProcesses.Length,
            webWorkingSetMiB = webWorkingSet / (1024d * 1024),
            sockets = after.GetProperty("sockets").GetInt32(),
            httpDelta = after.GetProperty("httpCount").GetInt32() - start.GetProperty("httpCount").GetInt32(),
            acceptsDelta = after.GetProperty("accepts").GetInt32() - start.GetProperty("accepts").GetInt32(),
            heartbeatsDelta = after.GetProperty("heartbeats").GetInt32() - start.GetProperty("heartbeats").GetInt32()
        };
        Console.WriteLine("PROFILE " + JsonSerializer.Serialize(record));
    }

    private static async Task VerifyLocalFlow(TimerForm host)
    {
        Assert(RaceWindow.IsSiteNavigation(LocalRaceTest.Http + "/races/create") &&
            !RaceWindow.IsSiteNavigation("https://therun.gg/races/create") && !RaceWindow.IsSiteNavigation("http://127.0.0.1:48651/races/create"),
            "the local WebView2 allowlist is restricted to one origin");
        Assert(!File.Exists(Path.Combine("Components", "LiveSplit.TheRun.dll")) &&
            !File.Exists(Path.Combine("Components", "LiveSplit.Racetime.dll")), "official sender and external provider are absent from this host");
        var nativeState = host.CurrentState;
        var current = TheRunRaceProvider.Session;
        var roomList = (await LocalRead("/state")).GetProperty("rooms");
        var listing = await RaceDirectory.Shared.RefreshAsync();
        Assert(roomList.EnumerateArray().Where(x => !x.GetProperty("visible").GetBoolean() || x.GetProperty("status").GetString() != "pending")
            .All(room => !listing.Any(x => x.Id == room.GetProperty("raceId").GetString())),
            "unlisted and non-pending races are filtered by the production parser");
        Assert(listing.Length > 0, "pending public rooms are retained by the production parser");
        await ProfileLocal("plugin-unjoined");

        WithLoginPrompt(() => MenuItems(host).First(item => item.Text != "New Race...").PerformClick(), yes: false);
        Assert(IndependentRaceWindows().Count() == 0 && current.State == null,
            "declining login opens no race and starts no observation");
        WithLoginPrompt(() => MenuItems(host).Single(item => item.Text == "New Race...").PerformClick(), yes: true);
        var page = IndependentRaceWindows().Single();
        var view = await WaitForView(page);
        var browser = view.CoreWebView2;
        await WaitUntil(() => page.DisplayedAddress == LocalRaceTest.Http + "/races/create", "native creation menu opens the local page", 15000);
        await ClickLocalPage(browser, "create", "create-panel");
        await WaitUntil(() => page.DisplayedRaceId != null && current.IsOnline, "creating in WebView2 opens the race and subscribes", 15000);
        var id = page.DisplayedRaceId;
        Assert(current.Information == ("", ""), "viewing a local race is still guest behavior");

        async Task Do(string action, int? value = null) => await LocalCommand(new { action, room = id, value });
        async Task Participant(string user, string status, int? split = null, double? estimate = null, double? finalTime = null) =>
            await LocalCommand(new { action = "participant", room = id, user, status, split, total = 8, time = 12345, estimate, finalTime });
        async Task Pending() { await Do("cancel"); await WaitUntil(() => current.State?.Status == "pending", "pending after cancel"); }
        void NativeTimerControl(string name)
        {
            host.ContextMenuStrip.Show(host, new System.Drawing.Point(5, 5));
            host.ContextMenuStrip.Close();
            var controls = ((ToolStripMenuItem)host.ContextMenuStrip.Items["controlMenuItem"]).DropDownItems;
            controls[name].PerformClick();
        }

        var offset = TimeSpan.FromSeconds(-3);
        LoadTimerFixtureRun(host, "local-race-fixture.lss", offset);
        var fixtureRun = nativeState.Run;
        host.Settings.WarnOnReset = false;
        host.Settings.HotkeyProfiles[nativeState.CurrentHotkeyProfile].DoubleTapPrevention = false;
        var realTimer = ComponentManager.LoadLayoutComponent("LiveSplit.Timer.dll", nativeState);
        var gameTimer = ComponentManager.LoadLayoutComponent("LiveSplit.Timer.dll", nativeState);
        var detailed = ComponentManager.LoadLayoutComponent("LiveSplit.DetailedTimer.dll", nativeState);
        var info = ComponentManager.LoadLayoutComponent(Dll, nativeState);
        host.Layout.LayoutComponents.Clear();
        foreach (var entry in new[] { realTimer, gameTimer, detailed, info }) { host.Layout.LayoutComponents.Add(entry); }
        ((NativeTimer)gameTimer.Component).Settings.TimingMethod = "Game Time";
        var original = (NativeTimer)realTimer.Component;

        await ClickLocalPage(browser, "join", "self-actions");
        await WaitUntil(() => current.Information == ("Status", "Not Ready"), "WebView2 Join reaches the plugin over WebSocket");
        Assert(File.Exists("TheRunRaceTracking.json") && MenuItems(host).Any(item => item.Text.StartsWith("Open Current Race", StringComparison.Ordinal)),
            "Join writes the tracking record and switches the native menu");
        Assert(page.Owner == null && !page.TopMost && page.ShowInTaskbar && page.MinimizeBox,
            "the race uses an independent, minimizable taskbar window");
        var alwaysOnTop = host.Layout.Settings.AlwaysOnTop;
        host.Layout.Settings.AlwaysOnTop = host.TopMost = true;
        page.Activate();
        Assert(!page.TopMost && WindowAbove(host, page), "an always-on-top LiveSplit can stay above the race window");
        host.Layout.Settings.AlwaysOnTop = host.TopMost = false;
        host.Activate();
        await WaitUntil(() => WindowAbove(host, page), "LiveSplit can cover the independent race window");
        await ClickLocalPage(browser, "ready", "self-actions");
        await WaitUntil(() => current.Information.Value == "Ready", "ready reaches the layout");
        Assert(WindowAbove(host, page), "race updates do not bring the race window forward");
        page.WindowState = FormWindowState.Minimized;
        MenuItems(host).Single(item => item.Text.StartsWith("Open Current Race", StringComparison.Ordinal)).PerformClick();
        await WaitUntil(() => page.WindowState == FormWindowState.Normal && WindowAbove(page, host), "explicit reopening restores and raises the same window");
        Assert(IndependentRaceWindows().Single() == page, "explicit reopening reuses the original race window");
        host.Layout.Settings.AlwaysOnTop = host.TopMost = alwaysOnTop;
        await Do("start");
        await WaitUntil(() => current.State.Status == "starting", "OFF sees actual countdown");
        Assert(realTimer.Component == original && nativeState.CurrentPhase == TimerPhase.NotRunning && nativeState.Run.Offset == offset,
            "OFF retains the real timer and original offset");
        await Pending();
        await ProfileLocal("joined-off-view-open", browser.Environment);
        await ClickLocalPage(browser, "unready", "self-actions");
        await WaitUntil(() => current.Information.Value == "Not Ready", "unready reaches the layout");
        CheckSettingsDialog(host, expected: false, next: true, acceptInner: true, acceptOuter: true, username: LocalRunner);
        await WaitUntil(() => nativeState.Run.Offset == TimeSpan.FromSeconds(-30), "native setting applies the room offset");
        var timing = (NativeTimer)realTimer.Component;
        var game = (NativeTimer)gameTimer.Component;
        var details = (DetailedTimer)detailed.Component;
        Assert(ReferenceEquals(timing, original) && timing.GetTime(nativeState, TimingMethod.RealTime) == TimeSpan.FromSeconds(-30) &&
            game.GetTime(nativeState, TimingMethod.GameTime) == TimeSpan.FromSeconds(-30) &&
            details.SegmentTimer.GetTime(nativeState, TimingMethod.RealTime) == TimeSpan.FromSeconds(-30),
            "all stock timers show the original room's negative waiting duration");
        await ClickLocalPage(browser, "ready", "self-actions");
        await WaitUntil(() => current.Information.Value == "Ready", "ready while stopped");
        var environment = browser.Environment;
        await ProfileLocal("joined-on-view-open", environment);
        page.Close();
        await Task.Delay(300);
        Assert(current.IsOnline && (await LocalRead("/state")).GetProperty("sockets").GetInt32() == 1,
            "closing the real race window leaves one independent plugin socket");
        await ProfileLocal("joined-on-view-closed", environment);
        int acceptsBeforeReopen = (await LocalRead("/state")).GetProperty("accepts").GetInt32();
        for (int i = 0; i < 2; i++)
        {
            MenuItems(host).Single(item => item.Text.StartsWith("Open Current Race", StringComparison.Ordinal)).PerformClick();
            var reopened = IndependentRaceWindows().Single();
            await WaitForView(reopened);
            await WaitUntil(() => reopened.DisplayedRaceId == id, "the current race can be reopened");
            reopened.Close();
            Assert(!IndependentRaceWindows().Any(), "closing each reopened race removes its window");
        }
        var afterReopen = await LocalRead("/state");
        Assert(afterReopen.GetProperty("sockets").GetInt32() == 1 &&
            afterReopen.GetProperty("accepts").GetInt32() == acceptsBeforeReopen,
            "repeated reopening does not add plugin race connections");

        int starts = 0;
        int resets = 0;
        TimeSpan onStartTime = TimeSpan.Zero;
        DateTimeOffset onStartUtc = default;
        TimeStamp onStartCounter = null;
        bool onStartAtomic = false;
        nativeState.OnStart += (_, _) =>
        {
            starts++;
            onStartCounter = TimeStamp.Now;
            onStartTime = nativeState.CurrentTime.RealTime.Value;
            onStartUtc = RaceTimerSynchronization.Now;
            onStartAtomic = TimeStamp.IsSyncedWithAtomicClock;
        };
        nativeState.OnReset += (_, _) => resets++;
        double maxError = 0;

        NativeTimerControl("splitMenuItem");
        Assert(nativeState.CurrentPhase == TimerPhase.Running, "manual native attempt began");
        await Do("start");
        await WaitUntil(() => current.State.Status == "starting", "server countdown reaches a manually running timer");
        var beforeManualCancel = resets;
        await Pending();
        Assert(nativeState.CurrentPhase == TimerPhase.Running && resets == beforeManualCancel,
            "cancel cannot reset a manually started attempt");
        NativeTimerControl("resetMenuItem");

        async Task MeasureStart(int delay)
        {
            var before = starts;
            if (delay > 0) { await Do("delay-event", delay); }
            await Do("start");
            var snapshot = (await LocalRead("/" + id)).GetProperty("result");
            var target = snapshot.GetProperty("startTime").GetDateTimeOffset();
            await WaitUntil(() => starts == before + 1, "one standard Start event reaches LiveSplit", 10000);
            var error = Math.Abs((onStartUtc - target - onStartTime).TotalMilliseconds);
            maxError = Math.Max(maxError, error);
            Assert(onStartTime < TimeSpan.Zero && error < 60, "late event aligns Real Time to the server timestamp");
            Console.WriteLine(FormattableString.Invariant($"START delay_ms={delay} real_ms={onStartTime.TotalMilliseconds:F2} error_ms={error:F3}"));
            await Do("duplicate");
            await Task.Delay(80);
            Assert(starts == before + 1, "duplicate event cannot start a second attempt");
        }

        foreach (int lag in new[] { 100, 500, 1000, 5000 })
        {
            await Do("countdown", 8);
            var attempts = nativeState.Run.AttemptCount;
            var history = nativeState.Run.AttemptHistory.Count;
            var resetCount = resets;
            await MeasureStart(lag);
            await Pending();
            Assert(nativeState.CurrentPhase == TimerPhase.Running && resets == resetCount &&
                nativeState.Run.AttemptCount == attempts + 1 && nativeState.Run.AttemptHistory.Count == history,
                "cancel leaves the native attempt and emits no Reset");
            NativeTimerControl("resetMenuItem");
            Assert(resets == resetCount + 1 && nativeState.CurrentPhase == TimerPhase.NotRunning &&
                timing.GetTime(nativeState, TimingMethod.RealTime) == TimeSpan.FromSeconds(-8), "manual Reset restores the pending room offset");
        }
        await Do("countdown", 15);
        await MeasureStart(0);
        await Do("disconnect");
        await WaitUntil(() => current.Information.Value == "Reconnecting", "losing the real socket during countdown is visible");
        Assert(nativeState.CurrentPhase == TimerPhase.Running, "a transport failure alone cannot stop the attempt");
        await Do("cancel");
        Assert(nativeState.CurrentPhase == TimerPhase.Running, "the cancellation has not reached the offline client");
        await Do("reconnect");
        await WaitUntil(() => current.IsOnline && current.State.Status == "pending", "fresh pending snapshot reconciles cancellation", 12000);
        Assert(nativeState.CurrentPhase == TimerPhase.Running, "reconnect does not reset the attempt");
        NativeTimerControl("resetMenuItem");
        Assert(timing.GetTime(nativeState, TimingMethod.RealTime) == TimeSpan.FromSeconds(-15), "manual Reset displays the restored waiting offset");
        await Do("countdown", 30);
        await MeasureStart(0);
        var deadline = (await LocalRead("/" + id)).GetProperty("result").GetProperty("startTime").GetDateTimeOffset();
        var zero = nativeState.StartTimeWithOffset;
        var startsAtCountdown = starts;
        var resetsAtCountdown = resets;
        await WaitUntil(() => nativeState.CurrentTime.RealTime >= TimeSpan.Zero, "actual standard timer crosses zero", 33000);
        var wallClock = RaceTimerSynchronization.Now;
        var monotonicClock = onStartUtc + (TimeStamp.Now - onStartCounter);
        var clockChanged = onStartAtomic != TimeStamp.IsSyncedWithAtomicClock;
        var currentTime = nativeState.CurrentTime.RealTime.Value;
        var zeroError = Math.Abs((monotonicClock - deadline - currentTime).TotalMilliseconds);
        var wallError = (wallClock - deadline - currentTime).TotalMilliseconds;
        maxError = Math.Max(maxError, zeroError);
        Assert(zeroError < 60 && nativeState.CurrentPhase == TimerPhase.Running && nativeState.StartTimeWithOffset == zero &&
            starts == startsAtCountdown && resets == resetsAtCountdown, "native clock reaches the original deadline without retiming or events");
        Assert(clockChanged || Math.Abs(wallError) < 60, "a stable wall clock agrees with the deadline");
        Console.WriteLine(FormattableString.Invariant(
            $"ZERO error_ms={zeroError:F3}; maximum_ms={maxError:F3} wall_error_ms={wallError:F3} atomic_at_start={onStartAtomic} atomic_at_zero={TimeStamp.IsSyncedWithAtomicClock}"));
        NativeTimerControl("resetMenuItem");
        Assert(nativeState.CurrentPhase == TimerPhase.NotRunning && timing.GetTime(nativeState, TimingMethod.RealTime) == offset,
            "manual reset after the start returns to the native offset");

        await Participant(LocalRunner, "started", 1, 90000);
        await WaitUntil(() => current.Information == ("Place", "1st / 1 (3)"),
            "only the tracked runner has current data after starting");
        await Participant("Aster", "started", 2, 85000);
        await Participant("Birch", "started", 3, 79000);
        await WaitUntil(() => current.Information == ("Place", "3rd / 3 (3)"), "all estimates sort by the pinned comparison branch");
        await Participant(LocalRunner, "started", 4, 75000);
        await WaitUntil(() => current.Information.Value == "1st / 3 (3)", "estimate change reverses the rank");
        await Participant("Cedar", "joined", 0, 120000);
        await WaitUntil(() => current.Information.Value == "1st / 4 (4)", "roster join changes the denominator");
        await Participant("Cedar", "unjoined");
        await WaitUntil(() => current.Information.Value == "1st / 3 (3)", "roster exit reduces the denominator");
        await Participant(LocalRunner, "finished", finalTime: 76000);
        await WaitUntil(() => current.Information.Value == "Unconfirmed", "finish awaiting confirmation");
        await WaitUntil(() => current.Information == ("Place", "1st / 3 (3)"), "finished runner alternates with a provisional rank", 6000);
        await Participant(LocalRunner, "confirmed", finalTime: 76000);
        await WaitUntil(() => current.Information.Value == "1st / 3 (3)", "confirmed final time participates in standings");
        await Participant(LocalRunner, "undo-confirm");
        await WaitUntil(() => current.Information.Value == "Unconfirmed", "undo confirmation");
        await Participant(LocalRunner, "undo-finish");
        await Participant(LocalRunner, "abandoned");
        await WaitUntil(() => current.Information.Value == "DNF", "DNF from actual event");
        await Participant(LocalRunner, "undo-abandon");
        await WaitUntil(() => current.Information.Value == "1st / 3 (3)", "undo abandon recovers rank");

        var beforeFaults = starts;
        await Do("unknown");
        await Do("invalid");
        await Do("message");
        await Task.Delay(150);
        Assert(current.IsOnline && starts == beforeFaults, "non-race events are ignored");
        await Do("disconnect");
        await WaitUntil(() => current.Information.Value == "Reconnecting", "block the application's real reconnect");
        await Do("fail-http", 500);
        await Do("reconnect");
        await WaitUntil(() => current.IsOnline && current.Information.Value == "1st / 3 (3)", "500 recovers with a fresh snapshot", 15000);
        await Do("disconnect");
        await WaitUntil(() => !current.IsOnline, "second disconnection");
        await Do("delay-http", 850);
        await Do("reconnect");
        var requestWait = Stopwatch.StartNew();
        while ((await LocalRead("/state")).GetProperty("nextHttpDelay").GetInt32() != 0)
        {
            Assert(requestWait.Elapsed < TimeSpan.FromSeconds(8), "the reconnect consumed the next-detail delay");
            await Task.Delay(20);
        }
        await Participant("Birch", "confirmed", finalTime: 70000);
        await WaitUntil(() => current.IsOnline && current.Information.Value == "2nd / 3 (3)", "event racing the HTTP snapshot survives reconnect", 15000);
        Assert(starts == beforeFaults && nativeState.CurrentPhase == TimerPhase.NotRunning, "outages do not touch the stopped timer");

        using (var file = File.Create("local-flow.lsl")) { new XMLLayoutSaver().Save(host.Layout, file); }
        host.Layout.HasChanged = false;
        Assert(host.OpenLayoutFromFile(Path.GetFullPath("local-flow.lsl")), "real live layout reloads");
        Assert(host.Layout.Components.Count(c => c.GetType() == typeof(NativeTimer)) == 2 &&
            host.Layout.Components.Count(c => c.GetType() == typeof(DetailedTimer)) == 1, "the layout reloads the same stock timer types");
        await Participant(LocalRunner, "confirmed", finalTime: 76000);
        await Participant("Aster", "confirmed", finalTime: 90000);
        await WaitUntil(() => current.State?.StatusOf(LocalRunner) == "confirmed" && current.State.StatusOf("Aster") == "confirmed",
            "all final times arrive before disconnect");
        await Do("disconnect");
        await WaitUntil(() => !current.IsOnline, "socket is offline before terminal update");
        await Do("finish");
        await Do("reconnect");
        await WaitUntil(() => current.Information == ("Result", "2nd / 3") && !File.Exists("TheRunRaceTracking.json"),
            "terminal HTTP snapshot retains the result and ends tracking", 15000);

        var late = await LocalCommand(new { action = "create", name = "Late team race notification", team = true });
        id = late;
        current.OpenRace(host, id, ((TheRunSettings)host.Settings.RaceProvider.Single(x => x.Name == Dll)).Account);
        await WaitUntil(() => current.IsOnline, "subscribe to the second room");
        Assert(current.Information == ("Result", "2nd / 3"), "viewing the next room leaves the result intact");
        await LocalCommand(new { action = "participant", room = id, user = LocalRunner, status = "ready" });
        await WaitUntil(() => current.Information.Value == "Ready", "ready for late case");
        await Do("countdown", 3);
        await Do("delay-event", 5000);
        await Do("start");
        await WaitUntil(() => current.State?.Status == "progress", "server progresses before delayed starting notice", 9000);
        Assert(current.Information == ("Status", "Awaiting Live Data"), "the late room initially has no run for the tracked runner");
        await Participant("Aster", "started", 3, 79000);
        await Participant("Birch", "started", 2, 85000);
        await Participant(LocalRunner, "started", 1, 90000);
        await WaitUntil(() => current.Information == ("Place", "3rd / 3 (3)"), "current split data restores the team race's individual rank");
        Assert(current.Information.Value == "3rd / 3 (3)", "team race still reports the individual position: " + current.Information.Value);
        await Task.Delay(2400);
        Assert(current.State.Status == "progress" && current.Information == ("Place", "3rd / 3 (3)") &&
            starts == beforeFaults && nativeState.CurrentPhase == TimerPhase.NotRunning,
            "a delayed starting event leaves rank and the stopped native timer unchanged");
        Console.WriteLine("LATE: progress and individual rank retained after stale starting delivery.");
        await Participant(LocalRunner, "unjoined");
        await WaitUntil(() => current.Information == ("", "") && !File.Exists("TheRunRaceTracking.json"), "leave clears local race tracking");
        Assert(MenuItems(host).All(x => !x.Text.StartsWith("Open Current Race", StringComparison.Ordinal)), "normal directory menu returns after leave");
        Assert(nativeState.Run.Offset == offset, "leaving restores the original offset");

        id = await LocalCommand(new { action = "create", name = "Abort during countdown" });
        current.OpenRace(host, id, ((TheRunSettings)host.Settings.RaceProvider.Single(x => x.Name == Dll)).Account);
        await WaitUntil(() => current.IsOnline && current.State?.Id == id, "subscribe to the abort fixture");
        await Participant(LocalRunner, "ready");
        await WaitUntil(() => current.Information.Value == "Ready", "ready before abort");
        await Do("countdown", 30);
        var attemptsBeforeAbort = nativeState.Run.AttemptCount;
        var resetsBeforeAbort = resets;
        await Do("start");
        await WaitUntil(() => nativeState.CurrentPhase == TimerPhase.Running, "abort fixture starts the countdown");
        await Do("abort");
        await WaitUntil(() => current.Information == ("", "") && nativeState.Run.Offset == offset,
            "race-wide abort ends tracking and restores the saved offset");
        Assert(nativeState.CurrentPhase == TimerPhase.Running && resets == resetsBeforeAbort &&
            nativeState.Run.AttemptCount == attemptsBeforeAbort + 1, "race-wide abort leaves the native attempt running");
        NativeTimerControl("resetMenuItem");

        id = await LocalCommand(new { action = "create", name = "Disable racing service" });
        current.OpenRace(host, id, ((TheRunSettings)host.Settings.RaceProvider.Single(x => x.Name == Dll)).Account);
        await WaitUntil(() => current.IsOnline && current.State?.Id == id, "subscribe to the disable fixture");
        await Participant(LocalRunner, "joined");
        await WaitUntil(() => current.Information.Value == "Not Ready", "joined before disabling the service");
        var oldWindow = IndependentRaceWindows().Single(window => window.DisplayedRaceId == id);
        var oldBrowser = (await WaitForView(oldWindow)).CoreWebView2;
        oldBrowser.Navigate(RaceSession.RaceOverview.AbsoluteUri);
        await WaitUntil(() => oldWindow.DisplayedAddress == RaceSession.RaceOverview.AbsoluteUri, "old window switched to the race list");
        current.OpenRace(host, id, ((TheRunSettings)host.Settings.RaceProvider.Single(x => x.Name == Dll)).Account);
        await WaitUntil(() => IndependentRaceWindows().Any(window => window != oldWindow && window.DisplayedRaceId == id),
            "reopening the tracked race creates another race window");
        CheckSettingsDialog(host, expected: true, next: true, acceptInner: true, acceptOuter: true, username: LocalRunner, enabled: false);
        Assert(oldWindow.IsDisposed && !IndependentRaceWindows().Any(), "disabling closes every race window, including the old list window");
        Assert(current.State == null && current.Information == ("", "") && File.Exists("TheRunRaceTracking.json") &&
            !host.ContextMenuStrip.Items.OfType<ToolStripMenuItem>().Any(x => x.Text == Provider) &&
            nativeState.Run.Offset == offset, "disabling restores the offset and preserves the saved participation");
        CheckSettingsDialog(host, expected: true, next: true, acceptInner: true, acceptOuter: true, username: LocalRunner, enabled: true);
        await WaitUntil(() => current.IsOnline && current.Information.Value == "Not Ready" &&
            nativeState.Run.Offset == TimeSpan.FromSeconds(-30), "re-enabling restores the saved race and the room offset");
        await Do("abort");
        await WaitUntil(() => current.Information == ("", "") && !File.Exists("TheRunRaceTracking.json"), "the disable fixture ends cleanly");
        MenuItems(host).Single(item => item.Text == "New Race...").PerformClick();
        var remainingWindows = IndependentRaceWindows().ToArray();
        Assert(remainingWindows.Length == 1, "opening a race page after re-enabling creates an independent window");
        remainingWindows[0].WindowState = FormWindowState.Minimized;
        nativeState.Run.HasChanged = false;
        host.Layout.HasChanged = false;
        host.Close();
        Assert(remainingWindows.All(window => window.IsDisposed) && !IndependentRaceWindows().Any(),
            "closing LiveSplit releases independent race windows");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    private static bool WindowAbove(Form front, Form back)
    {
        const uint previousWindow = 3;
        for (var window = GetWindow(back.Handle, previousWindow); window != IntPtr.Zero; window = GetWindow(window, previousWindow))
        {
            if (window == front.Handle) { return true; }
        }
        return false;
    }

    private static async Task ClickLocalPage(CoreWebView2 browser, string button, string panel)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            if (await Complete(browser.ExecuteScriptAsync($"(() => {{ const b = document.getElementById('{button}'); if (!b || document.getElementById('{panel}').hidden) return false; b.click(); return true; }})()")) == "true")
            {
                return;
            }
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Local page control missing: " + button);
    }

    private static async Task VerifyLocalRestore(TimerForm host)
    {
        var expected = Environment.GetEnvironmentVariable("THERUN_LOCAL_RESTORE_VALUE");
        var phase = Environment.GetEnvironmentVariable("THERUN_LOCAL_RESTORE_PHASE");
        var current = TheRunRaceProvider.Session;
        await WaitUntil(() => (expected == "countdown" ? current.Information.Name == "Starting in" :
            expected == "ended" ? !File.Exists("TheRunRaceTracking.json") && current.Information == ("", "") : current.Information.Value == expected) &&
            (phase != "running" || host.CurrentState.CurrentPhase == TimerPhase.Running), "restore saved participation from real HTTP and WebSocket", 15000);
        Assert(host.CurrentState.CurrentPhase == (phase == "running" ? TimerPhase.Running : TimerPhase.NotRunning),
            "restoration only starts a timer for a future scheduled start");
    }

    private static async Task VerifyLocalProtocol()
    {
        var room = await LocalCommand(new { action = "create", name = "Protocol verification", flag = false });
        var other = await LocalCommand(new { action = "create", name = "Other subscription", flag = false });
        using var first = new ClientWebSocket();
        using var second = new ClientWebSocket();
        using var isolated = new ClientWebSocket();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await first.ConnectAsync(RaceSync.SocketUri(room), lifetime.Token);
        await second.ConnectAsync(RaceSync.SocketUri(room), lifetime.Token);
        await isolated.ConnectAsync(RaceSync.SocketUri(other), lifetime.Token);
        await LocalCommand(new { action = "participant", room, user = LocalRunner, status = "ready" });
        async Task<string> Frame(ClientWebSocket socket)
        {
            var buffer = new byte[4096];
            var frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), lifetime.Token);
            return Encoding.UTF8.GetString(buffer, 0, frame.Count);
        }
        var own = await Frame(first);
        Assert(own == await Frame(second) && own.Contains("\"type\":\"participantUpdate\""), "two independent subscribers receive the same participant event");
        await LocalCommand(new { action = "message", room = other });
        Assert((await Frame(isolated)).Contains("\"type\":\"message\""), "a different subscription only receives its own frame");
        Assert((await LocalRead("/" + room)).GetProperty("result").GetProperty("participants").EnumerateArray()
            .Any(x => x.GetProperty("user").GetString() == LocalRunner && x.GetProperty("status").GetString() == "ready"),
            "HTTP and event data agree");
        await LocalCommand(new { action = "empty-list", flag = true });
        Assert((await LocalRead("/active")).GetProperty("result").GetArrayLength() == 0, "empty list response");
        await LocalCommand(new { action = "empty-list", flag = false });
        await LocalCommand(new { action = "fail-http", value = 503 });
        using (var offline = await Loopback.GetAsync("/" + room))
        {
            Assert(offline.StatusCode == HttpStatusCode.ServiceUnavailable, "temporary API failure surface");
        }
        await LocalCommand(new { action = "remove", room });
        using var missing = await Loopback.GetAsync("/" + room);
        Assert(RaceSync.ParseDetail(missing.StatusCode, await missing.Content.ReadAsStringAsync(), room).Status == RaceDetailStatus.Missing,
            "official missing-race shape is distinct from temporary API failure");
    }
}
#endif
