using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LiveSplit.TheRun.Races;
using LiveSplit.View;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static partial class Program
{
    private const string FixtureOrigin = "https://therun.gg/";
    private const string FixtureOAuth = "https://id.twitch.tv/oauth2/authorize?redirect_uri=https%3A%2F%2Ftherun.gg%2Fapi&amp;response_type=code";

    private static async Task VerifyAccountFlow(TimerForm host)
    {
        Assert(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")), "fixture uses an isolated profile");
        using var handler = new AccountApi();
        using var http = new HttpClient(handler);
        var account = new TheRunAccount(new SessionClient(http, () => TimeSpan.Zero));
        var site = new AccountSite();
        account.SetUsername("LastRegistered");

        using (var cancelled = site.Open(host, account, AccountAction.Login))
        {
            var browser = await WaitForOAuth(cancelled);
            browser.Navigate(FixtureOrigin + "api?error=access_denied");
            await WaitUntil(() => Find<Label>(cancelled).Any(x => x.Text == "Twitch login canceled."), "denied callback is handled");
            Assert(account.Username == null && handler.Requests == 0, "a missing cookie clears the stale registration even when login is cancelled");
            account.Open(host, AccountAction.Login);
            Assert(host.OwnedForms.OfType<RaceWindow>().Count() == 1, "an active account window is reused");
            cancelled.Close();
        }

        using (var deniedRace = site.Open(host, account, AccountAction.Browse, new Uri(FixtureOrigin + "races/fixture-race")))
        {
            var browser = await WaitForOAuth(deniedRace);
            browser.Navigate(FixtureOrigin + "api?error=access_denied");
            await WaitUntil(() => deniedRace.IsDisposed, "cancelling a selected race's sign-in closes its window");
            Assert(account.Username == null && handler.Requests == 0, "cancelled race login never registers a user");
        }

        using (var creation = site.Open(host, account, AccountAction.Browse, RaceSession.CreationPage))
        {
            var browser = await WaitForOAuth(creation);
            Assert(handler.Requests == 0, "opening with no cookie never probes the session API");
            SetFixtureCookie(browser, "session_id", "verification-one");
            SetFixtureCookie(browser, "has_session", "1");
            SetFixtureCookie(browser, "fixture_unrelated", "marker");
            SetFixtureCookie(browser, "fixture_twitch", "marker", ".twitch.tv");
            SetFixtureCookie(browser, "fixture_twitch_oauth", "marker", "id.twitch.tv", "/oauth2");
            SetFixtureCookie(browser, "fixture_other_site", "marker", "notwitch.tv");
            browser.Navigate(FixtureOrigin + "api?code=fixture");
            await WaitUntil(() => account.Username == "AccountOne" && browser.Source == RaceSession.CreationPage.AbsoluteUri,
                "verified OAuth return registers the account and opens the requested creation page");
            Assert(handler.Requests == 1, "the OAuth callback checks its session once");

            SetFixtureCookie(browser, "session_id", "verification-unavailable");
            creation.Close();
        }

        using (var unavailable = site.Open(host, account, AccountAction.Browse, RaceSession.CreationPage))
        {
            var browser = (await WaitForView(unavailable)).CoreWebView2;
            await WaitUntil(() => Find<Label>(unavailable).Any(x => x.Text == "Could not verify your TheRun login. Try again later."), "unavailable check is explained");
            Assert(account.Username == "AccountOne" && await TheRunBrowserSession.ReadSessionCookie(browser.CookieManager) != null && site.Logouts == 0,
                "outage retains the account and cookies without starting logout");
            SetFixtureCookie(browser, "session_id", "verification-expired");
            Assert(await TheRunBrowserSession.ReadSessionCookie(browser.CookieManager) == "verification-expired", "fixture persisted the expired marker before closing");
            unavailable.Close();
        }

        using (var expired = site.Open(host, account, AccountAction.Browse, RaceSession.CreationPage))
        {
            var browser = await WaitForOAuth(expired);
            Assert(account.Username == null && site.Logouts == 1 && await TheRunBrowserSession.ReadSessionCookie(browser.CookieManager) == null,
                "explicit expiry clears the expired cookie and stale registration before sign-in");
            var cookies = await browser.CookieManager.GetCookiesAsync("");
            Assert(cookies.Any(x => x.Name == "fixture_twitch") && cookies.Any(x => x.Name == "fixture_twitch_oauth"),
                "expiry recovery retains the Twitch session");
            SetFixtureCookie(browser, "session_id", "verification-one");
            SetFixtureCookie(browser, "has_session", "1");
            browser.Navigate(FixtureOrigin + "api?code=fixture");
            await WaitUntil(() => account.Username == "AccountOne" && browser.Source == RaceSession.CreationPage.AbsoluteUri,
                "expiry recovery verifies the new session and opens the requested page");
            expired.Close();
        }

        int confirmedRequests = handler.Requests;
        int completedOAuthStarts = site.OAuthStarts;
        using (var known = site.Open(host, account, AccountAction.Login))
        {
            await WaitUntil(() => known.IsDisposed, "an already validated profile closes the login window");
            Assert(account.Username == "AccountOne" && handler.Requests == confirmedRequests && site.OAuthStarts == completedOAuthStarts,
                "reusing a valid profile avoids duplicate API calls and Twitch reauthentication");
        }

        using (var logout = site.Open(host, account, AccountAction.Logout))
        {
            await WaitUntil(() => logout.IsDisposed && account.Username == null, "explicit logout clears the registered account and closes its window");
            Assert(site.Logouts == 2, "explicit logout sends exactly one official logout POST");
        }

        using (var login = site.Open(host, account, AccountAction.Login))
        {
            var browser = await WaitForOAuth(login);
            var cookies = await browser.CookieManager.GetCookiesAsync("");
            Assert(account.Username == null && handler.Requests == confirmedRequests &&
                cookies.All(x => x.Name is not ("session_id" or "has_session" or "fixture_twitch" or "fixture_twitch_oauth")) &&
                cookies.Any(x => x.Name == "fixture_unrelated") && cookies.Any(x => x.Name == "fixture_other_site"),
                "logout clears TheRun and Twitch authentication before the next login and keeps unrelated cookies");
            SetFixtureCookie(browser, "session_id", "verification-two");
            SetFixtureCookie(browser, "has_session", "1");
            browser.Navigate(FixtureOrigin + "api?code=fixture");
            await WaitUntil(() => login.IsDisposed && account.Username == "AccountTwo", "logging in again registers the selected account");
        }
    }

    private static async Task<CoreWebView2> WaitForOAuth(RaceWindow window, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var browser = (await WaitForView(window)).CoreWebView2;
        try
        {
            await WaitUntil(() => TheRunBrowserSession.IsOAuthEntry(browser.Source), "the synthetic OAuth destination was reached", 15000);
        }
        catch (InvalidOperationException)
        {
            var banner = Find<Label>(window).FirstOrDefault(x => x.Name == "accountStatus")?.Text ?? "No account banner.";
            Console.Error.WriteLine($"OAuth fixture at line {line}, closed={window.IsDisposed}. {banner}");
            throw;
        }
        return browser;
    }

    private static void SetFixtureCookie(CoreWebView2 browser, string name, string value, string domain = "therun.gg", string path = "/")
    {
        var cookie = browser.CookieManager.CreateCookie(name, value, domain, path);
        cookie.IsSecure = cookie.IsHttpOnly = true;
        cookie.Expires = DateTime.UtcNow.AddHours(1);
        browser.CookieManager.AddOrUpdateCookie(cookie);
    }

    private sealed class AccountSite
    {
        internal int Logouts;
        internal int OAuthStarts;

        internal RaceWindow Open(Form owner, TheRunAccount account, AccountAction action, Uri page = null)
        {
            var window = new RaceWindow(page ?? RaceSession.RaceOverview, account, action, loginApproved: true);
            window.ControlAdded += (_, added) =>
            {
                if (added.Control is WebView2 view)
                {
                    view.CoreWebView2InitializationCompleted += (_, e) =>
                    {
                        if (e.IsSuccess) { Configure(view.CoreWebView2); }
                    };
                }
            };
            if (action != AccountAction.Browse) { Assert(account.Reserve(window), "fixture reserves the account operation"); }
            window.Show(owner);
            return window;
        }

        private void Configure(CoreWebView2 browser)
        {
            browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            browser.WebResourceRequested += (_, e) =>
            {
                var uri = new Uri(e.Request.Uri);
                string content = "<title>Local TheRun fixture</title>";
                string headers = "Content-Type: text/html; charset=UTF-8";
                int status = 200;
                string reason = "OK";
                if (uri.Host == "therun.gg" && uri.AbsolutePath == "/races")
                {
                    content += $"<a href='{FixtureOAuth}'>Sign in</a>";
                }
                else if (uri.Host == "therun.gg" && uri.AbsolutePath == "/api/logout")
                {
                    Assert(e.Request.Method == "POST", "official logout uses POST");
                    Logouts++;
                }
                else if (uri.Host == "therun.gg" && uri.AbsolutePath == "/api")
                {
                    status = 302;
                    reason = "Found";
                    headers += "\r\nLocation: https://therun.gg/races";
                }
                else if (uri.Host == "id.twitch.tv" && uri.AbsolutePath == "/oauth2/authorize")
                {
                    OAuthStarts++;
                }
                e.Response = browser.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(content)), status, reason, headers);
            };
        }
    }

    private sealed class AccountApi : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            var query = request.RequestUri.Query;
            if (query.Contains("verification-unavailable"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") });
            }
            if (query.Contains("verification-expired"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("Access token is invalid") });
            }
            var name = query.Contains("verification-two") ? "AccountTwo" : "AccountOne";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"result\":{{\"data\":{{\"username\":\"{name}\"}}}}}}")
            });
        }
    }
}
