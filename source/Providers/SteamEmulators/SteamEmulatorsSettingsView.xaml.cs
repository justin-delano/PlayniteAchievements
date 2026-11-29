using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Playnite.SDK;
using PlayniteAchievements.Providers.Settings;

namespace PlayniteAchievements.Providers.SteamEmulators
{
    public partial class SteamEmulatorsSettingsView : ProviderSettingsViewBase, IAuthRefreshable
    {
        private readonly IPlayniteAPI _playniteApi;
        private readonly SteamEmulatorsDataProvider _provider;
        private SteamEmulatorsSettings _emulatorSettings;

        public static readonly DependencyProperty IsAuthenticatedProperty =
            DependencyProperty.Register(nameof(IsAuthenticated), typeof(bool), typeof(SteamEmulatorsSettingsView), new PropertyMetadata(false));

        public bool IsAuthenticated
        {
            get => (bool)GetValue(IsAuthenticatedProperty);
            set => SetValue(IsAuthenticatedProperty, value);
        }

        public static readonly DependencyProperty AuthStatusProperty =
            DependencyProperty.Register(nameof(AuthStatus), typeof(string), typeof(SteamEmulatorsSettingsView), new PropertyMetadata(string.Empty));

        public string AuthStatus
        {
            get => (string)GetValue(AuthStatusProperty);
            set => SetValue(AuthStatusProperty, value);
        }

        public new SteamEmulatorsSettings Settings => _emulatorSettings;

        internal SteamEmulatorsSettingsView(IPlayniteAPI playniteApi, SteamEmulatorsDataProvider provider)
        {
            _playniteApi = playniteApi;
            _provider = provider;
            InitializeComponent();
            ConnectionLabel.Text = string.Format(
                ResourceProvider.GetString("LOCPlayAch_Settings_ProviderConnection"),
                ResourceProvider.GetString("LOCPlayAch_Provider_SteamEmulators"));
            ExtraSaveFoldersEditor.Configure(
                ValidateSaveFolder,
                () => _playniteApi?.Dialogs?.SelectFolder());
            ExtraSaveFoldersEditor.PathsChanged += ExtraSaveFoldersEditor_PathsChanged;
        }

        public override void Initialize(IProviderSettings settings)
        {
            _emulatorSettings = settings as SteamEmulatorsSettings;
            base.Initialize(settings);
            ExtraSaveFoldersEditor.SetPaths(_emulatorSettings?.ExtraSaveFolders);
            UpdateStatus();
        }

        public Task RefreshAuthStatusAsync()
        {
            ExtraSaveFoldersEditor.Revalidate();
            UpdateStatus();
            return Task.CompletedTask;
        }

        private static ProviderPathValidation ValidateSaveFolder(string path)
        {
            return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path.Trim().Trim('"'))
                ? ProviderPathValidation.Valid
                : ProviderPathValidation.Invalid("LOCPlayAch_SteamEmulatorsValidation_FolderMissing");
        }

        private void ExtraSaveFoldersEditor_PathsChanged(object sender, EventArgs e)
        {
            if (_emulatorSettings != null)
            {
                _emulatorSettings.ExtraSaveFolders = ExtraSaveFoldersEditor.GetPaths();
            }

            UpdateStatus();
        }

        private void UpdateStatus()
        {
            var roots = _provider?.GetExistingSaveRoots(ProviderPathList.Normalize(_emulatorSettings?.ExtraSaveFolders))
                        ?? new System.Collections.Generic.List<string>();

            string status;
            if (roots.Count > 0)
            {
                var names = roots
                    .Select(root => Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                status = string.Format(
                    ResourceProvider.GetString("LOCPlayAch_Settings_SteamEmulators_StatusFound"),
                    roots.Count,
                    string.Join(", ", names));
            }
            else
            {
                status = ResourceProvider.GetString("LOCPlayAch_Settings_SteamEmulators_StatusNone");
            }

            void Apply()
            {
                IsAuthenticated = roots.Count > 0;
                AuthStatus = status;
            }

            if (Dispatcher.CheckAccess())
            {
                Apply();
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(Apply));
            }
        }
    }
}
