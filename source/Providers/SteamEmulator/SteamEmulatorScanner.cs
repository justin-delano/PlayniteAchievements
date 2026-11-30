using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteAchievements.Models;
using PlayniteAchievements.Models.Achievements;
using PlayniteAchievements.Services.Refresh;

namespace PlayniteAchievements.Providers.SteamEmulator
{
    /// <summary>
    /// Discovers Steam emulator achievement data for a game: the Steam app id, the achievement
    /// definitions shipped with the repack (or fetched from Steam) and the unlock state the
    /// emulator writes to its save folder.
    /// </summary>
    internal sealed class SteamEmulatorScanner
    {
        private const string SteamCdnIconBase =
            "https://cdn.cloudflare.steamstatic.com/steamcommunity/public/images/apps/";

        private static readonly HttpClient Http = CreateHttpClient();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SteamSchemaCacheEntry> SteamSchemaCache =
            new System.Collections.Concurrent.ConcurrentDictionary<int, SteamSchemaCacheEntry>();
        private static readonly TimeSpan SteamSchemaCacheLifetime = TimeSpan.FromHours(24);

        private readonly ILogger _logger;
        private readonly PlayniteAchievementsSettings _settings;
        private readonly SteamEmulatorSettings _providerSettings;
        private readonly SteamEmulatorDataProvider _provider;
        private readonly IPlayniteAPI _playniteApi;

        public SteamEmulatorScanner(
            ILogger logger,
            PlayniteAchievementsSettings settings,
            SteamEmulatorSettings providerSettings,
            SteamEmulatorDataProvider provider,
            IPlayniteAPI playniteApi)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _providerSettings = providerSettings ?? throw new ArgumentNullException(nameof(providerSettings));
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _playniteApi = playniteApi;
        }

        private static HttpClient CreateHttpClient()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
                // Older runtime without the TLS 1.2 flag; the request then fails and the game is skipped.
            }

            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PlayniteAchievements-SteamEmulator");
            return client;
        }

        public bool IsCapable(Game game)
        {
            if (game == null)
            {
                return false;
            }

            if (!TryResolveAppId(game, out var appId, out _))
            {
                return false;
            }

            if (FindProgressPath(appId) != null || HasLocalDefinitions(game))
            {
                return true;
            }

            // A repack with an emulator but no achievements recorded yet still belongs to this
            // provider: the first unlock then shows up on the next refresh.
            return HasEmulatorMarkers(game, appId);
        }

        public async Task<RebuildPayload> RefreshAsync(
            IReadOnlyList<Game> gamesToRefresh,
            Action<Game> onGameStarting,
            Func<Game, GameAchievementData, Task> onGameCompleted,
            CancellationToken cancel)
        {
            if (gamesToRefresh == null || gamesToRefresh.Count == 0)
            {
                return new RebuildPayload { Summary = new RebuildSummary() };
            }

            return await ProviderRefreshExecutor.RunProviderGamesAsync(
                gamesToRefresh,
                onGameStarting,
                (game, token) => Task.FromResult(new ProviderRefreshExecutor.ProviderGameResult
                {
                    Data = FetchGameData(game, token)
                }),
                onGameCompleted,
                isAuthRequiredException: _ => false,
                onGameError: (game, ex, consecutiveErrors) =>
                    _logger?.Error(ex, $"[SteamEmulator] Failed to scan '{game?.Name}'"),
                delayBetweenGamesAsync: null,
                delayAfterErrorAsync: null,
                cancel).ConfigureAwait(false) ?? new RebuildPayload { Summary = new RebuildSummary() };
        }

        private GameAchievementData FetchGameData(Game game, CancellationToken cancel)
        {
            if (game == null)
            {
                return null;
            }

            if (!TryResolveAppId(game, out var appId, out var appIdSource))
            {
                return null;
            }

            cancel.ThrowIfCancellationRequested();

            var progressPath = FindProgressPath(appId);
            var progress = ReadProgress(progressPath);

            var definitions = ReadLocalDefinitions(game);
            if (definitions.Count == 0)
            {
                definitions = FetchSteamDefinitions(appId);
            }

            if (definitions.Count == 0 && progress.Count == 0)
            {
                _logger?.Info(
                    $"[SteamEmulator] '{game.Name}': appid {appId} but no definitions or progress found; cached achievements preserved.");
                return null;
            }

            var achievements = new List<AchievementDetail>(definitions.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var definition in definitions)
            {
                if (string.IsNullOrWhiteSpace(definition.Name) || !seen.Add(definition.Name))
                {
                    continue;
                }

                progress.TryGetValue(definition.Name, out var state);
                achievements.Add(BuildDetail(appId, definition, state));
            }

            // Emulators can record an achievement the repack ships no definition for; keep it
            // visible instead of losing the unlock.
            foreach (var pair in progress)
            {
                if (seen.Contains(pair.Key))
                {
                    continue;
                }

                achievements.Add(BuildDetail(
                    appId,
                    new AchievementDefinition { Name = pair.Key, DisplayName = pair.Key },
                    pair.Value));
            }

            if (achievements.Count == 0)
            {
                return null;
            }

            var unlocked = achievements.Count(achievement => achievement.Unlocked);
            _logger?.Info(
                $"[SteamEmulator] '{game.Name}': {achievements.Count} achievements ({unlocked} unlocked) " +
                $"for appid {appId} (appid from {appIdSource}; progress '{progressPath ?? "none"}').");

            return new GameAchievementData
            {
                ProviderKey = SteamEmulatorDataProvider.ProviderKeyName,
                ProviderGameKey = appId.ToString(CultureInfo.InvariantCulture),
                RaritySource = RaritySource.None,
                LibrarySourceName = game.Source?.Name,
                GameName = game.Name,
                PlayniteGameId = game.Id,
                HasAchievements = true,
                Achievements = achievements,
                LastUpdatedUtc = DateTime.UtcNow
            };
        }

        private static AchievementDetail BuildDetail(
            int appId,
            AchievementDefinition definition,
            ProgressState state)
        {
            var unlocked = state != null && state.Unlocked;
            var icon = ResolveIconUrl(appId, definition.Icon);
            var lockedIcon = ResolveIconUrl(appId, definition.IconGray) ?? icon;

            return new AchievementDetail
            {
                ApiName = definition.Name,
                DisplayName = string.IsNullOrWhiteSpace(definition.DisplayName) ? definition.Name : definition.DisplayName,
                Description = definition.Description,
                Hidden = definition.Hidden,
                Unlocked = unlocked,
                UnlockTimeUtc = unlocked && state.UnlockTimeUtc.HasValue ? state.UnlockTimeUtc : null,
                UnlockedIconPath = icon,
                LockedIconPath = lockedIcon,
                GlobalPercentUnlocked = null,
                Rarity = RarityTier.Common,
                ProviderKey = SteamEmulatorDataProvider.ProviderKeyName
            };
        }

        // ===================== APP ID =====================

        internal bool TryResolveAppId(Game game, out int appId, out string source)
        {
            appId = 0;
            source = null;

            if (game == null)
            {
                return false;
            }

            if (SteamEmulatorDataProvider.TryGetAppIdOverride(game.Id, out appId))
            {
                source = "manual override";
                return true;
            }

            foreach (var folder in GetGameFolders(game))
            {
                if (TryReadAppIdFile(Path.Combine(folder, "steam_appid.txt"), out appId))
                {
                    source = "steam_appid.txt";
                    return true;
                }

                if (TryReadAppIdFile(Path.Combine(folder, "steam_settings", "steam_appid.txt"), out appId))
                {
                    source = "steam_settings\\steam_appid.txt";
                    return true;
                }

                if (TryReadColdClientAppId(Path.Combine(folder, "ColdClientLoader.ini"), out appId))
                {
                    source = "ColdClientLoader.ini";
                    return true;
                }
            }

            return false;
        }

        private IEnumerable<string> GetGameFolders(Game game)
        {
            var folders = new List<string>();
            if (!string.IsNullOrWhiteSpace(game.InstallDirectory))
            {
                folders.Add(game.InstallDirectory);
            }

            if (game.GameActions != null)
            {
                foreach (var action in game.GameActions)
                {
                    var path = action?.Path;
                    if (string.IsNullOrWhiteSpace(path) || path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
                        if (!string.IsNullOrWhiteSpace(folder))
                        {
                            folders.Add(folder);
                        }
                    }
                    catch
                    {
                        // Ignore malformed paths.
                    }
                }
            }

            return folders
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static bool TryReadAppIdFile(string path, out int appId)
        {
            appId = 0;
            try
            {
                if (!File.Exists(path))
                {
                    return false;
                }

                var text = File.ReadAllText(path).Trim();
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out appId) && appId > 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadColdClientAppId(string path, out int appId)
        {
            appId = 0;
            try
            {
                if (!File.Exists(path))
                {
                    return false;
                }

                foreach (var line in File.ReadAllLines(path))
                {
                    var separator = line.IndexOf('=');
                    if (separator <= 0)
                    {
                        continue;
                    }

                    var key = line.Substring(0, separator).Trim();
                    if (!key.Equals("AppId", StringComparison.OrdinalIgnoreCase) &&
                        !key.Equals("AppID", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var value = line.Substring(separator + 1).Trim().Trim('"');
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out appId) && appId > 0)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // Unreadable ini: treated as no app id.
            }

            return false;
        }

        // ===================== SAVE FOLDERS =====================

        private IEnumerable<string> GetSaveRoots()
        {
            var roots = new List<string>();
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(roaming))
            {
                roots.Add(Path.Combine(roaming, "Goldberg SteamEmu Saves"));
                roots.Add(Path.Combine(roaming, "GSE Saves"));
            }

            roots.AddRange(_providerSettings.AdditionalSaveFolders ?? new List<string>());
            return roots;
        }

        internal string FindProgressPath(int appId)
        {
            if (appId <= 0)
            {
                return null;
            }

            var appIdText = appId.ToString(CultureInfo.InvariantCulture);
            foreach (var root in GetSaveRoots())
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                var candidate = Path.Combine(root, appIdText, "achievements.json");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        // ===================== DEFINITIONS =====================

        private bool HasLocalDefinitions(Game game)
        {
            return GetGameFolders(game).Any(folder =>
                File.Exists(Path.Combine(folder, "steam_settings", "achievements.json")));
        }

        private bool HasEmulatorMarkers(Game game, int appId)
        {
            return GetGameFolders(game).Any(folder =>
                File.Exists(Path.Combine(folder, "steam_api64.dll")) ||
                File.Exists(Path.Combine(folder, "steam_api.dll")) ||
                Directory.Exists(Path.Combine(folder, "steam_settings")));
        }

        private List<AchievementDefinition> ReadLocalDefinitions(Game game)
        {
            var result = new List<AchievementDefinition>();
            foreach (var folder in GetGameFolders(game))
            {
                var path = Path.Combine(folder, "steam_settings", "achievements.json");
                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    result.AddRange(ParseDefinitions(File.ReadAllText(path)));
                }
                catch (Exception ex)
                {
                    _logger?.Warn($"[SteamEmulator] '{game?.Name}': unreadable definitions at '{path}' ({ex.Message}).");
                }

                if (result.Count > 0)
                {
                    break;
                }
            }

            return result;
        }

        private List<AchievementDefinition> FetchSteamDefinitions(int appId)
        {
            if (appId <= 0 ||
                !_providerSettings.UseSteamApiForDefinitions ||
                string.IsNullOrWhiteSpace(_providerSettings.SteamApiKey))
            {
                return new List<AchievementDefinition>();
            }

            try
            {
                if (SteamSchemaCache.TryGetValue(appId, out var cached) &&
                    cached != null &&
                    DateTime.UtcNow - cached.FetchedUtc < SteamSchemaCacheLifetime)
                {
                    return cached.Definitions;
                }

                var url = string.Format(
                    CultureInfo.InvariantCulture,
                    "https://api.steampowered.com/ISteamUserStats/GetSchemaForGame/v2/?key={0}&appid={1}&l=english",
                    _providerSettings.SteamApiKey,
                    appId);

                var json = Http.GetStringAsync(url).GetAwaiter().GetResult();
                var definitions = ParseDefinitions(json, steamApiSchema: true);
                if (definitions.Count > 0)
                {
                    SteamSchemaCache[appId] = new SteamSchemaCacheEntry
                    {
                        FetchedUtc = DateTime.UtcNow,
                        Definitions = definitions
                    };
                }

                return definitions;
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[SteamEmulator] Steam schema request failed for appid {appId} ({ex.Message}).");
                return new List<AchievementDefinition>();
            }
        }

        internal static List<AchievementDefinition> ParseDefinitions(string json, bool steamApiSchema = false)
        {
            var result = new List<AchievementDefinition>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return result;
            }

            JToken root;
            try
            {
                root = JToken.Parse(json);
            }
            catch
            {
                return result;
            }

            JArray rows = root as JArray;
            if (rows == null && root is JObject obj)
            {
                rows = steamApiSchema
                    ? obj["game"]?["availableGameStats"]?["achievements"] as JArray
                    : obj["achievements"] as JArray ?? obj["Achievements"] as JArray;
            }

            if (rows == null)
            {
                return result;
            }

            foreach (var row in rows.OfType<JObject>())
            {
                var name = ReadString(row, "name", "Name", "apiName");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                result.Add(new AchievementDefinition
                {
                    Name = name,
                    DisplayName = ReadString(row, "displayName", "DisplayName", "title") ?? name,
                    Description = ReadString(row, "description", "Description"),
                    Hidden = ReadBool(row, "hidden", "Hidden"),
                    Icon = ReadString(row, "icon", "Icon"),
                    IconGray = ReadString(row, "icongray", "IconGray", "iconGray", "icon_locked")
                });
            }

            return result;
        }

        internal static Dictionary<string, ProgressState> ParseProgress(string json)
        {
            var result = new Dictionary<string, ProgressState>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(json))
            {
                return result;
            }

            JToken root;
            try
            {
                root = JToken.Parse(json);
            }
            catch
            {
                return result;
            }

            var rows = root as JArray ?? root["achievements"] as JArray ?? root["Achievements"] as JArray;
            if (rows != null)
            {
                foreach (var row in rows.OfType<JObject>())
                {
                    var name = ReadString(row, "name", "Name", "apiName");
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        result[name] = ReadProgress(row);
                    }
                }

                return result;
            }

            if (root is JObject map)
            {
                foreach (var property in map.Properties())
                {
                    if (property.Value is JObject state &&
                        (state["achieved"] != null || state["Achieved"] != null ||
                         state["unlock_time"] != null || state["unlocktime"] != null))
                    {
                        result[property.Name] = ReadProgress(state);
                    }
                }
            }

            return result;
        }

        private Dictionary<string, ProgressState> ReadProgress(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new Dictionary<string, ProgressState>(StringComparer.OrdinalIgnoreCase);
            }

            try
            {
                return ParseProgress(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[SteamEmulator] Unreadable progress at '{path}' ({ex.Message}).");
                return new Dictionary<string, ProgressState>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static ProgressState ReadProgress(JObject row)
        {
            var state = new ProgressState
            {
                Unlocked = ReadBool(row, "achieved", "Achieved", "unlocked", "Unlocked")
            };

            var unlock = ReadLong(row, "unlock_time", "unlockTime", "UnlockTime", "unlockedAt");
            if (unlock.HasValue && unlock.Value > 0)
            {
                try
                {
                    state.UnlockTimeUtc = DateTimeOffset.FromUnixTimeSeconds(unlock.Value).UtcDateTime;
                }
                catch
                {
                    state.UnlockTimeUtc = null;
                }
            }

            if (state.UnlockTimeUtc.HasValue)
            {
                state.Unlocked = true;
            }

            return state;
        }

        private static string ResolveIconUrl(int appId, string icon)
        {
            if (string.IsNullOrWhiteSpace(icon))
            {
                return null;
            }

            if (icon.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                icon.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return icon;
            }

            if (Path.IsPathRooted(icon) && File.Exists(icon))
            {
                return icon;
            }

            return SteamCdnIconBase + appId.ToString(CultureInfo.InvariantCulture) + "/" + icon.TrimStart('/');
        }

        private static string ReadString(JObject row, params string[] names)
        {
            foreach (var name in names)
            {
                var token = row[name];
                if (token != null && token.Type != JTokenType.Null)
                {
                    var value = token.ToString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value.Trim();
                    }
                }
            }

            return null;
        }

        private static bool ReadBool(JObject row, params string[] names)
        {
            foreach (var name in names)
            {
                var token = row[name];
                if (token == null)
                {
                    continue;
                }

                switch (token.Type)
                {
                    case JTokenType.Boolean:
                        return token.Value<bool>();
                    case JTokenType.Integer:
                        return token.Value<long>() != 0;
                    case JTokenType.String:
                        var text = token.Value<string>();
                        return string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || text == "1";
                }
            }

            return false;
        }

        private static long? ReadLong(JObject row, params string[] names)
        {
            foreach (var name in names)
            {
                var token = row[name];
                if (token == null || token.Type == JTokenType.Null)
                {
                    continue;
                }

                if (token.Type == JTokenType.Integer)
                {
                    return token.Value<long>();
                }

                if (token.Type == JTokenType.String &&
                    long.TryParse(token.Value<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
            }

            return null;
        }
    }

    internal sealed class AchievementDefinition
    {
        public string Name { get; set; }
        public string DisplayName { get; set; }
        public string Description { get; set; }
        public bool Hidden { get; set; }
        public string Icon { get; set; }
        public string IconGray { get; set; }
    }

    internal sealed class SteamSchemaCacheEntry
    {
        public DateTime FetchedUtc { get; set; }
        public List<AchievementDefinition> Definitions { get; set; }
    }

    internal sealed class ProgressState
    {
        public bool Unlocked { get; set; }
        public DateTime? UnlockTimeUtc { get; set; }
    }
}
