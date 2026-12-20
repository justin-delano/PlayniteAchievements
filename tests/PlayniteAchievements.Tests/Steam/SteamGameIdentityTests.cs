using Microsoft.VisualStudio.TestTools.UnitTesting;
using Playnite.SDK.Models;
using PlayniteAchievements.Providers.Steam;
using System;

namespace PlayniteAchievements.Steam.Tests
{
    [TestClass]
    public class SteamGameIdentityTests
    {
        [DataTestMethod]
        [DataRow("cb91dfc9-b977-43bf-8e70-55f46e410fab")]
        [DataRow("830c8e97-99ec-4cb0-8710-10b61b39b433")]
        public void TryGetSteamAppId_UsesOriginalAppId(string pluginId)
        {
            var game = new Game { PluginId = Guid.Parse(pluginId), GameId = "440" };

            Assert.IsTrue(SteamGameIdentity.TryGetSteamAppId(game, out var appId));
            Assert.AreEqual(440, appId);
        }

        [TestMethod]
        public void TryGetSteamAppId_RejectsNumericIdFromOtherLibrary()
        {
            var game = new Game { PluginId = Guid.NewGuid(), GameId = "440" };

            Assert.IsFalse(SteamGameIdentity.TryGetSteamAppId(game, out _));
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("0")]
        [DataRow("-1")]
        [DataRow("steam:440")]
        [DataRow("2147483648")]
        public void TryGetSteamAppId_RejectsInvalidAppId(string gameId)
        {
            var game = new Game { PluginId = SteamGameIdentity.AureliaPluginId, GameId = gameId };

            Assert.IsFalse(SteamGameIdentity.TryGetSteamAppId(game, out _));
        }
    }
}
