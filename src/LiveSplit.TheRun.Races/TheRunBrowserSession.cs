using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Web.WebView2.Core;

namespace LiveSplit.TheRun.Races;

internal static class TheRunBrowserSession
{
#if LOCAL_RACE_TEST
    internal static Task<string> ReadSessionCookie(CoreWebView2CookieManager manager) =>
        Task.FromResult(LocalRaceTest.Session);
#else
    private const string Site = "https://therun.gg/";
    private const string Logout = Site + "api/logout";

    internal static async Task<string> ReadSessionCookie(CoreWebView2CookieManager manager) =>
        (await manager.GetCookiesAsync(Site)).FirstOrDefault(cookie => IsTheRunCookie(cookie) &&
            cookie.Name == "session_id" && cookie.IsSecure && cookie.IsHttpOnly &&
            (cookie.IsSession || cookie.Expires.ToUniversalTime() > DateTime.UtcNow))?.Value;
#endif

    internal static bool IsSitePage(string address, string path) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && IsEndpoint(uri, "therun.gg", path);

    internal static bool IsOAuthEntry(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !IsEndpoint(uri, "id.twitch.tv", "/oauth2/authorize"))
        {
            return false;
        }
        var query = HttpUtility.ParseQueryString(uri.Query);
        return IsSitePage(query["redirect_uri"], "/api") && query["response_type"] == "code";
    }

    internal static bool IsOAuthCallback(string address, out bool hasCode)
    {
        hasCode = false;
        if (!IsSitePage(address, "/api"))
        {
            return false;
        }
        var query = HttpUtility.ParseQueryString(new Uri(address).Query);
        hasCode = !string.IsNullOrEmpty(query["code"]);
        return hasCode || !string.IsNullOrEmpty(query["error"]);
    }

#if !LOCAL_RACE_TEST
    internal static async Task<Uri> FindOfficialLoginAsync(CoreWebView2 browser)
    {
        // Read the site's public login link so the client ID and callback stay managed by TheRun.
        using var document = JsonDocument.Parse(await browser.CallDevToolsProtocolMethodAsync("DOM.getDocument", "{\"depth\":0}"));
        var query = JsonSerializer.Serialize(new
        {
            nodeId = document.RootElement.GetProperty("root").GetProperty("nodeId").GetInt32(),
            selector = "a[href^='https://id.twitch.tv/oauth2/authorize']"
        });
        using var match = JsonDocument.Parse(await browser.CallDevToolsProtocolMethodAsync("DOM.querySelector", query));
        int linkId = match.RootElement.GetProperty("nodeId").GetInt32();
        if (linkId == 0)
        {
            return null;
        }

        using var attributes = JsonDocument.Parse(await browser.CallDevToolsProtocolMethodAsync(
            "DOM.getAttributes", JsonSerializer.Serialize(new { nodeId = linkId })));
        var pairs = attributes.RootElement.GetProperty("attributes").EnumerateArray().Select(x => x.GetString()).ToArray();
        for (int i = 0; i + 1 < pairs.Length; i += 2)
        {
            if (pairs[i] == "href" && IsOAuthEntry(pairs[i + 1]))
            {
                return new Uri(pairs[i + 1]);
            }
        }
        return null;
    }

    internal static async Task<bool> LogoutAsync(CoreWebView2 browser, Func<bool> isOpen, bool clearTwitch = false)
    {
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? logoutNavigation = null;
        void Starting(object _, CoreWebView2NavigationStartingEventArgs e)
        {
            if (e.Uri == Logout) { logoutNavigation = e.NavigationId; }
        }
        void Finished(object _, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (e.NavigationId == logoutNavigation) { completed.TrySetResult(true); }
        }

        browser.NavigationStarting += Starting;
        browser.NavigationCompleted += Finished;
        try
        {
            browser.NavigateWithWebResourceRequest(browser.Environment.CreateWebResourceRequest(Logout, "POST", Stream.Null, ""));
            if (await Task.WhenAny(completed.Task, Task.Delay(TimeSpan.FromSeconds(5))) != completed.Task && isOpen())
            {
                browser.Stop();
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("WebView.RemoteSignOut", error);
#endif
            // Local sign-out must still work during an outage.
        }
        finally
        {
            if (isOpen())
            {
                browser.NavigationStarting -= Starting;
                browser.NavigationCompleted -= Finished;
            }
        }

        if (!isOpen()) { return false; }
        try
        {
            // Twitch can reuse its own session after TheRun signs out. Check every path in this profile.
            string origin = clearTwitch ? string.Empty : Site;
            bool ShouldClear(CoreWebView2Cookie cookie) => IsTheRunCookie(cookie) || clearTwitch && IsTwitchCookie(cookie);
            var manager = browser.CookieManager;
            var cookies = await manager.GetCookiesAsync(origin);
            if (!isOpen()) { return false; }
            foreach (var cookie in cookies.Where(ShouldClear))
            {
                manager.DeleteCookie(cookie);
            }
            if (!(await manager.GetCookiesAsync(origin)).Any(ShouldClear)) { return isOpen(); }

            // The cookie store can still be applying the deletions when the first read completes.
            await Task.Delay(150);
            return isOpen() && !(await manager.GetCookiesAsync(origin)).Any(ShouldClear) && isOpen();
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("WebView.LocalSignOut", error);
#endif
            return false;
        }
    }

    private static bool IsTheRunCookie(CoreWebView2Cookie cookie) =>
        cookie.Domain.TrimStart('.').Equals("therun.gg", StringComparison.OrdinalIgnoreCase) && cookie.Path == "/" &&
        cookie.Name is "session_id" or "has_session";

    private static bool IsTwitchCookie(CoreWebView2Cookie cookie) =>
        cookie.Domain.TrimStart('.').Equals("twitch.tv", StringComparison.OrdinalIgnoreCase) ||
        cookie.Domain.EndsWith(".twitch.tv", StringComparison.OrdinalIgnoreCase);
#endif

    private static bool IsEndpoint(Uri uri, string host, string path) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        string.IsNullOrEmpty(uri.UserInfo) && uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath == path;
}
