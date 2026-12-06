using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace LiveSplit.TheRun.Races;

internal enum SessionStatus { Missing, Valid, Expired, Unavailable }

internal sealed class SessionCheck(SessionStatus status, string username = null)
{
    internal SessionStatus Status { get; } = status;
    internal string Username { get; } = username;
}

internal sealed class SessionClient(HttpClient client, Func<TimeSpan> elapsed)
{
#if LOCAL_RACE_TEST
    internal const string Endpoint = LocalRaceTest.Http + "/session";
#else
    internal const string Endpoint = "https://6ob8kz9k4g.execute-api.eu-west-1.amazonaws.com/session";
#endif
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    internal static SessionClient Shared { get; } = new(RaceDirectory.CreateHttpClient(), () => Clock.Elapsed);

    private readonly object gate = new();
    private readonly Dictionary<string, Task<SessionCheck>> pending = new();
    private string recentKey;
    private SessionCheck recent;
    private TimeSpan reuseUntil;

    internal Task<SessionCheck> CheckAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId == "undefined")
        {
            return Task.FromResult(new SessionCheck(SessionStatus.Missing));
        }

        // Keep only a fingerprint for deduplication after the request completes.
        using var sha = SHA256.Create();
        var key = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(sessionId)));
        lock (gate)
        {
            if (pending.TryGetValue(key, out var running))
            {
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("HTTP", "SessionCache", $"kind=in_flight");
#endif
                return running;
            }
            if (recentKey == key && elapsed() < reuseUntil)
            {
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Write("HTTP", "SessionCache", $"kind=stored result={recent.Status}");
#endif
                return Task.FromResult(recent);
            }
            return pending[key] = Task.Run(() => FetchAsync(key, sessionId));
        }
    }

    private async Task<SessionCheck> FetchAsync(string key, string sessionId)
    {
        var result = new SessionCheck(SessionStatus.Unavailable);
#if RACE_DIAGNOSTIC
        var latency = Stopwatch.StartNew();
#endif
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Endpoint}?id={Uri.EscapeDataString(sessionId)}&returnUser=true");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            using var response = await client.SendAsync(request).ConfigureAwait(false);
#if RACE_DIAGNOSTIC
            var responseMs = latency.Elapsed.TotalMilliseconds;
#endif
            result = Parse(response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Write("HTTP", "Session", $"code={(int)response.StatusCode} elapsed_ms={responseMs:F3} result={result.Status} retry_after_ms={RaceDiagnosticLog.RetryAfterMs(response.Headers.RetryAfter):F3}");
#endif
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or UriFormatException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("HTTP.Session", error, latency.Elapsed.TotalMilliseconds);
#endif
            // Request URIs can contain the session ID. Keep errors internal and status-only.
        }
        finally
        {
            lock (gate)
            {
                recentKey = key;
                recent = result;
                reuseUntil = elapsed() + TimeSpan.FromSeconds(15);
                pending.Remove(key);
            }
        }
        return result;
    }

    internal static SessionCheck Parse(HttpStatusCode status, string body)
    {
        if (status == HttpStatusCode.Unauthorized ||
            (status == HttpStatusCode.BadRequest && string.Equals(body?.Trim(), "Access token is invalid", StringComparison.OrdinalIgnoreCase)))
        {
            return new SessionCheck(SessionStatus.Expired);
        }
        if (status == HttpStatusCode.OK)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
                    result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    var username = RaceEntry.ReadString(data, "username");
                    if (IsUsername(username))
                    {
                        return new SessionCheck(SessionStatus.Valid, username);
                    }
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentNullException)
            {
#if RACE_DIAGNOSTIC
                RaceDiagnosticLog.Error("HTTP.SessionParse", error);
#endif
            }
        }
        return new SessionCheck(SessionStatus.Unavailable);
    }

    internal static bool IsUsername(string username) => !string.IsNullOrWhiteSpace(username) && username.Length <= 100 && !HasControlCharacter(username);

    private static bool HasControlCharacter(string value)
    {
        foreach (char character in value)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }
        return false;
    }
}
