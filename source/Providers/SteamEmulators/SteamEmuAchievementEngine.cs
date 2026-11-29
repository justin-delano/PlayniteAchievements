using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PlayniteAchievements.Providers.SteamEmulators
{
    internal sealed class SteamEmuScanRequest
    {
        public string AppId { get; set; }

        public IReadOnlyList<string> ExtraSaveFolders { get; set; } = Array.Empty<string>();

        public SteamEmuGameDirectoryScan GameDirectory { get; set; } = SteamEmuGameDirectoryScan.Empty;
    }

    /// <summary>
    /// Finds a game's emulator save files and merges the unlocks they record. Free of Playnite types
    /// so it can be tested on its own.
    /// </summary>
    internal sealed class SteamEmuAchievementEngine
    {
        private readonly SteamEmuKnownFolders _folders;
        private readonly IReadOnlyList<SteamEmuSaveLocation> _locations;

        public SteamEmuAchievementEngine(SteamEmuKnownFolders folders)
        {
            _folders = folders ?? SteamEmuKnownFolders.FromEnvironment();
            _locations = SteamEmuSaveLocations.Build(_folders);
        }

        public List<string> GetExistingSaveRoots(IReadOnlyList<string> extraSaveFolders)
        {
            return SteamEmuGameDirectory.DistinctPaths(
                    GetLocations(extraSaveFolders)
                        .Select(location => location.FolderPath)
                        .Concat(SteamEmuSaveLocations.GetGoldbergSaveRoots(_folders)))
                .Where(SteamEmuGameDirectory.DirectoryExists)
                .ToList();
        }

        /// <summary>
        /// All of a game's save files: the fixed emulator locations for the app id (and its
        /// alternative ids), Goldberg/GSE saves nested one folder deeper, and files inside the game folder.
        /// </summary>
        public List<SteamEmuAchievementFile> CollectFiles(SteamEmuScanRequest request)
        {
            var files = new List<SteamEmuAchievementFile>();
            if (string.IsNullOrWhiteSpace(request?.AppId))
            {
                return files;
            }

            var objectIds = SteamEmuSaveLocations.GetAlternativeObjectIds(request.AppId.Trim());
            var locations = GetLocations(request.ExtraSaveFolders);

            foreach (var location in locations)
            {
                foreach (var objectId in objectIds)
                {
                    var filePath = location.MapFilePath(objectId);
                    if (SteamEmuGameDirectory.FileExists(filePath))
                    {
                        files.Add(new SteamEmuAchievementFile(location.Emulator, filePath));
                    }
                }
            }

            foreach (var root in GetNestedGoldbergRoots(request.ExtraSaveFolders))
            {
                foreach (var objectId in objectIds)
                {
                    files.AddRange(ScanObjectIdFolder(Path.Combine(root, objectId))
                        .Select(path => new SteamEmuAchievementFile(SteamEmulator.Goldberg, path)));
                }
            }

            files.AddRange(SteamEmuGameDirectory.FindAchievementFiles(request.GameDirectory, objectIds));

            return Dedupe(files);
        }

        /// <summary>
        /// The files to watch while the game runs: every fixed location the game could write to,
        /// including ones that do not exist yet, plus the nested and in-game files already present.
        /// </summary>
        public List<string> GetWatchTargets(SteamEmuScanRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.AppId))
            {
                return new List<string>();
            }

            var objectIds = SteamEmuSaveLocations.GetAlternativeObjectIds(request.AppId.Trim());
            var targets = GetLocations(request.ExtraSaveFolders)
                .SelectMany(location => objectIds.Select(location.MapFilePath))
                .Concat(CollectFiles(request).Select(file => file.FilePath));

            return SteamEmuGameDirectory.DistinctPaths(targets).ToList();
        }

        /// <summary>
        /// The app ids that have at least one save file in the shared save folders: a cheap index for
        /// deciding which games this engine can serve.
        /// </summary>
        public HashSet<string> IndexObjectIds(IReadOnlyList<string> extraSaveFolders)
        {
            var objectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var location in GetLocations(extraSaveFolders))
            {
                foreach (var entry in (SteamEmuGameDirectory.ReadDirectorySafe(location.FolderPath) ?? new List<FileSystemInfo>()).OfType<DirectoryInfo>())
                {
                    if (!objectIds.Contains(entry.Name) && SteamEmuGameDirectory.FileExists(location.MapFilePath(entry.Name)))
                    {
                        objectIds.Add(entry.Name);
                    }
                }
            }

            foreach (var root in GetNestedGoldbergRoots(extraSaveFolders))
            {
                foreach (var entry in (SteamEmuGameDirectory.ReadDirectorySafe(root) ?? new List<FileSystemInfo>()).OfType<DirectoryInfo>())
                {
                    if (!objectIds.Contains(entry.Name) && ScanObjectIdFolder(entry.FullName).Count > 0)
                    {
                        objectIds.Add(entry.Name);
                    }
                }
            }

            return objectIds;
        }

        /// <summary>
        /// Reads every file and merges the unlocks by API name, ignoring case. When several files
        /// hold one achievement, the earliest known unlock time wins.
        /// </summary>
        public static List<SteamEmuUnlockedAchievement> ReadUnlocked(
            IEnumerable<SteamEmuAchievementFile> files,
            out int readableFiles,
            out int unreadableFiles)
        {
            readableFiles = 0;
            unreadableFiles = 0;
            var byName = new Dictionary<string, SteamEmuUnlockedAchievement>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();

            foreach (var file in files ?? Enumerable.Empty<SteamEmuAchievementFile>())
            {
                if (!SteamEmuAchievementParser.TryParse(file, out var unlocked))
                {
                    unreadableFiles++;
                    continue;
                }

                readableFiles++;
                foreach (var achievement in unlocked)
                {
                    if (!byName.TryGetValue(achievement.Name, out var existing))
                    {
                        byName[achievement.Name] = achievement;
                        order.Add(achievement.Name);
                        continue;
                    }

                    if (achievement.UnlockTimeUtc.HasValue &&
                        (!existing.UnlockTimeUtc.HasValue || achievement.UnlockTimeUtc.Value < existing.UnlockTimeUtc.Value))
                    {
                        existing.UnlockTimeUtc = achievement.UnlockTimeUtc;
                    }
                }
            }

            return order.Select(name => byName[name]).ToList();
        }

        private IReadOnlyList<SteamEmuSaveLocation> GetLocations(IReadOnlyList<string> extraSaveFolders)
        {
            if (extraSaveFolders == null || extraSaveFolders.Count == 0)
            {
                return _locations;
            }

            return _locations.Concat(SteamEmuSaveLocations.BuildForExtraFolders(extraSaveFolders)).ToList();
        }

        private IEnumerable<string> GetNestedGoldbergRoots(IReadOnlyList<string> extraSaveFolders)
        {
            return SteamEmuSaveLocations.GetGoldbergSaveRoots(_folders)
                .Concat(extraSaveFolders ?? Array.Empty<string>())
                .Where(root => !string.IsNullOrWhiteSpace(root));
        }

        /// <summary>
        /// achievements.json directly in an app id folder or in one of its subfolders (GSE keeps
        /// one per account).
        /// </summary>
        private static List<string> ScanObjectIdFolder(string objectIdPath)
        {
            var filePaths = new List<string>();
            var entries = SteamEmuGameDirectory.ReadDirectorySafe(objectIdPath);
            if (entries == null)
            {
                return filePaths;
            }

            var own = FindAchievementsFile(entries);
            if (own != null)
            {
                filePaths.Add(own);
            }

            foreach (var subfolder in entries.OfType<DirectoryInfo>())
            {
                var nested = FindAchievementsFile(SteamEmuGameDirectory.ReadDirectorySafe(subfolder.FullName));
                if (nested != null)
                {
                    filePaths.Add(nested);
                }
            }

            return filePaths;
        }

        private static string FindAchievementsFile(IEnumerable<FileSystemInfo> entries)
        {
            return entries?
                .OfType<FileInfo>()
                .FirstOrDefault(entry => string.Equals(entry.Name, SteamEmuGameDirectory.AchievementsFileName, StringComparison.OrdinalIgnoreCase))?
                .FullName;
        }

        private static List<SteamEmuAchievementFile> Dedupe(IEnumerable<SteamEmuAchievementFile> files)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<SteamEmuAchievementFile>();
            foreach (var file in files)
            {
                var fullPath = SteamEmuGameDirectory.SafeFullPath(file?.FilePath);
                if (fullPath != null && seen.Add(file.Emulator + ":" + fullPath))
                {
                    result.Add(new SteamEmuAchievementFile(file.Emulator, fullPath));
                }
            }

            return result;
        }
    }
}
