using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using LiveSplit.TheRun.Races;

internal static class SessionChecks
{
    internal const string FixtureUsername = "VerificationUser";

    internal static async Task Run()
    {
        const string response = "{\"result\":{\"data\":{\"username\":\"VerificationUser\",\"picture\":\"Ignored\"}}}";
        Program.Assert(SessionClient.Parse(HttpStatusCode.OK, response).Username == FixtureUsername, "uses result.data.username");
        Program.Assert(SessionClient.Parse(HttpStatusCode.BadRequest, "Access token is invalid").Status == SessionStatus.Expired,
            "known live invalid-session response is explicit expiry");
        Program.Assert(SessionClient.Parse(HttpStatusCode.Unauthorized, "").Status == SessionStatus.Expired, "HTTP 401 is explicit expiry");
        foreach (var example in new[] { (400, "Other"), (403, "Forbidden"), (429, ""), (502, "Access token is invalid"),
                 (200, "bad json"), (200, "{\"result\":null}"), (200, "{\"result\":{\"data\":{\"username\":false}}}") })
        {
            Program.Assert(SessionClient.Parse((HttpStatusCode)example.Item1, example.Item2).Status == SessionStatus.Unavailable,
                "ambiguous and transport failures do not expire an account");
        }

        using var handler = new SessionHandler();
        using var http = new HttpClient(handler);
        var now = TimeSpan.Zero;
        var client = new SessionClient(http, () => now);
        Program.Assert((await client.CheckAsync(null)).Status == SessionStatus.Missing &&
            (await client.CheckAsync("undefined")).Status == SessionStatus.Missing && handler.Requests == 0,
            "missing session never calls the API");
        const string fixture = "synthetic +/&?";
        var first = client.CheckAsync(fixture);
        Program.Assert(ReferenceEquals(first, client.CheckAsync(fixture)), "simultaneous session checks share one task");
        handler.Reply.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) });
        Program.Assert((await first).Username == FixtureUsername && handler.Requests == 1, "parses the checked username");
        Program.Assert((await client.CheckAsync(fixture)).Status == SessionStatus.Valid && handler.Requests == 1, "quick reopen uses the checked result");
        now = TimeSpan.FromSeconds(15);
        handler.Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = client.CheckAsync(fixture);
        handler.Reply.SetCanceled();
        Program.Assert((await retry).Status == SessionStatus.Unavailable && handler.Requests == 2, "timeout is an unavailable check");

        var settings = new TheRunSettings();
        var draft = (TheRunSettings)settings.Clone();
        draft.Account.SetUsername(FixtureUsername);
        var xml = new XmlDocument();
        var node = settings.ToXml(xml);
        Program.Assert(settings.Account.Username == FixtureUsername && node["Username"]?.InnerText == FixtureUsername &&
            !node.OuterXml.Contains(fixture) && node["SynchronizeTimerWithRaceStart"]?.InnerText == "false",
            "draft and live settings share registration, while storing only username and sync option");
        var reloaded = new TheRunSettings();
        reloaded.FromXml(node, new Version(1, 8, 37));
        Program.Assert(reloaded.Account.Username == FixtureUsername, "registration round-trips with official settings XML");
        draft.Account.SetUsername(null);
        Program.Assert(settings.ToXml(xml)["Username"] == null, "logout omits the stored username even after discarding the draft");

        const string auth = "https://id.twitch.tv/oauth2/authorize?redirect_uri=https%3A%2F%2Ftherun.gg%2Fapi&response_type=code";
        Program.Assert(TheRunBrowserSession.IsOAuthEntry(auth), "accepts the official Twitch flow");
        Program.Assert(!TheRunBrowserSession.IsOAuthEntry(auth.Replace("therun.gg", "therun.gg.example.org")), "rejects a different callback origin");
        Program.Assert(TheRunBrowserSession.IsOAuthCallback("https://therun.gg/api?error=access_denied", out bool denied) && !denied,
            "recognizes a user-cancelled callback");
        Program.Assert(TheRunBrowserSession.IsOAuthCallback("https://therun.gg/api?code=fixture", out bool code) && code &&
            !TheRunBrowserSession.IsOAuthCallback("https://therun.gg/races?code=fixture", out _), "recognizes only the official callback route");
    }

    private sealed class SessionHandler : HttpMessageHandler
    {
        internal TaskCompletionSource<HttpResponseMessage> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Program.Assert(request.Method == HttpMethod.Get && request.RequestUri.GetLeftPart(UriPartial.Path) == SessionClient.Endpoint &&
                request.RequestUri.Query == "?id=synthetic%20%2B%2F%26%3F&returnUser=true" && request.Headers.CacheControl.NoStore,
                "session check is escaped and sent only to the official HTTPS endpoint");
            Interlocked.Increment(ref Requests);
            return Reply.Task;
        }
    }
}
