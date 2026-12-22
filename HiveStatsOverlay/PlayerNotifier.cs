using OnixRuntime.Api;

namespace HiveStatsOverlay;

internal sealed class PlayerNotifier(HiveStatsSettings settings, CancellationToken ejectionToken) : IDisposable
{
    private const int BannerDurationMs = 3000;
    private const int TransitionMs = 200;
    private readonly Lock gate = new();
    private readonly HashSet<string> evaluatedPlayers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<PlayerJoinNotice> pendingAlerts = new();
    private PlayerJoinNotice? activeBanner;
    private long nextAlertAt;
    private bool disposed;

    public void CheckRoster(IEnumerable<KeyValuePair<string, OverlayRow>> roster, string localUsername, HiveGame game)
    {
        lock (gate)
        {
            if (disposed)
                return;

            bool enabled = settings.EnableNotification.Value;
            if (!enabled)
            {
                pendingAlerts.Clear();
                activeBanner = null;
                nextAlertAt = 0;
            }

            PlayerNotificationThresholds thresholds = enabled ? settings.GetNotificationThresholds(game) : default;
            foreach (var (username, row) in roster)
            {
                if (row.Stats.Status != PlayerStatsStatus.Ready ||
                    username.Equals(localUsername, StringComparison.OrdinalIgnoreCase) ||
                    !evaluatedPlayers.Add(username))
                    continue;

                if (enabled && thresholds.DescribeMatch(row.Stats) is { } matchedStat)
                    pendingAlerts.Enqueue(new PlayerJoinNotice(username, $"{username} has joined with a {matchedStat}"));
            }
        }
    }

    public (PlayerJoinNotice Notice, float Visibility)? GetActiveBanner()
    {
        lock (gate)
        {
            if (disposed)
                return null;

            long now = Environment.TickCount64;
            if (now >= nextAlertAt)
            {
                if (!pendingAlerts.TryDequeue(out activeBanner))
                    return null;

                nextAlertAt = now + BannerDurationMs;
                PlayerJoinNotice notice = activeBanner;
                Onix.Events.Scheduler.ScheduleNextTick(() => PlayBannerChime(notice), ejectionToken);
            }

            if (activeBanner is null)
                return null;

            long remaining = nextAlertAt - now;
            float progress = Math.Clamp(Math.Min(remaining, BannerDurationMs - remaining) / (float)TransitionMs, 0f, 1f);
            return (activeBanner, progress * progress * (3f - 2f * progress));
        }
    }

    private void PlayBannerChime(PlayerJoinNotice notice)
    {
        lock (gate)
        {
            if (ReferenceEquals(activeBanner, notice) && settings.EnableNotification.Value)
                Onix.Game.AudioEngine?.PlayUi("random.orb", volume: 0.65f);
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            evaluatedPlayers.Clear();
            pendingAlerts.Clear();
            activeBanner = null;
            nextAlertAt = 0;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            pendingAlerts.Clear();
            activeBanner = null;
        }
    }
}

internal sealed record PlayerJoinNotice(string Username, string Message);

internal readonly record struct PlayerNotificationThresholds(float Fkdr, float WinRate, int Level, float Kdr)
{
    private const long LevelsPerPrestige = 100;

    public string? DescribeMatch(PlayerStats stats)
    {
        if (stats.Status != PlayerStatsStatus.Ready)
            return null;

        if (Fkdr > 0 && stats.EstimatedFkdr >= Fkdr)
            return FormattableString.Invariant($"{stats.EstimatedFkdr:0.##} FKDR");
        if (WinRate > 0 && stats.WinRate >= WinRate)
            return FormattableString.Invariant($"{stats.WinRate:0.##}% win rate");
        long totalLevel = stats.Level + stats.Prestige * LevelsPerPrestige;
        if (Level > 0 && totalLevel >= Level)
            return FormattableString.Invariant($"level of {totalLevel}");
        if (Kdr > 0 && stats.Kdr >= Kdr)
            return FormattableString.Invariant($"{stats.Kdr:0.##} KDR");

        return null;
    }
}
