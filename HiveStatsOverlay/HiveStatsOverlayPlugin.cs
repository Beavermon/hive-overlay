using OnixRuntime.Plugin;

namespace HiveStatsOverlay;

public sealed class HiveStatsOverlayPlugin : OnixPluginBase
{
    private HiveApiClient? api;
    private HiveSessionController? session;
    private HiveStatsVisual? visual;
    private HiveStatsSettings? settings;

    public HiveStatsOverlayPlugin(OnixPluginInitInfo initInfo) : base(initInfo)
    {
        DisablingShouldUnloadPlugin = false;
    }

    protected override void OnLoaded()
    {
        settings = new HiveStatsSettings(PluginDisplayModule);
        visual = new HiveStatsVisual(SaveManager, settings, PluginPersistentDataPath);
    }

    protected override void OnEnabled()
    {
        if (session is not null)
            return;

        api ??= new HiveApiClient(Path.Combine(PluginPersistentDataPath, "stats-cache.json"), PluginEjectionCancellationToken);
        settings ??= new HiveStatsSettings(PluginDisplayModule);
        visual ??= new HiveStatsVisual(SaveManager, settings, PluginPersistentDataPath);
        session = new HiveSessionController(api, PluginEjectionCancellationToken, settings);
        settings.ExcludedUsernameChanged += session.RequestExcludedUsername;
        session.RequestExcludedUsername(settings.ExcludedUsername.ValueText);
        session.Start();
        visual.SetSession(session);
    }

    protected override void OnDisabled()
    {
        visual?.SetSession(null);
        if (settings is not null && session is not null)
        {
            settings.ExcludedUsernameChanged -= session.RequestExcludedUsername;
        }
        session?.Dispose();
        session = null;
    }

    protected override void OnUnloaded()
    {
        OnDisabled();
        visual?.Dispose();
        visual = null;
        api?.Dispose();
        api = null;
        settings = null;
    }
}
