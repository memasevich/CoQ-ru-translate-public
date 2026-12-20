using System;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;

namespace RussianLocalization
{
    // Display-only; never substitute invented lore for an untranslated description.
    [HarmonyPatch]
    public static class ProceduralHistoryDescriptionFilter
    {
        private const int MinEnglishPrefix = 120;
        private const int MaxDescriptionLength = 16384;
        private static readonly Regex LatinWord = new Regex("[A-Za-z]{2,}", RegexOptions.Compiled);
        private static readonly Regex CyrillicWord = new Regex("[А-Яа-яЁё]{2,}", RegexOptions.Compiled);
        private static readonly char[] LineBreak = { '\r', '\n' };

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
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled ||
                ProceduralHistoryScope.Active || __0 == null) return;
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
            if (string.IsNullOrEmpty(text) || text.Length < MinEnglishPrefix ||
                text.Length > MaxDescriptionLength) return text;
            int firstRussian = -1;
            for (int lineStart = 0; lineStart < text.Length;)
            {
                int lineEnd = text.IndexOfAny(LineBreak, lineStart);
                if (lineEnd < 0) lineEnd = text.Length;
                // Inspect original offsets. Do not normalize formatting in the untouched tail.
                if (CyrillicWord.IsMatch(text.Substring(lineStart, lineEnd - lineStart)))
                {
                    firstRussian = lineStart;
                    break;
                }
                lineStart = lineEnd + 1;
                if (lineEnd < text.Length && text[lineEnd] == '\r' && lineStart < text.Length &&
                    text[lineStart] == '\n') ++lineStart;
            }

            if (firstRussian < MinEnglishPrefix) return text;
            int firstVisible = 0, prefixEnd = firstRussian;
            while (firstVisible < prefixEnd && char.IsWhiteSpace(text[firstVisible])) ++firstVisible;
            while (prefixEnd > firstVisible && char.IsWhiteSpace(text[prefixEnd - 1])) --prefixEnd;
            if (prefixEnd - firstVisible < MinEnglishPrefix) return text;
            string source = text.Substring(firstVisible, prefixEnd - firstVisible);
            if (!LatinWord.IsMatch(source)) return text;

            try
            {
                // Use the ordinary bounded engine cache. An untranslated/partial result is
                // not grounds to hide the original or generate a new history for the object.
                string translated = TranslationEngine.Translate(source);
                if (string.IsNullOrWhiteSpace(translated) || string.Equals(translated, source, StringComparison.Ordinal))
                    return text;
                int cyr = CyrillicWord.Matches(translated).Count;
                int lat = LatinWord.Matches(translated).Count;
                if (cyr < 3 || cyr < lat * 2) return text;
                return text.Substring(0, firstVisible) + translated.Trim() + text.Substring(prefixEnd);
            }
            catch { return text; }
        }
    }
}
