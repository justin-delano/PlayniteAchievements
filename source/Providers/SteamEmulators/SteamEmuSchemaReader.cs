using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace PlayniteAchievements.Providers.SteamEmulators
{
    /// <summary>
    /// Reads a Goldberg / GSE <c>steam_settings\achievements.json</c> achievement list. Each entry
    /// carries <c>name</c>, <c>displayName</c>, <c>description</c>, <c>hidden</c>, <c>icon</c> and
    /// <c>icongray</c> (or <c>icon_gray</c>); text may be a string or a per-language object.
    /// </summary>
    internal static class SteamEmuSchemaReader
    {
        private const string DefaultLanguage = "english";

        private static readonly Regex WindowsDrivePrefix = new Regex(@"^[a-zA-Z]:", RegexOptions.CultureInvariant);

        /// <summary>The schema's achievements; null when the file is missing, unreadable or lists none.</summary>
        public static List<SteamEmuAchievementDefinition> TryRead(string schemaPath, string steamLanguage)
        {
            if (!SteamEmuGameDirectory.FileExists(schemaPath))
            {
                return null;
            }

            JToken root;
            try
            {
                root = JToken.Parse(SteamEmuAchievementParser.ReadAllTextShared(schemaPath));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                return null;
            }

            var entries = root as JArray ?? (root as JObject)?["achievements"] as JArray;
            if (entries == null)
            {
                return null;
            }

            var schemaDirectory = Path.GetDirectoryName(schemaPath);
            var language = string.IsNullOrWhiteSpace(steamLanguage) ? DefaultLanguage : steamLanguage.Trim().ToLowerInvariant();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<SteamEmuAchievementDefinition>();

            foreach (var entry in entries.OfType<JObject>())
            {
                var name = entry["name"]?.ToString()?.Trim();
                if (string.IsNullOrEmpty(name) || !seen.Add(name))
                {
                    continue;
                }

                var icon = ResolveIcon(schemaDirectory, entry["icon"]?.ToString());
                var iconGray = ResolveIcon(schemaDirectory, (entry["icongray"] ?? entry["icon_gray"])?.ToString());

                result.Add(new SteamEmuAchievementDefinition
                {
                    Name = name,
                    DisplayName = Localized(entry["displayName"] ?? entry["display_name"], language) ?? name,
                    Description = Localized(entry["description"], language) ?? string.Empty,
                    Hidden = IsHidden(entry["hidden"]),
                    Icon = icon,
                    IconGray = string.IsNullOrWhiteSpace(iconGray) ? icon : iconGray
                });
            }

            return result.Count > 0 ? result : null;
        }

        private static string Localized(JToken token, string language)
        {
            if (token == null || token.Type == JTokenType.Null)
            {
                return null;
            }

            if (token is JObject byLanguage)
            {
                var text = byLanguage[language]?.ToString();
                if (string.IsNullOrWhiteSpace(text))
                {
                    text = byLanguage[DefaultLanguage]?.ToString();
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    text = byLanguage.Properties()
                        .Select(property => property.Value?.ToString())
                        .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
                }

                return string.IsNullOrWhiteSpace(text) ? null : text;
            }

            var value = token.ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static bool IsHidden(JToken token)
        {
            if (token == null)
            {
                return false;
            }

            switch (token.Type)
            {
                case JTokenType.Boolean:
                    return token.Value<bool>();
                case JTokenType.Integer:
                    return token.Value<long>() != 0;
                case JTokenType.String:
                    var text = token.Value<string>()?.Trim();
                    return text == "1" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);
                default:
                    return false;
            }
        }

        /// <summary>
        /// A schema icon as an absolute path when it is a relative path to an existing file inside the
        /// schema's folder, else as written: an http(s) URL or a bare Steam icon file name the caller
        /// turns into a CDN address.
        /// </summary>
        internal static string ResolveIcon(string schemaDirectory, string rawIcon)
        {
            var raw = rawIcon?.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                return null;
            }

            if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return raw;
            }

            var normalized = raw.Replace('\\', '/');
            var isSafeRelative = !normalized.StartsWith("/", StringComparison.Ordinal) &&
                                 !WindowsDrivePrefix.IsMatch(normalized);
            var segments = normalized.Split('/').Where(segment => segment.Length > 0 && segment != ".").ToList();
            if (isSafeRelative && segments.Count > 0 && !segments.Contains("..") && !string.IsNullOrWhiteSpace(schemaDirectory))
            {
                var localPath = Path.Combine(new[] { schemaDirectory }.Concat(segments).ToArray());
                if (SteamEmuGameDirectory.FileExists(localPath))
                {
                    return localPath;
                }
            }

            // A bare file name is a Steam CDN icon; a relative path whose file is missing is not.
            return segments.Count == 1 && isSafeRelative ? segments[0] : null;
        }
    }
}
