using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace PlayniteAchievements.Providers.SteamEmulators
{
    internal sealed class SteamEmuGameDirectoryScan
    {
        public static readonly SteamEmuGameDirectoryScan Empty = new SteamEmuGameDirectoryScan();

        /// <summary>The executable's folder, the game root and the usual binary subfolders.</summary>
        public IReadOnlyList<string> EmulatorDirectories { get; set; } = Array.Empty<string>();

        public IReadOnlyList<string> SteamSettingsDirectories { get; set; } = Array.Empty<string>();
    }

    /// <summary>Finds emulator files and the Steam app id inside a game's install folder.</summary>
    internal static class SteamEmuGameDirectory
    {
        public const string SteamSettingsDirName = "steam_settings";
        public const string AchievementsFileName = "achievements.json";

        private const int MaxUpwardLevels = 3;
        private const int MaxSearchDepth = 8;
        private const int MaxDirectoriesVisited = 2000;
        private const string ColdClientDirName = "coldclient";
        private const string AnyProfileDir = "*";

        // Spacewar, the shared test app emulators (OnlineFix's FakeAppId among them) report.
        private const string SpacewarAppId = "480";

        private static readonly HashSet<string> NestedExecutableDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "bin32", "bin64", "binaries", "win32", "win64", "x64", "x86", "game", "runtime"
        };

        private static readonly HashSet<string> GameRootMarkerDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "engine", "binaries", "content", "plugins"
        };

        private static readonly HashSet<string> GameRootMarkerFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "steam_api.dll", "steam_api64.dll", "steam_appid.txt"
        };

        private static readonly HashSet<string> UnsafeRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "program files", "program files (x86)", "users", "windows", "system32", "appdata",
            "programdata", "steamapps", "common", "desktop", "documents", "downloads"
        };

        private static readonly HashSet<string> IgnoredSearchDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", "audio", "config", "configs", "content", "data", "intermediate", "localization", "logs",
            "movies", "music", "pak", "paks", "saved", "saves", "shaders", "sound", "sounds", "textures", "videos"
        };

        private static readonly string[] WindowsBinaryDirNames = { "Win64", "Win32", "WinGDK" };
        private static readonly string[] UnityPluginDirNames = { "x86_64", "x86" };

        private static readonly Regex ObjectIdDirPattern = new Regex(@"^\d+$", RegexOptions.CultureInvariant);

        private static readonly Regex AppIdLine = new Regex(
            @"^\s*(?<key>RealAppId|AppId|ApplicationId)\s*=\s*""?(?<id>\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

        private static readonly Regex LeadingDigits = new Regex(@"^\s*(\d+)", RegexOptions.CultureInvariant);

        private static readonly string[] AppIdConfigFiles =
        {
            "steam_emu.ini", "OnlineFix.ini", "SmartSteamEmu.ini", "cream_api.ini", "ALI213.ini",
            "CODEX.ini", "RUNE.ini", "CPY.ini", "steam_api.ini", "3DMGAME.ini", "valve.ini", "ds.ini"
        };

        private static readonly RelativeFileLocation[] RelativeFileLocations =
        {
            new RelativeFileLocation(SteamEmulator.UserStats, "SteamData", "user_stats.ini"),
            new RelativeFileLocation(SteamEmulator.ThreeDM, "3DMGAME", AnyProfileDir, "stats", "achievements.ini"),
            new RelativeFileLocation(SteamEmulator.Ali213, "Profile", AnyProfileDir, "Stats", "Achievements.Bin")
        };

        /// <summary>
        /// Guards against scanning a system or library folder: true for a folder named like
        /// Program Files, Users or steamapps, and for a drive root or a folder right under one.
        /// </summary>
        public static bool IsUnsafePath(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return true;
            }

            string normalized;
            try
            {
                normalized = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return true;
            }

            if (UnsafeRoots.Contains(Path.GetFileName(normalized) ?? string.Empty))
            {
                return true;
            }

            var parent = SafeGetParent(normalized);
            var root = Path.GetPathRoot(normalized);
            return parent == null ||
                   string.IsNullOrEmpty(root) ||
                   PathEquals(parent, root);
        }

        /// <summary>
        /// Walks up from the executable's folder while the parent looks like the game's root (it
        /// holds Engine, Binaries, *_Data, steam_settings or steam_api.dll), at most three levels.
        /// </summary>
        public static string ResolveGameSearchRoot(string executableDirectory)
        {
            var searchRoot = executableDirectory;
            for (var level = 0; level < MaxUpwardLevels; level++)
            {
                var parent = SafeGetParent(searchRoot);
                if (parent == null || PathEquals(parent, searchRoot) || IsUnsafePath(parent))
                {
                    break;
                }

                var entries = ReadDirectorySafe(parent);
                if (entries == null)
                {
                    break;
                }

                var currentIsNestedExecutableDir = NestedExecutableDirs.Contains(Path.GetFileName(searchRoot) ?? string.Empty);
                if (!currentIsNestedExecutableDir && !HasGameRootMarker(entries))
                {
                    break;
                }

                searchRoot = parent;
            }

            return searchRoot;
        }

        /// <summary>The folders an emulator DLL usually sits in: executable folder, game root, binary subfolders.</summary>
        public static List<string> CollectEmulatorDirectories(string executableDirectory)
        {
            if (string.IsNullOrWhiteSpace(executableDirectory) || IsUnsafePath(executableDirectory))
            {
                return new List<string>();
            }

            var searchRoot = ResolveGameSearchRoot(executableDirectory);
            var candidates = new List<string> { executableDirectory, searchRoot };
            candidates.AddRange(CollectLayoutDirectories(searchRoot));

            return DistinctPaths(candidates.Select(SafeFullPath).Where(path => path != null)).ToList();
        }

        /// <summary>
        /// Scans a game's folder once for everything the engine reads from it. Without
        /// <paramref name="deepSearch"/> the breadth-first steam_settings search is skipped, which keeps
        /// library-wide capability checks cheap.
        /// </summary>
        public static SteamEmuGameDirectoryScan Scan(string executableDirectory, bool deepSearch = true)
        {
            if (string.IsNullOrWhiteSpace(executableDirectory) ||
                !DirectoryExists(executableDirectory) ||
                IsUnsafePath(executableDirectory))
            {
                return SteamEmuGameDirectoryScan.Empty;
            }

            return new SteamEmuGameDirectoryScan
            {
                EmulatorDirectories = CollectEmulatorDirectories(executableDirectory),
                SteamSettingsDirectories = FindSteamSettingsDirectories(executableDirectory, deepSearch)
            };
        }

        /// <summary>
        /// The game's steam_settings folders: next to the emulator folders first (also under
        /// coldclient), else the first depth of a breadth-first search of the game root that has any.
        /// Reparse points are not followed, so the search stays inside the game folder.
        /// </summary>
        public static List<string> FindSteamSettingsDirectories(string executableDirectory, bool deepSearch = true)
        {
            var directories = new List<string>();
            if (string.IsNullOrWhiteSpace(executableDirectory) || IsUnsafePath(executableDirectory))
            {
                return directories;
            }

            var containmentRoot = SafeFullPath(ResolveGameSearchRoot(executableDirectory));
            if (containmentRoot == null || !DirectoryExists(containmentRoot))
            {
                return directories;
            }

            foreach (var emulatorDirectory in CollectEmulatorDirectories(executableDirectory))
            {
                foreach (var candidate in new[]
                {
                    Path.Combine(emulatorDirectory, SteamSettingsDirName),
                    Path.Combine(emulatorDirectory, ColdClientDirName, SteamSettingsDirName)
                })
                {
                    var resolved = ResolveContainedDirectory(containmentRoot, candidate);
                    if (resolved != null)
                    {
                        directories.Add(resolved);
                    }
                }
            }

            if (directories.Count > 0 || !deepSearch)
            {
                return DistinctPaths(directories).ToList();
            }

            foreach (var directory in SearchBreadthFirst(containmentRoot))
            {
                var resolved = ResolveContainedDirectory(containmentRoot, directory);
                if (resolved != null)
                {
                    directories.Add(resolved);
                }
            }

            return DistinctPaths(directories).ToList();
        }

        /// <summary>
        /// Save files kept inside the game folder: user_stats.ini, 3DM and ALI213 profiles, and
        /// Goldberg saves under steam_settings\&lt;app id&gt;\achievements.json for the given app ids.
        /// </summary>
        public static List<SteamEmuAchievementFile> FindAchievementFiles(SteamEmuGameDirectoryScan scan, IEnumerable<string> objectIds)
        {
            var files = new List<SteamEmuAchievementFile>();
            if (scan == null)
            {
                return files;
            }

            foreach (var baseDirectory in scan.EmulatorDirectories)
            {
                foreach (var location in RelativeFileLocations)
                {
                    foreach (var candidate in ResolveCandidatePaths(baseDirectory, location.Segments))
                    {
                        if (FileExists(candidate))
                        {
                            files.Add(new SteamEmuAchievementFile(location.Emulator, candidate));
                        }
                    }
                }
            }

            var ids = (objectIds ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id) && ObjectIdDirPattern.IsMatch(id.Trim()))
                .Select(id => id.Trim())
                .ToList();
            foreach (var steamSettingsDirectory in scan.SteamSettingsDirectories)
            {
                foreach (var id in ids)
                {
                    var filePath = Path.Combine(steamSettingsDirectory, id, AchievementsFileName);
                    if (FileExists(filePath))
                    {
                        files.Add(new SteamEmuAchievementFile(SteamEmulator.Goldberg, filePath));
                    }
                }
            }

            return files;
        }

        public static List<string> FindSchemaFiles(SteamEmuGameDirectoryScan scan)
        {
            return (scan?.SteamSettingsDirectories ?? Array.Empty<string>())
                .Select(directory => Path.Combine(directory, AchievementsFileName))
                .Where(FileExists)
                .ToList();
        }

        /// <summary>
        /// App ids named by the game's emulator files: steam_appid.txt next to the emulator or in
        /// steam_settings, and AppId / RealAppId lines in emulator configs. Spacewar (480) is skipped.
        /// </summary>
        public static List<string> FindAppIdCandidates(SteamEmuGameDirectoryScan scan)
        {
            var preferred = new List<string>();
            var others = new List<string>();
            if (scan == null)
            {
                return preferred;
            }

            var directories = DistinctPaths(scan.EmulatorDirectories.Concat(scan.SteamSettingsDirectories))
                .Where(DirectoryExists);

            foreach (var directory in directories)
            {
                var appIdText = ReadSmallFile(Path.Combine(directory, "steam_appid.txt"));
                if (appIdText != null)
                {
                    var match = LeadingDigits.Match(appIdText);
                    if (match.Success)
                    {
                        others.Add(match.Groups[1].Value);
                    }
                }

                foreach (var configFile in AppIdConfigFiles)
                {
                    var text = ReadSmallFile(Path.Combine(directory, configFile));
                    if (text == null)
                    {
                        continue;
                    }

                    foreach (Match match in AppIdLine.Matches(text))
                    {
                        var target = string.Equals(match.Groups["key"].Value, "RealAppId", StringComparison.OrdinalIgnoreCase)
                            ? preferred
                            : others;
                        target.Add(match.Groups["id"].Value);
                    }
                }
            }

            return preferred
                .Concat(others)
                .Select(id => id.TrimStart('0'))
                .Where(id => id.Length > 0 && id != SpacewarAppId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        private static IEnumerable<string> ResolveCandidatePaths(string baseDirectory, IReadOnlyList<string> segments)
        {
            var profileIndex = -1;
            for (var i = 0; i < segments.Count; i++)
            {
                if (segments[i] == AnyProfileDir)
                {
                    profileIndex = i;
                    break;
                }
            }

            if (profileIndex == -1)
            {
                return new[] { Path.Combine(new[] { baseDirectory }.Concat(segments).ToArray()) };
            }

            var profilesDirectory = Path.Combine(new[] { baseDirectory }.Concat(segments.Take(profileIndex)).ToArray());
            var remaining = segments.Skip(profileIndex + 1).ToArray();

            return (ReadDirectorySafe(profilesDirectory) ?? new List<FileSystemInfo>())
                .OfType<DirectoryInfo>()
                .Select(entry => Path.Combine(new[] { profilesDirectory, entry.Name }.Concat(remaining).ToArray()))
                .ToList();
        }

        private static List<string> SearchBreadthFirst(string searchRoot)
        {
            var found = new List<string>();
            var currentLevel = new List<string> { searchRoot };
            var visited = 0;

            for (var depth = 0; depth < MaxSearchDepth && currentLevel.Count > 0; depth++)
            {
                var nextLevel = new List<string>();
                foreach (var directory in currentLevel)
                {
                    if (visited >= MaxDirectoriesVisited)
                    {
                        break;
                    }

                    visited++;
                    foreach (var entry in (ReadDirectorySafe(directory) ?? new List<FileSystemInfo>()).OfType<DirectoryInfo>())
                    {
                        if (string.Equals(entry.Name, SteamSettingsDirName, StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add(Path.Combine(directory, entry.Name));
                        }
                        else if (!IgnoredSearchDirs.Contains(entry.Name) && !IsReparsePoint(entry))
                        {
                            nextLevel.Add(Path.Combine(directory, entry.Name));
                        }
                    }
                }

                if (found.Count > 0)
                {
                    break;
                }

                currentLevel = nextLevel;
            }

            return found;
        }

        private static IEnumerable<string> CollectLayoutDirectories(string searchRoot)
        {
            var directories = new List<string>();
            foreach (var entry in (ReadDirectorySafe(searchRoot) ?? new List<FileSystemInfo>()).OfType<DirectoryInfo>())
            {
                var name = entry.Name;
                if (NestedExecutableDirs.Contains(name))
                {
                    directories.Add(Path.Combine(searchRoot, name));
                }

                foreach (var architecture in WindowsBinaryDirNames)
                {
                    directories.Add(Path.Combine(searchRoot, name, "Binaries", architecture));
                }

                if (name.EndsWith("_data", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var architecture in UnityPluginDirNames)
                    {
                        directories.Add(Path.Combine(searchRoot, name, "Plugins", architecture));
                    }
                }
            }

            var steamworksPath = Path.Combine(searchRoot, "Engine", "Binaries", "ThirdParty", "Steamworks");
            foreach (var entry in (ReadDirectorySafe(steamworksPath) ?? new List<FileSystemInfo>()).OfType<DirectoryInfo>())
            {
                foreach (var architecture in WindowsBinaryDirNames)
                {
                    directories.Add(Path.Combine(steamworksPath, entry.Name, architecture));
                }
            }

            return directories;
        }

        private static bool HasGameRootMarker(IEnumerable<FileSystemInfo> entries)
        {
            return entries.Any(entry =>
            {
                var name = entry.Name;
                if (entry is DirectoryInfo)
                {
                    return GameRootMarkerDirs.Contains(name) ||
                           name.EndsWith("_data", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(name, SteamSettingsDirName, StringComparison.OrdinalIgnoreCase);
                }

                return GameRootMarkerFiles.Contains(name);
            });
        }

        private static string ResolveContainedDirectory(string containmentRoot, string candidate)
        {
            var resolved = SafeFullPath(candidate);
            if (resolved == null || !IsWithin(containmentRoot, resolved) || !DirectoryExists(resolved))
            {
                return null;
            }

            try
            {
                return IsReparsePoint(new DirectoryInfo(resolved)) ? null : resolved;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                return null;
            }
        }

        internal static bool IsWithin(string root, string target)
        {
            var normalizedRoot = SafeFullPath(root)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedTarget = SafeFullPath(target)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalizedRoot == null || normalizedTarget == null)
            {
                return false;
            }

            return string.Equals(normalizedRoot, normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
                   normalizedTarget.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsReparsePoint(FileSystemInfo entry)
        {
            try
            {
                return (entry.Attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return true;
            }
        }

        internal static List<FileSystemInfo> ReadDirectorySafe(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return null;
            }

            try
            {
                var info = new DirectoryInfo(directory);
                return info.Exists ? info.EnumerateFileSystemInfos().ToList() : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                return null;
            }
        }

        private static string ReadSmallFile(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > 64 * 1024)
                {
                    return null;
                }

                return SteamEmuAchievementParser.ReadAllTextShared(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is ArgumentException || ex is NotSupportedException)
            {
                return null;
            }
        }

        internal static bool FileExists(string path)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                return false;
            }
        }

        internal static bool DirectoryExists(string path)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                return false;
            }
        }

        internal static string SafeFullPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                                       ex is PathTooLongException || ex is System.Security.SecurityException)
            {
                return null;
            }
        }

        private static string SafeGetParent(string path)
        {
            try
            {
                return string.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is PathTooLongException)
            {
                return null;
            }
        }

        private static bool PathEquals(string left, string right)
        {
            return string.Equals(
                left?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                right?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }

        internal static IEnumerable<string> DistinctPaths(IEnumerable<string> paths)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths ?? Enumerable.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(path) &&
                    seen.Add(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                {
                    yield return path;
                }
            }
        }

        private sealed class RelativeFileLocation
        {
            public RelativeFileLocation(SteamEmulator emulator, params string[] segments)
            {
                Emulator = emulator;
                Segments = segments;
            }

            public SteamEmulator Emulator { get; }

            public IReadOnlyList<string> Segments { get; }
        }
    }
}
