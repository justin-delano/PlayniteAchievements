using Playnite.SDK.Models;
using PlayniteAchievements.Services;
using PlayniteAchievements.Services.GameCustomData;
using System;
using System.Globalization;

namespace PlayniteAchievements.Providers.Steam
{
    internal static class SteamGameIdentity
    {
        internal static readonly Guid SteamPluginId = Guid.Parse("CB91DFC9-B977-43BF-8E70-55F46E410FAB");
        internal static readonly Guid AureliaPluginId = Guid.Parse("830C8E97-99EC-4CB0-8710-10B61B39B433");

        internal static bool IsSteamLibrary(Guid pluginId) =>
            pluginId == SteamPluginId || pluginId == AureliaPluginId;

        internal static bool TryGetSteamAppId(Game game, out int appId)
        {
            appId = 0;
            if (game == null)
            {
                return false;
            }

            if (GameCustomDataLookup.TryGetSteamAppIdOverride(game.Id, out appId))
            {
                return true;
            }

            if (!IsSteamLibrary(game.PluginId))
            {
                return false;
            }

            return TryGetPositiveId(game.GameId, out appId);
        }

        internal static bool TryGetPositiveId(string value, out int id)
        {
            return int.TryParse(
                       (value ?? string.Empty).Trim(),
                       NumberStyles.Integer,
                       CultureInfo.InvariantCulture,
                       out id) &&
                   id > 0;
        }
    }
}
