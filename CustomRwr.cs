using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Logging;

namespace TraditionalRWR
{
    // How a contact is drawn/announced: chevron + "new air" sound, ship bar +
    // naval lamp, or ground dome + "new ground" sound. Normally decided from
    // the unit's own class (see RwrScopeController.GetContactKind); a custom
    // entry can force one.
    internal enum ContactKind
    {
        Air,
        Ship,
        Ground,
    }

    // User-supplied RWR entries for units the mod doesn't support out of the
    // box (modded aircraft/ships/ground units), read from
    // BepInEx\plugins\custom_rwr.txt. Gated by the "Custom RWR File" config
    // option: off means nothing is read and the file is never (re)created.
    internal static class CustomRwr
    {
        internal sealed class Entry
        {
            public string Key;
            public int? DefaultRank;
            public string Rank0Name;
            public string Rank1Name;
            public string RwrName;
            public ContactKind? Kind;
        }

        public const string FileName = "custom_rwr.txt";
        public static string FilePath => Path.Combine(Paths.PluginPath, FileName);

        private static readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        public static int Count => Entries.Count;

        // Shown next to the ConfigManager reload button.
        public static string LastStatus = "Not loaded.";
        private static int _problemCount;

        // Same lookup convention as RwrScopeController.TryGetByCodeOrJsonKey:
        // a line can be keyed by either the unit's code or its jsonKey.
        public static bool TryGet(UnitDefinition definition, out Entry entry)
        {
            entry = null;
            if (definition == null || Entries.Count == 0)
            {
                return false;
            }
            if (!string.IsNullOrEmpty(definition.code) && Entries.TryGetValue(definition.code, out entry))
            {
                return true;
            }
            return !string.IsNullOrEmpty(definition.jsonKey) && Entries.TryGetValue(definition.jsonKey, out entry);
        }

        public static bool TryGetName(UnitDefinition definition, int rank, out string name)
        {
            name = null;
            if (!TryGet(definition, out Entry entry))
            {
                return false;
            }
            name = rank == 0 ? entry.Rank0Name : rank == 1 ? entry.Rank1Name : entry.RwrName;
            return name != null;
        }

        public static bool TryGetDefaultRank(UnitDefinition definition, out int rank)
        {
            rank = 0;
            if (!TryGet(definition, out Entry entry) || !entry.DefaultRank.HasValue)
            {
                return false;
            }
            rank = entry.DefaultRank.Value;
            return true;
        }

        public static bool TryGetKind(UnitDefinition definition, out ContactKind kind)
        {
            kind = default;
            if (!TryGet(definition, out Entry entry) || !entry.Kind.HasValue)
            {
                return false;
            }
            kind = entry.Kind.Value;
            return true;
        }

        // Called on launch and whenever the config toggle changes.
        public static void Reload(bool enabled, ManualLogSource log)
        {
            Entries.Clear();
            _problemCount = 0;
            if (!enabled)
            {
                LastStatus = "Custom RWR File is off.";
                return;
            }

            try
            {
                if (!File.Exists(FilePath))
                {
                    File.WriteAllText(FilePath, Template, new UTF8Encoding(false));
                    log.LogInfo($"Created {FileName} in the plugins folder.");
                }

                string[] lines = File.ReadAllLines(FilePath);
                for (int i = 0; i < lines.Length; i++)
                {
                    ParseLine(lines[i], i + 1, log);
                }
                log.LogInfo($"Loaded {Entries.Count} custom RWR entr{(Entries.Count == 1 ? "y" : "ies")} from {FileName}.");
                LastStatus = $"{Entries.Count} entr{(Entries.Count == 1 ? "y" : "ies")} loaded"
                    + (_problemCount > 0 ? $", {_problemCount} problem(s), see LogOutput.log." : ".");
            }
            catch (Exception ex)
            {
                log.LogError($"Couldn't read {FileName}: {ex.Message}");
                LastStatus = $"Couldn't read {FileName}: {ex.Message}";
            }
        }

        private static void ParseLine(string line, int lineNumber, ManualLogSource log)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                return;
            }

            string[] fields = trimmed.Split(',');
            if (fields.Length < 5 || fields.Length > 6)
            {
                _problemCount++;
                log.LogWarning($"{FileName} line {lineNumber}: expected 5 or 6 comma-separated values, found {fields.Length}. Skipped.");
                return;
            }

            string key = Clean(fields[0]);
            if (key == null)
            {
                _problemCount++;
                log.LogWarning($"{FileName} line {lineNumber}: missing jsonKey. Skipped.");
                return;
            }

            Entry entry = new Entry
            {
                Key = key,
                Rank0Name = Clean(fields[2]),
                Rank1Name = Clean(fields[3]),
                RwrName = Clean(fields[4]),
            };

            string rank = Clean(fields[1]);
            if (rank != null)
            {
                if (int.TryParse(rank, out int parsedRank) && parsedRank >= 0 && parsedRank <= 4)
                {
                    entry.DefaultRank = parsedRank;
                }
                else
                {
                    _problemCount++;
                    log.LogWarning($"{FileName} line {lineNumber}: defaultrank '{rank}' isn't 0-4, ignored.");
                }
            }

            string kind = fields.Length == 6 ? Clean(fields[5]) : null;
            if (kind != null)
            {
                switch (kind.ToLowerInvariant())
                {
                    case "auto":
                        break;
                    case "air":
                        entry.Kind = ContactKind.Air;
                        break;
                    case "ship":
                    case "sea":
                        entry.Kind = ContactKind.Ship;
                        break;
                    case "ground":
                        entry.Kind = ContactKind.Ground;
                        break;
                    default:
                        _problemCount++;
                        log.LogWarning($"{FileName} line {lineNumber}: icontype '{kind}' isn't auto/air/ship/ground, using auto.");
                        break;
                }
            }

            if (Entries.ContainsKey(key))
            {
                log.LogWarning($"{FileName} line {lineNumber}: '{key}' was already listed, this line replaces it.");
            }
            Entries[key] = entry;
        }

        // Trims whitespace and optional surrounding quotes; "-" or blank
        // means "not set" (fall back to the mod's normal behavior).
        private static string Clean(string value)
        {
            string trimmed = value.Trim();
            if (trimmed.Length >= 2
                && ((trimmed[0] == '\'' && trimmed[trimmed.Length - 1] == '\'')
                    || (trimmed[0] == '"' && trimmed[trimmed.Length - 1] == '"')))
            {
                trimmed = trimmed.Substring(1, trimmed.Length - 2).Trim();
            }
            return trimmed.Length == 0 || trimmed == "-" ? null : trimmed;
        }

        private const string Template =
@"# =====================================================================
#  KaceyTronic-RWR -- Custom RWR entries
# =====================================================================
#  Add RWR support for units the mod doesn't cover (e.g. modded
#  aircraft, ships or SAMs). One unit per line, comma-separated:
#
#    jsonkey, defaultrank, rank0name, rank1name, rwrname, icontype
#
#  jsonkey      The unit's jsonKey. To find it, go into the editor, spawn
#               one instance of the thing you want to add, then hover your
#               mouse over it in the 3D world with it unselected. A banner
#               with its jsonkey in grey with white text will appear.
#  defaultrank  RWR rank (0-4) you get when FLYING this aircraft.
#               The per-aircraft override in ConfigManager still wins.
#  rank0name    What the contact reads on a Rank 0 RWR.
#  rank1name    What the contact reads on a Rank 1 RWR.
#  rwrname      What the contact reads on Rank 2, 3 and 4.
#  icontype     Optional. auto (default), air, ship or ground. Only
#               needed if the unit shows the wrong symbol, e.g. a
#               flyable ship that shows up as an aircraft.
#
#  Use - to leave a value unset (the mod's normal behavior is used).
#  Names are best kept to 3-4 characters so they fit on the scope.
#  Lines starting with # are ignored. An entry here takes priority over
#  the mod's own entry for the same unit.
#
#  Changes are read on game launch, or press ""Reload"" next to
#  ""Custom RWR File - Reload"" in ConfigManager (General) to apply
#  them without restarting.
#
#  Examples (remove the # to use):
#  Aryx_F22E_StrikeRaptor, 3, F+, F22, F22
#  MyModdedCarrier1, -, SHP, CV, CVN, ship
# =====================================================================

";
    }
}
