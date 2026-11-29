using System.Collections.Generic;
using PlayniteAchievements.Providers.Settings;

namespace PlayniteAchievements.Providers.SteamEmulators
{
    /// <summary>
    /// Steam Emulators provider settings.
    /// </summary>
    public class SteamEmulatorsSettings : ProviderSettingsBase
    {
        private List<string> _extraSaveFolders = new List<string>();
        private bool _scanGameFolders = true;
        private bool _useSteamDefinitions = true;
        private bool _preferLocalSchema;
        private bool _showAsSteam;

        /// <inheritdoc />
        public override string ProviderKey => "SteamEmulators";

        /// <summary>
        /// Extra save roots, each laid out like a built-in one: &lt;root&gt;\&lt;app id&gt;\...
        /// </summary>
        public List<string> ExtraSaveFolders
        {
            get => _extraSaveFolders;
            set => SetValue(ref _extraSaveFolders, ProviderPathList.Normalize(value));
        }

        public bool ScanGameFolders
        {
            get => _scanGameFolders;
            set => SetValue(ref _scanGameFolders, value);
        }

        public bool UseSteamDefinitions
        {
            get => _useSteamDefinitions;
            set => SetValue(ref _useSteamDefinitions, value);
        }

        public bool PreferLocalSchema
        {
            get => _preferLocalSchema;
            set => SetValue(ref _preferLocalSchema, value);
        }

        public bool ShowAsSteam
        {
            get => _showAsSteam;
            set => SetValue(ref _showAsSteam, value);
        }
    }
}
