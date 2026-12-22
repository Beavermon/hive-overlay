using OnixRuntime.Api.Inputs;
using OnixRuntime.Api.OnixClient;
using OnixRuntime.Api.OnixClient.Settings;

namespace HiveStatsOverlay;

internal sealed class HiveStatsSettings
{
    public readonly OnixSettingFloat UiScale;
    public readonly OnixSettingFloat Rounding;
    public readonly OnixSettingFloat BackgroundOpacity;
    public readonly OnixSettingFloat BorderOpacity;
    public readonly OnixSettingFloat TableWidth;
    public readonly OnixSettingFloat TableHeight;
    public readonly OnixSettingBool NickDetection;
    public readonly ExcludedPlayersSetting ExcludedUsername;
    public readonly OnixSettingBool DetectTeamColors;
    public readonly OnixSettingBool HoldToShow;
    public readonly OnixSettingKeybind ViewOverlayKey;
    public readonly OnixSettingBool RenderDummyTable;
    public readonly OnixSettingBool ShowPlayerHeads;
    public readonly OnixSettingBool TextShadow;
    public readonly OnixSettingBool EnableNotification;
    private readonly OnixSettingFloat notifierFkdr;
    private readonly OnixSettingFloat notifierWinRate;
    private readonly OnixSettingInt notifierLevel;
    private readonly OnixSettingFloat notifierKdr;
    private readonly OnixSettingFloat sgNotifierKdr;
    private readonly OnixSettingInt sgNotifierLevel;
    private readonly Dictionary<HiveGame, GameDisplaySettings> games = [];

    public event Action<string>? ExcludedUsernameChanged;

    public HiveStatsSettings(OnixModule module)
    {
        ViewOverlayKey = new OnixSettingKeybind(module, "View Overlay", "toggle_overlay_key", InputKey.Type.Tab, "Hold or press this key to show the overlay.");
        HoldToShow = new OnixSettingBool(module, "Hold to Show Overlay", "hold_to_show_overlay", false,
            "Show the overlay only while View Overlay is held. When off, each press shows or hides it.");
        UiScale = new OnixSettingFloat(module, "UI Scale", "ui_scale", 1f, 0.5f, 2.5f);
        Rounding = new OnixSettingFloat(module, "Rounding", "rounding", 4f, 0f, 16f);
        BackgroundOpacity = new OnixSettingFloat(module, "Background Opacity", "background_opacity", 0.94f, 0f, 1f);
        BorderOpacity = new OnixSettingFloat(module, "Border Opacity", "border_opacity", 0.82f, 0f, 1f);
        new OnixSettingCategory(module, "Layout", "Customize the table dimensions and orientation.", 2, true);
        TableWidth = new OnixSettingFloat(module, "Table Width", "table_width", 1f, 0.25f, 3f, "Adjust horizontal table spacing. Use UI Scale to shrink the full overlay.");
        TableHeight = new OnixSettingFloat(module, "Table Length", "table_length", 1f, 0.25f, 3f, "Adjust vertical table spacing and total length. Use UI Scale to shrink the full overlay.");
        new OnixSettingCategory(module, "Misc", "Other overlay options.", 6, true);
        DetectTeamColors = new OnixSettingBool(module, "Detect Team Colors", "detect_team_colors", true, "Use team colors for player names.");
        NickDetection = new OnixSettingBool(module, "Nick Detection", "nick_detection", true, "Highlights usernames missing from Hive's player registry. This is heuristic and may not be 100% accurate.");
        RenderDummyTable = new OnixSettingBool(module, "Render Dummy Table", "render_dummy_table", false, "Show sample rows anywhere for visual testing, including a probable nick.");
        ShowPlayerHeads = new OnixSettingBool(module, "Show Heads", "show_player_heads", true, "Show player heads next to usernames.");
        TextShadow = new OnixSettingBool(module, "Text Shadow", "text_shadow", true, "Draw a shadow behind overlay text.");
        ExcludedUsername = new ExcludedPlayersSetting(module, (_, setting, _) =>
            ExcludedUsernameChanged?.Invoke(((ExcludedPlayersSetting)setting).ValueText));
        new OnixSettingCategory(module, "Player Notifier", "Alert when a joining player meets any active minimum for BedWars (BW) or Survival Games (SG).", 7, false);
        EnableNotification = new OnixSettingBool(module, "Enable Notifications (BW & SG)", "notifier_show_banner", false);
        const string thresholdDescription = "Set to 0 to ignore this stat.";
        notifierFkdr = new OnixSettingFloat(module, "BW Minimum FKDR", "notifier_fkdr", 5f, 0f, 100f, thresholdDescription);
        notifierWinRate = new OnixSettingFloat(module, "BW Minimum Win Rate (%)", "notifier_win_rate", 50f, 0f, 100f, thresholdDescription);
        notifierLevel = new OnixSettingInt(module, "BW Minimum Level", "notifier_level", 70, 0, 1000,
            "Each prestige adds 100 levels. Set to 0 to ignore level.");
        notifierKdr = new OnixSettingFloat(module, "BW Minimum KDR", "notifier_kdr", 5f, 0f, 100f, thresholdDescription);
        sgNotifierKdr = new OnixSettingFloat(module, "SG Minimum KDR", "sg_notifier_kdr", 5f, 0f, 100f, thresholdDescription);
        sgNotifierLevel = new OnixSettingInt(module, "SG Minimum Level", "sg_notifier_level", 70, 0, 1000, thresholdDescription);

        AddGame(module, HiveGame.BedWars, "bed", PlayerSortMode.Wins,
            [(PlayerSortMode.Wins, "Wins"), (PlayerSortMode.Fkdr, "FKDR"), (PlayerSortMode.Kdr, "KD"), (PlayerSortMode.WinRate, "Winrate"), (PlayerSortMode.Level, "Level"), (PlayerSortMode.Name, "Name")],
            [(StatColumn.Fkdr, "FKDR"), (StatColumn.Kdr, "KD"), (StatColumn.WinRate, "Winrate"), (StatColumn.Level, "Level"), (StatColumn.Beds, "Beds"), (StatColumn.GamesPlayed, "Games Played")]);
        AddGame(module, HiveGame.SkyWars, "sky", PlayerSortMode.Wins,
            [(PlayerSortMode.Fkdr, "FKDR"), (PlayerSortMode.Kdr, "KDR"), (PlayerSortMode.WinRate, "Winrate"), (PlayerSortMode.Wins, "Wins"), (PlayerSortMode.GamesPlayed, "Games Played"), (PlayerSortMode.Level, "Level"), (PlayerSortMode.Name, "Name")],
            [(StatColumn.Wins, "Wins"), (StatColumn.Losses, "Losses"), (StatColumn.WinRate, "Winrate"), (StatColumn.GamesPlayed, "Games Played"), (StatColumn.Level, "Level"), (StatColumn.Kdr, "KDR"), (StatColumn.Fkdr, "FKDR")]);
        AddGame(module, HiveGame.MurderMystery, "murder", PlayerSortMode.Wins,
            [(PlayerSortMode.Wins, "Wins"), (PlayerSortMode.WinRate, "Winrate"), (PlayerSortMode.GamesPlayed, "Games Played"), (PlayerSortMode.Level, "Level"), (PlayerSortMode.Murders, "Murders"), (PlayerSortMode.Deaths, "Deaths"), (PlayerSortMode.Edr, "EDR"), (PlayerSortMode.CoinsPerGame, "CPG"), (PlayerSortMode.Coins, "Coins"), (PlayerSortMode.MurdererEliminations, "Murder Eliminations"), (PlayerSortMode.Name, "Name")],
            [(StatColumn.Wins, "Wins"), (StatColumn.Losses, "Losses"), (StatColumn.WinRate, "Winrate"), (StatColumn.GamesPlayed, "Games Played"), (StatColumn.Level, "Level"), (StatColumn.Murders, "Murders"), (StatColumn.Deaths, "Deaths"), (StatColumn.Edr, "EDR"), (StatColumn.CoinsPerGame, "CPG"), (StatColumn.Coins, "Coins"), (StatColumn.MurdererEliminations, "Murder Eliminations")],
            [StatColumn.Deaths, StatColumn.Edr, StatColumn.CoinsPerGame, StatColumn.MurdererEliminations]);
        AddGame(module, HiveGame.HideAndSeek, "hide", PlayerSortMode.Wins,
            [(PlayerSortMode.Wins, "Wins"), (PlayerSortMode.WinRate, "Winrate"), (PlayerSortMode.GamesPlayed, "Games Played"), (PlayerSortMode.Level, "Level"), (PlayerSortMode.HiderKills, "Hiders Killed"), (PlayerSortMode.Name, "Name")],
            [(StatColumn.Wins, "Wins"), (StatColumn.Losses, "Losses"), (StatColumn.WinRate, "Winrate"), (StatColumn.GamesPlayed, "Games Played"), (StatColumn.Level, "Level"), (StatColumn.HiderKills, "Hiders Killed")]);
        AddGame(module, HiveGame.SurvivalGames, "sg", PlayerSortMode.Wins,
            [(PlayerSortMode.Kdr, "KDR"), (PlayerSortMode.WinRate, "Winrate"), (PlayerSortMode.Wins, "Wins"), (PlayerSortMode.GamesPlayed, "Games Played"), (PlayerSortMode.Level, "Level"), (PlayerSortMode.Name, "Name")],
            [(StatColumn.Wins, "Wins"), (StatColumn.Losses, "Losses"), (StatColumn.WinRate, "Winrate"), (StatColumn.GamesPlayed, "Games Played"), (StatColumn.Level, "Level"), (StatColumn.Kdr, "KDR")]);
        AddGame(module, HiveGame.Bridge, "bridge", PlayerSortMode.Wins,
            [(PlayerSortMode.Wins, "Wins"), (PlayerSortMode.WinRate, "Winrate"), (PlayerSortMode.GamesPlayed, "Games Played"), (PlayerSortMode.Level, "Level"), (PlayerSortMode.Kdr, "KDR"), (PlayerSortMode.Goals, "Goals"), (PlayerSortMode.Name, "Name")],
            [(StatColumn.Wins, "Wins"), (StatColumn.Losses, "Losses"), (StatColumn.WinRate, "Winrate"), (StatColumn.GamesPlayed, "Games Played"), (StatColumn.Level, "Level"), (StatColumn.Kdr, "KDR"), (StatColumn.Goals, "Goals")]);
        AddGame(module, HiveGame.CaptureTheFlag, "ctf", PlayerSortMode.Wins,
            [(PlayerSortMode.Wins, "Wins"), (PlayerSortMode.WinRate, "Winrate"), (PlayerSortMode.GamesPlayed, "Games Played"), (PlayerSortMode.Level, "Level"), (PlayerSortMode.Kdr, "KDR"), (PlayerSortMode.FlagsCaptured, "Flags"), (PlayerSortMode.Name, "Name")],
            [(StatColumn.Wins, "Wins"), (StatColumn.Losses, "Losses"), (StatColumn.WinRate, "Winrate"), (StatColumn.GamesPlayed, "Games Played"), (StatColumn.Level, "Level"), (StatColumn.Kdr, "KDR"), (StatColumn.FlagsCaptured, "Flags")]);
    }

    public PlayerNotificationThresholds GetNotificationThresholds(HiveGame game) => game switch
    {
        HiveGame.BedWars => new(notifierFkdr.Value, notifierWinRate.Value, notifierLevel.Value, notifierKdr.Value),
        HiveGame.SurvivalGames => new(0, 0, sgNotifierLevel.Value, sgNotifierKdr.Value),
        _ => default
    };

    private void AddGame(
        OnixModule module,
        HiveGame game,
        string key,
        PlayerSortMode defaultSort,
        (PlayerSortMode Mode, string Label)[] sortEntries,
        (StatColumn Column, string Label)[] columns,
        StatColumn[]? disabledByDefault = null)
    {
        new OnixSettingCategory(module, game.Title(), "", columns.Length + 1, false);
        string sortKey = game == HiveGame.BedWars ? "sort_by" : $"{key}_sort_by";
        OnixSettingEnum sort = new(module, "Sort By", sortKey, (int)defaultSort, Entries(sortEntries));
        List<(StatColumn Column, string Label, OnixSettingBool Toggle)> toggles = new(columns.Length);
        foreach ((StatColumn column, string label) in columns)
        {
            OnixSettingBool toggle = new(module, $"Show {label}", SettingKey(game, key, column), disabledByDefault?.Contains(column) != true);
            toggles.Add((column, label, toggle));
        }
        games[game] = new GameDisplaySettings(sort, toggles);
    }

    private static string ColumnKey(StatColumn column) => column switch
    {
        StatColumn.WinRate => "winrate",
        StatColumn.GamesPlayed => "games_played",
        StatColumn.CoinsPerGame => "cpg",
        StatColumn.MurdererEliminations => "murder_eliminations",
        StatColumn.HiderKills => "hider_kills",
        StatColumn.FlagsCaptured => "flags_captured",
        _ => column.ToString().ToLowerInvariant()
    };

    private static string SettingKey(HiveGame game, string key, StatColumn column)
    {
        if (game != HiveGame.BedWars)
            return $"{key}_show_{ColumnKey(column)}";
        return column switch
        {
            StatColumn.Fkdr => "show_fkdr",
            StatColumn.Kdr => "show_kd",
            StatColumn.WinRate => "show_wr",
            StatColumn.Level => "show_level",
            StatColumn.Beds => "show_beds",
            StatColumn.GamesPlayed => "show_games_played",
            _ => $"show_{ColumnKey(column)}"
        };
    }

    private static OnixSettingEnum.EnumEntries Entries<T>((T Value, string Label)[] values) where T : Enum =>
        new(values.Select(value => new OnixSettingEnum.EnumEntry(Convert.ToInt32(value.Value), value.Label)).ToList());

    public GameDisplaySettings ForGame(HiveGame game) => games.TryGetValue(game, out GameDisplaySettings? value) ? value : games[HiveGame.BedWars];
}

internal sealed record GameDisplaySettings(
    OnixSettingEnum SortSetting,
    IReadOnlyList<(StatColumn Column, string Label, OnixSettingBool Toggle)> Columns)
{
    public PlayerSortMode Sort => (PlayerSortMode)SortSetting.Value;
}
