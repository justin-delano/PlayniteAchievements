using System;

namespace PlayniteAchievements.Providers.SteamEmulators
{
    /// <summary>The Steam emulator save formats read. SmartSteamEmu, FLT and RLE saves are not supported.</summary>
    internal enum SteamEmulator
    {
        Codex,
        Rune,
        OnlineFix,
        Goldberg,
        UserStats,
        Rld,
        Empress,
        Skidrow,
        CreamApi,
        ThreeDM,
        Razor1911,
        Ali213
    }

    internal sealed class SteamEmuAchievementFile
    {
        public SteamEmuAchievementFile(SteamEmulator emulator, string filePath)
        {
            Emulator = emulator;
            FilePath = filePath;
        }

        public SteamEmulator Emulator { get; }

        public string FilePath { get; }

        public override string ToString() => Emulator + ": " + FilePath;
    }

    internal sealed class SteamEmuUnlockedAchievement
    {
        public string Name { get; set; }

        /// <summary>Null when the file records no usable time.</summary>
        public DateTime? UnlockTimeUtc { get; set; }
    }

    /// <summary>One achievement from a Goldberg / GSE <c>steam_settings\achievements.json</c> schema.</summary>
    internal sealed class SteamEmuAchievementDefinition
    {
        public string Name { get; set; }

        public string DisplayName { get; set; }

        public string Description { get; set; }

        public bool Hidden { get; set; }

        /// <summary>An absolute local path, an http(s) URL, or a bare Steam icon file name; likewise <see cref="IconGray"/>.</summary>
        public string Icon { get; set; }

        public string IconGray { get; set; }
    }
}
