using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PlayniteAchievements.Providers.SteamEmulators
{
    /// <summary>Reads unlocks from Steam emulator save files.</summary>
    internal static class SteamEmuAchievementParser
    {
        private const int ThousandsOfSecondsTimestampLength = 7;

        private static readonly Regex LineBreaks = new Regex(@"[\r\n]+", RegexOptions.CultureInvariant);

        private static readonly Regex UnlockedPattern = new Regex(
            @"\bunlocked\s*=\s*true\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex UnlockTimePattern = new Regex(
            @"(?:^|[{,\s])time\s*=\s*(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// Reads one file. False when the file is missing, locked, or cannot be parsed (for example
        /// half written); <paramref name="unlocked"/> is then empty.
        /// </summary>
        public static bool TryParse(SteamEmuAchievementFile file, out List<SteamEmuUnlockedAchievement> unlocked)
        {
            unlocked = new List<SteamEmuUnlockedAchievement>();
            if (file == null || string.IsNullOrWhiteSpace(file.FilePath))
            {
                return false;
            }

            string text;
            try
            {
                if (!File.Exists(file.FilePath))
                {
                    return false;
                }

                text = ReadAllTextShared(file.FilePath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
            {
                return false;
            }

            try
            {
                unlocked = Parse(file.Emulator, text)
                    .Where(achievement => !string.IsNullOrWhiteSpace(achievement?.Name))
                    .Select(achievement => new SteamEmuUnlockedAchievement
                    {
                        Name = achievement.Name.Trim(),
                        UnlockTimeUtc = achievement.UnlockTimeUtc
                    })
                    .ToList();
                return true;
            }
            catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is InvalidCastException ||
                                       ex is ArgumentException || ex is OverflowException || ex is InvalidOperationException)
            {
                unlocked = new List<SteamEmuUnlockedAchievement>();
                return false;
            }
        }

        internal static List<SteamEmuUnlockedAchievement> Parse(SteamEmulator emulator, string text)
        {
            text = text ?? string.Empty;
            switch (emulator)
            {
                case SteamEmulator.Codex:
                case SteamEmulator.Rune:
                    return ProcessDefault(ParseIni(text), "Achieved", "UnlockTime");
                case SteamEmulator.OnlineFix:
                    return ProcessOnlineFix(ParseIni(text));
                case SteamEmulator.Goldberg:
                case SteamEmulator.Empress:
                    return ProcessGoldberg(JToken.Parse(text));
                case SteamEmulator.UserStats:
                    return ProcessUserStats(ParseIni(text));
                case SteamEmulator.Rld:
                    return ProcessRld(ParseIni(text));
                case SteamEmulator.Skidrow:
                    return ProcessSkidrow(ParseIni(text));
                case SteamEmulator.ThreeDM:
                    return Process3DM(ParseIni(text));
                case SteamEmulator.Ali213:
                    return ProcessDefault(ParseIni(text), "HaveAchieved", "HaveAchievedTime");
                case SteamEmulator.CreamApi:
                    return ProcessCreamApi(ParseIni(text));
                case SteamEmulator.Razor1911:
                    return ProcessRazor1911(text);
                default:
                    return new List<SteamEmuUnlockedAchievement>();
            }
        }

        /// <summary>
        /// A lenient INI reader: sections in brackets, <c>key=value</c> split on the first '=', lines
        /// starting with '#' or ';' skipped, keys before any section kept under an empty section name.
        /// Section and key lookups ignore case.
        /// </summary>
        internal static Dictionary<string, Dictionary<string, string>> ParseIni(string text)
        {
            var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var section = string.Empty;

            foreach (var line in LineBreaks.Split(text ?? string.Empty))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';')
                {
                    continue;
                }

                if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[trimmed.Length - 1] == ']')
                {
                    section = trimmed.Substring(1, trimmed.Length - 2);
                    if (!result.ContainsKey(section))
                    {
                        result[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    }

                    continue;
                }

                if (!result.TryGetValue(section, out var values))
                {
                    values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    result[section] = values;
                }

                var separator = trimmed.IndexOf('=');
                var name = (separator < 0 ? trimmed : trimmed.Substring(0, separator)).Trim();
                var value = separator < 0 ? string.Empty : trimmed.Substring(separator + 1).Trim();
                values[name] = value;
            }

            return result;
        }

        // CODEX, RUNE ([NAME] Achieved=1, UnlockTime=<seconds>) and ALI213 (HaveAchieved/HaveAchievedTime).
        private static List<SteamEmuUnlockedAchievement> ProcessDefault(
            Dictionary<string, Dictionary<string, string>> ini,
            string achievedKey,
            string unlockTimeKey)
        {
            var result = new List<SteamEmuUnlockedAchievement>();
            foreach (var section in ini)
            {
                if (string.Equals(Get(section.Value, achievedKey), "1", StringComparison.Ordinal))
                {
                    result.Add(Unlock(section.Key, FromUnixSeconds(Get(section.Value, unlockTimeKey))));
                }
            }

            return result;
        }

        // OnlineFix: [NAME] achieved=true, timestamp=<seconds>, or Achieved=true, TimeUnlocked=<time>.
        private static List<SteamEmuUnlockedAchievement> ProcessOnlineFix(Dictionary<string, Dictionary<string, string>> ini)
        {
            var result = new List<SteamEmuUnlockedAchievement>();
            foreach (var section in ini)
            {
                if (!IsTrueText(Get(section.Value, "achieved")))
                {
                    continue;
                }

                var time = FromUnixSeconds(Get(section.Value, "timestamp")) ??
                           ParseUnlockTime(Get(section.Value, "TimeUnlocked"));
                result.Add(Unlock(section.Key, time));
            }

            return result;
        }

        // CreamAPI: [NAME] achieved=true, unlocktime=<time>.
        private static List<SteamEmuUnlockedAchievement> ProcessCreamApi(Dictionary<string, Dictionary<string, string>> ini)
        {
            var result = new List<SteamEmuUnlockedAchievement>();
            foreach (var section in ini)
            {
                if (IsTrueText(Get(section.Value, "achieved")))
                {
                    result.Add(Unlock(section.Key, ParseUnlockTime(Get(section.Value, "unlocktime"))));
                }
            }

            return result;
        }

        // SKIDROW: [Achievements] NAME=1@...@<seconds>.
        private static List<SteamEmuUnlockedAchievement> ProcessSkidrow(Dictionary<string, Dictionary<string, string>> ini)
        {
            var result = new List<SteamEmuUnlockedAchievement>();
            if (!ini.TryGetValue("Achievements", out var achievements))
            {
                return result;
            }

            foreach (var entry in achievements)
            {
                var parts = (entry.Value ?? string.Empty).Split('@');
                if (parts.Length > 0 && parts[0].Trim() == "1")
                {
                    result.Add(Unlock(entry.Key, FromUnixSeconds(parts[parts.Length - 1])));
                }
            }

            return result;
        }

        // Goldberg / GSE / EMPRESS: { "NAME": { "earned": true, "earned_time": <seconds> } } or
        // [ { "name": "NAME", "earned": true, "earned_time": <seconds> } ].
        private static List<SteamEmuUnlockedAchievement> ProcessGoldberg(JToken root)
        {
            var result = new List<SteamEmuUnlockedAchievement>();
            if (root is JArray array)
            {
                foreach (var item in array.OfType<JObject>())
                {
                    if (IsTruthy(item["earned"]))
                    {
                        result.Add(Unlock(item["name"]?.ToString(), FromUnixSeconds(item["earned_time"])));
                    }
                }

                return result;
            }

            if (root is JObject obj)
            {
                foreach (var property in obj.Properties())
                {
                    if (property.Value is JObject achievement && IsTruthy(achievement["earned"]))
                    {
                        result.Add(Unlock(property.Name, FromUnixSeconds(achievement["earned_time"])));
                    }
                }
            }

            return result;
        }

        // 3DM: [State] NAME=0101 and [Time] NAME=<little-endian uint32 seconds as hex>.
        private static List<SteamEmuUnlockedAchievement> Process3DM(Dictionary<string, Dictionary<string, string>> ini)
        {
            var result = new List<SteamEmuUnlockedAchievement>();
            if (!ini.TryGetValue("State", out var states))
            {
                return result;
            }

            ini.TryGetValue("Time", out var times);
            foreach (var entry in states)
            {
                if (!string.Equals(entry.Value, "0101", StringComparison.Ordinal))
                {
                    continue;
                }

                DateTime? time = null;
                if (times != null &&
                    times.TryGetValue(entry.Key, out var hexTime) &&
                    TryReadUInt32LittleEndian(hexTime, out var seconds))
                {
                    time = FromUnixSeconds((double)seconds);
                }

                result.Add(Unlock(entry.Key, time));
            }

            return result;
        }

        // RLD! / dodi: [NAME] State=<little-endian uint32 as hex, 1 = unlocked>, Time=<same encoding>.
        private static List<SteamEmuUnlockedAchievement> ProcessRld(Dictionary<string, Dictionary<string, string>> ini)
        {
            var result = new List<SteamEmuUnlockedAchievement>();
            foreach (var section in ini)
            {
                if (string.Equals(section.Key, "Steam", StringComparison.Ordinal))
                {
                    continue;
                }

                var state = Get(section.Value, "State");
                if (string.IsNullOrEmpty(state) ||
                    !TryReadUInt32LittleEndian(state, out var unlocked) ||
                    unlocked != 1)
                {
                    continue;
                }

                DateTime? time = null;
                if (TryReadUInt32LittleEndian(Get(section.Value, "Time"), out var seconds))
                {
                    time = FromUnixSeconds((double)seconds);
                }

                result.Add(Unlock(section.Key, time));
            }

            return result;
        }

        // user_stats.ini: [ACHIEVEMENTS] "NAME" = {unlocked = true, time = <seconds>}.
        private static List<SteamEmuUnlockedAchievement> ProcessUserStats(Dictionary<string, Dictionary<string, string>> ini)
        {
            var result = new List<SteamEmuUnlockedAchievement>();
            if (!ini.TryGetValue("ACHIEVEMENTS", out var achievements))
            {
                return result;
            }

            foreach (var entry in achievements)
            {
                var value = entry.Value ?? string.Empty;
                if (!UnlockedPattern.IsMatch(value))
                {
                    continue;
                }

                var match = UnlockTimePattern.Match(value);
                result.Add(Unlock(
                    entry.Key.Replace("\"", string.Empty),
                    match.Success ? FromUnixSeconds(match.Groups[1].Value) : null));
            }

            return result;
        }

        // RAZOR1911: one "NAME 1 <seconds>" line per achievement.
        private static List<SteamEmuUnlockedAchievement> ProcessRazor1911(string text)
        {
            var result = new List<SteamEmuUnlockedAchievement>();
            foreach (var line in LineBreaks.Split(text ?? string.Empty))
            {
                var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[1] == "1")
                {
                    result.Add(Unlock(parts[0], parts.Length >= 3 ? FromUnixSeconds(parts[2]) : null));
                }
            }

            return result;
        }

        private static SteamEmuUnlockedAchievement Unlock(string name, DateTime? unlockTimeUtc)
        {
            return new SteamEmuUnlockedAchievement { Name = name, UnlockTimeUtc = unlockTimeUtc };
        }

        private static string Get(Dictionary<string, string> values, string key)
        {
            return values != null && values.TryGetValue(key, out var value) ? value : null;
        }

        private static bool IsTrueText(string value)
        {
            return string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }

        // "earned" counts when it is true, a non-zero number, or a non-empty string other than "false" and "0".
        private static bool IsTruthy(JToken token)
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
                case JTokenType.Float:
                    var number = token.Value<double>();
                    return number != 0 && !double.IsNaN(number);
                case JTokenType.String:
                    var text = token.Value<string>()?.Trim() ?? string.Empty;
                    return text.Length > 0 &&
                           !string.Equals(text, "false", StringComparison.OrdinalIgnoreCase) &&
                           text != "0";
                default:
                    return false;
            }
        }

        // A seven-character string holds thousands of seconds; anything else is seconds.
        private static DateTime? ParseUnlockTime(string value)
        {
            var trimmed = value?.Trim();
            if (string.IsNullOrEmpty(trimmed) || !TryParseNumber(trimmed, out var number))
            {
                return null;
            }

            return trimmed.Length == ThousandsOfSecondsTimestampLength
                ? FromUnixSeconds(number * 1000)
                : FromUnixSeconds(number);
        }

        private static DateTime? FromUnixSeconds(JToken token)
        {
            if (token == null)
            {
                return null;
            }

            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            {
                return FromUnixSeconds(token.Value<double>());
            }

            return token.Type == JTokenType.String ? FromUnixSeconds(token.Value<string>()) : null;
        }

        private static DateTime? FromUnixSeconds(string value)
        {
            return TryParseNumber(value, out var seconds) ? FromUnixSeconds(seconds) : null;
        }

        /// <summary>
        /// Converts Unix seconds to UTC. Zero, negative, unparseable and more-than-a-day-ahead
        /// values give no time: the achievement still counts as unlocked.
        /// </summary>
        internal static DateTime? FromUnixSeconds(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0)
            {
                return null;
            }

            var maxSeconds = (DateTime.UtcNow.AddDays(1) - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            if (seconds > maxSeconds)
            {
                return null;
            }

            return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(seconds * 1000)).UtcDateTime;
        }

        private static bool TryParseNumber(string value, out double number)
        {
            return double.TryParse(
                (value ?? string.Empty).Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out number);
        }

        /// <summary>
        /// Reads the first four bytes of a hex string as a little-endian unsigned integer.
        /// </summary>
        internal static bool TryReadUInt32LittleEndian(string hex, out uint value)
        {
            value = 0;
            var text = hex?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length < 8)
            {
                return false;
            }

            for (var i = 0; i < 4; i++)
            {
                if (!byte.TryParse(text.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                {
                    return false;
                }

                value |= (uint)b << (8 * i);
            }

            return true;
        }

        /// <summary>Reads a file the game may still hold open for writing.</summary>
        internal static string ReadAllTextShared(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                return reader.ReadToEnd();
            }
        }
    }
}
