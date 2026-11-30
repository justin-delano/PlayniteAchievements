using System.Windows.Controls;
using PlayniteAchievements.Providers.Settings;

namespace PlayniteAchievements.Providers.SteamEmulator
{
    /// <summary>
    /// Settings view for the Steam emulator provider: enable toggle, optional Steam Web API key
    /// used to download definitions the repack does not ship, and the save-folder fallback list.
    /// </summary>
    public partial class SteamEmulatorSettingsView : ProviderSettingsViewBase
    {
        public SteamEmulatorSettingsView()
        {
            InitializeComponent();
        }
    }
}
