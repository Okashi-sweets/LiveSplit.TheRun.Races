using System;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace LiveSplit.TheRun.Races;

internal sealed partial class RaceWindow
{
    internal const string BrowserFilesError = "Could not open TheRun. Check your LiveSplit installation.";

    private readonly TheRunAccount account;
    private readonly AccountAction accountAction;
#if !LOCAL_RACE_TEST
    private readonly bool loginApproved;
    private bool findLoginLink;
    private bool inOAuth;
    private ulong? callbackNavigation;
    private bool callbackHasCode;
    private Label accountBanner;
#endif

    private bool IsOpen => !IsDisposed && !Disposing;

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        RacePageChanged?.Invoke(this, null);
        account?.Release(this);
        base.OnFormClosed(e);
    }

#if LOCAL_RACE_TEST
    private async Task OpenPageAsync(CoreWebView2 browser)
    {
        if (account != null && accountAction == AccountAction.Logout)
        {
            account.SetUsername(null);
            Close();
            return;
        }
        if (account != null)
        {
            var check = await account.CheckAsync(this, browser);
            if (!IsOpen) { return; }
            if (accountAction != AccountAction.Browse && check?.Status == SessionStatus.Valid) { Close(); return; }
            account.Release(this);
        }
        browser.Navigate(page.AbsoluteUri);
    }
#else
    private async Task OpenPageAsync(CoreWebView2 browser)
    {
        if (account == null)
        {
            browser.Navigate(page.AbsoluteUri);
            return;
        }

        if (accountAction == AccountAction.Logout)
        {
            ShowAccountBanner("Logging out…");
            if (!await TheRunBrowserSession.LogoutAsync(browser, () => IsOpen, clearTwitch: true))
            {
                if (IsOpen) { ShowAccountBanner("Could not log out. Close this window and try again."); }
                return;
            }
            if (!IsOpen) { return; }
            account.SetUsername(null);
            Close();
            return;
        }

        var check = await account.CheckAsync(this, browser);
        if (!IsOpen) { return; }
        if (check == null) { Close(); return; }

        if (check.Status == SessionStatus.Valid)
        {
            if (accountAction == AccountAction.Login) { Close(); return; }
            account.Release(this);
            browser.Navigate(page.AbsoluteUri);
        }
        else if (check.Status is SessionStatus.Missing or SessionStatus.Expired)
        {
            if (accountAction == AccountAction.Browse && !loginApproved && !TheRunAccount.ConfirmLogin(this))
            {
                Close();
                return;
            }
            await StartLoginAsync(browser, expired: check.Status == SessionStatus.Expired);
        }
        else
        {
            account.Release(this);
            if (account.Username != null || accountAction == AccountAction.Login)
            {
                browser.Navigate(page.AbsoluteUri);
            }
            ShowAccountBanner("Could not verify your TheRun login. Try again later.");
        }
    }

    private async Task StartLoginAsync(CoreWebView2 browser, bool expired)
    {
        if (!IsOpen || !account.Reserve(this)) { return; }
        try
        {
            if (expired && !await TheRunBrowserSession.LogoutAsync(browser, () => IsOpen))
            {
                EndAccountAttempt("Could not reset your TheRun login. Close this window and try again.");
                return;
            }
            if (!IsOpen) { return; }
            findLoginLink = true;
            ShowAccountBanner("Opening Twitch login…");
            browser.Navigate(RaceSession.RaceOverview.AbsoluteUri);
        }
#if RACE_DIAGNOSTIC
        catch (Exception error)
#else
        catch (Exception)
#endif
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("WebView.NavigateLogin", error);
#endif
            EndAccountAttempt("Could not open the login page. Close this window and try again.");
        }
    }

    private void OnAccountNavigationStarting(CoreWebView2NavigationStartingEventArgs e)
    {
        if (TheRunBrowserSession.IsOAuthEntry(e.Uri))
        {
            if (!account.Reserve(this))
            {
                e.Cancel = true;
                return;
            }
            findLoginLink = false;
            inOAuth = true;
            callbackNavigation = null;
        }
        else if (inOAuth && TheRunBrowserSession.IsOAuthCallback(e.Uri, out bool hasCode))
        {
            callbackNavigation = e.NavigationId;
            callbackHasCode = hasCode;
        }
    }

    private async void OnAccountNavigationCompleted(CoreWebView2 browser, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!IsOpen) { return; }
        try
        {
            if (findLoginLink && TheRunBrowserSession.IsSitePage(browser.Source, "/races"))
            {
                findLoginLink = false;
                if (e.IsSuccess)
                {
                    var login = await TheRunBrowserSession.FindOfficialLoginAsync(browser);
                    if (!IsOpen) { return; }
                    if (login != null && !inOAuth && TheRunBrowserSession.IsSitePage(browser.Source, "/races"))
                    {
                        browser.Navigate(login.AbsoluteUri);
                    }
                    else if (!inOAuth)
                    {
                        EndAccountAttempt("Log in on the page below, or close this window and try again.");
                    }
                }
                else
                {
                    EndAccountAttempt("Could not open the login page. Close this window and try again.");
                }
            }
            else if (inOAuth && callbackNavigation == e.NavigationId)
            {
                inOAuth = false;
                callbackNavigation = null;
                if (!callbackHasCode)
                {
                    if (accountAction == AccountAction.Browse) { Close(); }
                    else { EndAccountAttempt("Twitch login canceled."); }
                    return;
                }

                var check = await account.CheckAsync(this, browser);
                if (!IsOpen || check == null) { return; }
                if (check.Status == SessionStatus.Valid)
                {
                    if (accountAction == AccountAction.Login)
                    {
                        Close();
                        return;
                    }

                    account.Release(this);
                    if (accountBanner != null) { accountBanner.Visible = false; }
                    if (page != null && browser.Source != page.AbsoluteUri)
                    {
                        browser.Navigate(page.AbsoluteUri);
                    }
                }
                else
                {
                    EndAccountAttempt("Could not verify your TheRun login. Try again later.");
                }
            }
        }
#if RACE_DIAGNOSTIC
        catch (Exception error)
#else
        catch (Exception)
#endif
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("WebView.CompleteLogin", error);
#endif
            EndAccountAttempt("Could not complete TheRun login. Close this window and try again.");
        }
    }

    private void EndAccountAttempt(string message)
    {
        if (!IsOpen) { return; }
        findLoginLink = inOAuth = false;
        callbackNavigation = null;
        if (accountAction == AccountAction.Browse)
        {
            account.Release(this);
        }
        ShowAccountBanner(message);
    }

    private void ShowAccountBanner(string text)
    {
        if (accountBanner == null)
        {
            accountBanner = new Label { AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(6), Name = "accountStatus" };
            Controls.Add(accountBanner);
            accountBanner.SendToBack();
        }
        accountBanner.Text = text;
        accountBanner.Visible = true;
    }
#endif
}
