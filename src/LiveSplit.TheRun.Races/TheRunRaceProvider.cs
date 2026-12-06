using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Forms;
using LiveSplit.Model;
using LiveSplit.Options;
using LiveSplit.UI.Components;

namespace LiveSplit.TheRun.Races;

internal sealed class TheRunRaceProvider : RaceProviderAPI
{
    internal static RaceSession Session { get; } = new();

    private readonly Form owner;
    private readonly TheRunAccount account;
    private readonly RaceSession session;
    private readonly RaceDirectory directory;
    private readonly ITimerModel model;
    private IRaceInfo[] published;
    private Task refresh;

    internal TheRunRaceProvider(Form owner, RaceProviderSettings settings, RaceSession session = null, RaceDirectory directory = null,
        ITimerModel model = null)
    {
        this.owner = owner;
        this.session = session ?? Session;
        this.directory = directory ?? RaceDirectory.Shared;
        this.model = model;
        Settings = settings;
        account = (settings as TheRunSettings)?.Account;
        JoinRace = (_, id) => this.session.OpenRace(owner, id, account);
        CreateRace = _ => this.session.OpenCreationPage(owner, account);
    }

    public override string ProviderName => TheRunFactory.Provider;
    public override string Username => string.Empty;

    public override IEnumerable<IRaceInfo> GetRaces() => session.CurrentMenu ?? directory.Snapshot;

    public override void RefreshRacesListAsync()
    {
        if (!Settings.Enabled) { session.Disable(owner); return; }
        session.Attach(owner, account, UpdateMenu, model?.CurrentState,
            Settings is TheRunSettings { SynchronizeTimerWithRaceStart: true });
        UpdateMenu();
    }

    private void UpdateMenu()
    {
        Publish();
        if (session.CurrentMenu == null && (refresh == null || refresh.IsCompleted))
        {
            refresh = RefreshAsync();
        }
    }

    private async Task RefreshAsync()
    {
        await directory.RefreshAsync();
        if (session.OwnsMenu(UpdateMenu)) { Publish(); }
    }

    private void Publish()
    {
        var races = session.CurrentMenu ?? directory.Snapshot;
        if (ReferenceEquals(published, races) || owner is { IsDisposed: true } or { Disposing: true })
        {
            return;
        }

        published = races;
        RacesRefreshedCallback?.Invoke(this);
    }
}
