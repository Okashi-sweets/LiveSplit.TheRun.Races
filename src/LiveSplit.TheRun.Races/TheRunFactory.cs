using System;
using LiveSplit.Model;
using LiveSplit.Options;
using LiveSplit.UI.Components;

[assembly: ComponentFactory(typeof(LiveSplit.TheRun.Races.TheRunFactory))]

namespace LiveSplit.TheRun.Races;

public sealed class TheRunFactory : IRaceProviderFactory, IComponentFactory
{
#if LOCAL_RACE_TEST
    internal const string Provider = "TheRun Local Test";
    internal const string DisplayName = "TheRun Local Test Races";
#else
    internal const string Provider = "therun.gg";
    internal const string DisplayName = "therun.gg Races";
#endif
    internal const string Component = "TheRun Race Information";
    internal const string DllName = "LiveSplit.TheRun.Races.dll";

    public string ComponentName => Component;
    public string Description => "Shows TheRun race status, countdown and position.";
    public ComponentCategory Category => ComponentCategory.Other;

    public string UpdateName => DisplayName;
    public string XMLURL => string.Empty;
    public string UpdateURL => string.Empty;
    public Version Version => typeof(TheRunFactory).Assembly.GetName().Version;

    public IComponent Create(LiveSplitState state) => new RaceInformationComponent();

    public RaceProviderAPI Create(ITimerModel model, RaceProviderSettings settings)
    {
        var host = model?.CurrentState?.Form;
        settings ??= CreateSettings();
        // LiveSplit skips RefreshRacesListAsync for disabled providers after creating them.
        if (!settings.Enabled) { TheRunRaceProvider.Session.Disable(host); }
        return new TheRunRaceProvider(host, settings, model: model);
    }

    public RaceProviderSettings CreateSettings() => new TheRunSettings();
}
