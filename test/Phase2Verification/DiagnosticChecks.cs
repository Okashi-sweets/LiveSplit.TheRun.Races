#if RACE_DIAGNOSTIC
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using LiveSplit.Model;
using LiveSplit.TheRun.Races;
using LiveSplit.View;

internal static partial class Program
{
    private static void RunDiagnosticStage(TimerForm host, string stage)
    {
        Exception failure = null;
        host.Shown += async (_, _) =>
        {
            await Task.Yield();
            try
            {
                if (stage == "diagnostic") { await VerifyDiagnostic(host); }
                else { VerifyDiagnosticSink(host, stage == "diagnostic-cap"); }
            }
            catch (Exception error) { failure = error; }
            finally
            {
                host.CurrentState.Run.HasChanged = false;
                host.Layout.HasChanged = false;
                host.Close();
            }
        };
        Application.Run(host);
        if (failure != null) { throw failure; }
    }

    private static async Task VerifyDiagnostic(TimerForm host)
    {
        const string secret = "PrivateFixtureSecret";
        const string guest = "OtherPrivateFixtureRunner";
        using var fixture = new TrackingHttp();
        using var http = new HttpClient(fixture);
        var sockets = new TrackingSockets();
        var store = new RaceTrackingStore(Path.GetFullPath("diagnostic-tracking.json"));
        store.Save(new TrackedRace(TrackingId, Runner));
        var session = new RaceSession(new RaceSync(http, sockets.Connect), store);
        var account = new TheRunSettings().Account;
        account.SetUsername(Runner);
        var state = host.CurrentState;
        LoadTimerFixtureRun(host, "diagnostic-fixture.lss", TimeSpan.Zero);
        var native = new TimerModel { CurrentState = state };
        state.Run.Add(new Segment("Fixture finish"));
        var raceStart = RaceTimerSynchronization.Now.AddSeconds(-20);
        fixture.Enqueue(Response(HttpStatusCode.OK, Detail(roster: $$$"""
            [
              { {{{JoinFields}}},"liveData":{"startedAt":"1712345678901","splitStartedAt":null,"{{{secret}}}":true}},
              {"user":"{{{guest}}}","status":"started","liveData":{"startedAt":{{{raceStart.ToUnixTimeMilliseconds()}}},"currentTime":999888777}},
              {"user":"OtherFinisher","status":"finished","finalTime":555},
              {"user":"OtherAbandoned","status":"abandoned"},
              {"user":"OtherJoined","status":"joined"}
            ]
            """).Replace("\"startTime\":null", "\"startTime\":null,\"countdownSeconds\":15")));
        session.Attach(host, account, null, state, true);
        await WaitUntil(() => session.IsOnline && state.Run.Offset == TimeSpan.FromSeconds(-15), "diagnostic fixture restored");

        var socket = sockets.Latest;
        socket.Message(Event(secret, $"\"session_id\":\"{secret}\""));
        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"ready\""));
        socket.Message(Event("raceUpdate", $"\"status\":\"starting\",\"startTime\":\"{RaceTimerSynchronization.Now.AddSeconds(15):O}\""));
        await WaitUntil(() => state.CurrentPhase == TimerPhase.Running, "standard Start happened during countdown");
        native.Reset(false);
        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"abandoned\""));
        await WaitUntil(() => session.State?.StatusOf(Runner) == "abandoned", "server abandonment applied");
        native.Start();
        native.InitializeGameTime();
        native.Pause();
        native.Pause();
        native.UndoAllPauses();
        native.SkipSplit();
        native.UndoSplit();
        native.Split();

        socket.Message(Event("raceUpdate", $"\"status\":\"progress\",\"startTime\":\"{raceStart:O}\""));
        socket.Message(Event("participantUpdate", $$"""
            "user":"{{Runner}}","status":"started","liveData":{"startedAt":"2026-12-05T11:00:00.000Z","splitStartedAt":"{{secret}}","currentTime":123}
            """));
        await WaitUntil(() => session.State?.StatusOf(Runner) == "started", "string timestamp update applied");
        var logPath = DiagnosticStream().Name;
        var display = typeof(RaceSession).GetField("observation", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(session);
        Assert(display.GetType().GetField("display", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(display) == null &&
            !ReadDiagnostic(logPath).Any(line => line.Contains(" Ranking Calculated ")),
            "logging leaves ranking and layout rendering uninitialized");
        Assert(session.Information == ("Status", "Not Connected"), "an ISO string does not supply a numeric start time");

        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"liveData\":null"));
        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"liveData\":[]"));
        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"liveData\":{{\"startedAt\":null}}"));
        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"liveData\":{{\"startedAt\":1e400}}"));
        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"liveData\":{{\"currentTime\":1}}"));
        socket.Message(Event("participantUpdate", $$"""
            "user":"{{Runner}}","status":"started","liveData":{"startedAt":1712345678901,"splitStartedAt":1712345679902,"currentTime":321,"estimatedFinishTime":456,"currentSplitIndex":1,"totalSplits":2,"uploadKey":"{{secret}}"}
            """));
        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"finished\",\"finalTime\":654"));
        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"confirmed\",\"finalTime\":654"));
        await WaitUntil(() => session.State?.StatusOf(Runner) == "confirmed", "final score confirmed");
        Assert(session.Information == ("Place", "2nd / 4 (5)") && session.Information == ("Place", "2nd / 4 (5)"),
            "existing position and its cached redraw agree");
        Assert(fixture.DetailCalls == 1 && sockets.Count == 1 && sockets.MaximumActive == 1, "logging adds no network requests");

        socket.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"unjoined\""));
        await WaitUntil(() => session.State == null, "unjoin ends tracking");
        session.Disable(host);
        int timerRows = ReadDiagnostic(logPath).Count(line => line.Contains(" Timer "));
        native.Reset(false);
        native.Start();
        Assert(ReadDiagnostic(logPath).Count(line => line.Contains(" Timer ")) == timerRows, "disable unsubscribes timer events");
        native.Reset(false);

        using var sessionHttp = new HttpClient(new ThrowingDiagnosticHttp(secret));
        await new SessionClient(sessionHttp, () => TimeSpan.Zero).CheckAsync(secret);
        var lines = ReadDiagnostic(logPath);
        var log = string.Join("\n", lines);
        foreach (var marker in new[] { "version=1.0.0-beta-diagnostic", "configuration=Diagnostic", "livesplit=1.8.37", "arch=",
            "Lifecycle TrackingRestored", "Lifecycle TrackingEnded", "Lifecycle Detached", "HTTP RaceDetail",
            "WebSocket Connected", "WebSocket Ignored", "reason=unknown_type", "Race Snapshot", "status=abandoned",
            "status=confirmed", "status=unjoined", "split_started_at=1712345679902", "final_ms=654",
            "Sync AutoStart", "scheduled_utc=", "calculated_utc=", "ntp=", "correction_ms=",
            "Offset Applied", "Offset Restored", "Timer Split", "Timer SkipSplit", "Timer UndoSplit",
            "Timer Pause", "Timer Resume", "Timer UndoAllPauses", "game_initialized=True", "Error HTTP.Session" })
        {
            Assert(log.Contains(marker), "diagnostic recorded " + marker);
        }
        bool HasPayload(string source, params string[] fields) => lines.Any(line => line.Contains(" Race SelfLivePayload ") &&
            line.Contains("source=" + source + " ") && fields.All(line.Contains));
        Assert(HasPayload("http_snapshot", "status=joined", "live_kind=Object", "startedAt,splitStartedAt", "unknown_fields=1",
            "started_at_kind=String started_at_raw=\"1712345678901\" started_at_parse=ok started_at_parsed=1712345678901",
            "split_started_at_kind=Null split_started_at_raw=null"),
            "HTTP snapshot records safe raw timestamp values and redacts unknown field names");
        Assert(HasPayload("websocket", "status=started", "started_at_raw=\"2026-12-05T11:00:00.000Z\" started_at_parse=rejected",
            "started_at_effective=null", "split_started_at_kind=String split_started_at_raw=<redacted>") &&
            HasPayload("websocket", "live_kind=Missing") && HasPayload("websocket", "live_kind=Null") && HasPayload("websocket", "live_kind=Array") &&
            HasPayload("websocket", "live_kind=Object", "started_at_kind=Missing", "started_at_parse=missing") &&
            HasPayload("websocket", "started_at_kind=Null started_at_raw=null started_at_parse=null") &&
            HasPayload("websocket", "started_at_kind=Number started_at_raw=1e400 started_at_parse=rejected") &&
            HasPayload("websocket", "started_at_kind=Number started_at_raw=1712345678901 started_at_parse=ok started_at_parsed=1712345678901",
                "split_started_at_kind=Number split_started_at_raw=1712345679902"),
            "WebSocket diagnostics distinguish missing, null, rejected and parsed times");
        var rank = lines.Single(line => line.Contains(" Ranking Calculated "));
        Assert(rank.Contains("total=5") && new[] { "confirmed", "started", "finished", "abandoned", "joined" }.All(status => rank.Contains(status + ":1")) &&
            rank.Contains("live=2 comparable=4 included_self=1 included_final_time=1 included_abandoned=1 included_current_run=1 position=\"2nd / 4 (5)\""),
            "one ranking calculation records status counts, inclusion reasons and display position");
        var start = Array.FindIndex(lines, line => line.Contains(" Timer Start phase=Running"));
        var reset = Array.FindIndex(lines, line => line.Contains(" Timer Reset phase=NotRunning previous_phase=Running"));
        var abandoned = Array.FindIndex(lines, line => line.Contains(" Race Self ") && line.Contains("status=abandoned"));
        var manualStart = Array.FindIndex(lines, abandoned + 1, line => line.Contains(" Timer Start "));
        Assert(start >= 0 && lines[start].Contains("real_ms=-") && start < reset && reset < abandoned && abandoned < manualStart,
            "log correlates negative Start, Reset, server abandonment and manual restart");
        Assert(!log.Contains(secret) && !log.Contains(guest) && !log.Contains(Runner) && !log.Contains("999888777") &&
            !log.Contains("session_id") && !log.Contains("https://"), "log excludes secrets, URLs, user names and other runners' data");
        Assert(lines.Select((line, index) => line.Split(' ')[1] == "#" + (index + 1).ToString(CultureInfo.InvariantCulture)).All(x => x),
            "all concurrent log writes form one ordered stream");
        Console.WriteLine($"LOG {logPath} rows={lines.Length} bytes={new FileInfo(logPath).Length}");
    }

    private static void VerifyDiagnosticSink(TimerForm host, bool cap)
    {
        RaceDiagnosticLog.Write("Test", "Begin");
        var file = DiagnosticStream();
        var path = file.Name;
        if (cap)
        {
            var block = new string('x', 32 * 1024);
            for (int i = 0; i < 400; i++) { RaceDiagnosticLog.Write("Test", "Fill", $"{block}"); }
            Assert(new FileInfo(path).Length is > 10 * 1024 * 1024 - 34 * 1024 and <= 10 * 1024 * 1024,
                "the writer stopped at the configured byte cap");
        }
        else
        {
            file.Dispose();
        }
        var length = new FileInfo(path).Length;
        var state = host.CurrentState;
        var probe = new RaceDiagnosticTimer(state, () => null);
        var native = new TimerModel { CurrentState = state };
        native.Start();
        Assert(state.CurrentPhase == TimerPhase.Running, "standard Start survives log failure or the byte cap");
        native.Reset(false);
        probe.Detach();
        Assert(DiagnosticStream() == null && new FileInfo(path).Length == length && state.CurrentPhase == TimerPhase.NotRunning,
            "Reset still works and the failed or full sink stays closed");
        Console.WriteLine($"LOG {path} bytes={length}");
    }

    private static FileStream DiagnosticStream() => (FileStream)typeof(RaceDiagnosticLog)
        .GetField("file", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

    private static string[] ReadDiagnostic(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd().Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed class ThrowingDiagnosticHttp(string secret) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken token) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException($"Cookie: session_id={secret}, Request: {request.RequestUri}"));
    }
}
#endif
