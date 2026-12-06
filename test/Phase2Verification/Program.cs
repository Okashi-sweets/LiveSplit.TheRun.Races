using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using LiveSplit.Model;
using LiveSplit.TheRun.Races;
using LiveSplit.UI;
using LiveSplit.UI.Components;
using LiveSplit.UI.LayoutSavers;
using LiveSplit.View;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static partial class Program
{
    private const string Dll = "LiveSplit.TheRun.Races.dll";
    private const string Component = "TheRun Race Information";
#if LOCAL_RACE_TEST
    private const string Provider = "TheRun Local Test Races";
    private const string SettingsLogin = "Log in as TestRunner";
#else
    private const string Provider = "therun.gg Races";
    private const string SettingsLogin = "Log in with Twitch";
#endif
    private const string TestCookieName = "phase2-verification";
    private const string TestCookieUrl = "https://verification.invalid/";
    private static bool resolveFixtureTimers;

    [STAThread]
    private static int Main(string[] args)
    {
        Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            var name = new AssemblyName(e.Name).Name;
            if (name is "LiveSplit.TheRun.Races" or "Microsoft.Web.WebView2.Core" or "Microsoft.Web.WebView2.WinForms" ||
                (resolveFixtureTimers && name is "LiveSplit.Timer" or "LiveSplit.DetailedTimer"))
            {
                var path = Path.GetFullPath(Path.Combine("Components", name + ".dll"));
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            }
            return null;
        };
        if (args.Length == 1 && args[0] == "waiting-layout-stock")
        {
            resolveFixtureTimers = true;
            return VerifyStockLayout();
        }
        return Run(args);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string[] args)
    {
        try
        {
            string stage = args.Single();
#if LOCAL_RACE_TEST
            if (stage == "local-protocol")
            {
                VerifyLocalProtocol().GetAwaiter().GetResult();
                Console.WriteLine($"PASS {stage}");
                return 0;
            }
            Assert(stage is "local-flow" or "local-restore", "use the Release build for the Phase 1–6.1 checks");
#endif
            if (stage == "api")
            {
                ApiChecks.Run().GetAwaiter().GetResult();
                SessionChecks.Run().GetAwaiter().GetResult();
                RaceTrackingChecks();
                VerifyRaceUpdateOrdering();
                VerifyReconnectBuffer().GetAwaiter().GetResult();
                RaceDisplayChecks();
            }
            else if (stage == "api-live")
            {
                var races = RaceDirectory.Shared.RefreshAsync().GetAwaiter().GetResult();
                Assert(races.Length > 0, "live API had public pending races when queried");
                Console.WriteLine($"Plugin received {races.Length} public pending races from TheRun.");
            }
            else
            {
                RunHost(stage);
            }
            Console.WriteLine($"PASS {stage}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void RunHost(string stage)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Console.WriteLine("Starting LiveSplit TimerForm.");
        using var host = new TimerForm();
#if RACE_DIAGNOSTIC
        if (stage is "diagnostic" or "diagnostic-cap" or "diagnostic-failure")
        {
            RunDiagnosticStage(host, stage);
            return;
        }
#endif
        if (stage is "web" or "web-restart" or "live" or "account" or "tracking" or "tracking-save" or "tracking-restore" or "standings-live" or "timer-sync" or "waiting-layout" or "local-flow" or "local-restore")
        {
            RunBrowserStage(host, stage);
            return;
        }
        host.Show();
        PumpUntil(() => host.ContextMenuStrip.Items.OfType<ToolStripMenuItem>().Any(x => x.Text == Provider), "racing menu opens");
        Console.WriteLine("LiveSplit racing menu is available.");
        Assert(MenuItems(host).Any(x => x.Text == "New Race..."), "creation available before a list arrives or when the list is empty");

        switch (stage)
        {
            case "initial":
                VerifyRegression(host);
                break;
            case "restart":
                CheckSettingsDialog(host, expected: true, next: false, acceptInner: true, acceptOuter: false,
                    username: SessionChecks.FixtureUsername);
                Assert(host.OpenLayoutFromFile(Path.GetFullPath("phase2.lsl")) && host.Layout.LayoutComponents.Any(x => x.Path == Dll),
                    "saved layout reloads after restart");
                AssertBlank(host, host.Layout.LayoutComponents.Single(x => x.Path == Dll).Component, LayoutMode.Vertical);
                break;
            case "web-failure":
                WithLoginPrompt(() => MenuItems(host).Single(x => x.Text == "New Race...").PerformClick(), yes: true);
                var window = IndependentRaceWindows().Single();
                PumpUntil(() => Find<Label>(window).Any(x => x.Name == "browserStatus" && x.Text != "Opening TheRun…"),
                    "an initialization failure is rendered in the race window", 10000);
                Assert(host.Visible, "LiveSplit still works after a WebView2 initialization failure");
                Console.WriteLine(Find<Label>(window).Single(x => x.Name == "browserStatus").Text);
                window.Close();
                break;
            default:
                throw new ArgumentException("Unknown verification mode.");
        }

        host.CurrentState.Run.HasChanged = false;
        host.Layout.HasChanged = false;
        host.Close();
        if (stage is "initial" or "restart")
        {
            var settings = new XmlDocument();
            settings.Load(TimerForm.SETTINGS_PATH);
            Assert(settings.SelectSingleNode($"//RaceProviderPlugins/Plugin[@name='{Dll}']/SynchronizeTimerWithRaceStart")?.InnerText == "true",
                "LiveSplit writes synchronization to settings.cfg with the existing setting key");
            Assert(settings.SelectSingleNode($"//RaceProviderPlugins/Plugin[@name='{Dll}']/Username")?.InnerText == SessionChecks.FixtureUsername,
                "the username persists outside the settings dialog draft");
        }
    }

    private static void RunBrowserStage(TimerForm host, string stage)
    {
        Exception failure = null;
        host.Shown += async (_, _) =>
        {
            await Task.Yield();
            try
            {
                Assert(MenuItems(host).Any(x => x.Text == "New Race..."), "standard racing menu is available");
                Console.WriteLine("LiveSplit racing menu is available.");
#if LOCAL_RACE_TEST
                if (stage == "local-flow") { resolveFixtureTimers = true; await VerifyLocalFlow(host); return; }
                if (stage == "local-restore") { await VerifyLocalRestore(host); return; }
#endif
                if (stage == "live")
                {
                    await VerifyLivePages(host);
                }
                else if (stage == "account")
                {
                    await VerifyAccountFlow(host);
                }
                else if (stage == "tracking")
                {
                    await VerifyRaceTracking(host);
                }
                else if (stage is "tracking-save" or "tracking-restore")
                {
                    await VerifyTrackingRestart(host, stage == "tracking-restore");
                }
                else if (stage == "standings-live")
                {
                    await CompareLiveStandings(host);
                }
                else if (stage == "timer-sync")
                {
                    await VerifyTimerSynchronization(host);
                }
                else if (stage == "waiting-layout")
                {
                    resolveFixtureTimers = true;
                    await VerifyWaitingLayout(host);
                }
                else
                {
                    await VerifyBrowserProfile(host, stage == "web-restart");
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (!host.IsDisposed)
                {
                    if (stage is "timer-sync" or "waiting-layout" or "local-flow" or "local-restore")
                    {
                        host.CurrentState.Run.HasChanged = false;
                        host.Layout.HasChanged = false;
                    }
                    host.Close();
                }
            }
        };
        Application.Run(host);
        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static void VerifyRegression(TimerForm host)
    {
        var componentFactory = ComponentManager.ComponentFactories[Dll];
        var providerFactory = ComponentManager.RaceProviderFactories[Dll];
        Assert(componentFactory.GetType() == providerFactory.GetType() && !ReferenceEquals(componentFactory, providerFactory),
            "both factory roles were independently loaded from the same DLL");

        CheckSettingsDialog(host, expected: false, next: true, acceptInner: false, acceptOuter: true);
        CheckSettingsDialog(host, expected: false, next: true, acceptInner: true, acceptOuter: false);
        CheckSettingsDialog(host, expected: false, next: true, acceptInner: true, acceptOuter: true);
        CheckSettingsDialog(host, expected: true, next: true, acceptInner: true, acceptOuter: true);
        CheckSettingsDialog(host, expected: true, next: false, acceptInner: false, acceptOuter: false,
            verifyAccountControls: true);

        ChangeLayout(host, editor =>
        {
            var addMenu = (ContextMenuStrip)typeof(LayoutEditorDialog).GetField("menuAddComponents", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(editor);
            ControlNamed<Button>(editor, "btnAdd").PerformClick();
            var category = addMenu.Items.OfType<ToolStripMenuItem>().Single(x => x.Text == "Other");
            category.DropDownItems.OfType<ToolStripMenuItem>().Single(x => x.Text == Component).PerformClick();
            addMenu.Close();
            ControlNamed<Button>(editor, "btnMoveUp").PerformClick();
        });
        Assert(host.Layout.LayoutComponents[0].Path == Dll, "Edit Layout added and moved the component");
        var component = host.Layout.LayoutComponents[0].Component;
        AssertBlank(host, component, LayoutMode.Vertical);
        Assert(component.VerticalHeight == 31, "blank vertical row retains its height");
        using (var stream = File.Create("phase2.lsl"))
        {
            new XMLLayoutSaver().Save(host.Layout, stream);
        }

        ChangeLayout(host, editor => ControlNamed<RadioButton>(editor, "rdoHorizontal").Checked = true);
        Assert(host.Layout.Mode == LayoutMode.Horizontal && host.Layout.Components.Contains(component), "horizontal layout retains the component");
        AssertBlank(host, component, LayoutMode.Horizontal);
        ChangeLayout(host, editor => ControlNamed<Button>(editor, "btnRemove").PerformClick());
        Assert(host.Layout.LayoutComponents.All(x => x.Path != Dll), "Edit Layout removed the component");
        host.Layout.HasChanged = false;
        Assert(host.OpenLayoutFromFile(Path.GetFullPath("phase2.lsl")), "LiveSplit reopened the saved vertical layout");
        component = host.Layout.LayoutComponents.Single(x => x.Path == Dll).Component;
        AssertBlank(host, component, LayoutMode.Vertical);

        VerifyTimer(host);
    }

    private static void VerifyTimer(TimerForm host)
    {
        host.ContextMenuStrip.Show(host, new Point(5, 5));
        Assert(host.ContextMenuStrip.Visible, "standard LiveSplit context menu opens");
        host.ContextMenuStrip.Close();
        host.Settings.HotkeyProfiles[host.CurrentState.CurrentHotkeyProfile].DoubleTapPrevention = false;
        host.Settings.WarnOnReset = false;
        var controls = ((ToolStripMenuItem)host.ContextMenuStrip.Items["controlMenuItem"]).DropDownItems;
        controls["splitMenuItem"].PerformClick();
        Assert(host.CurrentState.CurrentPhase == TimerPhase.Running, "native Start runs");
        controls["pauseMenuItem"].PerformClick();
        Assert(host.CurrentState.CurrentPhase == TimerPhase.Paused, "native Pause pauses");
        controls["splitMenuItem"].PerformClick();
        Assert(host.CurrentState.CurrentPhase == TimerPhase.Running, "native Resume resumes");
        controls["splitMenuItem"].PerformClick();
        Assert(host.CurrentState.CurrentPhase == TimerPhase.Ended, "native Split finishes the timer-only run");
        controls["resetMenuItem"].PerformClick();
        Assert(host.CurrentState.CurrentPhase == TimerPhase.NotRunning, "native Reset clears the timer");
    }

    private static async Task VerifyBrowserProfile(TimerForm host, bool afterRestart)
    {
        Assert(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")),
            "an isolated WebView2 test profile is configured");
        using var window = new RaceWindow(new Uri("about:blank"));
        window.Show(host);
        Console.WriteLine("Local WebView2 window shown.");
        var view = await WaitForView(window);
        Console.WriteLine("Local WebView2 control initialized.");
        var browser = view.CoreWebView2;
        string profile = browser.Environment.UserDataFolder;
        Assert(Directory.Exists(profile), "WebView2 created its test profile");
        var sdk = typeof(CoreWebView2).Assembly;
        Assert(Path.GetDirectoryName(sdk.Location) == Path.GetFullPath("Components") &&
            Path.GetDirectoryName(typeof(WebView2).Assembly.Location) == Path.GetFullPath("Components"),
            "both WebView2 assemblies came from the official Components directory");
        Console.WriteLine($"Bundled WebView2 SDK {sdk.GetName().Version}.");
        using (var process = Process.GetCurrentProcess())
        {
            var loader = process.Modules.Cast<ProcessModule>().Single(module => module.ModuleName == "WebView2Loader.dll");
            Assert(loader.FileName.StartsWith(Path.GetFullPath("Components/runtimes") + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase), "the native loader came from the official runtimes directory");
            Console.WriteLine(Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(loader.FileName))) + " WebView2 loader.");
        }
        Console.WriteLine("Local WebView2 initialized.");
        if (!afterRestart)
        {
            await WaitUntil(() => browser.Source == "about:blank", "the local WebView2 test page loaded");
            Assert(await Complete(browser.ExecuteScriptAsync("document.title = 'Phase 2 popup test'")) == "\"Phase 2 popup test\"",
                "the browser can render the local test page");
            Console.WriteLine("Local test page loaded.");
            var cookie = browser.CookieManager.CreateCookie(TestCookieName, "marker", "verification.invalid", "/");
            cookie.Expires = DateTime.UtcNow.AddHours(1);
            cookie.IsSecure = true;
            browser.CookieManager.AddOrUpdateCookie(cookie);
            Assert((await Complete(browser.CookieManager.GetCookiesAsync(TestCookieUrl))).Any(x => x.Name == TestCookieName),
                "WebView2 stored the persistent marker");
            Console.WriteLine("Local test cookie stored.");

            bool popupRequested = false;
            browser.NewWindowRequested += (_, _) =>
            {
                popupRequested = true;
                Console.WriteLine("Local popup requested.");
            };
            var opened = await Complete(browser.ExecuteScriptAsync("window.open('about:blank', 'phase2-verification-popup') !== null"));
            Assert(popupRequested && opened == "true", "the local test page requested a popup");
            await WaitUntil(() => window.OwnedForms.OfType<RaceWindow>().Any(), "WebView2 popup is hosted in an owned form");
            var popup = window.OwnedForms.OfType<RaceWindow>().Single();
            Assert((await WaitForView(popup)).CoreWebView2.Environment.UserDataFolder == profile, "popup uses the same profile");
            Console.WriteLine("Local popup initialized.");
            popup.Close();
            Assert(popup.IsDisposed, "closing the popup releases its form");
        }
        Assert((await Complete(browser.CookieManager.GetCookiesAsync(TestCookieUrl))).Any(x => x.Name == TestCookieName),
            "persistent profile cookie is available");
        window.Close();
        Assert(view.IsDisposed && Directory.Exists(profile), "closing releases WebView2 but retains its profile");
        using var reopened = new RaceWindow(new Uri("about:blank"));
        reopened.Show(host);
        var reopenedBrowser = (await WaitForView(reopened)).CoreWebView2;
        Assert(reopenedBrowser.Environment.UserDataFolder == profile &&
            (await Complete(reopenedBrowser.CookieManager.GetCookiesAsync(TestCookieUrl))).Any(x => x.Name == TestCookieName),
            "closing and reopening keeps the persistent profile cookie");

        using var earlyClose = new RaceWindow(new Uri("about:blank"));
        earlyClose.Shown += (_, _) => earlyClose.BeginInvoke((Action)earlyClose.Close);
        earlyClose.Show(host);
        await WaitUntil(() => earlyClose.IsDisposed, "closing during initialization does not crash");
        host.Close();
        Assert(reopened.IsDisposed, "closing LiveSplit releases its owned race windows");
    }

    private static async Task VerifyLivePages(TimerForm host)
    {
        await WaitUntil(() => MenuItems(host).Length > 1, "real TheRun API supplied at least one pending public race", 14000);
        var menu = MenuItems(host);
        var liveList = RaceDirectory.Shared.Snapshot;
        Assert(menu.Length == liveList.Length + 1 && liveList.All(x => x.State == 1), "native menu matches the filtered real API response");
        Console.WriteLine($"TheRun API displayed {liveList.Length} public pending races.");

        WithLoginPrompt(() => menu[0].PerformClick(), yes: false);
        Assert(IndependentRaceWindows().Count() == 0 && TheRunRaceProvider.Session.State == null,
            "declining sign-in opens no race and starts no subscription");
        WithLoginPrompt(() => menu[0].PerformClick(), yes: true);
        var window = IndependentRaceWindows().Single();
        menu[0].PerformClick();
        Assert(ReferenceEquals(window, IndependentRaceWindows().Single()), "opening the same race focuses the sign-in window");
        await WaitForView(window);
        await WaitUntil(() => TheRunBrowserSession.IsOAuthEntry(Find<WebView2>(window).Single().CoreWebView2.Source),
            "the selected race requires official Twitch sign-in", 20000);
        Assert(TheRunRaceProvider.Session.State == null, "the race is not tracked before sign-in");
        window.Close();

        WithLoginPrompt(() => menu.Single(x => x.Text == "New Race...").PerformClick(), yes: true);
        var creation = IndependentRaceWindows().Single();
        CoreWebView2NavigationCompletedEventArgs auth = null;
        ObserveNavigation(creation, (view, e) =>
        {
            if (Uri.TryCreate(view.CoreWebView2?.Source, UriKind.Absolute, out var uri) &&
                (uri.Host == "twitch.tv" || uri.Host.EndsWith(".twitch.tv", StringComparison.Ordinal)))
            {
                auth = e;
            }
        });
        await WaitForView(creation);
        await WaitUntil(() => auth != null, "the creation window reached Twitch sign-in", 20000);
        Assert(auth.IsSuccess && auth.HttpStatusCode == 200, "Twitch sign-in returned HTTP 200");
        Console.WriteLine("Native New Race flow reached official Twitch sign-in (HTTP 200).");
        creation.Close();
    }

    private static void ObserveNavigation(RaceWindow window, Action<WebView2, CoreWebView2NavigationCompletedEventArgs> action)
    {
        void Observe(WebView2 view) => view.NavigationCompleted += (_, e) => action(view, e);
        window.ControlAdded += (_, e) => { if (e.Control is WebView2 browser) { Observe(browser); } };
        foreach (var browser in Find<WebView2>(window)) { Observe(browser); }
    }

    private static async Task<WebView2> ConfirmOfficialNavigation(RaceWindow window, string path)
    {
        CoreWebView2NavigationCompletedEventArgs outcome = null;
        ObserveNavigation(window, (_, e) => outcome = e);

        var view = await WaitForView(window);
        await WaitUntil(() => Uri.TryCreate(view.CoreWebView2.Source, UriKind.Absolute, out var uri) &&
            uri.Host == "therun.gg" && uri.AbsolutePath == path, $"requested official route {path}", 15000);
        await WaitUntil(() => outcome != null, $"official route {path} responded", 20000);
        Console.WriteLine($"Official route {path}: HTTP {outcome.HttpStatusCode}; navigation success {outcome.IsSuccess}.");
        return view;
    }

    private static async Task<WebView2> WaitForView(RaceWindow window)
    {
        WebView2 view = null;
        var status = Find<Label>(window).Single(x => x.Name == "browserStatus");
        await WaitUntil(() => ((view = Find<WebView2>(window).SingleOrDefault())?.CoreWebView2 != null && !status.Visible) ||
            (status.Visible && status.Text != "Opening TheRun…"),
            "WebView2 initialization concluded", 18000);
        Assert(view?.CoreWebView2 != null && !status.Visible, status.Text);
        return view;
    }

    private static async Task<T> Complete<T>(Task<T> operation)
    {
        var finished = await Task.WhenAny(operation, Task.Delay(15000));
        Assert(finished == operation, "WebView2 operation completed");
        return await operation;
    }

    private static async Task WaitUntil(Func<bool> done, string description, int timeout = 5000)
    {
        var time = Stopwatch.StartNew();
        while (!done())
        {
            Assert(time.ElapsedMilliseconds < timeout, description);
            await Task.Delay(15);
        }
    }

    private static void AssertBlank(TimerForm host, IComponent component, LayoutMode mode)
    {
        component.Update(null, host.CurrentState, 300, 60, mode);
        var info = (InfoTextComponent)component;
        Assert(info.InformationName == "" && info.InformationValue == "", "both labels are blank without verified race participation");
        Assert(!RendersText(host, component, mode), "the component is visually blank");
    }

    private static bool RendersText(TimerForm host, IComponent component, LayoutMode mode)
    {
        using var bitmap = new Bitmap(300, 60);
        using var graphics = Graphics.FromImage(bitmap);
        using var clip = new Region(new Rectangle(0, 0, bitmap.Width, bitmap.Height));
        graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
        if (mode == LayoutMode.Vertical)
        {
            component.DrawVertical(graphics, host.CurrentState, bitmap.Width, clip);
        }
        else
        {
            component.DrawHorizontal(graphics, host.CurrentState, bitmap.Height, clip);
        }
        return Enumerable.Range(0, bitmap.Width).Any(x => Enumerable.Range(0, bitmap.Height).Any(y => bitmap.GetPixel(x, y).A != 0));
    }

    private static void CheckSettingsDialog(TimerForm host, bool expected, bool next, bool acceptInner, bool acceptOuter,
        string username = null, bool verifyAccountControls = false, bool? enabled = null)
    {
        WithDialog<SettingsDialog>(() => host.ContextMenuStrip.Items["settingsMenuItem"].PerformClick(), settings =>
        {
            WithDialog<RaceProviderManagingDialog>(() => ControlNamed<Button>(settings, "btnChooseRaceProvider").PerformClick(), manager =>
            {
                var providers = Find<CheckedListBox>(manager).Single();
                providers.SelectedIndex = providers.Items.IndexOf(TheRunFactory.Provider);
                var checkbox = Find<CheckBox>(manager).Single(x => x.Text == "Sync timer to race countdown");
                Assert(checkbox.Checked == expected, "native racing settings shows the expected value");
                Assert(Find<Label>(manager).Any(x => x.Text == $"Account: {username ?? "Not logged in"}"), "settings show the registered account");
                var accountButtons = Find<Button>(checkbox.Parent).ToArray();
                Assert(accountButtons.Length == 1 && accountButtons[0].Visible &&
                    accountButtons[0].Text == (username == null ? SettingsLogin : "Log out"), "settings show one account action");
                if (verifyAccountControls)
                {
                    Click(manager, SettingsLogin);
                    var login = manager.OwnedForms.OfType<RaceWindow>().Single();
                    Assert(login.Text == "Log in to TheRun", "login button opens an owned authentication window");
                    login.Close();
                    var account = manager.Settings.OfType<TheRunSettings>().Single().Account;
                    Assert(account.Username == null, "closing login leaves registration unchanged");
                    account.SetUsername(SessionChecks.FixtureUsername);
                    Assert(Find<Label>(manager).Any(x => x.Text == "Account: VerificationUser"), "an account update refreshes open settings");
                    Assert(accountButtons[0].Text == "Log out", "the button changes to log out");
                    accountButtons[0].PerformClick();
                    var logout = manager.OwnedForms.OfType<RaceWindow>().Single();
                    Assert(logout.Text == "Log out of TheRun", "logout opens an owned authentication window");
                    logout.Close();
                }
                checkbox.Checked = next;
                if (enabled.HasValue) { providers.SetItemChecked(providers.SelectedIndex, enabled.Value); }
                Click(manager, acceptInner ? "OK" : "Cancel");
            });
            Click(settings, acceptOuter ? "OK" : "Cancel");
        });
    }

    private static void ChangeLayout(TimerForm host, Action<LayoutEditorDialog> edit) =>
        WithDialog<LayoutEditorDialog>(() => host.ContextMenuStrip.Items["editLayoutMenuItem"].PerformClick(), editor =>
        {
            edit(editor);
            ControlNamed<Button>(editor, "btnOK").PerformClick();
        });

    private static ToolStripMenuItem[] MenuItems(TimerForm host) => host.ContextMenuStrip.Items.OfType<ToolStripMenuItem>()
        .Single(x => x.Text == Provider).DropDownItems.OfType<ToolStripMenuItem>().ToArray();

    private static IEnumerable<RaceWindow> IndependentRaceWindows() =>
        Application.OpenForms.OfType<RaceWindow>().Where(window => window.Owner == null);

    private static T ControlNamed<T>(Control parent, string name) where T : Control => Find<T>(parent).Single(x => x.Name == name);
    private static void Click(Control parent, string text) => Find<Button>(parent).Single(x => x.Text == text).PerformClick();
    private static IEnumerable<T> Find<T>(Control parent) where T : Control =>
        parent.Controls.Cast<Control>().OfType<T>().Concat(parent.Controls.Cast<Control>().SelectMany(Find<T>));

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string windowName);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    private static void WithLoginPrompt(Action open, bool yes)
    {
        bool found = false;
        using var driver = new System.Windows.Forms.Timer { Interval = 25 };
        driver.Tick += (_, _) =>
        {
            var dialog = FindWindow("#32770", Provider);
            if (dialog == IntPtr.Zero) { return; }
            GetWindowThreadProcessId(dialog, out uint processId);
            if (processId != Process.GetCurrentProcess().Id) { return; }
            driver.Stop();
            found = PostMessage(dialog, 0x0111, new IntPtr(yes ? 6 : 7), IntPtr.Zero); // WM_COMMAND, IDYES / IDNO
        };
        driver.Start();
        open();
        Assert(found, "native login confirmation was displayed");
    }

    private static void WithDialog<T>(Action open, Action<T> act) where T : Form
    {
        Exception failure = null;
        bool found = false;
        using var driver = new System.Windows.Forms.Timer { Interval = 25 };
        driver.Tick += (_, _) =>
        {
            var dialog = Application.OpenForms.OfType<T>().SingleOrDefault();
            if (dialog == null || !dialog.Visible)
            {
                return;
            }
            driver.Stop();
            found = true;
            try
            {
                act(dialog);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            if (dialog.Visible)
            {
                dialog.Close();
            }
        };
        driver.Start();
        open();
        if (failure != null)
        {
            throw new InvalidOperationException(typeof(T).Name, failure);
        }
        Assert(found, $"{typeof(T).Name} opened");
    }

    private static void PumpUntil(Func<bool> done, string description, int timeout = 5000)
    {
        var time = Stopwatch.StartNew();
        while (!done())
        {
            Assert(time.ElapsedMilliseconds < timeout, description);
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    internal static void Assert(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException(description);
        }
    }
}
