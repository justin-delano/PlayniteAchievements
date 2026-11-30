using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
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
            "ALI213.ini"
        };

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

            var definitions = ReadLocalDefinitions(game);
            if (definitions.Count == 0)
            {
                definitions = FetchSteamDefinitions(appId);
            }

            cancel.ThrowIfCancellationRequested();

            var progress = ReadAllProgress(game, appId, definitions);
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
            if (TryResolveAppIdInFolders(folders, out appId, out source))
            {
                return true;
            }

            // Repacks often keep the emulator files one folder down (e.g. "Game" inside the
            // installed root), so check the immediate children before giving up.
            var cacheKey = string.Join("|", folders);
            if (AppIdCache.TryGetValue(cacheKey, out var cached))
            {
                appId = cached.AppId;
                source = cached.Source;
                return appId > 0;
            }

            var nested = GetNestedGameFolders(folders).ToList();
            var found = nested.Count > 0 && TryResolveAppIdInFolders(nested, out appId, out source);
            if (found)
            {
                source = source + " (subfolder)";
            }

            AppIdCache[cacheKey] = new AppIdCacheEntry { AppId = found ? appId : 0, Source = source };
            return found;
        }

        /// <summary>
        /// Resolves the app id from a list of folders: <c>steam_appid.txt</c>, the
        /// <c>steam_settings</c> copy, and every emulator ini file.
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
            }

            return false;
        }

        private static IEnumerable<string> GetNestedGameFolders(IEnumerable<string> folders)
        {
            foreach (var folder in folders)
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
                    yield return child;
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
            return GetGameFolders(game).Any(folder =>
                File.Exists(Path.Combine(folder, "steam_settings", "achievements.json")));
        }

        private bool HasEmulatorMarkers(Game game)
        {
            return GetGameFolders(game).Any(folder =>
                File.Exists(Path.Combine(folder, "steam_api64.dll")) ||
                File.Exists(Path.Combine(folder, "steam_api.dll")) ||
                File.Exists(Path.Combine(folder, "SmartSteamEmu.ini")) ||
                File.Exists(Path.Combine(folder, "steam_emu.ini")) ||
                File.Exists(Path.Combine(folder, "ALI213.ini")) ||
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

    internal sealed class ProgressState
    {
        public bool Unlocked { get; set; }
        public DateTime? UnlockTimeUtc { get; set; }
    }
}
