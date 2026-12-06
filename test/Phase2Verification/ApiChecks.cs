using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using LiveSplit.TheRun.Races;

internal static class ApiChecks
{
    private const string Sample = """
        {"result":[
          {"raceId":"public","status":"pending","visible":true,"displayGame":"Game","displayCategory":"Any%","participantCount":8},
          {"raceId":"locked","status":"pending","visible":true,"game":"game-slug","category":"Category","customName":"Final","requiresPassword":true,"participantCount":2},
          {"raceId":"hidden","status":"pending","visible":false},
          {"raceId":"closed","status":"progress","visible":true},
          {"raceId":"starting","status":"starting","visible":true},
          {"raceId":"finished","status":"finished","visible":true},
          {"raceId":"not-a-boolean","status":"pending","visible":"true"},
          {"raceId":"..","status":"pending","visible":true},
          {"raceId":"public","status":"pending","visible":true},
          null
        ]}
        """;

    internal static async Task Run()
    {
        var now = TimeSpan.Zero;
        using var handler = new ApiHandler();
        using var client = new HttpClient(handler);
        var directory = new RaceDirectory(client, () => now);

        var first = directory.RefreshAsync();
        for (int i = 0; i < 10; i++)
        {
            Program.Assert(ReferenceEquals(first, directory.RefreshAsync()), "concurrent refreshes share the same task");
        }
        Program.Assert(!first.IsCompleted && directory.Snapshot.Length == 0, "the caller can use an empty snapshot while HTTP waits");
        handler.Respond(HttpStatusCode.OK, Sample);
        var result = await first;
        Program.Assert(result.Select(x => x.Id).SequenceEqual(new[] { "public", "locked" }), "pending public and password-protected races only");
        Program.Assert(result[0].GameName == "Game" && result[0].Goal == "Any%" && result[0].NumEntrants == 8 && result[0].State == 1,
            "display game, category, entrants and pending state mapped");
        Program.Assert(result[1].GameName == "game-slug" && result[1].Goal == "Final (Category)" && !result[1].IsParticipant(string.Empty),
            "custom race name and category mapped without inferring participation");
        now = TimeSpan.FromSeconds(29);
        Program.Assert(ReferenceEquals(result, await directory.RefreshAsync()) && handler.Requests == 1, "suppress duplicate requests during the 30-second cache interval");

        now = TimeSpan.FromSeconds(30);
        handler.Next();
        var limited = directory.RefreshAsync();
        handler.Respond((HttpStatusCode)429, "", TimeSpan.FromSeconds(90));
        Program.Assert(ReferenceEquals(result, await limited), "retain the last successful result on HTTP errors");
        now = TimeSpan.FromSeconds(119);
        await directory.RefreshAsync();
        Program.Assert(handler.Requests == 2, "honor Retry-After");

        now = TimeSpan.FromSeconds(120);
        handler.Next();
        var badShape = directory.RefreshAsync();
        handler.Respond(HttpStatusCode.OK, "{\"result\":null}");
        Program.Assert(ReferenceEquals(result, await badShape), "invalid response shape retains the last successful result");
        now = TimeSpan.FromSeconds(179);
        await directory.RefreshAsync();
        Program.Assert(handler.Requests == 3, "failure backs off for 60 seconds");

        now = TimeSpan.FromSeconds(180);
        handler.Next();
        var timeout = directory.RefreshAsync();
        handler.TimeOut();
        Program.Assert(ReferenceEquals(result, await timeout), "HTTP timeout leaves the cached menu usable");

        now = TimeSpan.FromSeconds(240);
        handler.Next();
        var empty = directory.RefreshAsync();
        handler.Respond(HttpStatusCode.OK, "{\"result\":[]}");
        Program.Assert((await empty).Length == 0 && handler.Requests == 5, "a successful empty response clears stale races");

        bool Site(string url) => RaceWindow.IsSiteNavigation(url);
        Program.Assert(Site("https://therun.gg/races/create") && Site("https://therun.gg/api?state=%2Fraces") &&
            Site("https://id.twitch.tv/oauth2/authorize") && Site("https://passport.twitch.tv/") && Site("about:blank"),
            "official navigation and OAuth callbacks are allowed");
        Program.Assert(!Site("https://not-twitch.tv/") && !Site("https://therun.gg.example.org/") &&
            !Site("http://therun.gg/") && !Site("file:///C:/example") && !Site("https://test@therun.gg/"),
            "outside origins and non-HTTPS navigation are blocked");
    }

    private sealed class ApiHandler : HttpMessageHandler
    {
        private TaskCompletionSource<HttpResponseMessage> reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int requests;
        internal int Requests => requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Program.Assert(request.Method == HttpMethod.Get && request.RequestUri == RaceDirectory.ActiveRaces, "uses only the official GET /active");
            Interlocked.Increment(ref requests);
            return reply.Task;
        }

        internal void Next() => reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void TimeOut() => reply.SetCanceled();

        internal void Respond(HttpStatusCode status, string content, TimeSpan? retry = null)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(content) };
            if (retry.HasValue)
            {
                response.Headers.RetryAfter = new RetryConditionHeaderValue(retry.Value);
            }
            reply.SetResult(response);
        }
    }
}
