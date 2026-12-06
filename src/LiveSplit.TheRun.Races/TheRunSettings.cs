using System;
using System.Windows.Forms;
using System.Xml;
using LiveSplit.Options;

namespace LiveSplit.TheRun.Races;

internal sealed class TheRunSettings : RaceProviderSettings
{
    private const string SyncElement = "SynchronizeTimerWithRaceStart";
    private const string UsernameElement = "Username";

    public override string Name { get; set; } = TheRunFactory.DllName;
    public override string DisplayName => TheRunFactory.Provider;
#if LOCAL_RACE_TEST
    public override string WebsiteLink => LocalRaceTest.Http;
#else
    public override string WebsiteLink => "https://therun.gg";
#endif
    public override string RulesLink => string.Empty;

    internal bool SynchronizeTimerWithRaceStart { get; private set; }
    internal TheRunAccount Account { get; } = new(SessionClient.Shared);

    // The checkbox is a dialog draft. Account changes affect the shared WebView2 profile immediately.
    public override object Clone() => MemberwiseClone();

    public override Control GetSettingsControl()
    {
        var control = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(4)
        };
        var account = new Label { AutoSize = true, UseMnemonic = false };
        var button = new Button { AutoSize = true };
        button.Click += (_, _) => Account.Open(control.FindForm(), Account.Username == null ? AccountAction.Login : AccountAction.Logout);
#if LOCAL_RACE_TEST
        const string login = "Log in as TestRunner";
#else
        const string login = "Log in with Twitch";
#endif
        void RefreshAccount()
        {
            account.Text = $"Account: {Account.Username ?? "Not logged in"}";
            button.Text = Account.Username == null ? login : "Log out";
        }
        control.Controls.Add(account);
        control.Controls.Add(button);
        RefreshAccount();
        control.ParentChanged += (_, _) =>
        {
            Account.Changed -= RefreshAccount;
            if (control.Parent != null && !control.IsDisposed && !control.Disposing)
            {
                Account.Changed += RefreshAccount;
                RefreshAccount();
            }
        };
        control.Disposed += (_, _) => Account.Changed -= RefreshAccount;
        var synchronize = new CheckBox
        {
            Text = "Sync timer to race countdown",
            AutoSize = true,
            Checked = SynchronizeTimerWithRaceStart
        };
        synchronize.CheckedChanged += (_, _) => SynchronizeTimerWithRaceStart = synchronize.Checked;
        control.Controls.Add(synchronize);
        return control;
    }

    public override void FromXml(XmlElement element, Version version)
    {
        Enabled = !bool.TryParse(element.GetAttribute("enabled"), out var enabled) || enabled;
        SynchronizeTimerWithRaceStart = bool.TryParse(element[SyncElement]?.InnerText, out var synchronize) && synchronize;
        var username = element[UsernameElement]?.InnerText;
        Account.SetUsername(SessionClient.IsUsername(username) ? username : null);
    }

    public override XmlElement ToXml(XmlDocument document)
    {
        var element = base.ToXml(document);
        var synchronize = document.CreateElement(SyncElement);
        synchronize.InnerText = XmlConvert.ToString(SynchronizeTimerWithRaceStart);
        element.AppendChild(synchronize);
        if (Account.Username != null)
        {
            element.AppendChild(document.CreateElement(UsernameElement)).InnerText = Account.Username;
        }
        return element;
    }
}
