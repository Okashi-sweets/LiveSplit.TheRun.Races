using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace LiveSplit.TheRun.Races;

internal enum AccountAction { Browse, Login, Logout }

internal sealed class TheRunAccount(SessionClient client)
{
    internal string Username { get; private set; }
    internal event Action Changed;
    private RaceWindow active;
    private int revision;

    internal bool Reserve(RaceWindow window)
    {
        if (active == window)
        {
            return true;
        }
        if (ActivatePending()) { return false; }
        active = window;
        ++revision;
        return true;
    }

    internal bool ActivatePending()
    {
        if (active == null) { return false; }
        if (active.WindowState == FormWindowState.Minimized) { active.WindowState = FormWindowState.Normal; }
        active.Activate();
        return true;
    }

    internal static bool ConfirmLogin(IWin32Window owner) =>
        MessageBox.Show(owner, "Log in to TheRun to continue?",
            TheRunFactory.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    internal void Release(RaceWindow window)
    {
        if (active == window)
        {
            active = null;
            ++revision;
        }
    }

    internal void SetUsername(string username)
    {
        if (username != Username)
        {
            Username = username;
            Changed?.Invoke();
        }
    }

    internal async Task<SessionCheck> CheckAsync(RaceWindow window, CoreWebView2 browser)
    {
        if (active != null && active != window)
        {
            return null;
        }

        int started = revision;
        SessionCheck check;
        try
        {
            var cookie = await TheRunBrowserSession.ReadSessionCookie(browser.CookieManager);
            if (window.IsDisposed || window.Disposing || revision != started)
            {
                return null;
            }
            check = await client.CheckAsync(cookie);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("WebView.ReadSession", error);
#endif
            check = new SessionCheck(SessionStatus.Unavailable);
        }

        if (window.IsDisposed || window.Disposing || revision != started)
        {
            return null;
        }
        if (check.Status == SessionStatus.Valid)
        {
            SetUsername(check.Username);
        }
        else if (check.Status is SessionStatus.Missing or SessionStatus.Expired)
        {
            SetUsername(null);
        }
        return check;
    }

    internal void Open(Form owner, AccountAction action)
    {
        if (ActivatePending()) { return; }

        RaceWindow window = null;
        try
        {
            window = new RaceWindow(RaceSession.RaceOverview, this, action);
            Reserve(window);
            window.Show(owner);
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("WebView.OpenLogin", error);
#endif
            Release(window);
            window?.Dispose();
            MessageBox.Show(owner, RaceWindow.BrowserFilesError,
                TheRunFactory.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
