using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteAchievements.Models;
using PlayniteAchievements.Models.Achievements;
using PlayniteAchievements.Providers.Overrides;
using PlayniteAchievements.Providers.Settings;

namespace PlayniteAchievements.Providers.SteamEmulator
{
    /// <summary>
    /// Tracks achievements for games that run through a local Steam emulator (Goldberg, GSE and
    /// compatible cracks) instead of the Steam client. Definitions come from the repack's
    /// <c>steam_settings</c> folder or the Steam Web API; progress is read from the emulator's
    /// per-app save folder.
    /// </summary>
    public sealed class SteamEmulatorDataProvider : DataProviderBase<SteamEmulatorSettings>, IDataProvider, IProviderOverride
    {
        internal const string ProviderKeyName = "SteamEmulator";

        private readonly ILogger _logger;
        private readonly SteamEmulatorScanner _scanner;

        public SteamEmulatorDataProvider(ILogger logger, PlayniteAchievementsSettings settings, IPlayniteAPI playniteApi)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            _scanner = new SteamEmulatorScanner(_logger, settings, ProviderSettings, this, playniteApi);
        }

        public ProviderOverrideDescriptor OverrideDescriptor { get; } = ProviderOverrideDescriptor.Text(
            "LOCPlayAch_ManageAchievements_Overrides_ProviderValueLabel_SteamEmulator",
            raw =>
            {
                var value = (raw ?? string.Empty).Trim();
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var appId) && appId > 0)
                {
                    return ProviderOverrideValidation.Valid(appId.ToString(CultureInfo.InvariantCulture));
                }

                return ProviderOverrideValidation.InvalidId("440");
            });

        public string ProviderName
        {
            get
            {
                var value = ResourceProvider.GetString("LOCPlayAch_Provider_SteamEmulator");
                return string.IsNullOrWhiteSpace(value) ? "Steam (emulator)" : value;
            }
        }

        public string ProviderKey => ProviderKeyName;

        public string ProviderIconKey => "ProviderIconSteamEmulator";

        public string ProviderColorHex => "#66C0F4";

        public bool IsAuthenticated => true;

        public ISessionManager AuthSession => null;

        public PlayniteAchievements.Models.Friends.IFriendsProvider Friends => null;

        public bool IsCapable(Game game) => _scanner.IsCapable(game);

        public Task<RebuildPayload> RefreshAsync(
            IReadOnlyList<Game> gamesToRefresh,
            Action<Game> onGameStarting,
            Func<Game, GameAchievementData, Task> onGameCompleted,
            CancellationToken cancel)
        {
            return _scanner.RefreshAsync(gamesToRefresh, onGameStarting, onGameCompleted, cancel);
        }

        public ProviderSettingsViewBase CreateSettingsView() => new SteamEmulatorSettingsView();

        internal static bool TryGetAppIdOverride(Guid gameId, out int appId)
        {
            appId = 0;
            return Services.GameCustomData.GameCustomDataLookup.TryGetProviderOverrideValue(
                       gameId,
                       ProviderKeyName,
                       out var raw) &&
                   int.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out appId) &&
                   appId > 0;
        }
    }
}
