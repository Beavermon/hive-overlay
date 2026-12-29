using OnixRuntime.Api;
using OnixRuntime.Plugin;

namespace HiveStatsOverlay;

public sealed class HiveStatsOverlayPlugin : OnixPluginBase
{
    private HiveApiClient? api;
    private HiveSessionController? session;
    private HiveStatsVisual? visual;
    private HiveStatsSettings? settings;
    private bool enabled;
    private int readyTicks;
    private bool attached;

    public HiveStatsOverlayPlugin(OnixPluginInitInfo initInfo) : base(initInfo)
    {
        DisablingShouldUnloadPlugin = false;
    }

    protected override void OnLoaded()
    {
        settings = new HiveStatsSettings(PluginDisplayModule);
    }

    protected override void OnEnabled()
    {
        if (enabled)
            return;

        api ??= new HiveApiClient(Path.Combine(PluginPersistentDataPath, "stats-cache.json"), PluginEjectionCancellationToken);
        settings ??= new HiveStatsSettings(PluginDisplayModule);
        enabled = true;
        Onix.Events.Session.SessionLeft += EndSession;
        Onix.Events.Common.Tick += EnsureSession;
        Console.WriteLine("[Hive Overlay] Enabled, waiting for world");
    }

    private void EnsureSession()
    {
        if (!enabled || settings is null || api is null)
            return;

        if (Onix.World is null || Onix.LocalPlayer is null)
        {
            EndSession();
            return;
        }
        if (attached || readyTicks < 0 && ++readyTicks < 0)
            return;

        try
        {
            if (session is null)
            {
                session = new HiveSessionController(api, PluginEjectionCancellationToken, settings);
                session.Start();
            }
            if (!session.IsHive)
                return;
            if (visual is null && ++readyTicks < 10)
                return;

            visual ??= new HiveStatsVisual(SaveManager, settings, PluginPersistentDataPath);
            visual.SetSession(session);
            attached = true;
            Console.WriteLine("[Hive Overlay] Session and HUD attached");
        }
        catch (Exception error)
        {
            EndSession();
            readyTicks = -90;
            Console.WriteLine($"[Hive Overlay] Failed to attach: {error}");
        }
    }

    private void EndSession()
    {
        readyTicks = 0;
        if (session is null)
            return;
        if (attached)
            visual?.SetSession(null);
        attached = false;
        session.Dispose();
        session = null;
    }

    protected override void OnDisabled()
    {
        if (!enabled)
            return;
        enabled = false;
        Onix.Events.Common.Tick -= EnsureSession;
        Onix.Events.Session.SessionLeft -= EndSession;
        EndSession();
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
