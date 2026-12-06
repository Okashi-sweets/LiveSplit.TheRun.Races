using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LiveSplit.Model;

namespace LiveSplit.TheRun.Races;

// State, window ownership and persistence transitions run on LiveSplit's UI thread.
internal sealed class RaceSession(RaceSync network = null, RaceTrackingStore storage = null)
{
#if LOCAL_RACE_TEST
    internal static readonly Uri RaceOverview = new(LocalRaceTest.Http + "/races");
    internal static readonly Uri CreationPage = new(LocalRaceTest.Http + "/races/create");
#else
    internal static readonly Uri RaceOverview = new("https://therun.gg/races");
    internal static readonly Uri CreationPage = new("https://therun.gg/races/create");
#endif
    private readonly RaceSync sync = network ?? RaceSync.Shared;
    private readonly RaceTrackingStore store = storage ?? new RaceTrackingStore(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TheRunRaceTracking.json"));
    private readonly Dictionary<RaceWindow, Uri> windows = new();
    private readonly Dictionary<RaceWindow, (string Id, long Order)> viewing = new();
    private long order;
    private Form owner;
    private TheRunAccount account;
    private Action refreshMenu;
    private TrackedRace current;
    private Observation observation;
    private Task networkTask = Task.CompletedTask;
    private RaceTimerSynchronization raceTimer;
    private bool synchronizeCountdown;
    private bool timerStartQueued;
    private string finalResult;
#if RACE_DIAGNOSTIC
    private RaceDiagnosticTimer diagnosticTimer;
#endif

    internal IRaceInfo[] CurrentMenu { get; private set; }
    internal RaceState State => observation?.State;
    internal bool IsOnline => observation?.Online == true;
    internal bool OwnsMenu(Action callback) => refreshMenu == callback;

    internal (string Name, string Value) Information => current != null ? observation.Information(current.Username) :
        finalResult != null ? ("Result", finalResult) : (string.Empty, string.Empty);

    internal void Attach(Form host, TheRunAccount registered, Action updateMenu, LiveSplitState timerState = null,
        bool syncCountdown = false)
    {
        if (host == null || host.IsDisposed || host.Disposing) { return; }
        refreshMenu = updateMenu;
        if (owner == host && account == registered)
        {
            ConfigureTimer(timerState, syncCountdown);
            return;
        }
        if (owner != null)
        {
            OnHostClosed(owner, null);
            refreshMenu = updateMenu;
        }
        owner = host;
#if RACE_DIAGNOSTIC
        RaceDiagnosticLog.Write("Lifecycle", "Attached", $"sync={syncCountdown}");
#endif
        account = registered;
        owner.FormClosed += OnHostClosed;
        if (account != null) { account.Changed += OnAccountChanged; }
        ConfigureTimer(timerState, syncCountdown);

        var saved = store.Load();
        if (saved != null)
        {
            if (account?.Username != saved.Username)
            {
                store.Save(null);
                return;
            }
            current = saved;
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("Lifecycle", "TrackingRestored", $"race={RaceDiagnosticLog.Id(saved.Id)}");
#endif
            StartObservation(saved.Id);
            SetCurrentMenu();
            UpdateTimer();
        }
    }

    internal static bool HasRaceId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128 || id is "all-races" or "create" or "finished" or "stats") { return false; }
        return id.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_');
    }

    internal static string RaceIdFromPage(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var page)) { return null; }
#if LOCAL_RACE_TEST
        if (!LocalRaceTest.IsOrigin(page)) { return null; }
#else
        if (page.Scheme != Uri.UriSchemeHttps || !page.IsDefaultPort || page.Host != "therun.gg" || page.UserInfo.Length != 0) { return null; }
#endif
        const string prefix = "/races/";
        if (!page.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) { return null; }
        var id = page.AbsolutePath.Substring(prefix.Length).TrimEnd('/');
        return HasRaceId(id) ? id : null;
    }

    internal void OpenRace(Form host, string id, TheRunAccount registered)
    {
        if (registered?.ActivatePending() == true) { return; }
        id = current?.Id ?? id;
        if (HasRaceId(id))
        {
            var visible = viewing.FirstOrDefault(entry => entry.Value.Id == id).Key;
            if (registered?.Username != null && visible != null && !visible.IsDisposed)
            {
                Activate(visible);
                return;
            }
            OpenPage(host, new Uri($"{RaceOverview.AbsoluteUri}/{id}"), registered);
        }
    }

    internal void OpenCreationPage(Form host, TheRunAccount registered)
    {
        if (current != null) { OpenRace(host, current.Id, registered); }
        else { OpenPage(host, CreationPage, registered); }
    }

    private void OpenPage(Form host, Uri page, TheRunAccount registered)
    {
        if (host != owner || host == null || host.IsDisposed || host.Disposing) { return; }
        if (registered?.ActivatePending() == true) { return; }
        bool loginApproved = registered != null && registered.Username == null;
        if (loginApproved && !TheRunAccount.ConfirmLogin(host)) { return; }
        var raceId = RaceIdFromPage(page.AbsoluteUri);
        var existing = windows.FirstOrDefault(entry => entry.Value == page && !entry.Key.IsDisposed &&
            (loginApproved || entry.Key.DisplayedAddress == null || raceId == null || entry.Key.DisplayedRaceId == raceId)).Key;
        if (existing != null && !loginApproved)
        {
            var currentId = existing.DisplayedRaceId;
            if (currentId != null) { ObservePage(existing, currentId); }
            Activate(existing);
            return;
        }

        RaceWindow window = null;
        try
        {
            existing?.Close();
            window = new RaceWindow(page, registered, loginApproved: loginApproved) { StartPosition = FormStartPosition.CenterScreen };
            if (loginApproved && !registered.Reserve(window))
            {
                window.Dispose();
                return;
            }
            windows.Add(window, page);
            window.RacePageChanged += ObservePage;
            window.FormClosed += (_, _) =>
            {
                windows.Remove(window);
                window.RacePageChanged -= ObservePage;
            };
            window.Show();
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("WebView.Open", error);
#endif
            if (window != null) { windows.Remove(window); }
            registered?.Release(window);
            window?.Dispose();
            MessageBox.Show(host, RaceWindow.BrowserFilesError,
                TheRunFactory.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void Activate(RaceWindow window)
    {
        if (window.WindowState == FormWindowState.Minimized) { window.WindowState = FormWindowState.Normal; }
        window.Activate();
    }

    internal void ObservePage(RaceWindow window, string id)
    {
        if (id == null) { viewing.Remove(window); }
        else { viewing[window] = (id, ++order); }
        ChooseObservation();
    }

    private void ChooseObservation()
    {
        if (owner == null || current != null) { return; }
        if (account?.Username == null) { StopObservation(); return; }
        var preferred = PreferredRace();
        if (observation != null && observation.State.Id == preferred) { return; }
        if (observation == null)
        {
            if (preferred != null) { StartObservation(preferred); }
        }
        else if (!observation.CheckingClose)
        {
            observation.CheckingClose = true;
            _ = CheckAfterLeavingAsync(observation, account.Username);
        }
    }

    private string PreferredRace() => viewing.Values.OrderByDescending(view => view.Order).FirstOrDefault().Id;

    private void StartObservation(string id)
    {
#if RACE_DIAGNOSTIC
        RaceDiagnosticLog.Write("Lifecycle", "ObservationStarted", $"race={RaceDiagnosticLog.Id(id)}");
#endif
        var started = new Observation(id);
        observation = started;
        var host = owner;
        var previous = networkTask;
        var token = started.Token;
        networkTask = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    await sync.RunAsync(id, update =>
                    {
                        if (token.IsCancellationRequested) { return; }
                        try { host.BeginInvoke((Action)(() => Apply(started, update))); }
                        catch (InvalidOperationException) { }
                    }, token).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Error("Race.Observation", error);
#endif
                Trace.TraceWarning("TheRun race synchronization stopped ({0}).", error.GetType().Name);
            }
            finally { started.Lifetime.Dispose(); }
        });
    }

    private async Task CheckAfterLeavingAsync(Observation watch, string username)
    {
        var token = watch.Token;
        try
        {
            // Drain delayed join notifications before a single final read. A pending initial read can serve instead.
            await Task.Delay(TimeSpan.FromMilliseconds(750), token);
            if (!NeedsCloseCheck(watch, username)) { return; }
            if (!watch.HasSnapshot)
            {
                await Task.WhenAny(watch.InitialSnapshot.Task, Task.Delay(TimeSpan.FromSeconds(8), token));
            }
            if (NeedsCloseCheck(watch, username) && watch.HasSnapshot)
            {
                var version = watch.SnapshotVersion;
                watch.CloseUpdates = new List<RaceMessage>();
                watch.CloseBytes = 0;
                var detail = await Task.Run(() => sync.GetDetailAsync(watch.State.Id, token), token);
                if (NeedsCloseCheck(watch, username) && watch.SnapshotVersion == version && detail.Status != RaceDetailStatus.Unavailable)
                {
                    Apply(watch, new RaceSyncUpdate(detail, buffered: watch.CloseUpdates.ToArray(), online: watch.Online));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            watch.CloseUpdates = null;
            watch.CheckingClose = false;
            if (NeedsCloseCheck(watch, username))
            {
                StopObservation();
                ChooseObservation();
            }
            else if (observation == watch && current == null)
            {
                ChooseObservation();
            }
        }
    }

    private bool NeedsCloseCheck(Observation watch, string username) => observation == watch && current == null &&
        username == account?.Username && PreferredRace() != watch.State.Id;

    private void Apply(Observation watch, RaceSyncUpdate update)
    {
        if (watch != observation) { return; }
        var username = current?.Username ?? account?.Username;
        var previousStatus = watch.State.StatusOf(username);
        bool explicitExit = false;
        JsonElement terminal = default;
        if (update.Detail is { } detail)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("Race", "Snapshot", $"race={RaceDiagnosticLog.Id(watch.State.Id)} result={detail.Status} online={update.Online} buffered={update.Buffered.Length}");
#endif
            if (detail.Status == RaceDetailStatus.Missing) { EndTracking(); return; }
            watch.State.Replace(detail.Data);
#if RACE_DIAGNOSTIC
            watch.Diagnostic.Observe(watch.State, username, detail.Data, "http_snapshot", roster: true);
#endif
            if (watch.State.Ended) { EndTracking(detail.Data); return; }
            foreach (var buffered in update.Buffered)
            {
                watch.State.Apply(buffered);
#if RACE_DIAGNOSTIC
                watch.Diagnostic.Observe(watch.State, username, buffered.Data, "websocket_buffered", buffered.IsRace, IsSelfExit(buffered, username));
#endif
                if (watch.State.Ended) { terminal = buffered.Data; break; }
            }
            watch.Online = update.Online;
            watch.HasSnapshot = true;
            watch.SnapshotVersion++;
            watch.InitialSnapshot.TrySetResult(true);
        }
        else if (update.Message is { } message)
        {
            if (watch.CloseUpdates is { } pending)
            {
                watch.CloseBytes += message.Size;
                if (watch.CloseBytes <= 8 * 1024 * 1024) { pending.Add(message); }
                else
                {
                    watch.CloseUpdates = null;
                    watch.SnapshotVersion++;
                }
            }
            watch.State.Apply(message);
            if (watch.State.Ended) { terminal = message.Data; }
            explicitExit = IsSelfExit(message, username);
#if RACE_DIAGNOSTIC
            watch.Diagnostic.Observe(watch.State, username, message.Data, "websocket", message.IsRace, explicitExit);
#endif
        }
        else
        {
            watch.Online = false;
            watch.ConnectionRevision++;
            raceTimer?.Disconnect();
            return;
        }

        var participant = watch.State.StatusOf(username);
        if (watch.State.Ended || (current != null && participant == null && (watch.HasSnapshot && update.Detail != null || explicitExit || previousStatus != null)))
        {
            EndTracking(terminal);
        }
        else if (participant != null && watch.State.Status != null)
        {
            if (current == null)
            {
                TrackRace(watch.State.Id, username);
            }
            else if (update.Detail != null || update.Message?.IsRace == true) { SetCurrentMenu(); }
            UpdateTimer();
        }
    }

    private static bool IsSelfExit(RaceMessage message, string username) => !message.IsRace && username != null &&
        RaceEntry.ReadString(message.Data, "user") == username && RaceEntry.ReadString(message.Data, "status") == "unjoined";

    private void TrackRace(string id, string username)
    {
        ClearResult();
#if RACE_DIAGNOSTIC
        RaceDiagnosticLog.Write("Lifecycle", "TrackingStarted", $"race={RaceDiagnosticLog.Id(id)}");
#endif
        current = new TrackedRace(id, username);
        store.Save(current);
        SetCurrentMenu();
    }

    private void SetCurrentMenu()
    {
        var old = CurrentMenu?.FirstOrDefault();
        if (old != null && old.Goal == State.Name && old.NumEntrants == State.NumEntrants) { return; }
        CurrentMenu = [new RaceEntry(State.Id, State.Id, "Open Current Race", State.Name, State.NumEntrants)];
        refreshMenu?.Invoke();
    }

    private void OnAccountChanged()
    {
        ClearResult();
        if (current != null && current.Username != account?.Username) { EndTracking(); }
        else if (observation?.State.StatusOf(account?.Username) != null && observation.State.Status != null)
        {
            TrackRace(observation.State.Id, account.Username);
            UpdateTimer();
        }
        else { ChooseObservation(); }
    }

    private void EndTracking(JsonElement terminal = default)
    {
        if (current != null && State?.Status == "finished")
        {
            finalResult = RaceStandings.FinalResult(State, current.Username, terminal);
        }
#if RACE_DIAGNOSTIC
        if (current != null)
        {
            RaceDiagnosticLog.Write("Lifecycle", "TrackingEnded", $"race={RaceDiagnosticLog.Id(current.Id)} status={State?.Status}");
        }
#endif
        raceTimer?.Release();
        var id = observation?.State.Id;
        foreach (var window in viewing.Where(entry => entry.Value.Id == id).Select(entry => entry.Key).ToArray()) { viewing.Remove(window); }
        StopObservation();
        if (current != null) { store.Save(null); }
        current = null;
        CurrentMenu = null;
        refreshMenu?.Invoke();
        ChooseObservation();
    }

    private void StopObservation()
    {
        var stopped = observation;
        observation = null;
        if (stopped == null) { return; }
#if RACE_DIAGNOSTIC
        RaceDiagnosticLog.Write("Lifecycle", "ObservationStopped", $"race={RaceDiagnosticLog.Id(stopped.State.Id)}");
#endif
        try { stopped.Lifetime.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal void Disable(Form host)
    {
#if RACE_DIAGNOSTIC
        RaceDiagnosticLog.Write("Lifecycle", "Disabled");
#endif
        if (owner == null || owner != host) { return; }
        OnHostClosed(host, null);
    }

    private void OnHostClosed(object sender, FormClosedEventArgs e)
    {
        ClearResult();
#if RACE_DIAGNOSTIC
        diagnosticTimer?.Detach();
        diagnosticTimer = null;
        RaceDiagnosticLog.Write("Lifecycle", "Detached", $"host_closed={e != null} race={RaceDiagnosticLog.Id(current?.Id)}");
#endif
        synchronizeCountdown = false;
        raceTimer?.Dispose();
        raceTimer = null;
        timerStartQueued = false;
        if (account != null) { account.Changed -= OnAccountChanged; }
        if (owner != null) { owner.FormClosed -= OnHostClosed; }
        StopObservation();
        owner = null;
        account = null;
        current = null;
        CurrentMenu = null;
        refreshMenu = null;
        viewing.Clear();
        foreach (var window in windows.Keys.ToArray()) { window.Close(); }
        windows.Clear();
    }

    private void ConfigureTimer(LiveSplitState state, bool enabled)
    {
        if (raceTimer?.State != state)
        {
#if RACE_DIAGNOSTIC
            diagnosticTimer?.Detach();
#endif
            raceTimer?.Dispose();
            raceTimer = state == null ? null : new RaceTimerSynchronization(state, ClearResult);
#if RACE_DIAGNOSTIC
            diagnosticTimer = state == null ? null : new RaceDiagnosticTimer(state, () => State?.StartTime);
#endif
        }
#if RACE_DIAGNOSTIC
        if (synchronizeCountdown != enabled) { RaceDiagnosticLog.Write("Sync", "SettingChanged", $"enabled={enabled}"); }
#endif
        synchronizeCountdown = enabled;
        if (!enabled) { raceTimer?.Release(); }
        UpdateTimer();
    }

    private void ClearResult() => finalResult = null;

    private void UpdateTimer()
    {
        if (raceTimer == null || current == null || !IsOnline) { return; }
        if (!raceTimer.Observe(State, current.Username, synchronizeCountdown) || timerStartQueued || !owner.IsHandleCreated) { return; }

        timerStartQueued = true;
        var host = owner;
        host.BeginInvoke((Action)(() =>
        {
            if (owner != host) { return; }
            timerStartQueued = false;
            if (synchronizeCountdown && current != null && IsOnline)
            {
                raceTimer?.StartIfEligible(State, current.Username);
            }
#if RACE_DIAGNOSTIC
            else { RaceDiagnosticLog.Write("Sync", "QueuedStartSkipped", $"enabled={synchronizeCountdown} tracked={current != null} online={IsOnline}"); }
#endif
        }));
    }

    private sealed class Observation
    {
        internal Observation(string id)
        {
            State = new RaceState(id);
            Token = Lifetime.Token;
        }

        internal RaceState State { get; }
#if RACE_DIAGNOSTIC
        internal RaceDiagnosticState Diagnostic { get; } = new();
#endif
        private RaceDisplay display;
        internal int ConnectionRevision { get; set; }
        internal (string Name, string Value) Information(string username) =>
            (display ??= new RaceDisplay()).GetInformation(State, username, Online, RaceTimerSynchronization.Now, ConnectionRevision);
        internal CancellationTokenSource Lifetime { get; } = new();
        internal CancellationToken Token { get; }
        internal TaskCompletionSource<bool> InitialSnapshot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool HasSnapshot { get; set; }
        internal bool Online { get; set; }
        internal bool CheckingClose { get; set; }
        internal int SnapshotVersion { get; set; }
        internal List<RaceMessage> CloseUpdates { get; set; }
        internal int CloseBytes { get; set; }
    }
}
