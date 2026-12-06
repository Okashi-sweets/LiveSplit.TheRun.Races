using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace LiveSplit.TheRun.Races;

internal sealed class RaceDirectory(HttpClient client, Func<TimeSpan> elapsed)
{
#if LOCAL_RACE_TEST
    internal static readonly Uri ActiveRaces = new(LocalRaceTest.Http + "/active");
#else
    internal static readonly Uri ActiveRaces = new("https://races.therun.gg/active");
#endif
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    internal static HttpClient PublicHttp { get; } = CreateHttpClient();
    internal static RaceDirectory Shared { get; } = new(PublicHttp, () => Clock.Elapsed);

    internal static HttpClient CreateHttpClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
#if LOCAL_RACE_TEST
        UseProxy = false,
#endif
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 8 * 1024 * 1024 };

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FailureInterval = TimeSpan.FromSeconds(60);
    private readonly object gate = new();
    private RaceEntry[] races = [];
    private TimeSpan refreshAfter;
    private Task<RaceEntry[]> inFlight;

    internal RaceEntry[] Snapshot
    {
        get { lock (gate) { return races; } }
    }

    internal Task<RaceEntry[]> RefreshAsync()
    {
        lock (gate)
        {
            if (inFlight is { IsCompleted: false })
            {
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("HTTP", "ActiveRacesCache", $"kind=in_flight");
#endif
                return inFlight;
            }
            if (elapsed() < refreshAfter)
            {
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("HTTP", "ActiveRacesCache", $"kind=stored count={races.Length}");
#endif
                return Task.FromResult(races);
            }
            return inFlight = Task.Run(FetchAsync);
        }
    }

    private async Task<RaceEntry[]> FetchAsync()
    {
        var nextRefresh = FailureInterval;
        RaceEntry[] result = null;
#if RACE_DIAGNOSTIC
        var latency = Stopwatch.StartNew();
#endif
        try
        {
            using var response = await client.GetAsync(ActiveRaces).ConfigureAwait(false);
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("HTTP", "ActiveRaces", $"code={(int)response.StatusCode} elapsed_ms={latency.Elapsed.TotalMilliseconds:F3}");
#endif
            if (response.IsSuccessStatusCode)
            {
                result = Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                nextRefresh = RefreshInterval;
            }
            else if (response.Headers.RetryAfter is { } retry)
            {
                var delay = retry.Delta ?? (retry.Date - DateTimeOffset.UtcNow);
                if (delay > nextRefresh)
                {
                    nextRefresh = delay.Value;
                }
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("HTTP", "ActiveRacesRetryAfter", $"retry_ms={delay?.TotalMilliseconds:F3} cache_ms={nextRefresh.TotalMilliseconds:F3}");
#endif
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or System.IO.IOException or InvalidOperationException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("HTTP.ActiveRaces", error, latency.Elapsed.TotalMilliseconds);
#endif
            // Keep the last successful menu during a temporary outage.
        }

        lock (gate)
        {
            if (result != null && (result.Length != races.Length || !result.Zip(races, (a, b) => a.MatchesMenuEntry(b)).All(x => x)))
            {
                races = result;
            }
            refreshAfter = elapsed() + nextRefresh;
            return races;
        }
    }

    internal static RaceEntry[] Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Expected a result array from TheRun.");
        }

        var entries = new List<RaceEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var race in result.EnumerateArray())
        {
            if (race.ValueKind != JsonValueKind.Object || RaceEntry.ReadString(race, "status") != "pending" ||
                !race.TryGetProperty("visible", out var visible) || visible.ValueKind != JsonValueKind.True) { continue; }
            var id = RaceEntry.ReadString(race, "raceId");
            if (RaceSession.HasRaceId(id) && seen.Add(id)) { entries.Add(RaceEntry.FromJson(id, race)); }
        }
        return entries.ToArray();
    }
}
