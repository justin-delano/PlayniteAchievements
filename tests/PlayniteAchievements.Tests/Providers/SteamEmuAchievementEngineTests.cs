using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Providers.SteamEmulators;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace PlayniteAchievements.Tests.Providers
{
    [TestClass]
    public sealed class SteamEmuAchievementEngineTests
    {
        private string _root;
        private SteamEmuKnownFolders _folders;

        [TestInitialize]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "PlayAchSteamEmuTests_" + Guid.NewGuid().ToString("N"));
            _folders = new SteamEmuKnownFolders
            {
                AppData = Path.Combine(_root, "Roaming"),
                LocalAppData = Path.Combine(_root, "Local"),
                Documents = Path.Combine(_root, "Documents"),
                PublicDocuments = Path.Combine(_root, "PublicDocuments"),
                ProgramData = Path.Combine(_root, "ProgramData")
            };
        }

        [TestCleanup]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }

        // 1700000000 = 0x6553F100, stored little-endian as hex "00F15365" by RLD! and 3DM.
        private static readonly DateTime Base = DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcDateTime;

        // The emulator is passed by name: SteamEmulator is internal and cannot type a public test parameter.
        [DataTestMethod]
        [DataRow("Codex", "[SteamAchievements]\n00000=ACH_A\nCount=1\n[ACH_A]\nAchieved=1\nUnlockTime=1700000000\n[ACH_B]\nAchieved=0\nUnlockTime=0\n")]
        [DataRow("Rune", "[ACH_A]\nAchieved=1\nUnlockTime=1700000000\n")]
        [DataRow("OnlineFix", "[ACH_A]\nachieved=true\ntimestamp=1700000000\n[ACH_B]\nachieved=false\n")]
        [DataRow("OnlineFix", "[ACH_A]\nAchieved=true\nTimeUnlocked=1700000000\n")]
        [DataRow("Goldberg", "{\"ACH_A\":{\"earned\":true,\"earned_time\":1700000000},\"ACH_B\":{\"earned\":false,\"earned_time\":0}}")]
        [DataRow("Empress", "[{\"name\":\"ACH_A\",\"earned\":true,\"earned_time\":1700000000},{\"name\":\"ACH_B\",\"earned\":0}]")]
        [DataRow("UserStats", "[ACHIEVEMENTS]\n\"ACH_A\" = {unlocked = true, time = 1700000000}\n\"ACH_B\" = {unlocked = false, time = 0}\n")]
        [DataRow("Rld", "[Steam]\nAppID=1\n[ACH_A]\nState=0100000000\nTime=00F15365\n[ACH_B]\nState=0000000000\n")]
        [DataRow("Skidrow", "[Achievements]\nACH_A=1@100@1700000000\nACH_B=0@0@0\n")]
        [DataRow("ThreeDM", "[State]\nACH_A=0101\nACH_B=0000\n[Time]\nACH_A=00F15365\n")]
        [DataRow("Ali213", "[ACH_A]\nHaveAchieved=1\nHaveAchievedTime=1700000000\n[ACH_B]\nHaveAchieved=0\n")]
        [DataRow("CreamApi", "[ACH_A]\nachieved=true\nunlocktime=1700000\n[ACH_B]\nachieved=false\n")]
        [DataRow("Razor1911", "ACH_A 1 1700000000\nACH_B 0 0\n")]
        public void Parse_EachEmulatorFormat_ReadsOnlyUnlockedAchievementWithItsTime(string emulatorName, string text)
        {
            var emulator = (SteamEmulator)Enum.Parse(typeof(SteamEmulator), emulatorName);

            var unlocked = SteamEmuAchievementParser.Parse(emulator, text);

            Assert.AreEqual(1, unlocked.Count);
            Assert.AreEqual("ACH_A", unlocked[0].Name);
            Assert.AreEqual(Base, unlocked[0].UnlockTimeUtc);
        }

        [TestMethod]
        public void Parse_ZeroTime_KeepsUnlockWithoutTime()
        {
            var unlocked = SteamEmuAchievementParser.Parse(SteamEmulator.Codex, "[ACH_A]\nAchieved=1\nUnlockTime=0\n");

            Assert.AreEqual(1, unlocked.Count);
            Assert.IsNull(unlocked[0].UnlockTimeUtc);
        }

        [TestMethod]
        public void Parse_UserStatsWithoutTime_KeepsUnlockWithoutTime()
        {
            var unlocked = SteamEmuAchievementParser.Parse(
                SteamEmulator.UserStats,
                "[ACHIEVEMENTS]\n\"ACH_A\" = {unlocked = true}\n\"ACH_B\" = {unlocked = true, time = soon}\n");

            CollectionAssert.AreEquivalent(new[] { "ACH_A", "ACH_B" }, unlocked.Select(a => a.Name).ToList());
            Assert.IsTrue(unlocked.All(a => a.UnlockTimeUtc == null));
        }

        [TestMethod]
        public void Parse_ReopenedIniSection_KeepsEarlierKeys()
        {
            var unlocked = SteamEmuAchievementParser.Parse(
                SteamEmulator.Codex,
                "[ACH_A]\nAchieved=1\n[ach_a]\nUnlockTime=1700000000\n");

            Assert.AreEqual(1, unlocked.Count);
            Assert.AreEqual(Base, unlocked[0].UnlockTimeUtc);
        }

        [TestMethod]
        public void Parse_Razor1911WithExtraWhitespace_ReadsFields()
        {
            var unlocked = SteamEmuAchievementParser.Parse(
                SteamEmulator.Razor1911,
                "  ACH_A   1\t1700000000\nACH_B\t0\t0\n");

            Assert.AreEqual(1, unlocked.Count);
            Assert.AreEqual("ACH_A", unlocked[0].Name);
            Assert.AreEqual(Base, unlocked[0].UnlockTimeUtc);
        }

        [TestMethod]
        public void FromUnixSeconds_FutureTime_GivesNoTime()
        {
            Assert.IsNull(SteamEmuAchievementParser.FromUnixSeconds(DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds()));
        }

        [TestMethod]
        public void TryParse_HalfWrittenJson_FailsWithoutThrowing()
        {
            var path = Write(Path.Combine(_root, "broken.json"), "{\"ACH_A\":{\"earned\":tr");

            var ok = SteamEmuAchievementParser.TryParse(new SteamEmuAchievementFile(SteamEmulator.Goldberg, path), out var unlocked);

            Assert.IsFalse(ok);
            Assert.AreEqual(0, unlocked.Count);
        }

        [TestMethod]
        public void CollectFiles_FindsSharedNestedAndGameFolderSaves_AndMergesEarliestTime()
        {
            var exeDirectory = CreateUnrealGame();
            Write(Path.Combine(_folders.AppData, "GSE Saves", "12345", "achievements.json"),
                "{\"ACH_A\":{\"earned\":true,\"earned_time\":1700000500}}");
            Write(Path.Combine(_folders.AppData, "GSE Saves", "12345", "76561198000000000", "achievements.json"),
                "{\"ACH_A\":{\"earned\":true,\"earned_time\":1700000000},\"ACH_C\":{\"earned\":true,\"earned_time\":1700000300}}");
            Write(Path.Combine(_folders.PublicDocuments, "Steam", "CODEX", "12345", "achievements.ini"),
                "[ACH_B]\nAchieved=1\nUnlockTime=1700000200\n");

            var engine = new SteamEmuAchievementEngine(_folders);
            var files = engine.CollectFiles(new SteamEmuScanRequest { AppId = "12345", GameDirectory = SteamEmuGameDirectory.Scan(exeDirectory) });
            var unlocked = SteamEmuAchievementEngine.ReadUnlocked(files, out var readable, out var unreadable)
                .ToDictionary(a => a.Name, a => a.UnlockTimeUtc, StringComparer.OrdinalIgnoreCase);

            Assert.AreEqual(5, files.Count, string.Join(" | ", files));
            Assert.AreEqual(5, readable);
            Assert.AreEqual(0, unreadable);
            Assert.AreEqual(4, unlocked.Count);
            Assert.AreEqual(Base, unlocked["ACH_A"]);
            Assert.AreEqual(Base.AddSeconds(100), unlocked["ACH_B"]);
            Assert.AreEqual(Base.AddSeconds(300), unlocked["ACH_C"]);
            Assert.AreEqual(Base.AddSeconds(400), unlocked["ACH_D"]);
        }

        [TestMethod]
        public void CollectFiles_GameFolderSavesOfAnotherApp_AreIgnored()
        {
            var exeDirectory = CreateUnrealGame();
            Write(Path.Combine(exeDirectory, "steam_settings", "67890", "achievements.json"),
                "{\"ACH_OTHER\":{\"earned\":true,\"earned_time\":1700000000}}");

            var files = new SteamEmuAchievementEngine(_folders)
                .CollectFiles(new SteamEmuScanRequest { AppId = "12345", GameDirectory = SteamEmuGameDirectory.Scan(exeDirectory) });

            Assert.IsFalse(files.Any(file => file.FilePath.Contains("67890")), string.Join(" | ", files));
            Assert.IsFalse(SteamEmuAchievementEngine.ReadUnlocked(files, out _, out _).Any(a => a.Name == "ACH_OTHER"));
        }

        [TestMethod]
        public void IndexObjectIds_ListsOnlyAppIdsWithSaveFiles()
        {
            Write(Path.Combine(_folders.PublicDocuments, "Steam", "CODEX", "111", "achievements.ini"), "[X]\nAchieved=1\n");
            Write(Path.Combine(_folders.AppData, "GSE Saves", "222", "account", "achievements.json"), "{}");
            Directory.CreateDirectory(Path.Combine(_folders.PublicDocuments, "Steam", "CODEX", "333"));

            var index = new SteamEmuAchievementEngine(_folders).IndexObjectIds(null);

            CollectionAssert.AreEquivalent(new[] { "111", "222" }, index.ToList());
        }

        [TestMethod]
        public void GetWatchTargets_IncludesFilesNotWrittenYet()
        {
            var targets = new SteamEmuAchievementEngine(_folders).GetWatchTargets(new SteamEmuScanRequest { AppId = "12345" });

            Assert.IsTrue(targets.Any(path => path.EndsWith(Path.Combine("OnlineFix", "12345", "Stats", "Achievements.ini"), StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(targets.Any(path => path.EndsWith(Path.Combine("GSE Saves", "12345", "achievements.json"), StringComparison.OrdinalIgnoreCase)));
        }

        [TestMethod]
        public void CollectFiles_ExtraSaveFolder_IsReadLikeAnEmulatorRoot()
        {
            var extra = Path.Combine(_root, "MovedSaves");
            Write(Path.Combine(extra, "777", "achievements.json"), "{\"ACH_X\":{\"earned\":true,\"earned_time\":1700000000}}");
            var engine = new SteamEmuAchievementEngine(_folders);

            var files = engine.CollectFiles(new SteamEmuScanRequest { AppId = "777", ExtraSaveFolders = new[] { extra } });

            Assert.IsTrue(SteamEmuAchievementEngine.ReadUnlocked(files, out _, out _).Any(a => a.Name == "ACH_X"));
            Assert.IsTrue(engine.IndexObjectIds(new[] { extra }).Contains("777"));
        }

        [TestMethod]
        public void Scan_UnrealLayout_WalksUpToGameRootAndFindsAppIdAndSchema()
        {
            var exeDirectory = CreateUnrealGame();

            var scan = SteamEmuGameDirectory.Scan(exeDirectory);

            Assert.AreEqual(Path.Combine(_root, "Games", "MyGame"), SteamEmuGameDirectory.ResolveGameSearchRoot(exeDirectory), true);
            Assert.AreEqual(1, scan.SteamSettingsDirectories.Count);
            CollectionAssert.AreEqual(new[] { "12345" }, SteamEmuGameDirectory.FindAppIdCandidates(scan));
            Assert.AreEqual(1, SteamEmuGameDirectory.FindSchemaFiles(scan).Count);
        }

        [TestMethod]
        public void Scan_SteamSettingsDeepInGame_FoundOnlyByDeepSearch()
        {
            var gameRoot = Path.Combine(_root, "Games", "Deep");
            Write(Path.Combine(gameRoot, "Game.exe"), "stub");
            Write(Path.Combine(gameRoot, "tools", "emu", "steam_settings", "steam_appid.txt"), "4242");

            Assert.AreEqual(0, SteamEmuGameDirectory.Scan(gameRoot, deepSearch: false).SteamSettingsDirectories.Count);
            Assert.AreEqual(1, SteamEmuGameDirectory.Scan(gameRoot, deepSearch: true).SteamSettingsDirectories.Count);
        }

        [TestMethod]
        public void FindAppIdCandidates_OnlineFixConfig_PrefersRealAppIdAndSkipsSpacewar()
        {
            var gameRoot = Path.Combine(_root, "Games", "OfxGame");
            Write(Path.Combine(gameRoot, "Game.exe"), "stub");
            Write(Path.Combine(gameRoot, "OnlineFix.ini"), "[Main]\nRealAppId=424242\nFakeAppId=480\n");

            CollectionAssert.AreEqual(new[] { "424242" }, SteamEmuGameDirectory.FindAppIdCandidates(SteamEmuGameDirectory.Scan(gameRoot)));
        }

        [DataTestMethod]
        [DataRow(@"C:\", true)]
        [DataRow(@"C:\Games", true)]
        [DataRow(@"C:\Program Files", true)]
        [DataRow(@"D:\SteamLibrary\steamapps\common", true)]
        [DataRow(@"C:\Games\Foo", false)]
        public void IsUnsafePath_FlagsSystemAndLibraryFolders(string path, bool expected)
        {
            Assert.AreEqual(expected, SteamEmuGameDirectory.IsUnsafePath(path));
        }

        [TestMethod]
        public void SchemaReader_ReadsLocalizedTextHiddenFlagsAndIcons()
        {
            var exeDirectory = CreateUnrealGame();
            var schemaPath = SteamEmuGameDirectory.FindSchemaFiles(SteamEmuGameDirectory.Scan(exeDirectory)).Single();

            var german = SteamEmuSchemaReader.TryRead(schemaPath, "german");
            var english = SteamEmuSchemaReader.TryRead(schemaPath, "english");

            Assert.AreEqual(4, german.Count);
            Assert.AreEqual("Erste", german[0].DisplayName);
            Assert.AreEqual("First", english[0].DisplayName);
            Assert.IsFalse(german[0].Hidden);
            Assert.IsTrue(File.Exists(german[0].Icon));
            Assert.AreEqual(german[0].Icon, german[0].IconGray, "a missing gray icon falls back to the unlocked one");
            Assert.IsTrue(german[1].Hidden);
            Assert.AreEqual("0123456789abcdef0123456789abcdef01234567.jpg", german[1].Icon);
            Assert.IsNull(german[2].Icon, "a path leaving steam_settings is rejected");
        }

        /// <summary>
        /// MyGame\MyGame\Binaries\Win64 holds the executable and a Goldberg steam_settings folder;
        /// MyGame\Engine marks the game root.
        /// </summary>
        private string CreateUnrealGame()
        {
            var gameRoot = Path.Combine(_root, "Games", "MyGame");
            var exeDirectory = Path.Combine(gameRoot, "MyGame", "Binaries", "Win64");
            Directory.CreateDirectory(Path.Combine(gameRoot, "Engine"));
            Write(Path.Combine(gameRoot, "MyGame.exe"), "stub");
            Write(Path.Combine(exeDirectory, "MyGame-Win64-Shipping.exe"), "stub");
            Write(Path.Combine(exeDirectory, "steam_api64.dll"), "stub");
            Write(Path.Combine(exeDirectory, "steam_settings", "steam_appid.txt"), "12345\n");
            Write(Path.Combine(exeDirectory, "steam_settings", "achievements.json"),
                "[{\"name\":\"ACH_A\",\"displayName\":{\"english\":\"First\",\"german\":\"Erste\"},\"description\":\"Do it\",\"hidden\":\"0\",\"icon\":\"images/a.jpg\",\"icongray\":\"images/a_gray.jpg\"}," +
                "{\"name\":\"ACH_B\",\"displayName\":\"Second\",\"hidden\":1,\"icon\":\"0123456789abcdef0123456789abcdef01234567.jpg\"}," +
                "{\"name\":\"ACH_C\",\"displayName\":\"Third\",\"hidden\":0,\"icon\":\"../escape.jpg\"}," +
                "{\"name\":\"ACH_D\",\"displayName\":\"Fourth\",\"hidden\":0}]");
            Write(Path.Combine(exeDirectory, "steam_settings", "images", "a.jpg"), "img");
            Write(Path.Combine(exeDirectory, "steam_settings", "12345", "achievements.json"),
                "{\"ACH_D\":{\"earned\":true,\"earned_time\":1700000400}}");
            Write(Path.Combine(exeDirectory, "SteamData", "user_stats.ini"),
                "[ACHIEVEMENTS]\n\"ACH_B\" = {unlocked = true, time = 1700000100}\n");
            return exeDirectory;
        }

        private static string Write(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content, new UTF8Encoding(true));
            return path;
        }
    }
}
