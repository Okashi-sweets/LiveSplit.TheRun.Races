using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LiveSplit.TheRun.Races;
using LiveSplit.View;
using Microsoft.Web.WebView2.Core;

internal static partial class Program
{
    private static async Task CompareLiveStandings(TimerForm host)
    {
        var id = Environment.GetEnvironmentVariable("THERUN_VERIFICATION_RACE_ID");
        Assert(RaceSession.HasRaceId(id), "select a public race via THERUN_VERIFICATION_RACE_ID");
        using var page = new RaceWindow(new Uri($"https://therun.gg/races/{id}"));
        var race = new RaceState(id);
        int raceEvents = 0;
        int participantEvents = 0;
        bool online = false;
        void ApplyMessage(RaceMessage message)
        {
            race.Apply(message);
            if (message.IsRace) { raceEvents++; }
            else { participantEvents++; }
        }

        using var lifetime = new CancellationTokenSource();
        var worker = Task.Run(() => RaceSync.Shared.RunAsync(id, update => host.BeginInvoke((Action)(() =>
        {
            if (lifetime.IsCancellationRequested) { return; }
            if (update.Detail?.Status == RaceDetailStatus.Available)
            {
                race.Replace(update.Detail.Data);
                foreach (var pending in update.Buffered) { ApplyMessage(pending); }
                online = update.Online;
            }
            else if (update.Message is { } message) { ApplyMessage(message); }
            else { online = false; }
        })), lifetime.Token));
        try
        {
            page.Show(host);
            var view = await ConfirmOfficialNavigation(page, $"/races/{id}");
            await WaitUntil(() => online && race.Participants.Count > 0, "live comparison has an API snapshot and dedicated WebSocket", 18000);
            bool matches = false;
            bool sameRoster = false;
            int rows = 0;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                long revision = race.StandingsVersion;
                var names = await ReadStandingsNames(view.CoreWebView2);
                var expected = RaceStandings.Calculate(race, null).Order;
                rows = names.Length;
                sameRoster = rows > 0 && revision == race.StandingsVersion &&
                    new HashSet<string>(expected, StringComparer.Ordinal).SetEquals(names);
                matches = sameRoster && names.SequenceEqual(expected);
                if (matches) { break; }
                await Task.Delay(500);
            }
            Console.WriteLine($"Live Standings: phase {race.Status}, {rows} displayed rows, same roster {sameRoster}, same order {matches}.");
            Assert(matches, "the C# order matches the official public Standings rows for the observed race");
            // Observe passively. A quiet socket is a valid result for this read-only test.
            await Task.Delay(TimeSpan.FromSeconds(12));
            Console.WriteLine($"Real WebSocket updates received: raceUpdate {raceEvents}, participantUpdate {participantEvents}.");
        }
        finally
        {
            lifetime.Cancel();
            await worker;
        }
    }

    private static async Task<string[]> ReadStandingsNames(CoreWebView2 browser)
    {
        using var document = JsonDocument.Parse(await Complete(browser.CallDevToolsProtocolMethodAsync("DOM.getDocument", "{\"depth\":0}")));
        int root = document.RootElement.GetProperty("root").GetProperty("nodeId").GetInt32();
        var query = JsonSerializer.Serialize(new { nodeId = root, selector = "table[class*='standingsTable'] tbody" });
        using var matched = JsonDocument.Parse(await Complete(browser.CallDevToolsProtocolMethodAsync("DOM.querySelector", query)));
        int node = matched.RootElement.GetProperty("nodeId").GetInt32();
        if (node == 0) { return []; }
        using var rendered = JsonDocument.Parse(await Complete(browser.CallDevToolsProtocolMethodAsync(
            "DOM.getOuterHTML", JsonSerializer.Serialize(new { nodeId = node }))));
        var html = rendered.RootElement.GetProperty("outerHTML").GetString();
        return Regex.Matches(html, "<tr\\b[^>]*>(.*?)</tr>", RegexOptions.Singleline).Cast<Match>()
            .Select(row => Regex.Match(row.Groups[1].Value, "href=\"/([^/\"?#]+)/races\""))
            .Where(link => link.Success)
            .Select(link => Uri.UnescapeDataString(WebUtility.HtmlDecode(link.Groups[1].Value)))
            .ToArray();
    }
}
