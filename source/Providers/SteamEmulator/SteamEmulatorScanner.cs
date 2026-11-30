using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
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
    /// definitions shipped with the repack (or fetched from Steam) and the unlock state written
    /// by the emulator. Supported emulators: Goldberg, GSE, CODEX, RUNE, EMPRESS, ALI213,
    /// OnlineFix, DARKSiDERS, SKIDROW, Steam's own ProgramData profile and SmartSteamEmu (SSE).
    /// </summary>
    internal sealed class SteamEmulatorScanner
    {
        private const string SteamCdnIconBase =
            "https://cdn.cloudflare.steamstatic.com/steamcommunity/public/images/apps/";

        private const string MirrorFileName = ".playnite-achievements.json";

        private static readonly HttpClient Http = CreateHttpClient();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SteamSchemaCacheEntry> SteamSchemaCache =
            new System.Collections.Concurrent.ConcurrentDictionary<int, SteamSchemaCacheEntry>();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AppIdCacheEntry> AppIdCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, AppIdCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan SteamSchemaCacheLifetime = TimeSpan.FromHours(24);

        /// <summary>Ini files different Steam emulators use to declare the game's app id.</summary>
        private static readonly string[] AppIdIniFiles =
        {
            "ColdClientLoader.ini",
            "SmartSteamEmu.ini",
            "steam_emu.ini",
            "steam_api.ini",
            "ALI213.ini",
            "OnlineFix.ini",
            "onlinefix.ini",
            "codex.ini",
            "rune.ini",
            "empress.ini",
            "cream_api.ini"
        };

        /// <summary>Ini files under <c>steam_settings</c> that may declare the app id.</summary>
        private static readonly string[] SteamSettingsIniFiles =
        {
            "configs.app.ini",
            "steam_appid.txt"
        };

        /// <summary>
        /// Files and folders that only appear when the game runs through an emulator or crack.
        /// A regular Steam install also ships <c>steam_api64.dll</c>, so that file alone is not
        /// enough to treat a folder as a repack.
        /// </summary>
        private static readonly string[] EmulatorMarkerFiles =
        {
            "steam_emu.ini",
            "SteamConfig.ini",
            "SmartSteamEmu.ini",
            "ALI213.ini",
            "ColdClientLoader.ini",
            "OnlineFix.ini",
            "onlinefix.ini",
            "cream_api.ini",
            "codex.ini",
            "rune.ini",
            "empress.ini",
            "steam_api.ini",
            "codex.dll",
            "steamclient.dll",
            "steamclient64.dll"
        };

        /// <summary>Generic ini names that hint at an emulator configuration file.</summary>
        private static readonly string[] GenericEmulatorIniHints =
        {
            "steam", "emu", "api", "onlinefix", "codex", "rune", "empress", "ali213", "cream", "goldberg", "gse"
        };

        private static readonly Regex SteamStoreAppIdRegex = new Regex(
            @"(?:store\.)?steampowered\.com/app/(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SteamRunAppIdRegex = new Regex(
            @"steam://(?:run|install)/(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NonAlphanumericRegex = new Regex(
            @"[^a-z0-9]+",
            RegexOptions.Compiled);

        private static readonly string[] EditionNoise =
        {
            "digital deluxe", "deluxe", "ultimate", "definitive", "gold", "complete",
            "enhanced", "game of the year", "goty", "standard", "remastered", "bundle", "edition"
        };

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AppIdCacheEntry> StoreSearchCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, AppIdCacheEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> MarkerCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTime> _lastDiagnosticUtc =
            new System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTime>();

        private readonly List<NoDataDiagnostic> _pendingDiagnostics = new List<NoDataDiagnostic>();
        private readonly object _pendingDiagnosticsLock = new object();

        private static readonly string[] NestedScanSkipFolders =
        {
            "_CommonRedist", "_Redist", "Redist", "Redistributables", "DirectX", "dotnet", "Support"
        };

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

            if (HasAnyProgressFile(appId) || HasLocalDefinitions(game))
            {
                return true;
            }

            // A repack with an emulator but no achievements recorded yet still belongs to this
            // provider: the first unlock then shows up on the next refresh.
            return HasEmulatorMarkers(game);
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

            var payload = await ProviderRefreshExecutor.RunProviderGamesAsync(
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
                cancel).ConfigureAwait(false);

            return payload == null
                ? new RebuildPayload { Summary = new RebuildSummary() }
                : FlushDiagnostics(payload);
        }

        private RebuildPayload FlushDiagnostics(RebuildPayload payload)
        {
            List<NoDataDiagnostic> pending;
            lock (_pendingDiagnosticsLock)
            {
                if (_pendingDiagnostics.Count == 0)
                {
                    return payload;
                }

                pending = new List<NoDataDiagnostic>(_pendingDiagnostics);
                _pendingDiagnostics.Clear();
            }

            if (_playniteApi?.Notifications == null)
            {
                return payload;
            }

            const string fallbackSingle =
                "{0}: the Steam emulator was detected (App ID {1}, from {2}), but no achievements " +
                "have been recorded yet. Unlock one in game and refresh, or set a Steam Web API key " +
                "to at least see the full achievement list.";

            const string fallbackSummary =
                "{0} detected repacks have no achievement data yet: {1}. Unlock an achievement in " +
                "game and refresh, or set a Steam Web API key to at least see the full lists.";

            string text;
            if (pending.Count == 1)
            {
                var diagnostic = pending[0];
                text = FormatSafe(
                    GetLocalized("LOCPlayAch_SteamEmulator_NoData", fallbackSingle),
                    fallbackSingle,
                    diagnostic.GameName,
                    diagnostic.AppId,
                    diagnostic.Source ?? "?");
            }
            else
            {
                var names = string.Join(
                    "; ",
                    pending.Take(6).Select(diagnostic =>
                        string.Format("{0} (App ID {1})", diagnostic.GameName, diagnostic.AppId)));

                text = FormatSafe(
                    GetLocalized("LOCPlayAch_SteamEmulator_NoDataSummary", fallbackSummary),
                    fallbackSummary,
                    pending.Count,
                    names);
            }

            _playniteApi.Notifications.Add(new NotificationMessage(
                "PlayniteAchievements.SteamEmulator.NoData",
                text,
                NotificationType.Info));

            return payload;
        }

        private static string FormatSafe(string template, string fallback, params object[] args)
        {
            try
            {
                return string.Format(template, args);
            }
            catch (FormatException)
            {
                return string.Format(fallback, args);
            }
        }

        private static string GetLocalized(string key, string fallback)
        {
            try
            {
                var value = ResourceProvider.GetString(key);
                return string.IsNullOrWhiteSpace(value) ||
                       value.StartsWith("LOCPlayAch_", StringComparison.Ordinal)
                    ? fallback
                    : value;
            }
            catch
            {
                return fallback;
            }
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

            var definitions = ReadLocalDefinitions(game);
            if (definitions.Count == 0)
            {
                definitions = FetchSteamDefinitions(appId);
            }

            cancel.ThrowIfCancellationRequested();

            var progress = ReadAllProgress(game, appId, definitions);
            if (definitions.Count == 0 && progress.Count == 0)
            {
                ReportNoData(game, appId, appIdSource);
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
                $"for appid {appId} (appid from {appIdSource}).");

            WriteMirror(game, appId, achievements);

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

        /// <summary>
        /// Logs that a game is recognized as a repack but there is nothing to display yet, and
        /// queues one line for the aggregated notification sent after the refresh. This keeps an
        /// empty achievements page from being mistaken for a detection failure without flooding
        /// the user with one notification per game.
        /// </summary>
        private void ReportNoData(Game game, int appId, string appIdSource)
        {
            var hasFile = HasAnyProgressFile(appId);
            var reason = hasFile
                ? "the emulator's achievement file exists but records no unlocks yet"
                : "no achievement file was found for this app id";

            _logger?.Info(
                $"[SteamEmulator] '{game?.Name}': appid {appId} from {appIdSource}; {reason}. " +
                "Cached achievements preserved.");

            if (!_providerSettings.ShowSteamEmulatorDiagnostics || game == null)
            {
                return;
            }

            if (_lastDiagnosticUtc.TryGetValue(game.Id, out var last) &&
                DateTime.UtcNow - last < TimeSpan.FromMinutes(30))
            {
                return;
            }

            _lastDiagnosticUtc[game.Id] = DateTime.UtcNow;
            lock (_pendingDiagnosticsLock)
            {
                _pendingDiagnostics.Add(new NoDataDiagnostic
                {
                    GameName = game.Name,
                    AppId = appId,
                    Source = appIdSource
                });
            }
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

            var folders = GetGameFolders(game).ToList();
            var cacheKey = BuildAppIdCacheKey(game, folders);
            if (AppIdCache.TryGetValue(cacheKey, out var cached))
            {
                appId = cached.AppId;
                source = cached.Source;
                return appId > 0;
            }

            if (TryResolveAppIdInFolders(folders, out appId, out source))
            {
                AppIdCache[cacheKey] = new AppIdCacheEntry { AppId = appId, Source = source };
                return true;
            }

            // Repacks often keep the emulator files one or two folders down (for example
            // "<root>\Game"), so look deeper before falling back to the game metadata.
            var nested = GetNestedGameFolders(folders, 2).ToList();
            if (nested.Count > 0 && TryResolveAppIdInFolders(nested, out appId, out source))
            {
                source = source + " (subfolder)";
                AppIdCache[cacheKey] = new AppIdCacheEntry { AppId = appId, Source = source };
                return true;
            }

            // The repack may not ship any file that declares the app id (very common with
            // FitGirl). Only then use the game itself: a regular Steam install keeps
            // steam_api64.dll but no emulator marker, and must not be claimed here.
            var looksLikeRepack = HasEmulatorMarkers(folders.Concat(nested));
            if (!looksLikeRepack)
            {
                AppIdCache[cacheKey] = new AppIdCacheEntry();
                return false;
            }

            if (TryResolveAppIdFromLinks(game, out appId))
            {
                source = "Playnite Steam link";
                AppIdCache[cacheKey] = new AppIdCacheEntry { AppId = appId, Source = source };
                return true;
            }

            if (_providerSettings.ResolveAppIdFromSteamStore &&
                TryResolveAppIdFromSteamStore(game, out appId, out source))
            {
                source = string.IsNullOrWhiteSpace(source) ? "Steam store search" : source;
                AppIdCache[cacheKey] = new AppIdCacheEntry { AppId = appId, Source = source };
                return true;
            }

            AppIdCache[cacheKey] = new AppIdCacheEntry();
            return false;
        }

        private static string BuildAppIdCacheKey(Game game, IEnumerable<string> folders)
        {
            var links = game.Links == null
                ? string.Empty
                : string.Join(",", game.Links.Select(link => link?.Url));

            return string.Join(
                "|",
                game.Id.ToString(),
                game.Name ?? string.Empty,
                links,
                string.Join("|", folders ?? Enumerable.Empty<string>()));
        }

        /// <summary>
        /// Resolves the app id from a list of folders: <c>steam_appid.txt</c>, the
        /// <c>steam_settings</c> copies, every known emulator ini file and, as a last local
        /// resort, any other ini whose name hints at an emulator.
        /// </summary>
        internal static bool TryResolveAppIdInFolders(IEnumerable<string> folders, out int appId, out string source)
        {
            appId = 0;
            source = null;
            if (folders == null)
            {
                return false;
            }

            foreach (var folder in folders)
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    continue;
                }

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

                foreach (var ini in AppIdIniFiles)
                {
                    if (TryReadIniAppId(Path.Combine(folder, ini), out appId))
                    {
                        source = ini;
                        return true;
                    }
                }

                foreach (var ini in SteamSettingsIniFiles)
                {
                    if (TryReadIniAppId(Path.Combine(folder, "steam_settings", ini), out appId))
                    {
                        source = "steam_settings\\" + ini;
                        return true;
                    }
                }

                var generic = TryResolveAppIdInGenericInis(folder);
                if (generic != null)
                {
                    appId = generic.AppId;
                    source = generic.Source;
                    return true;
                }
            }

            return false;
        }

        private static AppIdCacheEntry TryResolveAppIdInGenericInis(string folder)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(folder, "*.ini");
            }
            catch
            {
                return null;
            }

            foreach (var file in files.Take(48))
            {
                var name = Path.GetFileName(file);
                if (!GenericEmulatorIniHints.Any(hint => name.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    continue;
                }

                if (TryReadIniAppId(file, out var appId))
                {
                    return new AppIdCacheEntry { AppId = appId, Source = name };
                }
            }

            return null;
        }

        /// <summary>Reads the Steam app id from the game's Playnite links.</summary>
        internal static bool TryResolveAppIdFromLinks(Game game, out int appId)
        {
            appId = 0;
            try
            {
                return TryResolveAppIdFromUrls(game?.Links?.Select(link => link?.Url), out appId);
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryResolveAppIdFromUrls(IEnumerable<string> urls, out int appId)
        {
            appId = 0;
            if (urls == null)
            {
                return false;
            }

            foreach (var url in urls)
            {
                if (string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                var match = SteamStoreAppIdRegex.Match(url);
                if (!match.Success)
                {
                    match = SteamRunAppIdRegex.Match(url);
                }

                if (match.Success &&
                    int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out appId) &&
                    appId > 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Looks the game up in the public Steam store search (no API key needed) and accepts the
        /// result only when the name is a confident match.
        /// </summary>
        private bool TryResolveAppIdFromSteamStore(Game game, out int appId, out string source)
        {
            appId = 0;
            source = null;

            var query = BuildStoreQuery(game?.Name);
            if (string.IsNullOrWhiteSpace(query) || query.Length < 3)
            {
                return false;
            }

            var cacheKey = NormalizeGameName(query);
            if (StoreSearchCache.TryGetValue(cacheKey, out var cached))
            {
                appId = cached.AppId;
                source = cached.Source;
                return appId > 0;
            }

            try
            {
                var url = "https://store.steampowered.com/api/storesearch/?term=" +
                          Uri.EscapeDataString(query) +
                          "&l=english&cc=US";

                var json = Http.GetStringAsync(url).GetAwaiter().GetResult();
                if (TryParseStoreSearch(json, query, out appId, out var matchedName, out var score))
                {
                    source = "Steam store search (" + matchedName + ")";
                    StoreSearchCache[cacheKey] = new AppIdCacheEntry { AppId = appId, Source = source };
                    _logger?.Info(
                        $"[SteamEmulator] '{game?.Name}': appid {appId} resolved from the Steam store " +
                        $"('{matchedName}', score {score:0.00}).");
                    return true;
                }

                _logger?.Debug(
                    $"[SteamEmulator] '{game?.Name}': no confident Steam store match for '{query}'.");
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[SteamEmulator] '{game?.Name}': Steam store search failed ({ex.Message}).");
            }

            StoreSearchCache[cacheKey] = new AppIdCacheEntry();
            return false;
        }

        internal static bool TryParseStoreSearch(
            string json,
            string query,
            out int appId,
            out string matchedName,
            out double score)
        {
            appId = 0;
            matchedName = null;
            score = 0;
            if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(query))
            {
                return false;
            }

            JToken root;
            try
            {
                root = JToken.Parse(json);
            }
            catch
            {
                return false;
            }

            if (!(root["items"] is JArray items))
            {
                return false;
            }

            var wanted = NormalizeGameName(query);
            foreach (var item in items.OfType<JObject>())
            {
                var type = ReadString(item, "type");
                if (!string.IsNullOrWhiteSpace(type) &&
                    !type.Equals("app", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var id = item["id"]?.Value<int>() ?? 0;
                var name = ReadString(item, "name");
                if (id <= 0 || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var candidate = NameSimilarity(wanted, NormalizeGameName(name));
                if (candidate > score)
                {
                    score = candidate;
                    appId = id;
                    matchedName = name;
                }
            }

            if (appId <= 0 || score < 0.85)
            {
                appId = 0;
                matchedName = null;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Normalizes a game name for comparison: lowercase, without accents, trademark signs,
        /// edition suffixes or punctuation.
        /// </summary>
        internal static string NormalizeGameName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }

            var value = name.ToLowerInvariant();
            foreach (var noise in EditionNoise)
            {
                value = value.Replace(noise, " ");
            }

            value = NonAlphanumericRegex.Replace(value, " ").Trim();
            return value;
        }

        private static string BuildStoreQuery(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var value = name.Replace("™", " ").Replace("®", " ").Replace("©", " ");
            value = Regex.Replace(value, @"\s*[\(\[][^)\]]*[\)\]]", " ");
            return Regex.Replace(value, @"\s+", " ").Trim();
        }

        /// <summary>Dice coefficient over character bigrams, with containment as a strong hint.</summary>
        internal static double NameSimilarity(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            {
                return 0;
            }

            if (string.Equals(left, right, StringComparison.Ordinal))
            {
                return 1;
            }

            if (left.Length >= 4 && right.Length >= 4 &&
                (left.Contains(right) || right.Contains(left)))
            {
                return 0.9;
            }

            var leftBigrams = Bigrams(left);
            var rightBigrams = Bigrams(right);
            if (leftBigrams.Count == 0 || rightBigrams.Count == 0)
            {
                return 0;
            }

            var intersection = leftBigrams.Count(pair => rightBigrams.ContainsKey(pair.Key));
            return 2d * intersection / (leftBigrams.Count + rightBigrams.Count);
        }

        private static Dictionary<string, int> Bigrams(string value)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            var compact = value.Replace(" ", string.Empty);
            for (var index = 0; index < compact.Length - 1; index++)
            {
                var bigram = compact.Substring(index, 2);
                result.TryGetValue(bigram, out var count);
                result[bigram] = count + 1;
            }

            return result;
        }

        private static IEnumerable<string> GetNestedGameFolders(IEnumerable<string> folders, int depth)
        {
            var current = (folders ?? Enumerable.Empty<string>())
                .Where(folder => !string.IsNullOrWhiteSpace(folder))
                .ToList();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var level = 0; level < depth; level++)
            {
                var next = new List<string>();
                foreach (var folder in current)
                {
                    List<string> children;
                    try
                    {
                        children = Directory.GetDirectories(folder)
                            .Where(child => !NestedScanSkipFolders.Any(skip =>
                                string.Equals(Path.GetFileName(child), skip, StringComparison.OrdinalIgnoreCase)))
                            .Take(64)
                            .ToList();
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (var child in children)
                    {
                        if (seen.Add(child))
                        {
                            yield return child;
                            next.Add(child);
                        }
                    }
                }

                current = next;
                if (current.Count == 0)
                {
                    yield break;
                }
            }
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

        private static bool TryReadIniAppId(string path, out int appId)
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

                    var key = line.Substring(0, separator)
                        .Trim()
                        .Replace("_", string.Empty)
                        .Replace(" ", string.Empty);

                    if (!key.Equals("AppId", StringComparison.OrdinalIgnoreCase) &&
                        !key.Equals("AppID", StringComparison.OrdinalIgnoreCase) &&
                        !key.Equals("SteamAppId", StringComparison.OrdinalIgnoreCase) &&
                        !key.Equals("SteamAppID", StringComparison.OrdinalIgnoreCase) &&
                        !key.Equals("GameAppId", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var value = line.Substring(separator + 1).Trim().Trim('"');
                    var comment = value.IndexOfAny(new[] { ';', '#' });
                    if (comment >= 0)
                    {
                        value = value.Substring(0, comment).Trim();
                    }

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

        // ===================== LOCATIONS =====================

        private static string PublicDocuments =>
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);

        private static string MyDocuments =>
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        private static string RoamingAppData =>
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        private static string ProgramData =>
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        private IEnumerable<string> GetJsonSaveRoots()
        {
            var roots = new List<string>();
            if (!string.IsNullOrWhiteSpace(RoamingAppData))
            {
                roots.Add(Path.Combine(RoamingAppData, "Goldberg SteamEmu Saves"));
                roots.Add(Path.Combine(RoamingAppData, "GSE Saves"));
                roots.Add(Path.Combine(RoamingAppData, "EMPRESS"));
            }

            roots.AddRange(_providerSettings.AdditionalSaveFolders ?? new List<string>());
            return roots;
        }

        private static IEnumerable<string> GetCodexRuneRoots()
        {
            if (!string.IsNullOrWhiteSpace(PublicDocuments))
            {
                yield return Path.Combine(PublicDocuments, "Steam", "CODEX");
                yield return Path.Combine(PublicDocuments, "Steam", "RUNE");
            }

            if (!string.IsNullOrWhiteSpace(RoamingAppData))
            {
                yield return Path.Combine(RoamingAppData, "Steam", "CODEX");
                yield return Path.Combine(RoamingAppData, "Steam", "RUNE");
            }
        }

        private static IEnumerable<string> GetOnlineFixRoots()
        {
            if (!string.IsNullOrWhiteSpace(PublicDocuments))
            {
                yield return Path.Combine(PublicDocuments, "OnlineFix");
            }
        }

        private static IEnumerable<string> GetSkidrowRoots()
        {
            if (!string.IsNullOrWhiteSpace(MyDocuments))
            {
                yield return Path.Combine(MyDocuments, "SKIDROW");
                yield return Path.Combine(MyDocuments, "DARKSiDERS");
            }
        }

        private static IEnumerable<string> GetAli213Roots()
        {
            if (!string.IsNullOrWhiteSpace(MyDocuments))
            {
                yield return Path.Combine(MyDocuments, "VALVE");
            }
        }

        private IEnumerable<string> GetProgramDataSteamUsers()
        {
            if (string.IsNullOrWhiteSpace(ProgramData))
            {
                return Enumerable.Empty<string>();
            }

            try
            {
                var steamRoot = Path.Combine(ProgramData, "Steam");
                return Directory.Exists(steamRoot)
                    ? Directory.GetDirectories(steamRoot)
                    : Enumerable.Empty<string>();
            }
            catch
            {
                return Enumerable.Empty<string>();
            }
        }

        internal bool HasAnyProgressFile(int appId)
        {
            if (appId <= 0)
            {
                return false;
            }

            try
            {
                var appIdText = appId.ToString(CultureInfo.InvariantCulture);

                foreach (var root in GetJsonSaveRoots())
                {
                    if (string.IsNullOrWhiteSpace(root))
                    {
                        continue;
                    }

                    if (File.Exists(Path.Combine(root, appIdText, "achievements.json")) ||
                        File.Exists(Path.Combine(root, appIdText, "remote", appIdText, "achievements.json")))
                    {
                        return true;
                    }
                }

                foreach (var root in GetCodexRuneRoots())
                {
                    if (File.Exists(Path.Combine(root, appIdText, "achievements.ini")))
                    {
                        return true;
                    }
                }

                foreach (var root in GetOnlineFixRoots())
                {
                    if (File.Exists(Path.Combine(root, appIdText, "stats", "achievements.ini")))
                    {
                        return true;
                    }
                }

                foreach (var root in GetSkidrowRoots())
                {
                    if (File.Exists(Path.Combine(root, appIdText, "SteamEmu", "UserStats", "achiev.ini")))
                    {
                        return true;
                    }
                }

                foreach (var root in GetAli213Roots())
                {
                    if (File.Exists(Path.Combine(root, appIdText, "ALI213", "Stats", "Achievements.Bin")))
                    {
                        return true;
                    }
                }

                foreach (var user in GetProgramDataSteamUsers())
                {
                    if (File.Exists(Path.Combine(user, appIdText, "stats", "achievements.ini")))
                    {
                        return true;
                    }
                }

                var sse = Path.Combine(RoamingAppData ?? string.Empty, "SmartSteamEmu", appIdText, "stats.bin");
                return File.Exists(sse);
            }
            catch
            {
                return false;
            }
        }

        // ===================== PROGRESS =====================

        private Dictionary<string, ProgressState> ReadAllProgress(Game game, int appId, List<AchievementDefinition> definitions)
        {
            var result = new Dictionary<string, ProgressState>(StringComparer.OrdinalIgnoreCase);
            var appIdText = appId.ToString(CultureInfo.InvariantCulture);

            foreach (var root in GetJsonSaveRoots())
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                ReadJsonProgress(Path.Combine(root, appIdText, "achievements.json"), result);
                ReadJsonProgress(Path.Combine(root, appIdText, "remote", appIdText, "achievements.json"), result);
            }

            foreach (var root in GetCodexRuneRoots())
            {
                ReadIniProgress(Path.Combine(root, appIdText, "achievements.ini"), result, IniFlavor.Default);
            }

            foreach (var root in GetOnlineFixRoots())
            {
                ReadIniProgress(Path.Combine(root, appIdText, "stats", "achievements.ini"), result, IniFlavor.Default);
            }

            foreach (var root in GetSkidrowRoots())
            {
                ReadSkidrowProgress(Path.Combine(root, appIdText, "SteamEmu", "UserStats", "achiev.ini"), result);
            }

            foreach (var root in GetAli213Roots())
            {
                ReadIniProgress(Path.Combine(root, appIdText, "ALI213", "Stats", "Achievements.Bin"), result, IniFlavor.Default);
            }

            foreach (var user in GetProgramDataSteamUsers())
            {
                ReadIniProgress(Path.Combine(user, appIdText, "stats", "achievements.ini"), result, IniFlavor.Default);
            }

            ReadSseProgress(
                Path.Combine(RoamingAppData ?? string.Empty, "SmartSteamEmu", appIdText, "stats.bin"),
                definitions,
                result);

            // The mirror written by this provider lives inside the game folder, so a restored
            // backup (Ludusavi or any folder copy) brings the unlocks back even when the
            // emulator's own save file was lost.
            foreach (var folder in GetGameFolders(game))
            {
                var mirror = Path.Combine(folder, MirrorFileName);
                if (!File.Exists(mirror))
                {
                    continue;
                }

                try
                {
                    ParseMirrorInto(File.ReadAllText(mirror), result);
                }
                catch (Exception ex)
                {
                    _logger?.Warn($"[SteamEmulator] Unreadable achievement mirror at '{mirror}' ({ex.Message}).");
                }
            }

            return result;
        }

        /// <summary>
        /// Writes a small mirror of the unlocked achievements into the game folder so backup
        /// tools that copy the game directory keep the local progress next to the save data.
        /// Failures (read-only or protected folders) are ignored.
        /// </summary>
        private void WriteMirror(Game game, int appId, List<AchievementDetail> achievements)
        {
            if (!_providerSettings.MirrorAchievementsToGameFolder || string.IsNullOrWhiteSpace(appId.ToString(CultureInfo.InvariantCulture)))
            {
                return;
            }

            var folder = GetGameFolders(game).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            try
            {
                var unlocked = achievements?
                    .Where(achievement => achievement != null && achievement.Unlocked && !string.IsNullOrWhiteSpace(achievement.ApiName))
                    .Select(achievement => new JObject
                    {
                        ["name"] = achievement.ApiName,
                        ["unlocked"] = true,
                        ["unlockTimeUtc"] = achievement.UnlockTimeUtc?.ToString("o", CultureInfo.InvariantCulture)
                    })
                    .ToList() ?? new List<JObject>();

                var payload = new JObject
                {
                    ["provider"] = SteamEmulatorDataProvider.ProviderKeyName,
                    ["appId"] = appId,
                    ["gameName"] = game.Name,
                    ["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    ["achievements"] = new JArray(unlocked)
                };

                var path = Path.Combine(folder, MirrorFileName);
                File.WriteAllText(path, payload.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                _logger?.Debug($"[SteamEmulator] '{game?.Name}': could not write achievement mirror ({ex.Message}).");
            }
        }

        /// <summary>
        /// Reads the provider's own mirror file:
        /// <c>{ "achievements": [ { "name", "unlocked", "unlockTimeUtc" } ] }</c>.
        /// </summary>
        internal static void ParseMirrorInto(string json, Dictionary<string, ProgressState> target)
        {
            if (string.IsNullOrWhiteSpace(json) || target == null)
            {
                return;
            }

            JToken root;
            try
            {
                root = JToken.Parse(json);
            }
            catch
            {
                return;
            }

            if (!(root["achievements"] is JArray rows))
            {
                return;
            }

            foreach (var row in rows.OfType<JObject>())
            {
                var name = ReadString(row, "name", "Name", "apiName");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var unlocked = ReadBool(row, "unlocked", "Unlocked", "earned", "achieved");
                DateTime? unlockTime = null;
                var raw = ReadString(row, "unlockTimeUtc", "unlockTime", "earned_time");
                if (!string.IsNullOrWhiteSpace(raw) &&
                    DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                {
                    unlockTime = parsed.ToUniversalTime();
                }

                if (!unlocked && !unlockTime.HasValue)
                {
                    continue;
                }

                Merge(target, name, new ProgressState
                {
                    Unlocked = true,
                    UnlockTimeUtc = unlockTime
                });
            }
        }

        private void ReadJsonProgress(string path, Dictionary<string, ProgressState> target)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                ParseProgressInto(File.ReadAllText(path), target);
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[SteamEmulator] Unreadable progress at '{path}' ({ex.Message}).");
            }
        }

        private void ReadIniProgress(string path, Dictionary<string, ProgressState> target, IniFlavor flavor)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                ParseIniProgressInto(File.ReadAllLines(path), target, flavor);
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[SteamEmulator] Unreadable emulator ini at '{path}' ({ex.Message}).");
            }
        }

        private void ReadSkidrowProgress(string path, Dictionary<string, ProgressState> target)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                ParseSkidrowProgressInto(File.ReadAllLines(path), target);
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[SteamEmulator] Unreadable SKIDROW/DARKSiDERS file at '{path}' ({ex.Message}).");
            }
        }

        /// <summary>
        /// SmartSteamEmu stores fixed 24-byte records: a 4-byte count header, then each record's
        /// first 4 bytes hold the CRC32 of the achievement name (stored big-endian) and bytes 8-11
        /// the unlock time. Names are recovered from the CRC of the known definitions.
        /// </summary>
        private void ReadSseProgress(string path, List<AchievementDefinition> definitions, Dictionary<string, ProgressState> target)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || definitions == null || definitions.Count == 0)
            {
                return;
            }

            try
            {
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var definition in definitions)
                {
                    if (string.IsNullOrWhiteSpace(definition.Name))
                    {
                        continue;
                    }

                    var hash = FormatCrcHash(Crc32.Compute(Encoding.ASCII.GetBytes(definition.Name)));
                    if (!names.ContainsKey(hash))
                    {
                        names.Add(hash, definition.Name);
                    }
                }

                var bytes = File.ReadAllBytes(path);
                if (bytes.Length < 4)
                {
                    return;
                }

                var recordCount = BitConverter.ToInt32(bytes, 0);
                var usable = Math.Min(recordCount, (bytes.Length - 4) / 24);
                for (var i = 0; i < usable; i++)
                {
                    var offset = 4 + (i * 24);
                    var nameBytes = new[] { bytes[offset + 3], bytes[offset + 2], bytes[offset + 1], bytes[offset] };
                    var hash = FormatCrcHash(nameBytes);
                    if (!names.TryGetValue(hash, out var name))
                    {
                        continue;
                    }

                    var unlockTime = BitConverter.ToInt32(bytes, offset + 8);
                    if (unlockTime <= 0)
                    {
                        continue;
                    }

                    target[name] = new ProgressState
                    {
                        Unlocked = true,
                        UnlockTimeUtc = FromUnixSeconds(unlockTime)
                    };
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[SteamEmulator] Unreadable SmartSteamEmu stats at '{path}' ({ex.Message}).");
            }
        }

        private static string FormatCrcHash(byte[] hash)
        {
            return string.Join("-", hash.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        }

        private static DateTime? FromUnixSeconds(long seconds)
        {
            if (seconds <= 0)
            {
                return null;
            }

            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
            }
            catch
            {
                return null;
            }
        }

        // ===================== DEFINITIONS =====================

        private bool HasLocalDefinitions(Game game)
        {
            return GetLocalDefinitionFolders(game)
                .Any(folder => File.Exists(Path.Combine(folder, "steam_settings", "achievements.json")));
        }

        private bool HasEmulatorMarkers(Game game)
        {
            var folders = GetGameFolders(game).ToList();
            return HasEmulatorMarkers(folders.Concat(GetNestedGameFolders(folders, 2)));
        }

        private static bool HasEmulatorMarkers(IEnumerable<string> folders)
        {
            if (folders == null)
            {
                return false;
            }

            foreach (var folder in folders)
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    continue;
                }

                if (MarkerCache.TryGetValue(folder, out var cached))
                {
                    if (cached)
                    {
                        return true;
                    }

                    continue;
                }

                var isMarker = Directory.Exists(Path.Combine(folder, "steam_settings")) ||
                               EmulatorMarkerFiles.Any(marker => File.Exists(Path.Combine(folder, marker)));

                MarkerCache[folder] = isMarker;
                if (isMarker)
                {
                    return true;
                }
            }

            return false;
        }

        private IEnumerable<string> GetLocalDefinitionFolders(Game game)
        {
            var roots = GetGameFolders(game).ToList();
            return roots.Concat(GetNestedGameFolders(roots, 2));
        }

        private List<AchievementDefinition> ReadLocalDefinitions(Game game)
        {
            var result = new List<AchievementDefinition>();
            foreach (var folder in GetLocalDefinitionFolders(game))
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

        internal static void ParseProgressInto(string json, Dictionary<string, ProgressState> target)
        {
            if (string.IsNullOrWhiteSpace(json) || target == null)
            {
                return;
            }

            JToken root;
            try
            {
                root = JToken.Parse(json);
            }
            catch
            {
                return;
            }

            var rows = root as JArray ?? root["achievements"] as JArray ?? root["Achievements"] as JArray;
            if (rows != null)
            {
                foreach (var row in rows.OfType<JObject>())
                {
                    var name = ReadString(row, "name", "Name", "apiName");
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        Merge(target, name, ReadProgressState(row));
                    }
                }

                return;
            }

            if (root is JObject map)
            {
                foreach (var property in map.Properties())
                {
                    if (!(property.Value is JObject state))
                    {
                        continue;
                    }

                    if (state["achieved"] != null || state["Achieved"] != null ||
                        state["earned"] != null || state["Earned"] != null ||
                        state["unlocked"] != null || state["Unlocked"] != null ||
                        state["unlock_time"] != null || state["unlocktime"] != null ||
                        state["earned_time"] != null)
                    {
                        Merge(target, property.Name, ReadProgressState(state));
                    }
                }
            }
        }

        internal static void ParseIniProgressInto(string[] lines, Dictionary<string, ProgressState> target, IniFlavor flavor)
        {
            if (lines == null || target == null)
            {
                return;
            }

            string current = null;
            var achieved = false;
            long unlockTime = 0;

            void Flush()
            {
                if (string.IsNullOrWhiteSpace(current))
                {
                    return;
                }

                if (achieved || unlockTime > 0)
                {
                    Merge(target, current, new ProgressState
                    {
                        Unlocked = true,
                        UnlockTimeUtc = FromUnixSeconds(unlockTime)
                    });
                }

                current = null;
                achieved = false;
                unlockTime = 0;
            }

            foreach (var raw in lines)
            {
                var line = (raw ?? string.Empty).Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    Flush();
                    var section = line.Substring(1, line.Length - 2).Trim();
                    if (IsIgnoredSection(section))
                    {
                        continue;
                    }

                    current = section;
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var key = line.Substring(0, separator).Trim();
                var value = line.Substring(separator + 1).Trim().Trim('"');

                if (key.Equals("HaveAchieved", StringComparison.OrdinalIgnoreCase))
                {
                    achieved = value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
                }
                else if (key.Equals("achieved", StringComparison.OrdinalIgnoreCase))
                {
                    achieved = value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1";
                }
                else if (key.Equals("State", StringComparison.OrdinalIgnoreCase))
                {
                    achieved = value != "0" && value.Trim('0').Length > 0;
                }
                else if (key.Equals("UnlockTime", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("HaveAchievedTime", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("timestamp", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("Time", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    {
                        unlockTime = parsed;
                    }
                }
            }

            Flush();
        }

        internal static void ParseSkidrowProgressInto(string[] lines, Dictionary<string, ProgressState> target)
        {
            if (lines == null || target == null)
            {
                return;
            }

            var inSection = false;
            foreach (var raw in lines)
            {
                var line = (raw ?? string.Empty).Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    inSection = line.Equals("[AchievementsUnlockTimes]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inSection)
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var name = line.Substring(0, separator).Trim();
                var value = line.Substring(separator + 1).Trim();
                if (name.Length == 0 ||
                    !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ||
                    seconds <= 0)
                {
                    continue;
                }

                Merge(target, name, new ProgressState
                {
                    Unlocked = true,
                    UnlockTimeUtc = FromUnixSeconds(seconds)
                });
            }
        }

        private static bool IsIgnoredSection(string section)
        {
            return string.Equals(section, "Steam", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(section, "Stats", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(section, "AchievementsUnlockTimes", StringComparison.OrdinalIgnoreCase);
        }

        private static void Merge(Dictionary<string, ProgressState> target, string name, ProgressState state)
        {
            if (target == null || string.IsNullOrWhiteSpace(name) || state == null)
            {
                return;
            }

            if (target.TryGetValue(name, out var existing))
            {
                if (existing.Unlocked && !state.Unlocked)
                {
                    return;
                }

                if (existing.Unlocked && state.Unlocked)
                {
                    // Keep the earliest recorded unlock so several emulators agree on one date.
                    if (existing.UnlockTimeUtc.HasValue &&
                        state.UnlockTimeUtc.HasValue &&
                        existing.UnlockTimeUtc <= state.UnlockTimeUtc)
                    {
                        return;
                    }
                }
            }

            target[name] = state;
        }

        private static ProgressState ReadProgressState(JObject row)
        {
            var state = new ProgressState
            {
                Unlocked = ReadBool(row, "achieved", "Achieved", "earned", "Earned", "unlocked", "Unlocked")
            };

            var unlock = ReadLong(row, "unlock_time", "unlockTime", "unlocktime", "UnlockTime",
                "earned_time", "earnedTime", "unlockedAt", "timestamp");
            state.UnlockTimeUtc = FromUnixSeconds(unlock ?? 0);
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
                if (token == null || token.Type == JTokenType.Null)
                {
                    continue;
                }

                // Json.NET turns ISO timestamps into Date tokens; keep them round-trippable
                // instead of returning the culture-formatted text.
                if (token.Type == JTokenType.Date)
                {
                    return token.Value<DateTime>().ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
                }

                var value = token.ToString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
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

    internal enum IniFlavor
    {
        Default
    }

    /// <summary>
    /// Classic CRC32 (poly 0xEDB88320) used by SmartSteamEmu to hash achievement names in stats.bin.
    /// </summary>
    internal static class Crc32
    {
        private static readonly uint[] Table = CreateTable();

        private static uint[] CreateTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var value = i;
                for (var bit = 0; bit < 8; bit++)
                {
                    value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
                }

                table[i] = value;
            }

            return table;
        }

        public static byte[] Compute(byte[] data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in data)
            {
                crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }

            crc ^= 0xFFFFFFFFu;
            return new[]
            {
                (byte)(crc >> 24),
                (byte)(crc >> 16),
                (byte)(crc >> 8),
                (byte)crc
            };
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

    internal sealed class AppIdCacheEntry
    {
        public int AppId { get; set; }
        public string Source { get; set; }
    }

    internal sealed class NoDataDiagnostic
    {
        public string GameName { get; set; }
        public int AppId { get; set; }
        public string Source { get; set; }
    }

    internal sealed class ProgressState
    {
        public bool Unlocked { get; set; }
        public DateTime? UnlockTimeUtc { get; set; }
    }
}
