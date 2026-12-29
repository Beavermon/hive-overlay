using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using OnixRuntime.Api;
using OnixRuntime.Api.Entities;
using OnixRuntime.Api.Events.Session;
using OnixRuntime.Api.UI;
using OnixRuntime.Api.Utils;

namespace HiveStatsOverlay;

internal sealed partial class HiveSessionController : IDisposable
{
    private static readonly TimeSpan RosterSettleDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan FailedStatsRetryInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RosterAbsenceGrace = TimeSpan.FromSeconds(3);

    private readonly HiveApiClient api;
    private readonly CancellationToken pluginEjectionToken;
    private readonly HiveStatsSettings settings;
    private readonly PlayerNotifier playerNotifier;
    private readonly ObservedTaskCollection backgroundTasks = new();
    private readonly ConcurrentDictionary<string, OverlayRow> rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> missingPlayers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> eliminatedPlayers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, char> teamColorCodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PlayerHeadImage> playerHeads = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource sessionCancellation;
    private DateTimeOffset nextRosterPoll = DateTimeOffset.MinValue;
    private DateTimeOffset nextPlayerAppearancePoll = DateTimeOffset.MinValue;
    private DateTimeOffset rosterCaptureReadyAt = DateTimeOffset.MinValue;
    private DateTimeOffset nextFailedStatsRetry = DateTimeOffset.MinValue;
    private int currentGame;
    private int dimensionTransitionGame;
    private long lobbyGeneration;
    private string gameCode = "";
    private string localUsername = "";
    private HashSet<string> excludedUsernames = new(StringComparer.OrdinalIgnoreCase);
    private string appliedExclusions = "";
    private volatile bool isHive;
    private volatile bool isInMatch;
    private bool matchStarted;
    private long nextAddressCheck;
    private long nextConnectionProbe;
    private long nextRecoveryProbe;
    private long lastProbeAt = -1000;
    private int probesRemaining;
    private bool hadHubSelector;
    private long lobbySignalUntil;
    private bool firstGamePending = true;
    private bool waitingForNextGame;
    private string completedServer = "";
    private bool disposed;

    public HiveSessionController(HiveApiClient api, CancellationToken pluginEjectionToken, HiveStatsSettings settings)
    {
        this.api = api;
        this.pluginEjectionToken = pluginEjectionToken;
        this.settings = settings;
        playerNotifier = new PlayerNotifier(settings, pluginEjectionToken);
        sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(pluginEjectionToken);
    }

    private bool SupportsPlayerNotifications => CurrentGame is HiveGame.BedWars or HiveGame.SurvivalGames;

    public bool IsInMatch => isInMatch;
    public bool IsHive => isHive;
    public event Action? FirstGameDetected;
    public HiveGame CurrentGame => (HiveGame)Volatile.Read(ref currentGame);
    public string LocalUsername => Volatile.Read(ref localUsername);

    public (PlayerJoinNotice Notice, float Visibility)? GetActivePlayerNotice() =>
        isInMatch && SupportsPlayerNotifications ? playerNotifier.GetActiveBanner() : null;

    public PlayerHeadImage? GetPlayerHead(string username) => playerHeads.GetValueOrDefault(username);

    public IReadOnlyList<OverlayRow> Snapshot()
    {
        bool detectTeamColors = settings.DetectTeamColors.Value;
        return rows.Values
            .Select(row => row with
            {
                TeamColorCode = detectTeamColors && teamColorCodes.TryGetValue(row.Username, out char code) ? code : null,
                PlayerHead = playerHeads.GetValueOrDefault(row.Username)
            })
            .ToArray();
    }

    public void Start()
    {
        Onix.Events.Session.Tick += OnTick;
        Onix.Events.Session.DimensionChanged += OnDimensionChanged;
        Onix.Events.Session.Title.Title += OnTitleMessage;
        Onix.Events.Session.Title.Subtitle += OnTitleMessage;
        Onix.Events.Session.Title.ActionBar += OnTitleMessage;
        Onix.Events.Session.Chat.CommandResponse += OnCommandResponse;
        Onix.Events.Session.Chat.Receive += OnChatReceive;
        Onix.Events.Session.Chat.SendCommand += OnSendCommand;
        ResetLobby();
    }

    private void OnDimensionChanged(OnixRuntime.Api.World.Dimension _)
    {
        HiveGame previousGame = CurrentGame;
        bool leftWaitingLobby = isInMatch && !matchStarted && previousGame != HiveGame.Unknown;
        Volatile.Write(ref dimensionTransitionGame, leftWaitingLobby ? (int)previousGame : (int)HiveGame.Unknown);
        ResetLobby();
    }

    private void ResetLobby()
    {
        ReplaceSessionCancellation();
        Interlocked.Increment(ref lobbyGeneration);
        ClearRoster();
        gameCode = "";
        Volatile.Write(ref currentGame, (int)HiveGame.Unknown);
        isInMatch = false;
        matchStarted = false;
        hadHubSelector = false;
        lobbySignalUntil = 0;
        nextRecoveryProbe = 0;
        BeginConnectionProbe();
        nextPlayerAppearancePoll = DateTimeOffset.MinValue;
        nextRosterPoll = DateTimeOffset.MinValue;
        rosterCaptureReadyAt = DateTimeOffset.MinValue;
        nextFailedStatsRetry = DateTimeOffset.MinValue;
    }

    private void BeginConnectionProbe()
    {
        probesRemaining = 4;
        nextConnectionProbe = 0;
    }

    private bool TakeConnectionProbe(long now)
    {
        if (now - lastProbeAt < 1000 || now < nextConnectionProbe)
            return false;

        if (probesRemaining == 0)
        {
            if (!isHive || isInMatch || waitingForNextGame || hadHubSelector || now < nextRecoveryProbe)
                return false;
        }
        else
        {
            probesRemaining = isHive ? probesRemaining - 1 : 0;
            nextConnectionProbe = now + (1000L << (3 - probesRemaining));
        }
        lastProbeAt = now;
        nextRecoveryProbe = now + 15000;
        return true;
    }

    private void OnTick()
    {
        if (disposed)
            return;
        if (ApplyExclusions(settings.ExcludedUsername.ValueText))
        {
            RemoveExcludedRosterEntry();
            nextRosterPoll = DateTimeOffset.MinValue;
        }

        if (Onix.LocalPlayer is null || Onix.World is null || sessionCancellation.IsCancellationRequested)
            return;

        long ticks = Environment.TickCount64;
        if (!isHive && ticks >= nextAddressCheck)
        {
            nextAddressCheck = ticks + 1000;
            if (IsHiveConnection())
            {
                isHive = true;
                BeginConnectionProbe();
            }
        }

        if (isHive && ticks >= lobbySignalUntil && UpdateHubStateFromInventory())
            return;
        if (TakeConnectionProbe(ticks))
            Onix.Game.ExecuteCommand("/connection");
        if (!isHive)
            return;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now >= nextPlayerAppearancePoll)
        {
            nextPlayerAppearancePoll = now + TimeSpan.FromMilliseconds(250);
            RefreshPlayerAppearance();
        }
        UpdateMatchStartFromPlayer();

        if (now < nextRosterPoll)
            return;

        nextRosterPoll = now + TimeSpan.FromMilliseconds(250);
        RefreshRoster();
        if (isInMatch && SupportsPlayerNotifications)
            playerNotifier.CheckRoster(rows, LocalUsername, CurrentGame);
    }

    private void RefreshRoster()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HiveGame game = CurrentGame;
        if (game == HiveGame.Unknown || now < rosterCaptureReadyAt || Onix.World is not { } world)
            return;

        bool retryFailedStats = now >= nextFailedStatsRetry;
        if (retryFailedStats)
            nextFailedStatsRetry = now + FailedStatsRetryInterval;

        var connected = world.ServerConnectedPlayers;
        HashSet<string> current = new(StringComparer.OrdinalIgnoreCase);

        foreach (var player in connected)
        {
            string username = CleanUsername(player.Username);
            if (username.Length == 0)
                continue;
            current.Add(username);
        }

        if (Onix.LocalPlayer is { } localPlayer)
        {
            string localUsername = CleanUsername(localPlayer.Username);
            if (localUsername.Length != 0)
            {
                Volatile.Write(ref this.localUsername, localUsername);
                if (matchStarted && game.RemovesEliminatedPlayers() && localPlayer.GameMode == GameMode.Spectator)
                    MarkEliminated(localUsername);
                else
                    current.Add(localUsername);
            }
        }

        current.RemoveWhere(eliminatedPlayers.ContainsKey);
        current.RemoveWhere(IsExcludedUsername);
        RemoveExcludedRosterEntry();

        if (!matchStarted || !game.RemovesEliminatedPlayers())
        {
            missingPlayers.Clear();
            foreach (string oldName in rows.Keys)
            {
                if (!current.Contains(oldName))
                    rows.TryRemove(oldName, out _);
            }
        }
        else
            ReconcileRosterAbsences(current, now);

        long generation = Volatile.Read(ref lobbyGeneration);
        foreach (string username in current)
        {
            if (eliminatedPlayers.ContainsKey(username) || IsExcludedUsername(username))
                continue;

            rows.TryGetValue(username, out OverlayRow? previous);
            if (previous is not null && (!retryFailedStats || !IsRetryable(previous.Stats.Status)))
                continue;

            OverlayRow loading = new(username, PlayerStats.Loading(username));
            bool refreshStarted = previous is null
                ? rows.TryAdd(username, loading)
                : rows.TryUpdate(username, loading, previous);
            if (refreshStarted)
                backgroundTasks.Track(FetchForRosterAsync(username, game, generation, sessionCancellation.Token));
        }
    }

    private void RefreshPlayerAppearance()
    {
        if (Onix.World is not { } world)
            return;

        bool showHeads = settings.ShowPlayerHeads.Value ||
            (SupportsPlayerNotifications && settings.EnableNotification.Value);
        bool readTags = settings.DetectTeamColors.Value;
        if (!readTags && !teamColorCodes.IsEmpty)
            teamColorCodes.Clear();
        if (!showHeads)
            playerHeads.Clear();
        if (!showHeads && !readTags)
            return;

        HashSet<string> seenPlayers = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var connectedPlayer in world.ServerConnectedPlayers)
            {
                string username = CleanUsername(connectedPlayer.Username);
                if (username.Length == 0)
                    continue;

                seenPlayers.Add(username);
                try
                {
                    if (showHeads)
                    {
                        PlayerSkin skin = connectedPlayer.Skin;
                        string skinId = skin.Id;
                        if ((!playerHeads.TryGetValue(username, out PlayerHeadImage? existingHead) ||
                             !existingHead.SkinId.Equals(skinId, StringComparison.Ordinal)) &&
                            CropPlayerHead(skin.SkinImage, skinId) is { } newHead)
                            playerHeads[username] = newHead;
                    }

                    if (readTags && connectedPlayer.ClientPlayer is { } player)
                    {
                        if (ParseTeamColor(player.Nametag ?? "", username) is { } color)
                            teamColorCodes[username] = color;
                        else
                            teamColorCodes.TryRemove(username, out _);
                    }
                }
                catch (Exception)
                {
                }
            }

            foreach (string username in playerHeads.Keys)
                if (!seenPlayers.Contains(username))
                    playerHeads.TryRemove(username, out _);
            foreach (string username in teamColorCodes.Keys)
                if (!seenPlayers.Contains(username))
                    teamColorCodes.TryRemove(username, out _);
        }
        catch (Exception)
        {
        }
    }

    internal static PlayerHeadImage? CropPlayerHead(RawImageData image, string skinId)
    {
        int width = image.Width;
        int height = image.Height;
        if (width < 64 || width > 512 || (width & (width - 1)) != 0 ||
            (height != width && height != width / 2))
            return null;

        byte[] source = image.Data;
        if (source.Length < width * height * 4)
            return null;

        int sourceScale = width / 64;
        const int headResolution = 16;
        byte[] pixels = new byte[headResolution * headResolution * 4];
        for (int y = 0; y < headResolution; y++)
        {
            for (int x = 0; x < headResolution; x++)
            {
                int skinX = 8 * sourceScale + x * (8 * sourceScale) / headResolution;
                int skinY = 8 * sourceScale + y * (8 * sourceScale) / headResolution;
                int baseIndex = (skinY * width + skinX) * 4;
                int overlayIndex = baseIndex + 32 * sourceScale * 4;
                int targetIndex = (y * headResolution + x) * 4;

                int overlayAlpha = source[overlayIndex + 3];
                int inverseAlpha = 255 - overlayAlpha;
                pixels[targetIndex] = (byte)((source[overlayIndex] * overlayAlpha + source[baseIndex] * inverseAlpha + 127) / 255);
                pixels[targetIndex + 1] = (byte)((source[overlayIndex + 1] * overlayAlpha + source[baseIndex + 1] * inverseAlpha + 127) / 255);
                pixels[targetIndex + 2] = (byte)((source[overlayIndex + 2] * overlayAlpha + source[baseIndex + 2] * inverseAlpha + 127) / 255);
                pixels[targetIndex + 3] = (byte)(overlayAlpha + (source[baseIndex + 3] * inverseAlpha + 127) / 255);
            }
        }

        return new PlayerHeadImage(skinId, pixels);
    }

    private static char? ParseTeamColor(string nametag, string username)
    {
        foreach (string line in nametag.Split('\n'))
        {
            string text = CleanUsername(line);
            if (!text.Equals(username, StringComparison.OrdinalIgnoreCase) &&
                !text.StartsWith(username + " ", StringComparison.OrdinalIgnoreCase))
                continue;

            char? color = ExtractTeamColorCode(line);
            if ((color == 'i' && text.EndsWith("[U]", StringComparison.OrdinalIgnoreCase)) ||
                (color == 'a' && text.EndsWith("[+]", StringComparison.Ordinal)))
                return null;
            return color;
        }
        return null;
    }

    private static char? ExtractTeamColorCode(string nametag)
    {
        for (int i = 0; i + 1 < nametag.Length; i++)
        {
            if (nametag[i] is not ('\u00a7' or '&'))
                continue;
            char code = char.ToLowerInvariant(nametag[i + 1]);
            if ("0123456789abcdefpsij".Contains(code))
                return code;
        }
        return null;
    }

    private void ReconcileRosterAbsences(IReadOnlySet<string> current, DateTimeOffset now)
    {
        foreach (string username in current)
            missingPlayers.TryRemove(username, out _);

        string[] absent = rows.Keys.Where(username => !current.Contains(username)).ToArray();
        bool credible = current.Count > 0 && (absent.Length <= 4 || current.Count * 2 >= rows.Count);
        if (!credible)
        {
            missingPlayers.Clear();
            return;
        }

        foreach (string username in absent)
        {
            DateTimeOffset missingSince = missingPlayers.GetOrAdd(username, now);
            if (now - missingSince >= RosterAbsenceGrace)
                MarkEliminated(username);
        }
    }

    private void MarkEliminated(string username)
    {
        eliminatedPlayers[username] = 0;
        missingPlayers.TryRemove(username, out _);
        rows.TryRemove(username, out _);
    }

    private static bool IsRetryable(PlayerStatsStatus status) =>
        status is PlayerStatsStatus.RateLimited or PlayerStatsStatus.Unavailable or PlayerStatsStatus.InvalidResponse;

    private async Task FetchForRosterAsync(string username, HiveGame game, long generation, CancellationToken cancellationToken)
    {
        try
        {
            PlayerStats stats = await api.GetPlayerAsync(username, game, cancellationToken);
            if (generation != Volatile.Read(ref lobbyGeneration) || game != CurrentGame || cancellationToken.IsCancellationRequested)
                return;

            if (!eliminatedPlayers.ContainsKey(username) && rows.TryGetValue(username, out OverlayRow? current))
                rows.TryUpdate(username, new OverlayRow(username, stats), current);
        }
        catch (OperationCanceledException) { }
    }

    private bool OnCommandResponse(CommandResponseMessage[] messages, int _, int __)
    {
        foreach (CommandResponseMessage response in messages)
        {
            if (TryParseConnection(response.Message, out string parsed) ||
                response.MessageParams.Any(value =>
                    TryParseConnection(value, out parsed) || TryParseHiveServerToken(value, out parsed)))
            {
                ApplyConnectionServer(parsed);
                return true;
            }
        }

        return messages.Any(response =>
            IsConnectionStatusMessage(response.Message) || response.MessageParams.Any(IsConnectionStatusMessage));
    }

    private bool OnChatReceive(string message, string _, string __, ChatMessageType ___)
    {
        string cleaned = StripFormatting(message);
        if (TryParseConnection(cleaned, out string parsed))
        {
            ApplyConnectionServer(parsed);
            return true;
        }

        if (IsConnectionStatusMessage(cleaned))
            return true;

        if (!isHive)
            return false;

        ObserveHiveAutoQueueSignals(cleaned);
        ObserveMatchStartSignal(cleaned);
        ObserveRosterRemovalSignal(cleaned);
        ObserveMatchEndSignal(cleaned);
        return false;
    }

    private static bool IsConnectionStatusMessage(string value) =>
        StripFormatting(value).Contains("You are connected to", StringComparison.OrdinalIgnoreCase);

    private bool OnTitleMessage(string text)
    {
        if (!isInMatch && Environment.TickCount64 >= lobbySignalUntil && !sessionCancellation.IsCancellationRequested &&
            StripFormatting(text).TrimStart().StartsWith("Starting game in ", StringComparison.OrdinalIgnoreCase))
        {
            ObserveWaitingLobby();
        }
        ObserveMatchStartSignal(text);
        ObserveRosterRemovalSignal(text);
        ObserveMatchEndSignal(text);
        return false;
    }

    private void ObserveWaitingLobby()
    {
        lobbySignalUntil = Environment.TickCount64 + 12000;
        hadHubSelector = false;
        BeginNextGameDetection();
    }

    private void ObserveMatchStartSignal(string value)
    {
        if (!isInMatch || matchStarted)
            return;

        string normalized = StripFormatting(value).Trim();
        if (normalized.Equals("GO!", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("GO", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("GAME HAS STARTED", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("GAME STARTED", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("MATCH HAS STARTED", StringComparison.OrdinalIgnoreCase))
            MarkMatchStarted();
    }

    private void ObserveHiveAutoQueueSignals(string message)
    {
        if (!isHive)
            return;

        if (message.Contains("Voting has ended!", StringComparison.OrdinalIgnoreCase))
        {
            ObserveWaitingLobby();
            return;
        }

        string localName = Onix.LocalPlayer is { } player ? CleanUsername(player.Username) : "";
        if (localName.Length != 0 &&
            message.Contains(" joined.", StringComparison.OrdinalIgnoreCase) &&
            message.Contains(localName, StringComparison.OrdinalIgnoreCase))
            BeginNextGameDetection();
    }

    private void ObserveRosterRemovalSignal(string value)
    {
        if (!isInMatch || !matchStarted || !CurrentGame.RemovesEliminatedPlayers())
            return;

        string message = StripFormatting(value).Trim();
        foreach (string username in rows.Keys)
        {
            if (RosterSignalParser.IsRemovalSignalForPlayer(message, username))
                MarkEliminated(username);
        }
    }

    private bool UpdateHubStateFromInventory()
    {
        if (!isHive || Onix.LocalPlayer is not { } player)
            return false;

        bool hasGameSelector = player.Inventory.Slots.Any(stack =>
            StripFormatting(stack.CustomName).Trim().Equals("Game Selector [Use]", StringComparison.OrdinalIgnoreCase));
        if (!hasGameSelector)
        {
            if (hadHubSelector)
                BeginNextGameDetection();
            hadHubSelector = false;
            return false;
        }

        hadHubSelector = true;

        if (isInMatch || !gameCode.Contains("HUB", StringComparison.OrdinalIgnoreCase))
        {
            gameCode = "HUB";
            Volatile.Write(ref currentGame, (int)HiveGame.Unknown);
            Volatile.Write(ref dimensionTransitionGame, (int)HiveGame.Unknown);
            isInMatch = false;
            matchStarted = false;
            ClearRoster();
        }

        probesRemaining = 0;
        return true;
    }

    private void BeginNextGameDetection()
    {
        waitingForNextGame = false;
        completedServer = "";
        BeginConnectionProbe();
    }

    private void UpdateMatchStartFromPlayer()
    {
        if (!isInMatch || matchStarted || Onix.LocalPlayer is not { } player)
            return;

        if (player.Inventory.Slots.Any(stack =>
            (stack.Item?.Name ?? "").EndsWith("_sword", StringComparison.OrdinalIgnoreCase)))
            MarkMatchStarted();
    }

    private void MarkMatchStarted()
    {
        matchStarted = true;
        probesRemaining = 0;
    }

    private bool OnSendCommand(string command)
    {
        string normalized = command.Trim();
        if (normalized.Equals("/hub", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("/hub ", StringComparison.OrdinalIgnoreCase))
            HideUntilNextGame(probeConnection: true);
        return false;
    }

    private void ObserveMatchEndSignal(string value)
    {
        if (!isInMatch)
            return;

        string normalized = StripFormatting(value).Trim();
        if (normalized.Contains("GAME OVER", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("VICTORY", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("DEFEAT", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("WON THE GAME", StringComparison.OrdinalIgnoreCase))
            HideUntilNextGame(probeConnection: false);
    }

    private void HideUntilNextGame(bool probeConnection)
    {
        if (!isHive)
            return;

        waitingForNextGame = true;
        lobbySignalUntil = 0;
        completedServer = gameCode;
        isInMatch = false;
        matchStarted = false;
        gameCode = "";
        Volatile.Write(ref currentGame, (int)HiveGame.Unknown);
        ClearRoster();
        probesRemaining = 0;
        if (probeConnection)
            BeginConnectionProbe();
    }

    private void ApplyConnectionServer(string server)
    {
        if (sessionCancellation.IsCancellationRequested)
            return;
        isHive = true;
        bool isHub = server.Contains("HUB", StringComparison.OrdinalIgnoreCase);
        HiveGame detectedGame = isHub ? HiveGame.Unknown : HiveGames.FromServer(server);
        if (isHub && Environment.TickCount64 < lobbySignalUntil)
            return;
        if (waitingForNextGame && detectedGame != HiveGame.Unknown && server.Equals(completedServer, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (waitingForNextGame && detectedGame != HiveGame.Unknown)
        {
            waitingForNextGame = false;
            completedServer = "";
        }

        bool wasInMatch = isInMatch;
        HiveGame previousGame = CurrentGame;
        string previousServer = gameCode;
        gameCode = server;
        HiveGame transitionGame = (HiveGame)Interlocked.Exchange(ref dimensionTransitionGame, (int)HiveGame.Unknown);
        bool startedFromDimensionChange = detectedGame != HiveGame.Unknown && transitionGame == detectedGame;
        Volatile.Write(ref currentGame, (int)detectedGame);
        isInMatch = detectedGame != HiveGame.Unknown;

        if (!isInMatch)
        {
            matchStarted = false;
            ClearRoster();
            return;
        }

        probesRemaining = 0;
        if (!wasInMatch)
            lobbySignalUntil = Environment.TickCount64 + 1500;
        if (firstGamePending)
        {
            firstGamePending = false;
            FirstGameDetected?.Invoke();
        }
        if (!wasInMatch || previousGame != detectedGame || !previousServer.Equals(server, StringComparison.OrdinalIgnoreCase))
        {
            ReplaceSessionCancellation();
            Interlocked.Increment(ref lobbyGeneration);
            ClearRoster();
            rosterCaptureReadyAt = DateTimeOffset.UtcNow + RosterSettleDelay;
            nextRosterPoll = rosterCaptureReadyAt;
            nextFailedStatsRetry = rosterCaptureReadyAt + FailedStatsRetryInterval;
        }

        RefreshRoster();
        if (startedFromDimensionChange)
            MarkMatchStarted();
    }

    private static bool IsHiveConnection()
    {
        string connected = Onix.ConnectionInfo.ConnectedIp ?? "";
        string joined = Onix.ConnectionInfo.JoinedIp ?? "";
        return connected.Contains("hive", StringComparison.OrdinalIgnoreCase) ||
               joined.Contains("hive", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseConnection(string message, out string game)
    {
        game = "";
        Match match = ConnectionResponseRegex().Match(StripFormatting(message));
        if (!match.Success)
            return false;

        return TryParseHiveServerToken(match.Groups["server"].Value, out game);
    }

    private static bool TryParseHiveServerToken(string value, out string game)
    {
        game = StripFormatting(value).Trim().TrimEnd('.', ',', ';', ':').ToUpperInvariant();
        if (game.StartsWith("HUB", StringComparison.Ordinal) || HiveGames.FromServer(game) != HiveGame.Unknown)
            return true;

        game = "";
        return false;
    }

    private static string CleanUsername(string value) => StripFormatting(value).Trim();

    private static string StripFormatting(string value) => FormattingRegex().Replace(value, "");

    private void ReplaceSessionCancellation()
    {
        sessionCancellation.Cancel();
        sessionCancellation.Dispose();
        sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(pluginEjectionToken);
    }

    private void ClearRoster()
    {
        rows.Clear();
        missingPlayers.Clear();
        eliminatedPlayers.Clear();
        teamColorCodes.Clear();
        playerHeads.Clear();
        playerNotifier.Reset();
    }

    private bool ApplyExclusions(string text)
    {
        if (text == appliedExclusions)
            return false;

        excludedUsernames = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        appliedExclusions = text;
        return true;
    }

    private bool IsExcludedUsername(string username) => excludedUsernames.Contains(username);

    private void RemoveExcludedRosterEntry()
    {
        foreach (string excluded in excludedUsernames)
        {
            rows.TryRemove(excluded, out _);
            missingPlayers.TryRemove(excluded, out _);
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        Onix.Events.Session.Tick -= OnTick;
        Onix.Events.Session.DimensionChanged -= OnDimensionChanged;
        Onix.Events.Session.Title.Title -= OnTitleMessage;
        Onix.Events.Session.Title.Subtitle -= OnTitleMessage;
        Onix.Events.Session.Title.ActionBar -= OnTitleMessage;
        Onix.Events.Session.Chat.CommandResponse -= OnCommandResponse;
        Onix.Events.Session.Chat.Receive -= OnChatReceive;
        Onix.Events.Session.Chat.SendCommand -= OnSendCommand;
        playerNotifier.Dispose();
        sessionCancellation.Cancel();
        backgroundTasks.WaitAll(TimeSpan.FromSeconds(5));
        sessionCancellation.Dispose();
    }

    [GeneratedRegex("You are connected to server(?: name)?\\s+(?<server>[A-Z][A-Z0-9-]*)", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionResponseRegex();

    [GeneratedRegex("(?:§|&)[0-9A-FI-PRS-T]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FormattingRegex();
}
