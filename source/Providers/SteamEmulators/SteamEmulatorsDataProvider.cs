using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteAchievements.Common;
using PlayniteAchievements.Models;
using PlayniteAchievements.Models.Achievements;
using PlayniteAchievements.Providers.Manual;
using PlayniteAchievements.Providers.Overrides;
using PlayniteAchievements.Providers.Settings;
using PlayniteAchievements.Providers.Steam;
using PlayniteAchievements.Services.GameCustomData;
using PlayniteAchievements.Services.Refresh;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PlayniteAchievements.Providers.SteamEmulators
{
    /// <summary>
    /// Tracks achievements of games run through Steam emulators. Unlocks come from the emulator save
    /// files; the achievement list comes from Steam (through this plugin's Steam sign-in) or from the
    /// game's own steam_settings\achievements.json.
    /// </summary>
    internal sealed class SteamEmulatorsDataProvider : DataProviderBase<SteamEmulatorsSettings>, IDataProvider, IProviderOverride, IInGameProgressSource
    {
        public const string Key = "SteamEmulators";

        private static readonly TimeSpan ContextLifetime = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan IndexLifetime = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan SteamRetryDelay = TimeSpan.FromMinutes(10);

        private readonly ILogger _logger;
        private readonly IPlayniteAPI _playniteApi;
        private readonly PlayniteAchievementsSettings _settings;
        private readonly ManualSourceRegistry _manualSourceRegistry;
        private readonly SteamEmuAchievementEngine _engine;

        private readonly object _cacheLock = new object();
        private readonly Dictionary<Guid, SteamEmuGameContext> _contexts = new Dictionary<Guid, SteamEmuGameContext>();
        private HashSet<string> _objectIdIndex;
        private DateTime _objectIdIndexBuiltUtc;
        private DateTime _steamDefinitionsRetryUtc = DateTime.MinValue;

        public SteamEmulatorsDataProvider(
            ILogger logger,
            PlayniteAchievementsSettings settings,
            IPlayniteAPI playniteApi,
            ManualSourceRegistry manualSourceRegistry)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _playniteApi = playniteApi;
            _manualSourceRegistry = manualSourceRegistry;
            _engine = new SteamEmuAchievementEngine(SteamEmuKnownFolders.FromEnvironment());
        }

        /// <summary>Without the shared manual sources: achievement lists then come only from the games' files.</summary>
        public SteamEmulatorsDataProvider(ILogger logger, PlayniteAchievementsSettings settings, IPlayniteAPI playniteApi)
            : this(logger, settings, playniteApi, null)
        {
        }

        public string ProviderName => ResourceProvider.GetString("LOCPlayAch_Provider_SteamEmulators");
        public string ProviderKey => Key;
        public string ProviderIconKey => "ProviderIconSteamEmulators";
        public string ProviderColorHex => "#F472B6";

        /// <summary>No account: the data is local files.</summary>
        public bool IsAuthenticated => true;

        public ISessionManager AuthSession => null;

        public PlayniteAchievements.Models.Friends.IFriendsProvider Friends => null;

        /// <summary>
        /// Binds a game to this provider, with an optional Steam app id for games whose id cannot be found
        /// in their files or links.
        /// </summary>
        public ProviderOverrideDescriptor OverrideDescriptor { get; } = ProviderOverrideDescriptor.Text(
            "LOCPlayAch_ManageAchievements_Overrides_ProviderValueLabel_SteamEmulators",
            raw =>
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return ProviderOverrideValidation.Valid(null);
                }

                return SteamAppIds.TryParse(raw) is int appId
                    ? ProviderOverrideValidation.Valid(appId.ToString(CultureInfo.InvariantCulture))
                    : ProviderOverrideValidation.InvalidId("1245620");
            },
            valueOptional: true);

        /// <summary>
        /// A game is this provider's when the user bound it here, or when a Steam app id can be found for it
        /// and an emulator save or achievement list exists for that id. Emulated console games are
        /// left to their emulator providers. The capability check never runs the deep folder search.
        /// </summary>
        public bool IsCapable(Game game)
        {
            if (game == null || game.Id == Guid.Empty)
            {
                return false;
            }

            if (TryGetOverride(game.Id, out _))
            {
                return true;
            }

            if (IsEmulatedGame(game))
            {
                return false;
            }

            var context = GetContext(game, allowCached: true, deepSearch: false);
            if (string.IsNullOrWhiteSpace(context.AppId))
            {
                return false;
            }

            var objectIds = SteamEmuSaveLocations.GetAlternativeObjectIds(context.AppId);
            var index = GetObjectIdIndex();
            if (objectIds.Any(index.Contains))
            {
                return true;
            }

            return SteamEmuGameDirectory.FindAchievementFiles(context.Scan, objectIds).Count > 0 ||
                   SteamEmuGameDirectory.FindSchemaFiles(context.Scan).Count > 0;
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

            InvalidateCaches();
            var language = _settings.Persisted?.GlobalLanguage ?? "english";

            return await ProviderRefreshExecutor.RunProviderGamesAsync(
                gamesToRefresh,
                onGameStarting,
                async (game, token) => new ProviderRefreshExecutor.ProviderGameResult
                {
                    Data = await BuildGameDataAsync(game, language, token).ConfigureAwait(false)
                },
                onGameCompleted,
                isAuthRequiredException: _ => false,
                onGameError: (game, ex, consecutiveErrors) =>
                {
                    _logger?.Error(ex, $"[Steam Emulators] Failed to read achievements for '{game?.Name}' ({game?.Id})");
                },
                delayBetweenGamesAsync: null,
                delayAfterErrorAsync: null,
                cancel).ConfigureAwait(false);
        }

        private async Task<GameAchievementData> BuildGameDataAsync(Game game, string language, CancellationToken cancel)
        {
            var context = GetContext(game, allowCached: false, deepSearch: true);
            if (string.IsNullOrWhiteSpace(context.AppId))
            {
                _logger?.Warn($"[Steam Emulators] No Steam app id found for '{game.Name}'. Set one in Manage Achievements > Platform Override > Steam Emulators.");
                return CreateGameData(game, context, 0, new List<AchievementDetail>());
            }

            var files = _engine.CollectFiles(CreateRequest(context, context.AppId));
            var unlocked = SteamEmuAchievementEngine.ReadUnlocked(files, out var readable, out var unreadable);
            _logger?.Debug(
                $"[Steam Emulators] '{game.Name}' appId={context.AppId}: {files.Count} save file(s), {readable} read, " +
                $"{unreadable} unreadable, {unlocked.Count} unlock(s).");

            // Every save file failed to read (locked or half written): keep the cached data rather
            // than replace it with an all-locked list.
            if (files.Count > 0 && readable == 0)
            {
                throw new IOException($"None of the {files.Count} emulator save file(s) for '{game.Name}' could be read.");
            }

            int.TryParse(context.AppId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId);
            var definitions = await ResolveDefinitionsAsync(game, context, appId, language, cancel).ConfigureAwait(false);
            var fromCache = false;
            if (definitions == null || definitions.Count == 0)
            {
                // No list from Steam or the game's files this time (for example a lapsed Steam
                // sign-in): reuse the last saved one, so its locked achievements are not deleted.
                definitions = LoadCachedDefinitions(game);
                fromCache = definitions != null;
            }

            var achievements = ApplyUnlocks(game, definitions, unlocked, addUnlistedUnlocks: fromCache);
            var data = CreateGameData(game, context, appId, achievements);
            data.KeepStoredMetadata = fromCache;
            return data;
        }

        private static List<AchievementDetail> LoadCachedDefinitions(Game game)
        {
            var cached = PlayniteAchievementsPlugin.Instance?.CacheManager?.LoadGameData(game.Id.ToString());
            if (cached?.Achievements == null ||
                cached.Achievements.Count == 0 ||
                !string.Equals(cached.ProviderKey, Key, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return cached.Achievements
                .Where(source => !string.IsNullOrWhiteSpace(source?.ApiName))
                .Select(source => new AchievementDetail
                {
                    ApiName = source.ApiName,
                    DisplayName = source.DisplayName,
                    Description = source.Description,
                    UnlockedIconPath = source.UnlockedIconPath,
                    LockedIconPath = source.LockedIconPath,
                    Points = source.Points,
                    ScaledPoints = source.ScaledPoints,
                    Tags = source.Tags,
                    CategoryKind = source.CategoryKind,
                    Category = source.Category,
                    TrophyType = source.TrophyType,
                    IsCapstone = source.IsCapstone,
                    Hidden = source.Hidden,
                    GlobalPercentUnlocked = source.GlobalPercentUnlocked,
                    Rarity = source.Rarity,
                    ProgressNum = source.ProgressNum,
                    ProgressDenom = source.ProgressDenom
                })
                .ToList();
        }

        private GameAchievementData CreateGameData(Game game, SteamEmuGameContext context, int appId, List<AchievementDetail> achievements)
        {
            return new GameAchievementData
            {
                LastUpdatedUtc = DateTime.UtcNow,
                ProviderKey = ProviderKey,
                ProviderPlatformKey = ProviderSettings.ShowAsSteam ? "Steam" : null,
                LibrarySourceName = game?.Source?.Name,
                HasAchievements = achievements.Count > 0 || appId > 0,
                GameName = game?.Name,
                AppId = appId,
                IsAppIdOverridden = context?.AppIdFromOverride == true,
                PlayniteGameId = game?.Id,
                Game = game,
                Achievements = achievements
            };
        }

        /// <summary>
        /// The achievement list, in the configured order of preference: the game's own
        /// steam_settings list, then Steam's. Null when neither is available.
        /// </summary>
        private async Task<List<AchievementDetail>> ResolveDefinitionsAsync(
            Game game,
            SteamEmuGameContext context,
            int appId,
            string language,
            CancellationToken cancel)
        {
            var local = ReadLocalDefinitions(context, appId, language);
            if (local != null && ProviderSettings.PreferLocalSchema)
            {
                return local;
            }

            if (ProviderSettings.UseSteamDefinitions && appId > 0)
            {
                var steam = await TryGetSteamDefinitionsAsync(game, appId, language, cancel).ConfigureAwait(false);
                if (steam != null && steam.Count > 0)
                {
                    return steam;
                }
            }

            return local;
        }

        private List<AchievementDetail> ReadLocalDefinitions(SteamEmuGameContext context, int appId, string language)
        {
            foreach (var schemaPath in SteamEmuGameDirectory.FindSchemaFiles(context.Scan))
            {
                var definitions = SteamEmuSchemaReader.TryRead(schemaPath, language);
                if (definitions == null)
                {
                    continue;
                }

                return definitions
                    .Select(definition => new AchievementDetail
                    {
                        ApiName = definition.Name,
                        DisplayName = definition.DisplayName,
                        Description = definition.Description ?? string.Empty,
                        Hidden = definition.Hidden,
                        UnlockedIconPath = ResolveIconPath(appId, definition.Icon),
                        LockedIconPath = ResolveIconPath(appId, definition.IconGray)
                    })
                    .ToList();
            }

            return null;
        }

        private static string ResolveIconPath(int appId, string icon)
        {
            if (string.IsNullOrWhiteSpace(icon))
            {
                return string.Empty;
            }

            if (Path.IsPathRooted(icon) ||
                icon.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                icon.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return icon;
            }

            // A bare file name: Steam's icon store.
            return appId > 0 ? SteamApiClient.BuildAchievementIconUrl(appId, icon) : string.Empty;
        }

        private async Task<List<AchievementDetail>> TryGetSteamDefinitionsAsync(
            Game game,
            int appId,
            string language,
            CancellationToken cancel)
        {
            lock (_cacheLock)
            {
                if (DateTime.UtcNow < _steamDefinitionsRetryUtc)
                {
                    return null;
                }
            }

            var steam = _manualSourceRegistry?.GetSourceByKey("Steam");
            if (steam == null)
            {
                return null;
            }

            try
            {
                return await steam
                    .GetAchievementsAsync(appId.ToString(CultureInfo.InvariantCulture), language, cancel)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (ManualSourceAuthenticationException)
            {
                // Not signed in to Steam: use local lists for a while instead of asking per game.
                lock (_cacheLock)
                {
                    _steamDefinitionsRetryUtc = DateTime.UtcNow + SteamRetryDelay;
                }

                _logger?.Info("[Steam Emulators] Steam achievement lists are unavailable until this plugin is signed in to Steam; using the games' steam_settings lists.");
                return null;
            }
            catch (Exception ex)
            {
                _logger?.Debug(ex, $"[Steam Emulators] Steam achievement list fetch failed for '{game?.Name}' (appId={appId}).");
                return null;
            }
        }

        /// <summary>
        /// Marks the listed achievements the save files unlock, matching API names ignoring case.
        /// With no list at all, the unlocks themselves become the list; with
        /// <paramref name="addUnlistedUnlocks"/>, unlocks the list lacks are added to it.
        /// </summary>
        private List<AchievementDetail> ApplyUnlocks(
            Game game,
            List<AchievementDetail> definitions,
            List<SteamEmuUnlockedAchievement> unlocked,
            bool addUnlistedUnlocks = false)
        {
            if (definitions == null || definitions.Count == 0)
            {
                return unlocked.Select(ToUnlockedDetail).ToList();
            }

            var unlockedByName = new Dictionary<string, SteamEmuUnlockedAchievement>(StringComparer.OrdinalIgnoreCase);
            foreach (var achievement in unlocked)
            {
                unlockedByName[achievement.Name] = achievement;
            }

            var matched = 0;
            foreach (var definition in definitions)
            {
                if (definition == null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(definition.ApiName) &&
                    unlockedByName.TryGetValue(definition.ApiName.Trim(), out var unlock))
                {
                    definition.Unlocked = true;
                    definition.UnlockTimeUtc = unlock.UnlockTimeUtc;
                    matched++;
                }
                else
                {
                    definition.Unlocked = false;
                    definition.UnlockTimeUtc = null;
                }
            }

            var result = definitions.Where(definition => definition != null).ToList();
            if (matched < unlockedByName.Count)
            {
                if (addUnlistedUnlocks)
                {
                    var listed = new HashSet<string>(
                        result
                            .Where(definition => !string.IsNullOrWhiteSpace(definition.ApiName))
                            .Select(definition => definition.ApiName.Trim()),
                        StringComparer.OrdinalIgnoreCase);
                    result.AddRange(unlocked.Where(achievement => !listed.Contains(achievement.Name)).Select(ToUnlockedDetail));
                }
                else
                {
                    _logger?.Debug($"[Steam Emulators] '{game?.Name}': {unlockedByName.Count - matched} unlock(s) name no listed achievement and were skipped.");
                }
            }

            return result;
        }

        private static AchievementDetail ToUnlockedDetail(SteamEmuUnlockedAchievement achievement)
        {
            return new AchievementDetail
            {
                ApiName = achievement.Name,
                DisplayName = achievement.Name,
                Description = string.Empty,
                Unlocked = true,
                UnlockTimeUtc = achievement.UnlockTimeUtc
            };
        }

        InGameProgressRegistration IInGameProgressSource.TryRegister(Game game, GameAchievementData cachedSchema)
        {
            if (game == null ||
                cachedSchema?.Achievements == null ||
                cachedSchema.Achievements.Count == 0 ||
                !string.Equals(cachedSchema.ProviderKey, ProviderKey, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var context = GetContext(game, allowCached: true, deepSearch: true);
            var appId = cachedSchema.AppId > 0
                ? cachedSchema.AppId.ToString(CultureInfo.InvariantCulture)
                : context.AppId;
            if (string.IsNullOrWhiteSpace(appId))
            {
                return null;
            }

            var request = CreateRequest(context, appId);
            var targets = _engine.GetWatchTargets(request);
            if (targets.Count == 0)
            {
                return null;
            }

            return new InGameProgressRegistration
            {
                ProviderKey = ProviderKey,
                // Missing folders are skipped by the watcher pool; the safety poll still re-reads them.
                WatchTargets = targets,
                PollInterval = InGameProgressRegistration.FileWatchSafetyPollInterval,
                // Emulator stamps are second-truncated and written by the game, so a clip anchors on
                // when the change was seen, as for linked files.
                UnlockAnchorPolicy = InGameUnlockAnchorPolicy.SourceObservation,
                State = request
            };
        }

        Task<IReadOnlyList<InGameProgressQueryResult>> IInGameProgressSource.QueryAsync(
            IReadOnlyList<InGameTrackingContext> games,
            CancellationToken cancellationToken)
        {
            var results = new List<InGameProgressQueryResult>();
            foreach (var tracking in games ?? Array.Empty<InGameTrackingContext>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var gameId = tracking?.Game?.Id ?? Guid.Empty;
                if (!(tracking?.Registration?.State is SteamEmuScanRequest request))
                {
                    results.Add(InGameProgressQueryResult.Failed(gameId, "no_state"));
                    continue;
                }

                var files = _engine.CollectFiles(request);
                var unlocked = SteamEmuAchievementEngine.ReadUnlocked(files, out var readable, out var unreadable);
                if (unreadable > 0 && readable == 0)
                {
                    results.Add(InGameProgressQueryResult.Failed(gameId, "file_unstable"));
                    continue;
                }

                var apiNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var achievement in tracking.CachedSchema?.Achievements ?? new List<AchievementDetail>())
                {
                    if (!string.IsNullOrWhiteSpace(achievement?.ApiName) && !apiNames.ContainsKey(achievement.ApiName.Trim()))
                    {
                        apiNames[achievement.ApiName.Trim()] = achievement.ApiName;
                    }
                }

                var observations = unlocked
                    .Where(achievement => apiNames.ContainsKey(achievement.Name))
                    .Select(achievement => new AchievementProgressObservation
                    {
                        ApiName = apiNames[achievement.Name],
                        Unlocked = true,
                        UnlockTimeUtc = achievement.UnlockTimeUtc
                    })
                    .ToList();

                results.Add(InGameProgressQueryResult.Succeeded(gameId, observations));
            }

            return Task.FromResult<IReadOnlyList<InGameProgressQueryResult>>(results);
        }

        internal List<string> GetExistingSaveRoots(IReadOnlyList<string> extraSaveFolders)
        {
            return _engine.GetExistingSaveRoots(extraSaveFolders ?? ProviderSettings.ExtraSaveFolders);
        }

        public ProviderSettingsViewBase CreateSettingsView() => new SteamEmulatorsSettingsView(_playniteApi, this);

        private SteamEmuScanRequest CreateRequest(SteamEmuGameContext context, string appId)
        {
            return new SteamEmuScanRequest
            {
                AppId = appId,
                ExtraSaveFolders = ProviderSettings.ExtraSaveFolders?.ToList() ?? new List<string>(),
                GameDirectory = context?.Scan ?? SteamEmuGameDirectoryScan.Empty
            };
        }

        private void InvalidateCaches()
        {
            lock (_cacheLock)
            {
                _contexts.Clear();
                _objectIdIndex = null;
            }
        }

        private HashSet<string> GetObjectIdIndex()
        {
            lock (_cacheLock)
            {
                if (_objectIdIndex == null || DateTime.UtcNow - _objectIdIndexBuiltUtc > IndexLifetime)
                {
                    _objectIdIndex = _engine.IndexObjectIds(ProviderSettings.ExtraSaveFolders);
                    _objectIdIndexBuiltUtc = DateTime.UtcNow;
                }

                return _objectIdIndex;
            }
        }

        private SteamEmuGameContext GetContext(Game game, bool allowCached, bool deepSearch)
        {
            var installDirectory = game?.InstallDirectory ?? string.Empty;
            lock (_cacheLock)
            {
                if (allowCached &&
                    _contexts.TryGetValue(game.Id, out var cached) &&
                    DateTime.UtcNow - cached.ResolvedUtc < ContextLifetime &&
                    string.Equals(cached.InstallDirectory, installDirectory, StringComparison.OrdinalIgnoreCase) &&
                    (cached.IsDeepSearch || !deepSearch))
                {
                    return cached;
                }
            }

            var context = ResolveContext(game, deepSearch);
            lock (_cacheLock)
            {
                _contexts[game.Id] = context;
            }

            return context;
        }

        /// <summary>
        /// Finds the game's Steam app id, in order: this provider's override, a Steam override or Steam
        /// library entry, the emulator files in the game folder, then a Steam store link.
        /// </summary>
        private SteamEmuGameContext ResolveContext(Game game, bool deepSearch)
        {
            var context = new SteamEmuGameContext
            {
                InstallDirectory = game?.InstallDirectory ?? string.Empty,
                IsDeepSearch = deepSearch,
                ResolvedUtc = DateTime.UtcNow
            };

            if (TryGetOverride(game.Id, out var overrideAppId) && !string.IsNullOrWhiteSpace(overrideAppId))
            {
                context.AppId = overrideAppId;
                context.AppIdFromOverride = true;
            }
            else if (SteamGameIdentity.TryGetSteamAppId(game, out var steamAppId))
            {
                context.AppId = steamAppId.ToString(CultureInfo.InvariantCulture);
            }

            if (ProviderSettings.ScanGameFolders && game.IsInstalled)
            {
                var executableDirectory = ResolveExecutableDirectory(game);
                if (!string.IsNullOrWhiteSpace(executableDirectory))
                {
                    context.Scan = SteamEmuGameDirectory.Scan(executableDirectory, deepSearch);
                }
            }

            if (string.IsNullOrWhiteSpace(context.AppId))
            {
                var candidates = SteamEmuGameDirectory.FindAppIdCandidates(context.Scan);
                if (candidates.Count > 1)
                {
                    var index = GetObjectIdIndex();
                    context.AppId = candidates.FirstOrDefault(index.Contains) ?? candidates[0];
                }
                else
                {
                    context.AppId = candidates.FirstOrDefault();
                }
            }

            if (string.IsNullOrWhiteSpace(context.AppId))
            {
                context.AppId = TryGetAppIdFromLinks(game);
            }

            return context;
        }

        /// <summary>
        /// The folder of the game's first runnable executable (play actions first), else its install
        /// folder. Null when neither exists.
        /// </summary>
        private string ResolveExecutableDirectory(Game game)
        {
            string installDirectory = null;
            try
            {
                installDirectory = PathExpansion.ExpandGamePath(_playniteApi, game, game.InstallDirectory)?.Trim().Trim('"');
                var actions = (game.GameActions ?? Enumerable.Empty<GameAction>())
                    .Where(action => action != null && action.Type == GameActionType.File && !string.IsNullOrWhiteSpace(action.Path))
                    .OrderByDescending(action => action.IsPlayAction);

                foreach (var action in actions)
                {
                    var path = PathExpansion.ExpandGamePath(_playniteApi, game, action.Path)?.Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        continue;
                    }

                    if (!Path.IsPathRooted(path))
                    {
                        var workingDirectory = PathExpansion.ExpandGamePath(_playniteApi, game, action.WorkingDir)?.Trim().Trim('"');
                        var baseDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                            ? installDirectory
                            : Path.IsPathRooted(workingDirectory) || string.IsNullOrWhiteSpace(installDirectory)
                                ? workingDirectory
                                : Path.Combine(installDirectory, workingDirectory);
                        if (string.IsNullOrWhiteSpace(baseDirectory))
                        {
                            continue;
                        }

                        path = Path.Combine(baseDirectory, path);
                    }

                    if (SteamEmuGameDirectory.FileExists(path))
                    {
                        return Path.GetDirectoryName(Path.GetFullPath(path));
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                _logger?.Debug($"[Steam Emulators] Could not resolve the executable of '{game?.Name}': {ex.Message}");
            }

            return SteamEmuGameDirectory.DirectoryExists(installDirectory)
                ? SteamEmuGameDirectory.SafeFullPath(installDirectory)
                : null;
        }

        private static string TryGetAppIdFromLinks(Game game)
        {
            foreach (var link in game?.Links ?? Enumerable.Empty<Link>())
            {
                var url = link?.Url;
                if (string.IsNullOrWhiteSpace(url) || url.IndexOf("/app/", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                var appId = SteamAppIds.TryParse(url);
                if (appId.HasValue)
                {
                    return appId.Value.ToString(CultureInfo.InvariantCulture);
                }
            }

            return null;
        }

        private static bool IsEmulatedGame(Game game)
        {
            return game.Roms?.Count > 0 ||
                   game.GameActions?.Any(action => action?.Type == GameActionType.Emulator) == true;
        }

        /// <summary>True when the game is bound to this provider; <paramref name="appId"/> is its override id, or null to detect.</summary>
        internal static bool TryGetOverride(Guid gameId, out string appId)
        {
            appId = null;
            if (!GameCustomDataLookup.TryGetProviderOverrideValue(gameId, Key, out var value))
            {
                return false;
            }

            appId = SteamAppIds.TryParse(value)?.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        private sealed class SteamEmuGameContext
        {
            public string AppId { get; set; }

            public bool AppIdFromOverride { get; set; }

            public string InstallDirectory { get; set; }

            public SteamEmuGameDirectoryScan Scan { get; set; } = SteamEmuGameDirectoryScan.Empty;

            public bool IsDeepSearch { get; set; }

            public DateTime ResolvedUtc { get; set; }
        }
    }
}
