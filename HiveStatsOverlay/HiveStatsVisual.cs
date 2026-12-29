using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OnixRuntime.Api;
using OnixRuntime.Api.Inputs;
using OnixRuntime.Api.Maths;
using OnixRuntime.Api.OnixClient;
using OnixRuntime.Api.Rendering;
using OnixRuntime.Api.Utils;

namespace HiveStatsOverlay;

internal sealed class HiveStatsVisual : IDisposable
{
    private const float CellPadding = 1.25f;
    private const float PlayerRowPadding = 0.75f;
    private const float TextScale = 0.75f;
    private const float TitleTextScale = 0.9f;
    private const float BaseScale = 1.5f;
    private const float TitleGap = 3f;
    private const float PlayerHeadSize = 9f;
    private const float PlayerHeadGap = 1.25f;
    private const float PlayerHeadBorderGap = 0.6f;
    private const int SkinFacePixels = 8;

    private static readonly ColorF Text = new(255, 255, 255, 255);
    private static readonly ColorF Gray = new(160, 160, 160, 255);
    private static readonly ColorF DarkBlue = new(38, 93, 255, 255);
    private static readonly ColorF Red = new(255, 102, 102, 255);
    private static readonly ColorF Green = new(76, 217, 100, 255);
    private static readonly ColorF Gold = new(255, 183, 77, 255);
    private static readonly ColorF Magenta = new(213, 128, 255, 255);
    private static readonly ColorF Aqua = new(77, 208, 225, 255);
    private static readonly ColorF Yellow = new(255, 213, 79, 255);
    private static readonly ColorF LightGray = new(192, 192, 192, 255);
    private static readonly ColorF TextShadow = new(0, 0, 0, 210);
    private static readonly ColorF HeadShadow = new(0, 0, 0, 230);
    private static readonly IReadOnlyDictionary<char, ColorF> TeamColors = new Dictionary<char, ColorF>
    {
        ['0'] = new(0, 0, 0, 255), ['1'] = new(0, 0, 170, 255), ['2'] = new(0, 170, 0, 255),
        ['3'] = new(0, 170, 170, 255), ['4'] = new(170, 0, 0, 255), ['5'] = new(170, 0, 170, 255),
        ['6'] = new(255, 170, 0, 255), ['7'] = new(170, 170, 170, 255), ['8'] = new(85, 85, 85, 255),
        ['9'] = new(85, 85, 255, 255), ['a'] = new(85, 255, 85, 255), ['b'] = new(85, 255, 255, 255),
        ['c'] = new(255, 85, 85, 255), ['d'] = new(255, 85, 255, 255), ['e'] = new(255, 255, 85, 255),
        ['f'] = new(255, 255, 255, 255), ['p'] = new(82, 255, 25, 255), ['s'] = new(246, 140, 10, 255),
        ['i'] = new(211, 96, 255, 255), ['j'] = new(84, 255, 255, 255)
    };
    private static readonly IReadOnlyList<OverlayRow> DummyRows = [
        Dummy("BeavermonE", 100, 5, 1200, 1080, 12000, 800, 8400, 2600),
        Dummy("beavermon2", 80, 4, 900, 720, 5200, 650, 3000, 1400),
        Dummy("beaverbum3", 50, 3, 600, 360, 2100, 600, 1200, 700),
        Dummy("bubububbubu", 30, 2, 300, 135, 700, 350, 420, 210),
        Dummy("beaver5", 25, 1, 180, 63, 300, 180, 180, 90),
        Dummy("beaver6", 20, 0, 100, 25, 120, 100, 60, 40),
        Dummy("beavermon7", 10, 0, 50, 8, 40, 50, 18, 12),
        Dummy("beavereight", PlayerStatsStatus.NoData),
        Dummy("Nick", PlayerStatsStatus.Nicked)
    ];

    private readonly OnixRuntime.Plugin.OnixPluginSaveManager saveManager;
    private readonly HudEditorModule module;
    private readonly HiveStatsSettings settings;
    private readonly string playerHeadTextureDirectory;
    private readonly Dictionary<string, UploadedPlayerHead> uploadedPlayerHeads = new(StringComparer.OrdinalIgnoreCase);
    private HiveSessionController? session;
    private TexturePath? steveSkin;
    private long retrySteveHeadAt = long.MinValue;
    private volatile InputKey.Type pressedViewKey;
    private volatile bool overlayVisible = true;

    public HiveStatsVisual(OnixRuntime.Plugin.OnixPluginSaveManager saveManager, HiveStatsSettings settings, string pluginPersistentDataPath)
    {
        this.saveManager = saveManager;
        this.settings = settings;
        playerHeadTextureDirectory = Path.Combine(pluginPersistentDataPath, "player-heads");
        module = new HudEditorModule();
        saveManager.TrackModule(module);
        module.Enabled = false;
        Onix.Events.Rendering.HudRender += Render;
        Onix.Events.Input.Input += OnInput;
        Onix.Events.Input.InputReset += ResetViewKey;
        Onix.Events.Session.SessionJoined += ResetVisibility;
    }

    public void SetSession(HiveSessionController? activeSession)
    {
        ResetVisibility();
        Volatile.Write(ref session, activeSession);
        module.Enabled = activeSession is not null;
    }

    private void ResetVisibility()
    {
        ResetViewKey();
        overlayVisible = true;
    }

    private bool OnInput(InputKey key, bool isDown)
    {
        if (!isDown && key == pressedViewKey)
            ResetViewKey();
        if (isDown && Volatile.Read(ref session) is not null &&
            key != InputKey.None && key != pressedViewKey && key == settings.ViewOverlayKey.Value)
        {
            pressedViewKey = key.Value;
            if (!settings.HoldToShow.Value)
                overlayVisible = !overlayVisible;
        }

        return false;
    }

    private void ResetViewKey() => pressedViewKey = InputKey.None.Value;

    private void Render(RendererCommon2D gfx, float _)
    {
        HiveSessionController? activeSession = Volatile.Read(ref session);
        if (activeSession is null)
            return;

        bool renderDummy = settings.RenderDummyTable.Value;
        InputKey.Type pressed = pressedViewKey;
        bool isVisible = settings.HoldToShow.Value
            ? pressed != InputKey.None.Value && settings.ViewOverlayKey.Value == pressed
            : overlayVisible;
        bool renderTable = isVisible && (renderDummy || activeSession.IsInMatch);
        var joinBanner = settings.EnableNotification.Value ? activeSession.GetActivePlayerNotice() : null;
        if (!renderTable && joinBanner is null)
            return;

        using var hudTransform = gfx.PushTransformation(TransformationMatrix.Identity(), multiplyPrevious: false);

        HiveGame game = activeSession.CurrentGame;
        if (game == HiveGame.Unknown)
            game = HiveGame.BedWars;
        IReadOnlyList<OverlayRow> rows = renderTable
            ? SortRows(renderDummy ? DummyRows : activeSession.Snapshot(), game, activeSession.LocalUsername)
            : [];
        bool showHeads = renderTable && settings.ShowPlayerHeads.Value;
        string? bannerPlayer = joinBanner?.Notice.Username;
        PlayerHeadImage? bannerHead = bannerPlayer is null ? null : activeSession.GetPlayerHead(bannerPlayer);
        if (showHeads || bannerPlayer is not null || uploadedPlayerHeads.Count > 0)
            PreparePlayerHeadTextures(gfx, showHeads ? rows : [], bannerPlayer, bannerHead);
        if (renderTable)
            RenderTable(gfx, game, rows, renderDummy, showHeads);
        if (joinBanner is { } banner)
        {
            TexturePath? head = uploadedPlayerHeads.TryGetValue(banner.Notice.Username, out UploadedPlayerHead? uploaded)
                ? uploaded.Path
                : steveSkin ??= LoadSteveHead();
            DrawJoinBanner(gfx, banner.Notice.Message, head, banner.Visibility);
        }
    }

    private void RenderTable(RendererCommon2D gfx, HiveGame game, IReadOnlyList<OverlayRow> rows, bool renderDummy, bool showHeads)
    {
        float scale = settings.UiScale.Value * BaseScale;
        TexturePath? dummySkin = renderDummy && showHeads ? steveSkin ??= LoadSteveHead() : null;
        List<TableColumn> columns = GetColumns(game);
        float tableTextHeight = gfx.MeasureText("Ag", TextScale * scale).Y;
        float lineWidth = Math.Max(scale, 1f);
        float tableHeightScale = settings.TableHeight.Value;
        float paddingScale = scale * Math.Min(tableHeightScale, 1f);
        float textHeight = tableTextHeight * Math.Max(tableHeightScale, 1f);
        float headerHeight = textHeight + CellPadding * paddingScale * 2 + lineWidth;
        float rowContentHeight = Math.Max(textHeight, showHeads ? PlayerHeadSize * scale : 0f);
        float rowHeight = rowContentHeight + PlayerRowPadding * paddingScale * 2 + lineWidth;
        float headInset = showHeads ? PlayerHeadBorderGap * scale : scale;
        float headSize = 0f;
        float pixelsPerUnit = Onix.Gui.GuiScale;
        if (!float.IsFinite(pixelsPerUnit) || pixelsPerUnit <= 0f)
            pixelsPerUnit = 1f;
        if (showHeads)
        {
            float desiredHeadPixels = (rowHeight - lineWidth - headInset * 2) * pixelsPerUnit;
            lineWidth = Math.Max(1f, MathF.Round(lineWidth * pixelsPerUnit)) / pixelsPerUnit;
            headInset = Math.Max(1f, MathF.Round(headInset * pixelsPerUnit)) / pixelsPerUnit;
            float minimumHeadPixels = (tableTextHeight - headInset * 2) * pixelsPerUnit;
            float faceScale = Math.Max(1f, Math.Max(
                MathF.Round(desiredHeadPixels / SkinFacePixels),
                MathF.Ceiling(minimumHeadPixels / SkinFacePixels)));
            headSize = faceScale * SkinFacePixels / pixelsPerUnit;
            headInset += 2f / pixelsPerUnit;
            rowHeight = headSize + headInset * 2 + lineWidth;
            headerHeight = MathF.Round(headerHeight * pixelsPerUnit) / pixelsPerUnit;
        }
        float nameOffset = showHeads ? headInset + headSize + PlayerHeadGap * scale : 0f;
        string gameTitle = game.Title();
        const string modeTitle = "all-time stats";
        float titleScale = TitleTextScale * scale;
        Vec2 titleSize = gfx.MeasureText(gameTitle, titleScale);
        Vec2 modeSize = gfx.MeasureText(modeTitle, titleScale);
        float titleWidth = titleSize.X + TitleGap * scale + modeSize.X;
        float titleHeight = Math.Max(titleSize.Y, modeSize.Y) * Math.Max(tableHeightScale, 1f)
            + 2 * CellPadding * paddingScale + lineWidth;
        float headShadowOffset = Math.Max(1f, MathF.Round(0.65f * scale * pixelsPerUnit)) / pixelsPerUnit;
        float textShadowOffset = settings.TextShadow.Value ? headShadowOffset : 0f;
        float[] columnEdges = MeasureColumnEdges(gfx, columns, rows, scale, lineWidth, nameOffset, textShadowOffset);
        float extraWidth = titleWidth + 2 * (CellPadding * scale + lineWidth) - (columnEdges[^1] + lineWidth);
        if (extraWidth > 0f)
            for (int index = 1; index < columnEdges.Length; index++)
                columnEdges[index] += extraWidth;
        float tableWidth = columnEdges[^1] + lineWidth;
        float height = titleHeight + headerHeight + rows.Count * rowHeight + lineWidth;
        Rect area = module.GetTableArea(new Vec2(tableWidth, height));
        ColorF background = new(15, 15, 15, Alpha(settings.BackgroundOpacity.Value));
        ColorF grid = new(79, 79, 89, Alpha(settings.BorderOpacity.Value));
        float rounding = settings.Rounding.Value * scale;
        gfx.FillRoundedRectangle(area, background, rounding);

        float titleY = area.Y + (titleHeight - titleSize.Y) / 2;
        float titleX = area.X + (tableWidth - titleWidth) / 2;
        float tableLeft = area.X;
        float tableTop = area.Y + titleHeight;
        if (showHeads)
        {
            tableLeft = MathF.Round(tableLeft * pixelsPerUnit) / pixelsPerUnit;
            tableTop = MathF.Round(tableTop * pixelsPerUnit) / pixelsPerUnit;
        }
        FontShadowType previousShadow = gfx.FontShadowType;
        gfx.FontShadowType = FontShadowType.NoShadow;
        try
        {
            DrawShadowedText(gfx, titleX, titleY, Gold, gameTitle, titleScale, textShadowOffset);
            DrawShadowedText(gfx, titleX + titleSize.X + TitleGap * scale, area.Y + (titleHeight - modeSize.Y) / 2,
                LightGray, modeTitle, titleScale, textShadowOffset);
            DrawBorder(gfx, tableLeft, area.Y, tableLeft + tableWidth, tableTop, scale, grid);
            DrawPane(gfx, columns, columnEdges, rows, tableLeft, tableTop, headerHeight, rowHeight,
                scale, lineWidth, headInset, headSize, nameOffset, grid, dummySkin,
                textShadowOffset, headShadowOffset);
        }
        finally
        {
            gfx.FontShadowType = previousShadow;
        }
    }

    private void DrawJoinBanner(RendererCommon2D gfx, string message, TexturePath? head, float visibility)
    {
        const float margin = 3f;
        const float horizontalPadding = 6f;
        const float verticalPadding = 3f;
        const float headSize = 18f;
        const float headGap = 6f;
        const float shadowOffset = 0.75f;
        float headWidth = head is null ? 0f : headSize + headGap;
        float textWidth = Math.Min(460f, gfx.Width - (margin + horizontalPadding) * 2f - headWidth);
        if (visibility <= 0f || textWidth <= 0f)
            return;

        float scale = Math.Min(1.5f, textWidth / gfx.MeasureText(message, 1f).X);
        Vec2 textSize = gfx.MeasureText(message, scale);
        float width = headWidth + textSize.X + horizontalPadding * 2f;
        float height = Math.Max(head is null ? 0f : headSize, textSize.Y) + verticalPadding * 2f;
        float left = (gfx.Width - width) / 2f;
        float top = margin - (1f - visibility) * (height + margin + shadowOffset);
        float centerY = top + height / 2f;
        float contentLeft = left + horizontalPadding;

        using var opacity = gfx.PushOpacity(visibility);
        gfx.FillRoundedRectangle(Rect.FromSize(left, top, width, height), new ColorF(0, 0, 0, 80), 5f);
        if (head is not null)
            DrawShadowedHead(gfx, Rect.FromSize(contentLeft, centerY - headSize / 2f, headSize, headSize), head, shadowOffset);

        FontShadowType previousShadow = gfx.FontShadowType;
        gfx.FontShadowType = FontShadowType.NoShadow;
        try
        {
            DrawShadowedText(gfx, contentLeft + headWidth, centerY - textSize.Y / 2f, Text, message, scale, shadowOffset);
        }
        finally
        {
            gfx.FontShadowType = previousShadow;
        }
    }

    private void DrawPane(
        RendererCommon2D gfx,
        IReadOnlyList<TableColumn> columns,
        float[] columnEdges,
        IReadOnlyList<OverlayRow> rows,
        float left,
        float top,
        float headerHeight,
        float rowHeight,
        float scale,
        float lineWidth,
        float headInset,
        float headSize,
        float nameOffset,
        ColorF grid,
        TexturePath? dummySkin,
        float textShadowOffset,
        float headShadowOffset
    )
    {
        float right = left + columnEdges[^1] + lineWidth;
        float bottom = top + headerHeight + rows.Count * rowHeight + lineWidth;
        float backgroundOpacity = settings.BackgroundOpacity.Value;
        ColorF header = new(48, 48, 51, Alpha(backgroundOpacity));
        ColorF alternateRow = new(35, 35, 37, Alpha(backgroundOpacity * 235f / 255f));
        ColorF nickRow = new(78, 52, 21, Alpha(backgroundOpacity * 235f / 255f));
        gfx.FillRectangle(new Rect(left, top, right, top + headerHeight), header);
        for (int index = 0; index < rows.Count; index++)
        {
            ColorF? background = IsProbableNick(rows[index]) ? nickRow : (index & 1) == 1 ? alternateRow : null;
            if (background is { } color)
            {
                float rowTop = top + headerHeight + index * rowHeight;
                gfx.FillRectangle(new Rect(left, rowTop, right, rowTop + rowHeight), color);
            }
        }

        DrawGrid(gfx, columnEdges, left, top, right, bottom, rows.Count, headerHeight, rowHeight, lineWidth, grid);
        DrawColumns(gfx, columns, columnEdges, left, top, headerHeight, scale,
            lineWidth, headInset, headSize, nameOffset, textShadowOffset, headShadowOffset, null);
        for (int index = 0; index < rows.Count; index++)
        {
            float rowTop = top + headerHeight + index * rowHeight;
            DrawColumns(gfx, columns, columnEdges, left, rowTop, rowHeight, scale,
                lineWidth, headInset, headSize, nameOffset, textShadowOffset, headShadowOffset, rows[index], dummySkin);
        }
    }

    private List<TableColumn> GetColumns(HiveGame game)
    {
        List<TableColumn> columns = [new("Player", StatColumn.Player)];
        GameDisplaySettings display = settings.ForGame(game);
        foreach (var (column, label, toggle) in display.Columns)
        {
            if (!toggle.Value)
                continue;

            string header = column switch
            {
                StatColumn.GamesPlayed => "Games",
                StatColumn.MurdererEliminations => "Murder Elims",
                _ => label
            };
            columns.Add(new(header, column));
        }
        return columns;
    }

    private float[] MeasureColumnEdges(RendererCommon2D gfx, IReadOnlyList<TableColumn> columns,
        IReadOnlyList<OverlayRow> rows, float scale, float lineWidth, float nameOffset, float textShadowOffset)
    {
        float[] edges = new float[columns.Count + 1];
        float textScale = TextScale * scale;
        float padding = Math.Max(CellPadding * scale * settings.TableWidth.Value, textShadowOffset);
        for (int i = 0; i < columns.Count; i++)
        {
            TableColumn column = columns[i];
            float contentWidth = gfx.MeasureText(column.Header, textScale).X;
            bool isPlayerColumn = column.Kind == StatColumn.Player;
            foreach (OverlayRow row in rows)
            {
                float rowWidth = gfx.MeasureText(GetValue(column.Kind, row), textScale).X;
                if (isPlayerColumn)
                    rowWidth += nameOffset;
                contentWidth = Math.Max(contentWidth, rowWidth);
            }
            edges[i + 1] = edges[i] + lineWidth + contentWidth + padding * 2;
        }
        return edges;
    }

    private void DrawColumns(RendererCommon2D gfx, IReadOnlyList<TableColumn> columns, float[] columnEdges,
        float left, float rowTop, float rowHeight, float scale, float lineWidth,
        float headInset, float headSize, float nameOffset, float textShadowOffset, float headShadowOffset,
        OverlayRow? row, TexturePath? dummySkin = null)
    {
        float interiorTop = rowTop + lineWidth;
        for (int index = 0; index < columns.Count; index++)
        {
            TableColumn column = columns[index];
            string value = row is null ? column.Header : GetValue(column.Kind, row);
            ColorF color = row is null ? Text : GetColor(column.Kind, row);
            Vec2 textSize = gfx.MeasureText(value, TextScale * scale);
            float cellTextLeft = left + columnEdges[index] + lineWidth;
            float cellTextRight = left + columnEdges[index + 1];
            bool isPlayerColumn = column.Kind == StatColumn.Player;
            float textLeft = cellTextLeft + (isPlayerColumn && row is not null ? nameOffset : 0f);
            float textX = textLeft + (cellTextRight - textLeft - textSize.X) / 2;
            float y = interiorTop + (rowHeight - lineWidth - textSize.Y) / 2;
            if (headSize > 0f && row is not null && isPlayerColumn)
            {
                float headX = cellTextLeft + headInset;
                float headY = interiorTop + headInset;
                Rect headArea = new(headX, headY, headX + headSize, headY + headSize);
                if (dummySkin is not null)
                    DrawShadowedHead(gfx, headArea, dummySkin, headShadowOffset);
                else if (row.PlayerHead is not null && uploadedPlayerHeads.TryGetValue(row.Username, out UploadedPlayerHead? head))
                    DrawShadowedHead(gfx, headArea, head.Path, headShadowOffset);
            }
            DrawShadowedText(gfx, textX, y, color, value, TextScale * scale, textShadowOffset);
        }
    }

    private static void DrawShadowedText(RendererCommon2D gfx, float x, float y, ColorF color, string text,
        float scale, float offset)
    {
        if (offset > 0f)
            gfx.RenderText(new Vec2(x + offset, y + offset), TextShadow, text, scale);
        gfx.RenderText(new Vec2(x, y), color, text, scale);
    }

    private static void DrawShadowedHead(RendererCommon2D gfx, Rect area, TexturePath texture, float offset)
    {
        gfx.RenderTexture(OffsetShadow(area, offset), texture, HeadShadow);
        gfx.RenderTexture(area, texture, 1f);
    }

    private static Rect OffsetShadow(Rect area, float offset) =>
        new(area.X + offset, area.Y + offset, area.BottomRight.X + offset, area.BottomRight.Y + offset);

    private TexturePath? LoadSteveHead()
    {
        long now = Environment.TickCount64;
        if (now < retrySteveHeadAt)
            return null;
        retrySteveHeadAt = now + 5000;

        try
        {
            using TexturePath skinPath = TexturePath.Game("textures/entity/steve");
            byte[]? skin = Onix.Game.PackManager?.LoadContentOrNull(skinPath, [".png"]);
            if (skin is null || HiveSessionController.CropPlayerHead(new RawImageData(skin), "steve") is not { } head)
                return null;

            TexturePath path = SaveHeadTexture("dummy-steve", head);
            retrySteveHeadAt = long.MinValue;
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    private TexturePath SaveHeadTexture(string textureName, PlayerHeadImage head)
    {
        Directory.CreateDirectory(playerHeadTextureDirectory);
        string imagePath = Path.Combine(playerHeadTextureDirectory, $"{textureName}.png");
        new RawImageData(head.Pixels, 16, 16).SavePng(imagePath);
        return TexturePath.PersistentData($"player-heads/{textureName}.png");
    }

    private void PreparePlayerHeadTextures(RendererCommon2D gfx, IReadOnlyList<OverlayRow> rows, string? bannerPlayer,
        PlayerHeadImage? bannerHead)
    {
        HashSet<string> activeNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (OverlayRow row in rows)
        {
            if (row.PlayerHead is not { } playerHead)
                continue;

            activeNames.Add(row.Username);
            PreparePlayerHeadTexture(gfx, row.Username, playerHead);
        }
        if (bannerPlayer is not null)
        {
            activeNames.Add(bannerPlayer);
            if (bannerHead is not null)
                PreparePlayerHeadTexture(gfx, bannerPlayer, bannerHead);
        }

        foreach (string username in uploadedPlayerHeads.Keys.Where(name => !activeNames.Contains(name)).ToArray())
        {
            gfx.UnloadTexture(uploadedPlayerHeads[username].Path);
            uploadedPlayerHeads.Remove(username);
        }
    }

    private void PreparePlayerHeadTexture(RendererCommon2D gfx, string username, PlayerHeadImage playerHead)
    {
        if (uploadedPlayerHeads.TryGetValue(username, out UploadedPlayerHead? existing))
        {
            if (existing.SkinId.Equals(playerHead.SkinId, StringComparison.Ordinal))
                return;

            gfx.UnloadTexture(existing.Path);
        }

        string textureName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username.ToLowerInvariant())));
        TexturePath path = SaveHeadTexture(textureName, playerHead);
        uploadedPlayerHeads[username] = new UploadedPlayerHead(playerHead.SkinId, path);
    }

    private string GetValue(StatColumn kind, OverlayRow row) => kind switch
    {
        StatColumn.Player => row.Username,
        StatColumn.Wins => Count(row.Stats, stats => stats.Victories),
        StatColumn.Losses => Count(row.Stats, stats => stats.Losses),
        StatColumn.WinRate => Metric(row.Stats, stats => stats.WinRate, "0") + (HasNumericStats(row.Stats) ? "%" : ""),
        StatColumn.GamesPlayed => Count(row.Stats, stats => stats.Played),
        StatColumn.Kdr => Metric(row.Stats, stats => stats.Kdr, "0.00"),
        StatColumn.Fkdr => Metric(row.Stats, stats => stats.EstimatedFkdr, "0.00"),
        StatColumn.Level => LevelText(row.Stats),
        StatColumn.Beds => Count(row.Stats, stats => stats.BedsDestroyed),
        StatColumn.Murders => Count(row.Stats, stats => stats.Murders),
        StatColumn.Deaths => Count(row.Stats, stats => stats.Deaths),
        StatColumn.Edr => Metric(row.Stats, stats => stats.Edr, "0.00"),
        StatColumn.CoinsPerGame => Metric(row.Stats, stats => stats.CoinsPerGame, "0.00"),
        StatColumn.Coins => Count(row.Stats, stats => stats.Coins),
        StatColumn.MurdererEliminations => Count(row.Stats, stats => stats.MurdererEliminations),
        StatColumn.HiderKills => Count(row.Stats, stats => stats.HiderKills),
        StatColumn.Goals => Count(row.Stats, stats => stats.Goals),
        StatColumn.FlagsCaptured => Count(row.Stats, stats => stats.FlagsCaptured),
        _ => ""
    };

    private ColorF GetColor(StatColumn kind, OverlayRow row)
    {
        if (kind == StatColumn.Player)
        {
            if (row.TeamColorCode is { } code && TeamColors.TryGetValue(code, out ColorF teamColor))
                return teamColor;
            return IsProbableNick(row) ? Gold : Text;
        }
        if (row.Stats.Status != PlayerStatsStatus.Ready)
            return Text;
        return kind switch
        {
            StatColumn.Fkdr => RatioColor(row.Stats.EstimatedFkdr),
            StatColumn.Kdr => RatioColor(row.Stats.Kdr),
            StatColumn.Edr => RatioColor(row.Stats.Edr),
            StatColumn.CoinsPerGame => RatioColor(row.Stats.CoinsPerGame),
            StatColumn.WinRate => WinRateColor(row.Stats.WinRate),
            StatColumn.Level => LevelColor(row.Stats.Level),
            StatColumn.Beds => BedsColor(row.Stats.BedsDestroyed),
            _ => Text
        };
    }

    private IReadOnlyList<OverlayRow> SortRows(IReadOnlyList<OverlayRow> rows, HiveGame game, string localName)
    {
        IOrderedEnumerable<OverlayRow> ordered = rows
            .OrderBy(row => localName.Length != 0 && row.Username.Equals(localName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(row => row.Stats.Status == PlayerStatsStatus.Ready ? 0 : 1);
        ordered = settings.ForGame(game).Sort switch
        {
            PlayerSortMode.Fkdr => ordered.ThenByDescending(row => row.Stats.EstimatedFkdr),
            PlayerSortMode.Kdr => ordered.ThenByDescending(row => row.Stats.Kdr),
            PlayerSortMode.WinRate => ordered.ThenByDescending(row => row.Stats.WinRate),
            PlayerSortMode.Level => ordered.ThenByDescending(row => row.Stats.Level),
            PlayerSortMode.Wins => ordered.ThenByDescending(row => row.Stats.Victories),
            PlayerSortMode.GamesPlayed => ordered.ThenByDescending(row => row.Stats.Played),
            PlayerSortMode.Murders => ordered.ThenByDescending(row => row.Stats.Murders),
            PlayerSortMode.Deaths => ordered.ThenByDescending(row => row.Stats.Deaths),
            PlayerSortMode.Edr => ordered.ThenByDescending(row => row.Stats.Edr),
            PlayerSortMode.CoinsPerGame => ordered.ThenByDescending(row => row.Stats.CoinsPerGame),
            PlayerSortMode.Coins => ordered.ThenByDescending(row => row.Stats.Coins),
            PlayerSortMode.MurdererEliminations => ordered.ThenByDescending(row => row.Stats.MurdererEliminations),
            PlayerSortMode.HiderKills => ordered.ThenByDescending(row => row.Stats.HiderKills),
            PlayerSortMode.Goals => ordered.ThenByDescending(row => row.Stats.Goals),
            PlayerSortMode.FlagsCaptured => ordered.ThenByDescending(row => row.Stats.FlagsCaptured),
            _ => ordered
        };
        return ordered.ThenBy(row => row.Username, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void DrawGrid(
        RendererCommon2D gfx,
        float[] columnEdges,
        float left,
        float top,
        float right,
        float bottom,
        int rowCount,
        float headerHeight,
        float rowHeight,
        float lineWidth,
        ColorF grid
    )
    {
        foreach (float edge in columnEdges)
        {
            float lineX = left + edge;
            gfx.FillRectangle(new Rect(lineX, top, lineX + lineWidth, bottom), grid);
        }

        gfx.FillRectangle(new Rect(left, top, right, top + lineWidth), grid);
        gfx.FillRectangle(new Rect(left, top + headerHeight, right, top + headerHeight + lineWidth), grid);
        for (int i = 1; i <= rowCount; i++)
        {
            float lineY = top + headerHeight + i * rowHeight;
            gfx.FillRectangle(new Rect(left, lineY, right, lineY + lineWidth), grid);
        }
    }

    private static void DrawBorder(RendererCommon2D gfx, float left, float top, float right, float bottom, float scale, ColorF grid)
    {
        float lineWidth = Math.Max(scale, 1f);
        gfx.FillRectangle(new Rect(left, top, right, top + lineWidth), grid);
        gfx.FillRectangle(new Rect(left, bottom, right, bottom + lineWidth), grid);
        gfx.FillRectangle(new Rect(left, top, left + lineWidth, bottom), grid);
        gfx.FillRectangle(new Rect(right - lineWidth, top, right, bottom), grid);
    }

    private string LevelText(PlayerStats stats)
    {
        if (!HasNumericStats(stats))
            return StatusText(stats.Status);
        string prestige = stats.Prestige switch
        {
            1 => "[I] ",
            2 => "[II] ",
            3 => "[III] ",
            4 => "[IV] ",
            5 => "[V] ",
            > 5 => $"[{stats.Prestige}] ",
            _ => ""
        };
        return $"{prestige}{stats.Level}";
    }

    private string Metric(PlayerStats stats, Func<PlayerStats, double> selector, string format) =>
        HasNumericStats(stats) ? selector(stats).ToString(format) : StatusText(stats.Status);

    private string Count(PlayerStats stats, Func<PlayerStats, int> selector) =>
        HasNumericStats(stats) ? CompactCount(selector(stats)) : StatusText(stats.Status);

    private static string CompactCount(int value)
    {
        if (value < 1000)
            return value.ToString(CultureInfo.InvariantCulture);
        if (value < 1_000_000)
            return $"{(value / 1000d).ToString("0.#", CultureInfo.InvariantCulture)}k";
        return $"{(value / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture)}m";
    }

    private static bool HasNumericStats(PlayerStats stats) =>
        stats.Status == PlayerStatsStatus.Ready;

    private string StatusText(PlayerStatsStatus status) => status switch
    {
        PlayerStatsStatus.Loading => "...",
        PlayerStatsStatus.NoData or PlayerStatsStatus.Nicked => "n/a",
        PlayerStatsStatus.RateLimited => "429",
        PlayerStatsStatus.Unauthorized => "401",
        PlayerStatsStatus.InvalidResponse => "ERR",
        _ => "OFF"
    };

    private bool IsProbableNick(OverlayRow row) => settings.NickDetection.Value && row.Stats.Status == PlayerStatsStatus.Nicked;

    private static ColorF RatioColor(double value) =>
        value >= 10 ? DarkBlue : value >= 5 ? Red : value >= 3 ? Green : value >= 1.5 ? Gold : Gray;

    private static ColorF WinRateColor(double value) =>
        value >= 90 ? DarkBlue : value >= 80 ? Red : value >= 50 ? Green : value >= 20 ? Gold : Gray;

    private static ColorF LevelColor(int value) =>
        value >= 100 ? DarkBlue : value >= 80 ? Red : value >= 50 ? Green : value >= 30 ? Magenta :
        value >= 25 ? Aqua : value >= 20 ? Yellow : value >= 10 ? Gold : Gray;

    private static ColorF BedsColor(int value) =>
        value >= 5000 ? DarkBlue : value >= 3000 ? Red : value >= 1000 ? Green : value >= 500 ? Magenta :
        value >= 200 ? Aqua : value >= 100 ? Yellow : value >= 50 ? Gold : Gray;

    private static byte Alpha(float opacity) => (byte)Math.Clamp((int)MathF.Round(opacity * 255f), 0, 255);

    private static OverlayRow Dummy(
        string username,
        int level,
        int prestige,
        int played,
        int victories,
        int kills,
        int deaths,
        int finalKills,
        int beds
    ) => new(username, new PlayerStats
    {
        Username = username,
        Level = level,
        Prestige = prestige,
        Played = played,
        Victories = victories,
        Kills = kills,
        Deaths = deaths,
        FinalKills = finalKills,
        BedsDestroyed = beds,
        Murders = finalKills / 3,
        Coins = played * 14,
        MurdererEliminations = victories / 2,
        HiderKills = kills / 4,
        Goals = victories * 3,
        FlagsCaptured = victories / 2,
        Status = PlayerStatsStatus.Ready
    });

    private static OverlayRow Dummy(string username, PlayerStatsStatus status) => new(username, new PlayerStats
    {
        Username = username,
        Status = status
    });

    public void Dispose()
    {
        Onix.Events.Input.Input -= OnInput;
        Onix.Events.Input.InputReset -= ResetViewKey;
        Onix.Events.Session.SessionJoined -= ResetVisibility;
        Onix.Events.Rendering.HudRender -= Render;
        saveManager.UntrackModule(module);
        module.Dispose();
        steveSkin?.Dispose();
    }

    private sealed class TableColumn(string header, StatColumn kind)
    {
        public string Header { get; } = header;
        public StatColumn Kind { get; } = kind;
    }

    private sealed record UploadedPlayerHead(string SkinId, TexturePath Path);

    private sealed class HudEditorModule() : OnixModuleVisual(
        "Hive Stats Overlay",
        "Displays Hive stats of players in your game",
        new Vec2(20, 50),
        VisualAnchor.TopLeft,
        PreviewSize,
        "hive_stats_overlay",
        true)
    {
        private static readonly Vec2 PreviewSize = new(180, 90);

        public override void Load(JsonNode data)
        {
            base.Load(data);
            Size = PreviewSize;
        }

        public Rect GetTableArea(Vec2 size)
        {
            Rect preview = Area;
            float left = preview.X + (preview.Width - size.X) * HorizontalAlignment;
            return Rect.FromSize(new Vec2(left, preview.Y), size);
        }

        private float HorizontalAlignment => ExpandDirection switch
        {
            ModuleExpandDirection.TopLeft or ModuleExpandDirection.BottomLeft or ModuleExpandDirection.CenterLeft => 1f,
            ModuleExpandDirection.TopCenter or ModuleExpandDirection.BottomCenter or ModuleExpandDirection.Center => 0.5f,
            ModuleExpandDirection.Automatic => Anchor switch
            {
                VisualAnchor.TopRight or VisualAnchor.BottomRight or VisualAnchor.CenterRight => 1f,
                VisualAnchor.TopCenter or VisualAnchor.BottomCenter or VisualAnchor.Center => 0.5f,
                _ => 0f
            },
            _ => 0f
        };
    }
}
