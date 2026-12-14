using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using XRL;

namespace RussianLocalization
{
    // Final presentation-only pass for mutation methods that override
    // BaseMutation.GetLevelText/GetDescription and therefore bypass the
    // template callbacks. The method result is translated line by line;
    // templates, stat providers, mutation state and serialized data stay untouched.
    internal static class MutationFinalTextDisplay
    {
        private static readonly Regex Markup = new Regex(@"\{\{[^{}]*\}\}|<[^>]*>", RegexOptions.CultureInvariant);
        private static readonly Regex LatinWord = new Regex(@"[A-Za-z]{2,}", RegexOptions.CultureInvariant);
        private static readonly Regex StatPrefix = new Regex(
            @"\A(?<prefix>(?:[+\-]?\{\{(?:rules|[A-Za-z])\|[^{}\r\n]{1,128}\}\}%?|[+\-]?[0-9]{1,10}(?:-[0-9]{1,10})?%?|[+\-]?)\s*)(?<rest>[A-Za-z][^\r\n]{1,1024})\z",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        private static readonly ConcurrentDictionary<string, string> Cache =
            new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private const int MaxCache = 4096;
        private static readonly object MapSync = new object();
        private static volatile Dictionary<string, string> textMap;
        private static volatile bool textMapHasDlc;

        private sealed class LineRule
        {
            internal readonly Regex Pattern;
            internal readonly string Replacement;
            internal LineRule(Regex pattern, string replacement) { Pattern = pattern; Replacement = replacement; }
        }

        private static readonly LineRule[] LineRules =
        {
            new LineRule(new Regex(@"\ACooldown:\s*(?<v>\{\{(?:rules|[A-Za-z])\|[^{}\r\n]+\}\}|[0-9]{1,10}(?:-[0-9]{1,10})?)\s+rounds?\z", RegexOptions.CultureInvariant),
                "Перезарядка: ${v} раундов"),
            new LineRule(new Regex(@"\ADuration:\s*(?<v>\{\{(?:rules|[A-Za-z])\|[^{}\r\n]+\}\}|[0-9]{1,10}(?:-[0-9]{1,10})?)\s+rounds?\z", RegexOptions.CultureInvariant),
                "Длительность: ${v} раундов"),
            new LineRule(new Regex(@"\ARange:\s*Radius\s*(?<v>\{\{(?:rules|[A-Za-z])\|[^{}\r\n]+\}\}|[0-9]{1,10})\s+around\s+you\z", RegexOptions.CultureInvariant),
                "Радиус: ${v} вокруг вас"),
            new LineRule(new Regex(@"\ASave difficulty:\s*Willpower\s*(?<v>\{\{(?:rules|[A-Za-z])\|[^{}\r\n]+\}\}|[0-9]{1,10})\z", RegexOptions.CultureInvariant),
                "Сложность спасброска: Сила воли ${v}")
        };

        private static readonly Dictionary<string, string> StatWords =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "Strength", "к силе" },
                { "Agility", "к ловкости" },
                { "Toughness", "к стойкости" },
                { "Intelligence", "к интеллекту" },
                { "Willpower", "к силе воли" },
                { "Ego", "к эго" },
                { "Quickness", "к быстроте" },
                { "AV", "ОБ" },
                { "DV", "УК" },
                { "Acid Resistance", "к сопротивлению кислоте" },
                { "Electrical Resistance", "к сопротивлению электричеству" },
                { "Electric Resistance", "к сопротивлению электричеству" },
                { "Heat Resistance", "к сопротивлению жаре" },
                { "Cold Resistance", "к сопротивлению холоду" },
                { "faster natural healing rate", "к скорости естественного исцеления" },
                { "move speed while sprinting", "к скорости передвижения во время спринта" },
                { "DV while occupying the same space as foliage", "УК, пока вы находитесь в одной клетке с растительностью" }
            };

        internal static bool Ready()
        {
            return TranslationEngine.Initialized && TranslationEngine.IsEnabled && !ProceduralHistoryScope.Active;
        }

        internal static string Translate(string text)
        {
            if (String.IsNullOrEmpty(text) || text.Length > 32768 || !Ready()) return text;
            if (!ContainsLatin(text)) return text;

            string cached;
            if (Cache.TryGetValue(text, out cached)) return cached;

            string result;
            try { result = TranslateLines(text); }
            catch { return text; }

            if (result != null && result != text)
            {
                if (Cache.Count >= MaxCache) Cache.Clear();
                Cache[text] = result;
            }
            return result ?? text;
        }

        private static string TranslateLines(string text)
        {
            string[] lines = text.Split('\n');
            bool changed = false;
            for (int i = 0; i < lines.Length; i++)
            {
                bool cr = lines[i].EndsWith("\r", StringComparison.Ordinal);
                string core = cr ? lines[i].Substring(0, lines[i].Length - 1) : lines[i];
                string translated = TranslateLine(core);
                if (translated != core)
                {
                    lines[i] = translated + (cr ? "\r" : "");
                    changed = true;
                }
            }
            return changed ? String.Join("\n", lines) : text;
        }

        private static string TranslateLine(string line)
        {
            if (String.IsNullOrEmpty(line) || line.Length > 4096) return line;
            int before = CountLatin(line);
            if (before == 0) return line;

            string best = line;
            string exact;
            if (TryExact(line, out exact) && Better(line, exact, before)) best = exact;

            if (best == line)
            {
                try { exact = TranslateStatLine(line); }
                catch { exact = line; }
                if (Better(line, exact, before)) best = exact;
            }

            if (best == line)
            {
                try { exact = ApplyRules(line); }
                catch { exact = line; }
                if (Better(line, exact, before)) best = exact;
            }

            string candidate = null;
            if (best == line)
            {
                try { candidate = TranslationEngine.TranslateTextStrict(line); }
                catch { candidate = null; }
                if (Better(line, candidate, before)) best = candidate;
            }

            if (best == line)
            {
                try { candidate = TranslationEngine.Translate(line); }
                catch { candidate = null; }
                if (Better(line, candidate, before)) best = candidate;
            }
            return best;
        }

        private static bool TryExact(string line, out string translated)
        {
            translated = null;
            string value;
            if (Base213DisplayText.TryGet(line, out value))
            {
                translated = value;
                return true;
            }
            if (DiasporaOptionalText.IsActive && DiasporaOptionalText.TryGet(line, out value))
            {
                translated = value;
                return true;
            }
            string direct;
            if (TranslationEngine.staticDictionary.TryGetValue(line, out direct) && !String.IsNullOrEmpty(direct) &&
                ContainsCyrillic(direct))
            {
                translated = direct;
                return true;
            }
            Dictionary<string, string> map = TextMap();
            if (map != null && map.TryGetValue(line, out value))
            {
                translated = value;
                return true;
            }
            return false;
        }

        private static Dictionary<string, string> TextMap()
        {
            bool dlc = DiasporaOptionalText.IsActive;
            Dictionary<string, string> current = textMap;
            if (current != null && textMapHasDlc == dlc) return current;
            lock (MapSync)
            {
                if (textMap != null && textMapHasDlc == dlc) return textMap;
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                LoadTemplateMap(map, "Base213");
                if (dlc) LoadTemplateMap(map, "Diaspora");
                textMap = map;
                textMapHasDlc = dlc;
                return map;
            }
        }

        private static void LoadTemplateMap(Dictionary<string, string> map, string scope)
        {
            try
            {
                var self = ModManager.GetMod(typeof(MutationFinalTextDisplay).Assembly);
                if (self == null || !Object.ReferenceEquals(self.Assembly, typeof(MutationFinalTextDisplay).Assembly) ||
                    String.IsNullOrEmpty(self.Path)) return;
                var file = new FileInfo(Path.Combine(self.Path, "Optional", scope, "mutation-templates.ru.json"));
                if (!file.Exists || file.Length <= 0 || file.Length > 4 * 1024 * 1024) return;
                JArray rows = JArray.Parse(File.ReadAllText(file.FullName));
                foreach (JToken row in rows) Walk(row["Nodes"], map);
            }
            catch { }
        }

        private static void Walk(JToken token, Dictionary<string, string> map)
        {
            if (token == null) return;
            JObject obj = token as JObject;
            if (obj != null)
            {
                if ((string)obj["Kind"] == "TextNode")
                {
                    string text = (string)obj["Text"];
                    string russian = (string)obj["Russian"];
                    if (!String.IsNullOrEmpty(text) && !String.IsNullOrEmpty(russian) && text != russian)
                    {
                        map[text] = russian;
                        string trimmed = text.Trim();
                        if (trimmed.Length > 0 && trimmed != text) map[trimmed] = russian.Trim();
                    }
                }
                foreach (JProperty property in obj.Properties()) Walk(property.Value, map);
                return;
            }
            JArray array = token as JArray;
            if (array != null) foreach (JToken child in array) Walk(child, map);
        }

        private static string ApplyRules(string line)
        {
            for (int i = 0; i < LineRules.Length; i++)
            {
                Match match = LineRules[i].Pattern.Match(line);
                if (match.Success) return match.Result(LineRules[i].Replacement);
            }
            return line;
        }

        private static string TranslateStatLine(string line)
        {
            Match m = StatPrefix.Match(line);
            if (!m.Success) return line;
            string rest = m.Groups["rest"].Value;
            if (String.IsNullOrEmpty(rest)) return line;
            string stat;
            if (StatWords.TryGetValue(rest, out stat)) return m.Groups["prefix"].Value + stat;
            return line;
        }

        private static bool Better(string original, string candidate, int before)
        {
            if (String.IsNullOrEmpty(candidate) || candidate == original) return false;
            if (candidate.Length > original.Length * 4 + 128) return false;
            if (!ContainsCyrillic(candidate)) return false;
            return CountLatin(candidate) < before;
        }

        private static int CountLatin(string value)
        {
            if (String.IsNullOrEmpty(value)) return 0;
            string stripped = Markup.Replace(value, " ");
            return LatinWord.Matches(stripped).Count;
        }

        private static bool ContainsCyrillic(string value)
        {
            if (String.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c >= '\u0400' && c <= '\u04FF') return true;
            }
            return false;
        }

        private static bool ContainsLatin(string value)
        {
            if (String.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) return true;
            }
            return false;
        }

        internal static List<MethodBase> Targets()
        {
            var result = new List<MethodBase>();
            try
            {
                Assembly game = typeof(ModManager).Assembly;
                Type baseType = game.GetType("XRL.World.Parts.Mutation.BaseMutation");
                if (baseType == null) return result;

                Type[] types;
                try { types = game.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }

                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                           BindingFlags.Instance | BindingFlags.DeclaredOnly;
                foreach (Type type in types)
                {
                    if (type == null || type.ContainsGenericParameters || !baseType.IsAssignableFrom(type)) continue;
                    if (type != baseType && type.IsAbstract) continue;
                    if (type.FullName == null ||
                        !type.FullName.StartsWith("XRL.World.Parts.Mutation.", StringComparison.Ordinal)) continue;
                    try
                    {
                        MethodInfo level = type.GetMethod("GetLevelText", flags, null, new[] { typeof(int) }, null);
                        if (level != null && level.ReturnType == typeof(string) &&
                            !level.IsAbstract && !level.ContainsGenericParameters) result.Add(level);

                        MethodInfo description = type.GetMethod("GetDescription", flags, null, Type.EmptyTypes, null);
                        if (description != null && description.ReturnType == typeof(string) &&
                            !description.IsAbstract && !description.ContainsGenericParameters) result.Add(description);
                    }
                    catch { /* unrelated type or missing dependency */ }
                }
            }
            catch { /* retain native text if reflection is unavailable */ }
            return result;
        }
    }

    [HarmonyPatch]
    internal static class MutationFinalTextPatch
    {
        static bool Prepare()
        {
            return typeof(ModManager).Assembly.GetName().Version >= new System.Version(2, 0, 211, 0);
        }

        static IEnumerable<MethodBase> TargetMethods()
        {
            return MutationFinalTextDisplay.Targets();
        }

        static void Postfix(MethodBase __originalMethod, ref string __result)
        {
            if (String.IsNullOrEmpty(__result)) return;
            try { __result = MutationFinalTextDisplay.Translate(__result); }
            catch { /* retain native text */ }
        }
    }
}
