using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using LiveSplit.Model;
using LiveSplit.TheRun.Races;
using LiveSplit.TimeFormatters;
using LiveSplit.UI;
using LiveSplit.UI.Components;
using LiveSplit.UI.LayoutFactories;
using LiveSplit.UI.LayoutSavers;
using LiveSplit.View;
using IComponent = LiveSplit.UI.Components.IComponent;
using NativeTimer = LiveSplit.UI.Components.Timer;

internal static partial class Program
{
    private const string NativeTimerPath = "LiveSplit.Timer.dll";
    private const string DetailedTimerPath = "LiveSplit.DetailedTimer.dll";
    private const string ExportedLayout = "waiting-layout.lsl";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task VerifyWaitingLayout(TimerForm host)
    {
        var state = host.CurrentState;
        var originalOffset = TimeSpan.FromSeconds(3);
        state.Run.Offset = originalOffset;
        var real = ComponentManager.LoadLayoutComponent(NativeTimerPath, state);
        var game = ComponentManager.LoadLayoutComponent(NativeTimerPath, state);
        var detail = ComponentManager.LoadLayoutComponent(DetailedTimerPath, state);
        var secondDetail = ComponentManager.LoadLayoutComponent(DetailedTimerPath, state);
        var entries = new[] { real, game, detail, secondDetail };
        state.Layout.LayoutComponents.Clear();
        foreach (var entry in entries) { state.Layout.LayoutComponents.Add(entry); }
        var original = entries.Select(entry => entry.Component).ToArray();
        var realTimer = (NativeTimer)real.Component;
        var gameTimer = (NativeTimer)game.Component;
        var detailed = (DetailedTimer)detail.Component;
        var originalMain = detailed.InternalComponent;
        var originalSegment = detailed.SegmentTimer;
        realTimer.Settings.TimingMethod = "Real Time";
        realTimer.Settings.DecimalsSize = 45f;
        realTimer.Settings.BackgroundColor = Color.RoyalBlue;
        realTimer.Settings.BackgroundColor2 = Color.DarkMagenta;
        realTimer.Settings.GradientString = "Vertical";
        gameTimer.Settings.TimingMethod = "Game Time";
        ((DetailedTimer)secondDetail.Component).Settings.SegmentTimerSizeRatio = 42;
        state.Layout.HasChanged = false;

        var saver = new XMLLayoutSaver();
        int hash = saver.CreateLayoutNode(null, null, state.Layout);
        var settings = original.Select(c => c.GetSettings(new XmlDocument()).InnerXml).ToArray();
        var geometry = original.Select(c => (c.VerticalHeight, c.HorizontalWidth, c.MinimumHeight, c.MinimumWidth)).ToArray();
        using var stoppedVertical = DrawNativeTimer(state, realTimer, LayoutMode.Vertical);
        using var stoppedHorizontal = DrawNativeTimer(state, detailed, LayoutMode.Horizontal);

        using var fixture = new TrackingHttp();
        using var http = new HttpClient(fixture);
        var sockets = new TrackingSockets();
        var session = new RaceSession(new RaceSync(http, sockets.Connect), new RaceTrackingStore(Path.GetFullPath("waiting-layout-tracking.json")));
        var account = new TheRunSettings().Account;
        account.SetUsername(Runner);
        void Enable(bool enabled) => session.Attach(host, account, null, state, enabled);
        using var page = new RaceWindow(new Uri("about:blank"));
        fixture.Enqueue(Response(HttpStatusCode.OK, Detail().Replace("\"startTime\":null", "\"startTime\":null,\"countdownSeconds\":30")));
        Enable(true);
        session.ObservePage(page, TrackingId);
        await WaitUntil(() => session.IsOnline, "public viewing initializes");
        Assert(state.Run.Offset == originalOffset, "a guest with synchronization ON retains the native offset");
        sockets.Latest.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"joined\""));
        var waiting = TimeSpan.FromSeconds(-30);
        await WaitUntil(() => state.Run.Offset == waiting, "Join sets the waiting offset before Ready");

        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var observation = typeof(RaceSession).GetField("observation", privateInstance).GetValue(session);
        Assert(observation.GetType().GetField("display", privateInstance).GetValue(observation) == null,
            "joining without a race information row does not create display state");
        Assert(realTimer.GetTime(state, TimingMethod.RealTime) == waiting &&
            gameTimer.GetTime(state, TimingMethod.GameTime) == waiting &&
            detailed.InternalComponent.GetTime(state, TimingMethod.RealTime) == waiting &&
            detailed.SegmentTimer.GetTime(state, TimingMethod.RealTime) == waiting, "native timers read the negative room offset");
        Assert(entries.Select(entry => entry.Component).SequenceEqual(original) &&
            detailed.InternalComponent == originalMain && detailed.SegmentTimer == originalSegment,
            "native timer and detailed timer instances are stable");
        Assert(original.Select(c => c.GetSettings(new XmlDocument()).InnerXml).SequenceEqual(settings) &&
            original.Select(c => (c.VerticalHeight, c.HorizontalWidth, c.MinimumHeight, c.MinimumWidth)).SequenceEqual(geometry) &&
            saver.CreateLayoutNode(null, null, state.Layout) == hash && !state.Layout.HasChanged,
            "waiting changes neither layout settings, geometry nor save state");
        using var waitingVertical = DrawNativeTimer(state, realTimer, LayoutMode.Vertical);
        using var waitingHorizontal = DrawNativeTimer(state, detailed, LayoutMode.Horizontal);
        Assert(!SamePixels(stoppedVertical, waitingVertical) && !SamePixels(stoppedHorizontal, waitingHorizontal),
            "vertical and horizontal native rendering display the changed offset");
        Assert(realTimer.BigTextLabel.Text == TimeFormatConstants.MINUS + "30" && realTimer.SmallTextLabel.Text == ".00",
            "the native precision settings render -30.00");

        var extra = ComponentManager.LoadLayoutComponent(NativeTimerPath, state);
        ChangeLayout(host, editor =>
        {
            var list = ControlNamed<ListBox>(editor, "lbxComponents");
            ((BindingList<ILayoutComponent>)list.DataSource).Add(extra);
            list.SelectedItem = game;
            ControlNamed<Button>(editor, "btnMoveUp").PerformClick();
            ControlNamed<RadioButton>(editor, "rdoHorizontal").Checked = true;
        });
        Assert(state.Layout.Mode == LayoutMode.Horizontal && state.Layout.LayoutComponents[0] == game &&
            ((NativeTimer)extra.Component).GetTime(state, TimingMethod.RealTime) == waiting,
            "adding, reordering and changing layout mode use the same native offset");
        void EditDecimals(int value, bool accept) => ChangeLayout(host, editor =>
            WithDialog<LayoutSettingsDialog>(() => ControlNamed<Button>(editor, "btnLayoutSettings").PerformClick(), dialog =>
            {
                var tabs = ControlNamed<TabControl>(dialog, "tabControl");
                tabs.SelectedTab = tabs.TabPages.Cast<TabPage>().Single(tab => tab.Controls.Contains(realTimer.Settings));
                var size = ControlNamed<TrackBar>(realTimer.Settings, "trkDecimalsSize");
                size.Value = value;
                size.DataBindings["Value"].WriteValue();
                Click(dialog, accept ? "OK" : "Cancel");
            }));
        EditDecimals(32, false);
        Assert(realTimer.Settings.DecimalsSize == 45f, "Layout Settings Cancel restores native precision");
        EditDecimals(40, true);
        Assert(realTimer.Settings.DecimalsSize == 40f, "Layout Settings OK saves native precision");

        using (var stream = File.Create(ExportedLayout)) { saver.Save(state.Layout, stream); }
        var saved = new XmlDocument();
        saved.Load(ExportedLayout);
        Assert(saved.SelectNodes("/Layout/Components/Component/Path").Cast<XmlNode>().All(x =>
            x.InnerText is NativeTimerPath or DetailedTimerPath), "XML stores only the stock component paths");
        state.Layout.HasChanged = false;
        Assert(host.OpenLayoutFromFile(Path.GetFullPath(ExportedLayout)) &&
            state.Layout.Components.OfType<NativeTimer>().Count() == 3 &&
            state.Layout.Components.OfType<DetailedTimer>().Any(timer => timer.Settings.SegmentTimerSizeRatio == 42),
            "LiveSplit reloads all timers and detailed timer settings");
        Assert(state.Layout.Components.OfType<NativeTimer>().Any(timer => timer.Settings.DecimalsSize == 40f) &&
            state.Layout.Components.OfType<NativeTimer>().All(timer => timer.GetTime(state, TimingMethod.RealTime) == waiting),
            "reloaded timers retain native presentation and use the current room offset");

        Enable(false);
        Assert(state.Run.Offset == originalOffset, "OFF restores the saved offset without replacing the reloaded layout");
        Enable(true);
        Assert(state.Run.Offset == waiting, "ON applies the pending room offset again");
        sockets.Latest.Message(Event("participantUpdate", $"\"user\":\"{Runner}\",\"status\":\"unjoined\""));
        await WaitUntil(() => state.Run.Offset == originalOffset && session.Information == ("", ""), "exit restores the original offset");
        fixture.Enqueue(Response(HttpStatusCode.OK, Detail(roster: $"[{{{JoinFields}}}]")
            .Replace("\"startTime\":null", "\"startTime\":null,\"countdownSeconds\":30")));
        session.ObservePage(page, TrackingId);
        await WaitUntil(() => state.Run.Offset == waiting, "a subsequent join owns the pending offset again");
        state.Run.HasChanged = false;
        state.Layout.HasChanged = false;
        host.Close();
        Assert(state.Run.Offset == originalOffset, "closing LiveSplit restores the in-memory offset");
    }

    private static Bitmap DrawNativeTimer(LiveSplitState state, IComponent component, LayoutMode mode)
    {
        var bitmap = new Bitmap(280, 160);
        using var graphics = Graphics.FromImage(bitmap);
        using var clip = new Region(new Rectangle(0, 0, bitmap.Width, bitmap.Height));
        graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
        // The first native draw establishes measured label widths used on the next frame.
        for (int frame = 0; frame < 2; frame++)
        {
            graphics.ResetTransform();
            graphics.Clear(Color.Transparent);
            component.Update(null, state, 260, 65, mode);
            if (mode == LayoutMode.Vertical) { component.DrawVertical(graphics, state, 260, clip); }
            else { component.DrawHorizontal(graphics, state, 65, clip); }
        }
        return bitmap;
    }

    private static bool SamePixels(Bitmap first, Bitmap second) =>
        Enumerable.Range(0, first.Width).All(x => Enumerable.Range(0, first.Height).All(y => first.GetPixel(x, y) == second.GetPixel(x, y)));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int VerifyStockLayout()
    {
        try
        {
            Assert(!File.Exists(Path.Combine("Components", Dll)), "the stock verification has no races plugin");
            using var file = File.OpenRead(ExportedLayout);
            var state = new LiveSplitState(null, null, null, null, null);
            var layout = new XMLLayoutFactory(file).Create(state);
            Assert(layout.Components.Count(c => c.GetType() == typeof(NativeTimer)) == 3 &&
                layout.Components.Count(c => c.GetType() == typeof(DetailedTimer)) == 2,
                "stock LiveSplit loads all saved entries as original components");
            Console.WriteLine("PASS waiting-layout-stock");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
