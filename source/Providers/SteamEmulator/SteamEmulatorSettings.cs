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
    }
}
