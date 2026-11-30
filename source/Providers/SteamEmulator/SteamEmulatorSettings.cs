using System.Collections.Generic;
using PlayniteAchievements.Providers.Settings;

namespace PlayniteAchievements.Providers.SteamEmulator
{
    /// <summary>
    /// Settings for the Steam emulator provider, which reads achievement progress written by
    /// local Steam emulators (Goldberg, GSE and compatible forks) used by repacks.
    /// </summary>
    public class SteamEmulatorSettings : ProviderSettingsBase
    {
        private List<string> _additionalSaveFolders = new List<string>();
        private string _steamApiKey = string.Empty;
        private bool _useSteamApiForDefinitions = true;
        private bool _mirrorAchievementsToGameFolder = true;
        private bool _resolveAppIdFromSteamStore = true;
        private bool _showSteamEmulatorDiagnostics = true;

        /// <inheritdoc />
        public override string ProviderKey => SteamEmulatorDataProvider.ProviderKeyName;

        /// <summary>
        /// Extra folders that contain one sub-folder per Steam app id with the emulator's
        /// <c>achievements.json</c>. Added to the default Goldberg/GSE save locations.
        /// </summary>
        public List<string> AdditionalSaveFolders
        {
            get => _additionalSaveFolders;
            set => SetValue(ref _additionalSaveFolders, ProviderPathList.Normalize(value));
        }

        /// <summary>
        /// Optional Steam Web API key. When set, achievement definitions missing from the game's
        /// <c>steam_settings</c> folder are downloaded from Steam.
        /// </summary>
        public string SteamApiKey
        {
            get => _steamApiKey;
            set => SetValue(ref _steamApiKey, (value ?? string.Empty).Trim());
        }

        /// <summary>
        /// When true and <see cref="SteamApiKey"/> is set, definitions are fetched from Steam for
        /// games whose repack ships no <c>steam_settings\achievements.json</c>.
        /// </summary>
        public bool UseSteamApiForDefinitions
        {
            get => _useSteamApiForDefinitions;
            set => SetValue(ref _useSteamApiForDefinitions, value);
        }

        /// <summary>
        /// When true, unlocked achievements are mirrored to
        /// <c>&lt;game folder&gt;\.playnite-achievements.json</c> after every refresh. Saves travel
        /// with the game folder, so backup tools such as Ludusavi keep local achievements next to
        /// the save data, and the mirror is read back when the emulator's own save file is gone.
        /// </summary>
        public bool MirrorAchievementsToGameFolder
        {
            get => _mirrorAchievementsToGameFolder;
            set => SetValue(ref _mirrorAchievementsToGameFolder, value);
        }

        /// <summary>
        /// When true, a game whose emulator files do not declare an App ID is matched by name
        /// against the public Steam store search (no API key needed). This is how repacks that
        /// only replace <c>steam_api64.dll</c> are still recognized.
        /// </summary>
        public bool ResolveAppIdFromSteamStore
        {
            get => _resolveAppIdFromSteamStore;
            set => SetValue(ref _resolveAppIdFromSteamStore, value);
        }

        /// <summary>
        /// When true, a Playnite notification explains why a detected emulator shows no
        /// achievements (for example because its save file still has no unlocks).
        /// </summary>
        public bool ShowSteamEmulatorDiagnostics
        {
            get => _showSteamEmulatorDiagnostics;
            set => SetValue(ref _showSteamEmulatorDiagnostics, value);
        }
    }
}
