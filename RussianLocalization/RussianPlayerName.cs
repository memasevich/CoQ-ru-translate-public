using System;
using System.Reflection;
using System.Text;
using HarmonyLib;

namespace RussianLocalization
{
    // Random player names at character creation. The game keeps its own name
    // generator; we only transliterate the generated Latin name into Cyrillic.
    [HarmonyPatch]
    public static class RussianPlayerNameBuilderPatch
    {
        static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("XRL.CharacterBuilds.Qud.QudGameBootModule");
            var game = AccessTools.TypeByName("XRL.XRLGame");
            var builder = AccessTools.TypeByName("XRL.CharacterBuilds.EmbarkBuilder");
            if (type == null || game == null || builder == null) return null;
            return AccessTools.Method(type, "GenerateName", new[] { game, builder });
        }

        static bool Prepare() { return TargetMethod() != null; }

        static void Postfix(ref string __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
            __result = RussianNameGenerator.Transliterate(__result);
        }
    }

    [HarmonyPatch]
    public static class RussianPlayerNameInfoPatch
    {
        static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("XRL.CharacterBuilds.Qud.QudGameBootModule");
            var game = AccessTools.TypeByName("XRL.XRLGame");
            var info = AccessTools.TypeByName("XRL.CharacterBuilds.EmbarkInfo");
            if (type == null || game == null || info == null) return null;
            return AccessTools.Method(type, "GenerateName", new[] { game, info });
        }

        static bool Prepare() { return TargetMethod() != null; }

        static void Postfix(ref string __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
            __result = RussianNameGenerator.Transliterate(__result);
        }
    }

    internal static class RussianNameGenerator
    {
        internal static string Transliterate(string source)
        {
            if (string.IsNullOrEmpty(source)) return source;
            var sb = new StringBuilder(source.Length + 8);

            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                char lower = char.ToLowerInvariant(c);
                bool upper = char.IsUpper(c);

                if (char.IsLetter(c) && i + 1 < source.Length)
                {
                    char nextRaw = source[i + 1];
                    char next = char.ToLowerInvariant(nextRaw);
                    string pair = new string(new[] { lower, next });
                    string pairRu = Pair(pair);
                    if (pairRu != null)
                    {
                        Append(sb, pairRu, upper);
                        i++;
                        continue;
                    }
                }

                if (lower == 'c' && i + 1 < source.Length && "eiy".IndexOf(char.ToLowerInvariant(source[i + 1])) >= 0)
                {
                    Append(sb, "с", upper);
                    continue;
                }

                if (lower == 'c' && i + 1 < source.Length && char.ToLowerInvariant(source[i + 1]) == 'h')
                {
                    Append(sb, "ч", upper);
                    i++;
                    continue;
                }

                string one = One(lower, i + 1 >= source.Length);
                if (one == null)
                {
                    sb.Append(c);
                    continue;
                }
                Append(sb, one, upper);
            }
            return sb.ToString();
        }

        private static void Append(StringBuilder sb, string value, bool upper)
        {
            if (string.IsNullOrEmpty(value)) return;
            if (upper) value = char.ToUpperInvariant(value[0]) + value.Substring(1);
            sb.Append(value);
        }

        private static string Pair(string p)
        {
            switch (p)
            {
                case "sh": return "ш";
                case "ch": return "ч";
                case "zh": return "ж";
                case "kh": return "х";
                case "ph": return "ф";
                case "th": return "т";
                case "qu": return "кв";
                case "ck": return "к";
                case "ya": return "я";
                case "yu": return "ю";
                case "yo": return "ё";
                case "ye": return "е";
                case "ay": return "ай";
                case "ey": return "ей";
                case "oy": return "ой";
                case "uy": return "уй";
                case "ai": return "ай";
                case "ei": return "ей";
                case "oo": return "у";
                case "ou": return "у";
                case "ee": return "и";
                case "ea": return "и";
                case "ii": return "ий";
                default: return null;
            }
        }

        private static string One(char c, bool last)
        {
            switch (c)
            {
                case 'a': return "а";
                case 'b': return "б";
                case 'c': return "к";
                case 'd': return "д";
                case 'e': return "е";
                case 'f': return "ф";
                case 'g': return "г";
                case 'h': return "х";
                case 'i': return "и";
                case 'j': return "дж";
                case 'k': return "к";
                case 'l': return "л";
                case 'm': return "м";
                case 'n': return "н";
                case 'o': return "о";
                case 'p': return "п";
                case 'q': return "к";
                case 'r': return "р";
                case 's': return "с";
                case 't': return "т";
                case 'u': return "у";
                case 'v': return "в";
                case 'w': return "в";
                case 'x': return "кс";
                case 'y': return last ? "й" : "и";
                case 'z': return "з";
                case 'ÿ': return "и";
                case 'ü': return "ю";
                case 'ö': return "ё";
                case 'ä': return "э";
                case 'é': return "е";
                case 'è': return "е";
                case 'ê': return "е";
                case 'á': return "а";
                case 'ó': return "о";
                case 'í': return "и";
                case 'ú': return "у";
                case 'ñ': return "н";
                case 'ç': return "с";
                default: return null;
            }
        }
    }
}
