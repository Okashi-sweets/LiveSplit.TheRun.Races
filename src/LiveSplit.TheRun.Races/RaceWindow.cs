using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LiveSplit.TheRun.Races;

internal sealed partial class RaceWindow : Form
{
#if LOCAL_RACE_TEST
    internal static readonly string ProfileDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LocalRaceTest-WebView2");
#else
    internal static readonly string ProfileDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LiveSplit.TheRun.Races", "OfficialSite", "WebView2");
#endif
    private const string RuntimeDownload = "https://developer.microsoft.com/microsoft-edge/webview2/";

    private readonly Uri page;
    private readonly Label status = new() { Text = "Opening TheRun…", AutoSize = true, Name = "browserStatus" };
    private readonly FlowLayoutPanel statusPanel = new()
    {
        Dock = DockStyle.Fill, Padding = new Padding(14), FlowDirection = FlowDirection.TopDown, WrapContents = false
    };
    private CoreWebView2Environment environment;
    internal event Action<RaceWindow, string> RacePageChanged;
    internal string DisplayedAddress { get; private set; }
    internal string DisplayedRaceId { get; private set; }

    internal RaceWindow(Uri page, TheRunAccount account = null, AccountAction accountAction = AccountAction.Browse,
        bool loginApproved = false)
    {
        this.page = page;
        this.account = account;
        this.accountAction = accountAction;
#if !LOCAL_RACE_TEST
        this.loginApproved = loginApproved;
#endif
        Text = accountAction switch
        {
            AccountAction.Login => "Log in to TheRun",
            AccountAction.Logout => "Log out of TheRun",
            _ => page == RaceSession.CreationPage ? "Create a race" : TheRunFactory.DisplayName
        };
        AutoScaleMode = AutoScaleMode.Font;
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(420, 300);
        ClientSize = new Size(1000, 700);

        statusPanel.Controls.Add(status);
        Controls.Add(statusPanel);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (page == null || !IsOpen)
        {
            return;
        }

        try
        {
            var browser = await InitializeAsync();
            if (browser != null)
            {
                await OpenPageAsync(browser);
            }
        }
        catch (Exception error)
        {
            ShowInitializationError(error);
        }
    }

    private async Task<CoreWebView2> InitializeAsync(CoreWebView2Environment sharedEnvironment = null)
    {
#if LOCAL_RACE_TEST
        environment = sharedEnvironment ?? await CoreWebView2Environment.CreateAsync(userDataFolder: ProfileDirectory,
            options: new CoreWebView2EnvironmentOptions("--no-proxy-server --disable-background-networking"));
#else
        environment = sharedEnvironment ?? await CoreWebView2Environment.CreateAsync(userDataFolder: ProfileDirectory);
#endif
        if (!IsOpen)
        {
            return null;
        }

        var view = new WebView2 { Name = "raceBrowser", Dock = DockStyle.Fill };
        Controls.Add(view);
        statusPanel.BringToFront();
        await view.EnsureCoreWebView2Async(environment);
        if (!IsOpen)
        {
            return null;
        }

        var browser = view.CoreWebView2;
        browser.Settings.AreDevToolsEnabled = false;
#if LOCAL_RACE_TEST
        browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        browser.WebResourceRequested += (_, e) =>
        {
            if (!IsSiteNavigation(e.Request.Uri))
            {
                e.Response = environment.CreateWebResourceResponse(null, 403, "Local test origin only", "");
            }
        };
#endif
        browser.SourceChanged += (_, _) =>
        {
            if (!IsOpen) { return; }
            var source = browser.Source;
            if (source != "about:blank") { DisplayedAddress = source; }
            var raceId = RaceSession.RaceIdFromPage(source);
            if (DisplayedRaceId == raceId) { return; }
            DisplayedRaceId = raceId;
            RacePageChanged?.Invoke(this, raceId);
        };
        browser.NavigationStarting += (_, e) =>
        {
            e.Cancel = !IsSiteNavigation(e.Uri);
#if !LOCAL_RACE_TEST
            if (!e.Cancel && account != null)
            {
                OnAccountNavigationStarting(e);
            }
#endif
        };
        browser.NavigationCompleted += (_, e) =>
        {
            if (!IsOpen)
            {
                return;
            }
            if (!e.IsSuccess && e.HttpStatusCode == 0 && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            {
                ShowStatus("Could not load the page. Close this window and try again.");
            }
            else if (e.IsSuccess || e.HttpStatusCode != 0)
            {
                statusPanel.Visible = false;
            }
        };
#if !LOCAL_RACE_TEST
        if (account != null)
        {
            browser.NavigationCompleted += (_, e) => OnAccountNavigationCompleted(browser, e);
        }
#endif
        browser.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
            {
                ShowStatus("The page stopped responding. Close this window and try again.");
            }
        };
        browser.NewWindowRequested += OpenPopup;
        browser.WindowCloseRequested += (_, _) => Close();
        statusPanel.Visible = false;
        view.BringToFront();
        if (page == RaceSession.CreationPage)
        {
            // The site's creation route requires an account; its overview offers the sign-in flow.
            var overview = new LinkLabel { Text = "Race overview", AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(6) };
            overview.LinkClicked += (_, _) => browser.Navigate(RaceSession.RaceOverview.AbsoluteUri);
            Controls.Add(overview);
            overview.SendToBack();
        }
        return browser;
    }

    private async void OpenPopup(object sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (!IsOpen || !IsSiteNavigation(e.Uri))
        {
            return;
        }

#if !LOCAL_RACE_TEST
        if (account != null && TheRunBrowserSession.IsOAuthEntry(e.Uri))
        {
            var entry = e.Uri;
            await Task.Yield();
            if (IsOpen && account.Reserve(this))
            {
                try { ((CoreWebView2)sender).Navigate(entry); }
                catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    EndAccountAttempt("Could not open Twitch. Close this window and try again.");
                }
            }
            return;
        }
#endif

        var deferral = e.GetDeferral();
        RaceWindow popup = null;
        try
        {
            // Let the WebView2 event callback return before creating another controller.
            await Task.Yield();
            if (!IsOpen)
            {
                return;
            }
            popup = new RaceWindow(null, account);
            popup.RacePageChanged += RacePageChanged;
            popup.Show(this);
            var browser = await popup.InitializeAsync(environment);
            if (browser != null && IsOpen)
            {
                e.NewWindow = browser;
            }
        }
        catch (Exception error)
        {
            popup?.ShowInitializationError(error);
        }
        finally
        {
            try
            {
                deferral.Complete();
            }
            catch (Exception error) when (!IsOpen &&
                error is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
            }
        }
    }

    private void ShowInitializationError(Exception error)
    {
#if RACE_DIAGNOSTIC
        RaceDiagnosticLog.Error("WebView.Initialize", error);
#endif
        if (!IsOpen)
        {
            return;
        }

        ShowStatus(error switch
        {
            WebView2RuntimeNotFoundException => "Install Microsoft Edge WebView2 Runtime to open TheRun.",
            UnauthorizedAccessException => "Could not access TheRun's browser data. Check folder permissions.",
            DllNotFoundException or BadImageFormatException => BrowserFilesError,
            _ => "Could not open TheRun. Close this window and try again."
        });
#if !LOCAL_RACE_TEST
        if (error is WebView2RuntimeNotFoundException)
        {
            var link = new LinkLabel { Text = "Download WebView2 Runtime", AutoSize = true };
            link.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo(RuntimeDownload) { UseShellExecute = true });
            statusPanel.Controls.Add(link);
        }
#endif
    }

    private void ShowStatus(string message)
    {
        if (IsOpen)
        {
            status.Text = message;
            statusPanel.Visible = true;
            statusPanel.BringToFront();
        }
    }

    internal static bool IsSiteNavigation(string address)
    {
        if (address == "about:blank")
        {
            return true;
        }

#if LOCAL_RACE_TEST
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && LocalRaceTest.IsOrigin(uri);
#else
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            (IsDomain(uri.Host, "therun.gg") || IsDomain(uri.Host, "twitch.tv"));
#endif
    }

    private static bool IsDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}
