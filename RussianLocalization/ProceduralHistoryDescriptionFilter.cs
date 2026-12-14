using System;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;

namespace RussianLocalization
{
    // Procedural histories are generated in English by HistoryKit. The look
    // window builds the description through GetLongDescription(TextBuilder).
    // Drop the leading English-only lines and leave a short Russian note so the
    // description area never becomes empty.
    [HarmonyPatch]
    public static class ProceduralHistoryDescriptionFilter
    {
        private const string Fallback = "История этого существа не сохранилась.";

        static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("XRL.World.Parts.Description");
            var builder = AccessTools.TypeByName("XRL.World.Text.TextBuilder");
            if (type == null || builder == null) return null;
            return AccessTools.Method(type, "GetLongDescription", new[] { builder });
        }

        static bool Prepare() { return TargetMethod() != null; }

        static void Postfix(object __0)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || __0 == null) return;
            try
            {
                string original = __0.ToString();
                string filtered = Filter(original);
                if (string.IsNullOrEmpty(filtered) || filtered == original) return;

                var clear = AccessTools.Method(__0.GetType(), "Clear", Type.EmptyTypes);
                var append = AccessTools.Method(__0.GetType(), "Append", new[] { typeof(string) });
                if (clear == null || append == null) return;
                clear.Invoke(__0, null);
                append.Invoke(__0, new object[] { filtered });
            }
            catch { }
        }

        static string Filter(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            int firstRussian = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (Regex.IsMatch(lines[i], "[А-Яа-яЁё]"))
                {
                    firstRussian = i;
                    break;
                }
            }
            if (firstRussian <= 0) return text;

            int prefixLength = 0;
            bool prefixHasLatin = false;
            for (int i = 0; i < firstRussian; i++)
            {
                prefixLength += lines[i].Length;
                if (Regex.IsMatch(lines[i], "[A-Za-z]")) prefixHasLatin = true;
            }
            if (!prefixHasLatin || prefixLength < 120) return text;

            string rest = string.Join("\n", lines, firstRussian, lines.Length - firstRussian).Trim();
            return string.IsNullOrEmpty(rest) ? Fallback : (Fallback + "\n\n" + rest);
        }
    }
}
