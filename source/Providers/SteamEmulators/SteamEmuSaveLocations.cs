using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PlayniteAchievements.Providers.SteamEmulators
{
    internal sealed class SteamEmuKnownFolders
    {
        public string AppData { get; set; }

        public string LocalAppData { get; set; }

        public string Documents { get; set; }

        public string PublicDocuments { get; set; }

        public string ProgramData { get; set; }

        public static SteamEmuKnownFolders FromEnvironment()
        {
            return new SteamEmuKnownFolders
            {
                AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                PublicDocuments = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments),
                ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            };
        }
    }

    /// <summary>
    /// A save folder and the path of a game's file inside it; <see cref="SteamEmuSaveLocations.ObjectIdToken"/>
    /// stands for the Steam app id.
    /// </summary>
    internal sealed class SteamEmuSaveLocation
    {
        public SteamEmuSaveLocation(SteamEmulator emulator, string folderPath, params string[] fileLocation)
        {
            Emulator = emulator;
            FolderPath = folderPath;
            FileLocation = fileLocation ?? Array.Empty<string>();
        }

        public SteamEmulator Emulator { get; }

        public string FolderPath { get; }

        public IReadOnlyList<string> FileLocation { get; }

        public string MapFilePath(string objectId)
        {
            var segments = new List<string> { FolderPath };
            segments.AddRange(FileLocation.Select(segment => segment.Replace(SteamEmuSaveLocations.ObjectIdToken, objectId)));
            return Path.Combine(segments.ToArray());
        }
    }

    /// <summary>Where each emulator keeps a game's achievements.</summary>
    internal static class SteamEmuSaveLocations
    {
        public const string ObjectIdToken = "<objectId>";

        public static IReadOnlyList<SteamEmuSaveLocation> Build(SteamEmuKnownFolders folders)
        {
            var locations = new List<SteamEmuSaveLocation>();
            if (folders == null)
            {
                return locations;
            }

            void Add(SteamEmulator emulator, string root, string relativeFolder, params string[] fileLocation)
            {
                if (!string.IsNullOrWhiteSpace(root))
                {
                    locations.Add(new SteamEmuSaveLocation(emulator, Path.Combine(root, relativeFolder), fileLocation));
                }
            }

            Add(SteamEmulator.Codex, folders.PublicDocuments, Path.Combine("Steam", "CODEX"), ObjectIdToken, "achievements.ini");
            Add(SteamEmulator.Codex, folders.AppData, Path.Combine("Steam", "CODEX"), ObjectIdToken, "achievements.ini");

            foreach (var goldbergRoot in GetGoldbergSaveRoots(folders))
            {
                locations.Add(new SteamEmuSaveLocation(SteamEmulator.Goldberg, goldbergRoot, ObjectIdToken, "achievements.json"));
            }

            Add(SteamEmulator.Rune, folders.PublicDocuments, Path.Combine("Steam", "RUNE"), ObjectIdToken, "achievements.ini");

            Add(SteamEmulator.OnlineFix, folders.PublicDocuments, "OnlineFix", ObjectIdToken, "Stats", "Achievements.ini");
            Add(SteamEmulator.OnlineFix, folders.PublicDocuments, "OnlineFix", ObjectIdToken, "Achievements.ini");

            Add(SteamEmulator.Rld, folders.ProgramData, "RLD!", ObjectIdToken, "achievements.ini");
            Add(SteamEmulator.Rld, folders.ProgramData, Path.Combine("Steam", "Player"), ObjectIdToken, "stats", "achievements.ini");
            Add(SteamEmulator.Rld, folders.ProgramData, Path.Combine("Steam", "RLD!"), ObjectIdToken, "stats", "achievements.ini");
            Add(SteamEmulator.Rld, folders.ProgramData, Path.Combine("Steam", "dodi"), ObjectIdToken, "stats", "achievements.ini");

            Add(SteamEmulator.Skidrow, folders.Documents, "SKIDROW", ObjectIdToken, "SteamEmu", "UserStats", "achiev.ini");
            Add(SteamEmulator.Skidrow, folders.Documents, "Player", ObjectIdToken, "SteamEmu", "UserStats", "achiev.ini");
            Add(SteamEmulator.Skidrow, folders.LocalAppData, "SKIDROW", ObjectIdToken, "SteamEmu", "UserStats", "achiev.ini");

            Add(SteamEmulator.CreamApi, folders.AppData, "CreamAPI", ObjectIdToken, "stats", "CreamAPI.Achievements.cfg");

            Add(SteamEmulator.Empress, folders.AppData, Path.Combine("EMPRESS", "remote"), ObjectIdToken, "achievements.json");
            Add(SteamEmulator.Empress, folders.PublicDocuments, "EMPRESS", ObjectIdToken, "remote", ObjectIdToken, "achievements.json");

            Add(SteamEmulator.Razor1911, folders.AppData, ".1911", ObjectIdToken, "achievement");

            return locations;
        }

        /// <summary>
        /// The same layouts rooted at each folder the user added. A layout several emulators share is
        /// read with each of their formats; every format reads only its own keys.
        /// </summary>
        public static IReadOnlyList<SteamEmuSaveLocation> BuildForExtraFolders(IEnumerable<string> extraFolders)
        {
            var layouts = Build(new SteamEmuKnownFolders
                {
                    AppData = "_",
                    LocalAppData = "_",
                    Documents = "_",
                    PublicDocuments = "_",
                    ProgramData = "_"
                })
                .GroupBy(location => location.Emulator + "|" + string.Join("|", location.FileLocation), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            var locations = new List<SteamEmuSaveLocation>();
            foreach (var folder in extraFolders ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(folder))
                {
                    continue;
                }

                foreach (var layout in layouts)
                {
                    locations.Add(new SteamEmuSaveLocation(layout.Emulator, folder, layout.FileLocation.ToArray()));
                }
            }

            return locations;
        }

        /// <summary>Goldberg and GSE save roots; their games may nest the file one folder deeper.</summary>
        public static IReadOnlyList<string> GetGoldbergSaveRoots(SteamEmuKnownFolders folders)
        {
            if (string.IsNullOrWhiteSpace(folders?.AppData))
            {
                return Array.Empty<string>();
            }

            return new[]
            {
                Path.Combine(folders.AppData, "Goldberg SteamEmu Saves"),
                Path.Combine(folders.AppData, "GSE Saves")
            };
        }

        /// <summary>App ids some games save under instead of their store id.</summary>
        public static IReadOnlyList<string> GetAlternativeObjectIds(string objectId)
        {
            // Dishonored
            if (objectId == "205100")
            {
                return new[] { "205100", "217980", "31292" };
            }

            return new[] { objectId };
        }
    }
}
