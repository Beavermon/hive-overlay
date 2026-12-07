using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HiveStatsOverlay;

internal sealed class HiveApiClient : IDisposable
{
    private static readonly TimeSpan SuccessTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan SuccessRetention = TimeSpan.FromHours(72);
    private static readonly TimeSpan NoDataTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan NickedTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan UnauthorizedTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinimumRequestSpacing = TimeSpan.FromMilliseconds(500);
    private const int MaxCacheEntries = 1024;
    private static readonly HiveGame[] SupportedGames = Enum.GetValues<HiveGame>()
        .Where(game => game != HiveGame.Unknown && game.ApiCode().Length != 0)
        .ToArray();

    private readonly HttpClient http;
    private readonly SemaphoreSlim concurrency = new(1, 1);
    private readonly Dictionary<string, CacheEntry> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<IReadOnlyDictionary<HiveGame, PlayerStats>>> inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    private readonly string? cachePath;
    private readonly CancellationToken shutdownToken;
    private DateTimeOffset nextRequestAt = DateTimeOffset.MinValue;
    private bool disposed;

    public HiveApiClient(string? cachePath, CancellationToken shutdownToken)
    {
        this.cachePath = cachePath;
        this.shutdownToken = shutdownToken;
        http = new HttpClient
        {
            BaseAddress = new Uri("https://api.hivebackpack.com/"),
            Timeout = TimeSpan.FromSeconds(10)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OnixHiveStatsOverlay/1.2.0");
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        LoadCache();
    }

    public Task<PlayerStats> GetPlayerAsync(string username, HiveGame game, CancellationToken cancellationToken)
    {
        string normalized = Normalize(username);
        string cacheKey = CacheKey(normalized, game);
        lock (gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (TryReadCache(cacheKey, now) is { } cached)
                return Task.FromResult(cached with { Username = username });

            string previousCacheKey = $"hivebackpack-v2:{game.ApiCode()}:{normalized}";
            if (TryReadCache(previousCacheKey, now) is { } previousCached)
                return Task.FromResult(previousCached with { Username = username });

            TrimCache(now);
            if (!inFlight.TryGetValue(normalized, out Task<IReadOnlyDictionary<HiveGame, PlayerStats>>? profileRequest))
            {
                profileRequest = FetchAndCacheProfileAsync(username, normalized, shutdownToken);
                inFlight[normalized] = profileRequest;
            }

            return GetGameFromProfileAsync(profileRequest, game, username, cancellationToken);
        }
    }

    private PlayerStats? TryReadCache(string cacheKey, DateTimeOffset now)
    {
        if (cache.TryGetValue(cacheKey, out CacheEntry? cached))
        {
            if (cached.ExpiresAt > now)
                return cached.Stats;
            if (cached.RetainUntil <= now)
                cache.Remove(cacheKey);
        }
        return null;
    }

    private static async Task<PlayerStats> GetGameFromProfileAsync(
        Task<IReadOnlyDictionary<HiveGame, PlayerStats>> profileRequest,
        HiveGame game,
        string username,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<HiveGame, PlayerStats> profile = await profileRequest.WaitAsync(cancellationToken);
        return profile.TryGetValue(game, out PlayerStats? stats) && stats is not null
            ? stats with { Username = username }
            : Error(username, PlayerStatsStatus.InvalidResponse);
    }

    private async Task<IReadOnlyDictionary<HiveGame, PlayerStats>> FetchAndCacheProfileAsync(
        string username,
        string normalized,
        CancellationToken cancellationToken)
    {
        Dictionary<HiveGame, PlayerStats> results;
        try
        {
            results = await FetchPlayerProfileAsync(username, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (gate)
                inFlight.Remove(normalized);
            throw;
        }
        catch (Exception)
        {
            results = SupportedGames.ToDictionary(game => game, game => Error(username, PlayerStatsStatus.Unavailable));
        }

        try
        {
            lock (gate)
            {
                CacheProfileResults(username, normalized, results, DateTimeOffset.UtcNow);
                SaveCache();
            }
            return results;
        }
        finally
        {
            lock (gate)
                inFlight.Remove(normalized);
        }
    }

    private void CacheProfileResults(
        string username,
        string normalized,
        Dictionary<HiveGame, PlayerStats> results,
        DateTimeOffset now)
    {
        foreach ((HiveGame game, PlayerStats fetched) in results.ToArray())
        {
            string cacheKey = CacheKey(normalized, game);
            PlayerStats result = fetched;
            TimeSpan ttl = CacheTtl(result);
            DateTimeOffset retainUntil = result.Status == PlayerStatsStatus.Ready ? now + SuccessRetention : now + ttl;
            if (result.Status != PlayerStatsStatus.Ready &&
                cache.TryGetValue(cacheKey, out CacheEntry? stale) &&
                stale.Stats.Status == PlayerStatsStatus.Ready &&
                stale.RetainUntil > now)
            {
                ttl = result.Status switch
                {
                    PlayerStatsStatus.RateLimited => RateLimitTtl(result),
                    PlayerStatsStatus.Unauthorized => UnauthorizedTtl,
                    _ => FailureTtl
                };
                result = stale.Stats with { Username = username };
                retainUntil = stale.RetainUntil;
                results[game] = result;
            }

            DateTimeOffset expiresAt = now + ttl;
            if (expiresAt > retainUntil)
                expiresAt = retainUntil;
            cache[cacheKey] = new CacheEntry(result, expiresAt, retainUntil);
        }
        TrimCache(now);
    }

    private static TimeSpan CacheTtl(PlayerStats stats) => stats.Status switch
    {
        PlayerStatsStatus.Ready => SuccessTtl,
        PlayerStatsStatus.NoData => NoDataTtl,
        PlayerStatsStatus.Nicked => NickedTtl,
        PlayerStatsStatus.RateLimited => RateLimitTtl(stats),
        PlayerStatsStatus.Unauthorized => UnauthorizedTtl,
        _ => FailureTtl
    };

    private async Task<Dictionary<HiveGame, PlayerStats>> FetchPlayerProfileAsync(string username, CancellationToken cancellationToken)
    {
        await concurrency.WaitAsync(cancellationToken);
        try
        {
            TimeSpan delay;
            lock (gate)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                delay = nextRequestAt > now ? nextRequestAt - now : TimeSpan.Zero;
                nextRequestAt = (delay > TimeSpan.Zero ? nextRequestAt : now) + MinimumRequestSpacing;
            }
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);

            string escaped = Uri.EscapeDataString(username);
            using HttpResponseMessage response = await http.GetAsync($"lookup/players/{escaped}", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                PlayerStats error = await ErrorFromResponseAsync(username, response, cancellationToken);
                return ProfileResults(error);
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken);
            return ParsePlayerProfileResponse(username, json);
        }
        finally
        {
            concurrency.Release();
        }
    }

    private static string CacheKey(string normalizedUsername, HiveGame game) =>
        $"hivebackpack-v3:{normalizedUsername}:{game.ApiCode()}";

    private static Dictionary<HiveGame, PlayerStats> ParsePlayerProfileResponse(string username, string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement response = document.RootElement;
            if (response.TryGetProperty("success", out JsonElement success) && success.ValueKind == JsonValueKind.False)
            {
                string errorMessage = GetErrorMessage(response);
                PlayerStats error = Error(username,
                    errorMessage.StartsWith("Invalid identifier", StringComparison.OrdinalIgnoreCase)
                        ? PlayerStatsStatus.Nicked
                        : PlayerStatsStatus.NoData);
                return ProfileResults(error);
            }
            if (!response.TryGetProperty("data", out JsonElement data) ||
                !data.TryGetProperty("statistics", out JsonElement statistics) ||
                statistics.ValueKind != JsonValueKind.Object)
                return ProfileResults(Error(username, PlayerStatsStatus.InvalidResponse));

            Dictionary<HiveGame, PlayerStats> results = new(SupportedGames.Length);
            foreach (HiveGame game in SupportedGames)
            {
                if (!statistics.TryGetProperty(game.ApiCode(), out JsonElement root) || root.ValueKind == JsonValueKind.Null ||
                    root.ValueKind != JsonValueKind.Object ||
                    (!root.TryGetProperty("xp", out _) && !root.TryGetProperty("played", out _)))
                {
                    results[game] = Error(username, PlayerStatsStatus.NoData);
                    continue;
                }

                results[game] = ReadStats(username, root) with
                {
                    Level = WholeLevel(root, "level"),
                    Prestige = Int(root, "prestige")
                };
            }
            return results;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return ProfileResults(Error(username, PlayerStatsStatus.InvalidResponse));
        }
    }

    private static Dictionary<HiveGame, PlayerStats> ProfileResults(PlayerStats stats) =>
        SupportedGames.ToDictionary(game => game, _ => stats);

    private static async Task<PlayerStats> ErrorFromResponseAsync(string username, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if ((int)response.StatusCode == 429)
            return Error(username, PlayerStatsStatus.RateLimited, GetRetryAt(response));
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return Error(username, PlayerStatsStatus.Unauthorized);
        if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound))
            return Error(username, PlayerStatsStatus.Unavailable);

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            string message = GetErrorMessage(document.RootElement);
            return Error(username,
                message.StartsWith("Invalid identifier", StringComparison.OrdinalIgnoreCase)
                    ? PlayerStatsStatus.Nicked
                    : PlayerStatsStatus.NoData);
        }
        catch (JsonException)
        {
            return Error(username, PlayerStatsStatus.NoData);
        }
    }

    private static string GetErrorMessage(JsonElement response)
    {
        if (response.TryGetProperty("error", out JsonElement error))
        {
            if (error.ValueKind == JsonValueKind.String)
                return error.GetString() ?? "";
            if (error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("message", out JsonElement nestedMessage))
                return nestedMessage.GetString() ?? "";
        }
        return response.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.String
            ? message.GetString() ?? ""
            : "";
    }

    private static PlayerStats ReadStats(string username, JsonElement root) => new()
    {
        Username = username,
        Played = Int(root, "played"),
        Victories = Int(root, "victories"),
        Kills = Int(root, "kills"),
        Deaths = Int(root, "deaths"),
        FinalKills = Int(root, "final_kills"),
        BedsDestroyed = Int(root, "beds_destroyed"),
        Murders = Int(root, "murders"),
        Coins = Int(root, "coins"),
        MurdererEliminations = Int(root, "murderer_eliminations"),
        HiderKills = Int(root, "hider_kills"),
        Goals = Int(root, "goals"),
        FlagsCaptured = Int(root, "flags_captured"),
        Status = PlayerStatsStatus.Ready
    };

    private static int Int(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int parsed) ? parsed : 0;

    private static int WholeLevel(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.TryGetDouble(out double parsed)
            ? (int)Math.Floor(parsed)
            : 0;

    private static string Normalize(string username) => username.Trim().ToUpperInvariant();

    private void TrimCache(DateTimeOffset now)
    {
        foreach (string key in cache.Where(entry => entry.Value.RetainUntil <= now).Select(entry => entry.Key).ToArray())
            cache.Remove(key);

        int excess = cache.Count - MaxCacheEntries;
        if (excess <= 0)
            return;
        foreach (string key in cache.OrderBy(entry => entry.Value.RetainUntil).Take(excess).Select(entry => entry.Key).ToArray())
            cache.Remove(key);
    }

    private void LoadCache()
    {
        if (cachePath is null || !File.Exists(cachePath))
            return;

        try
        {
            Dictionary<string, CacheEntry>? stored = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(File.ReadAllText(cachePath));
            if (stored is null)
                return;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach ((string key, CacheEntry entry) in stored)
            {
                if (entry.RetainUntil > now)
                    cache[key] = entry;
            }
            TrimCache(now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void SaveCache()
    {
        if (cachePath is null)
            return;

        try
        {
            string? directory = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            string temporaryPath = cachePath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(cache));
            File.Move(temporaryPath, cachePath, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static DateTimeOffset GetRetryAt(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? retry = response.Headers.RetryAfter;
        if (retry?.Date is { } date)
            return date;
        if (retry?.Delta is { } delta)
            return DateTimeOffset.UtcNow + delta;
        return DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
    }

    private static TimeSpan RateLimitTtl(PlayerStats stats)
    {
        TimeSpan remaining = (stats.RetryAt ?? DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30)) - DateTimeOffset.UtcNow;
        return remaining > FailureTtl ? remaining : FailureTtl;
    }

    private static PlayerStats Error(string username, PlayerStatsStatus status, DateTimeOffset? retryAt = null) => new()
    {
        Username = username,
        Status = status,
        RetryAt = retryAt
    };

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        Task<IReadOnlyDictionary<HiveGame, PlayerStats>>[] inflight;
        lock (gate)
        {
            inflight = inFlight.Values.ToArray();
        }

        List<Task> pending = new(inflight.Length);
        pending.AddRange(inflight);

        if (pending.Count > 0)
        {
            try
            {
                Task.WhenAll(pending).Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException aggregate) when (aggregate.InnerExceptions.All(static ex => ex is OperationCanceledException))
            {
            }
        }

        http.Dispose();
    }
}
