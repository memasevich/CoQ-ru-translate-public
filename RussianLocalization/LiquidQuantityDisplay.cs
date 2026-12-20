using System;
using System.Collections.Generic;
using System.Text;

namespace RussianLocalization
{
    // Bounded lexical adapter for the native LiquidVolume amount, Name Clause and Description Tag.
    // Never let an unrecognized liquid name flow into the generic, lossy pattern fallback.
    internal static class LiquidQuantityDisplay
    {
        private const int MaxLabel = 256;
        private const int MaxDepth = 6;
        private const int MaxWords = 7;

        private struct Lexeme
        {
            public int Start, End;
            public string Value;
            public Lexeme(int start, int end, string value) { Start = start; End = end; Value = value; }
        }

        private struct Noun
        {
            public string Genitive;
            public MorphGender Gender;
            public Noun(string genitive, MorphGender gender) { Genitive = genitive; Gender = gender; }
        }

        // Reviewed display labels only. Unknown heads/modifiers are preserved verbatim.
        private static readonly Dictionary<string, Noun> Heads = new Dictionary<string, Noun>(StringComparer.OrdinalIgnoreCase)
        {
            { "вода", new Noun("воды", MorphGender.Fem) }, { "water", new Noun("воды", MorphGender.Fem) },
            { "соль", new Noun("соли", MorphGender.Fem) }, { "salt", new Noun("соли", MorphGender.Fem) },
            { "вино", new Noun("вина", MorphGender.Neut) }, { "wine", new Noun("вина", MorphGender.Neut) },
            { "масло", new Noun("масла", MorphGender.Neut) }, { "oil", new Noun("масла", MorphGender.Neut) },
            { "кровь", new Noun("крови", MorphGender.Fem) }, { "blood", new Noun("крови", MorphGender.Fem) },
            { "слизь", new Noun("слизи", MorphGender.Fem) }, { "slime", new Noun("слизи", MorphGender.Fem) },
            { "мёд", new Noun("мёда", MorphGender.Masc) }, { "мед", new Noun("мёда", MorphGender.Masc) },
            { "honey", new Noun("мёда", MorphGender.Masc) }, { "кислота", new Noun("кислоты", MorphGender.Fem) },
            { "acid", new Noun("кислоты", MorphGender.Fem) },
            { "молоко", new Noun("молока", MorphGender.Neut) }, { "milk", new Noun("молока", MorphGender.Neut) },
            { "воск", new Noun("воска", MorphGender.Masc) }, { "wax", new Noun("воска", MorphGender.Masc) },
            { "convalessence", new Noun("эссенции выздоровления", MorphGender.Fem) },
            { "сидр", new Noun("сидра", MorphGender.Masc) }, { "cider", new Noun("сидра", MorphGender.Masc) }
        };

        // Preserve the actual substance and mixture modifiers; choose case by real head, not color.
        private static readonly Dictionary<string, string[]> Modifiers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        static LiquidQuantityDisplay()
        {
            Add("пресного", "пресной", "fresh", "пресный", "пресная", "пресное");
            Add("солёного", "солёной", "salty", "солёный", "солёная", "солёное", "соленый", "соленая", "соленое");
            Add("солоноватого", "солоноватой", "brackish", "солоноватый", "солоноватая", "солоноватое");
            Add("кровавого", "кровавой", "bloody", "кровавый", "кровавая", "кровавое");
            Add("окровавленного", "окровавленной", "bloodstained", "окровавленный", "окровавленная", "окровавленное");
            Add("разбавленного", "разбавленной", "dilute", "diluted", "разбавленный", "разбавленная", "разбавленное");
            Add("слабого", "слабой", "weak", "слабый", "слабая", "слабое");
            Add("чистого", "чистой", "pure", "чистый", "чистая", "чистое");
            Add("грязного", "грязной", "dirty", "грязный", "грязная", "грязное");
            Add("гомогенизированного", "гомогенизированной", "homogenized", "гомогенизированный", "гомогенизированная", "гомогенизированное");
        }
        private static void Add(string nonFem, string fem, params string[] aliases)
        {
            var forms = new[] { nonFem, fem };
            foreach (string alias in aliases) Modifiers.Add(alias, forms);
        }

        private static bool At(string s, int p, int end, string token)
        {
            return p >= 0 && p <= end - token.Length &&
                   string.CompareOrdinal(s, p, token, 0, token.Length) == 0;
        }

        private static bool ColorId(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                   (c >= '0' && c <= '9') || c == '-' || c == '_';
        }

        private static bool ScanWords(string input, ref int p, int end, int depth, List<Lexeme> words)
        {
            while (p < end)
            {
                if (At(input, p, end, "}}"))
                {
                    if (depth == 0) return false;
                    p += 2;
                    return true;
                }
                if (At(input, p, end, "{{"))
                {
                    if (depth >= MaxDepth) return false;
                    p += 2;
                    int first = p;
                    while (p < end && p - first < 24 && ColorId(input[p])) ++p;
                    if (p == first || p == end || input[p++] != '|') return false;
                    if (!ScanWords(input, ref p, end, depth + 1, words)) return false;
                    continue;
                }
                if (input[p] == ' ') { ++p; continue; }
                if (!char.IsLetter(input[p]) || words.Count >= MaxWords) return false;
                int start = p++;
                while (p < end && char.IsLetter(input[p])) ++p;
                words.Add(new Lexeme(start, p, input.Substring(start, p - start)));
            }
            return depth == 0;
        }

        private static string MatchInitialCase(string original, string translated)
        {
            return char.IsUpper(original[0])
                ? char.ToUpperInvariant(translated[0]) + translated.Substring(1)
                : translated;
        }

        private static string StructureAndMeasure(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > MaxLabel) return null;
            int depth = 0, brackets = 0, n = text.Length;
            bool russian = false;
            var sig = new StringBuilder(48);
            for (int p = 0; p < n;)
            {
                if (At(text, p, n, "{{"))
                {
                    if (++depth > MaxDepth) return null;
                    p += 2; int start = p;
                    while (p < n && p - start < 24 && ColorId(text[p])) ++p;
                    if (p == start || p == n || text[p] != '|') return null;
                    sig.Append('{').Append(text, start, p - start).Append('|'); ++p;
                }
                else if (At(text, p, n, "}}"))
                {
                    if (--depth < 0) return null;
                    sig.Append('}'); p += 2;
                }
                else
                {
                    char c = text[p++];
                    if (c == '{' || c == '}' || c == '<' || c == '>' || c == '|' || char.IsControl(c)) return null;
                    if (c == '[') { ++brackets; sig.Append(c); }
                    else if (c == ']') { if (--brackets < 0) return null; sig.Append(c); }
                    else if (c >= '0' && c <= '9')
                    {
                        int start = p - 1;
                        while (p < n && text[p] >= '0' && text[p] <= '9') ++p;
                        sig.Append('#').Append(text, start, p - start).Append(';');
                    }
                    else if ((c >= 'А' && c <= 'я') || c == 'Ё' || c == 'ё') russian = true;
                }
            }
            if (depth != 0 || brackets != 0) return null;
            return (russian ? "+" : "-") + sig.ToString();
        }

        private static bool KeepUnknown(string input, bool quantityColored, out string result, int liquidStart = -1)
        {
            result = input;
            // Do not claim ordinary colorless text outside the supported liquids.
            if (!quantityColored) return false;
            if (TranslationEngine.staticDictionary.TryGetValue(input, out string exact))
            {
                string a = StructureAndMeasure(input), b = StructureAndMeasure(exact);
                if (a != null && b != null && b[0] == '+' && a.Length == b.Length && string.CompareOrdinal(a, 1, b, 1, a.Length - 1) == 0)
                {
                    result = exact;
                    return true;
                }
            }
            // A colored/markup-wrapped liquid with an unknown head (for example
            // {{rules|500}} drams of {{putrid|putrescence}}) must be handled by the
            // regular dictionary/markup pipeline instead of being kept verbatim here.
            if (liquidStart >= 0 && input.IndexOf("{{", liquidStart, StringComparison.Ordinal) >= 0) return false;
            return true;
        }

        internal static bool TryTranslate(string input, out string result)
        {
            result = input;
            // Keep general text on the old cheap path; no regex, allocations or callbacks on a miss.
            if (input == null || input.Length < 10 || input.Length > MaxLabel ||
                (input.IndexOf(" dram", StringComparison.Ordinal) < 0 && input.IndexOf(" драм", StringComparison.Ordinal) < 0))
                return false;

            int start = 0, end = input.Length;
            while (start < end && input[start] == ' ') ++start;
            while (end > start && input[end - 1] == ' ') --end;
            int p = start;
            if (At(input, p, end, "{{y|["))
            {
                if (!At(input, end - 3, end, "]}}")) return false;
                p += 5; end -= 3;
            }
            else if (p < end && input[p] == '[')
            {
                if (input[end - 1] != ']') return false;
                ++p; --end;
            }

            int prefixStart = p, prefixLen = 0;
            string translatedPrefix = null;
            if (At(input, p, end, "of ")) { prefixLen = 3; translatedPrefix = "из "; }
            else if (At(input, p, end, "with ")) prefixLen = 5;
            else if (At(input, p, end, "из ")) prefixLen = 3;
            else if (At(input, p, end, "с ")) prefixLen = 2;
            p += prefixLen;

            bool quantityColored = At(input, p, end, "{{rules|");
            if (quantityColored) p += 8;
            int digits = p, modulo100 = 0;
            while (p < end && input[p] >= '0' && input[p] <= '9')
            {
                modulo100 = (modulo100 * 10 + (input[p] - '0')) % 100;
                ++p;
            }
            if (digits == p || p - digits > 10) return false;
            if (quantityColored)
            {
                if (!At(input, p, end, "}}")) return false;
                p += 2;
            }

            int unitStart = p;
            if (At(input, p, end, " drams of ")) p += 10;
            else if (At(input, p, end, " dram of ")) p += 9;
            else if (At(input, p, end, " драмов ") || At(input, p, end, " драма ") || At(input, p, end, " драм "))
            {
                // Both native producers can surround an already translated inner amount.
                // Keep it intact; the next top-level hook must not re-process the Russian label.
                if (translatedPrefix != null)
                    result = input.Substring(0, prefixStart) + translatedPrefix + input.Substring(prefixStart + prefixLen);
                return true;
            }
            else return false;

            int wordEnd = end;
            string sealText = null;
            int sealStart = end;
            foreach (string seal in Seals)
            {
                if (!At(input, end - seal.Length, end, seal)) continue;
                wordEnd = end - seal.Length;
                sealStart = wordEnd;
                if (seal == ", {{c|sealed}}") sealText = ", {{c|запечатано}}";
                else if (seal == ", sealed") sealText = ", запечатано";
                break;
            }

            var words = new List<Lexeme>(4);
            int scan = p;
            if (p == wordEnd || !ScanWords(input, ref scan, wordEnd, 0, words) || words.Count == 0) return KeepUnknown(input, quantityColored, out result, p);
            Lexeme head = words[words.Count - 1];
            if (!Heads.TryGetValue(head.Value, out Noun noun)) return KeepUnknown(input, quantityColored, out result, p);
            for (int i = 0; i + 1 < words.Count; ++i)
                if (!Modifiers.ContainsKey(words[i].Value)) return KeepUnknown(input, quantityColored, out result, p);

            // Russian 'с' requires instrumental, which is not the native 'of' case.
            // These uncommon prefixes stay untouched until a dedicated declension is reviewed.
            if (prefixLen == 5 || (prefixLen == 2 && At(input, prefixStart, end, "с "))) return KeepUnknown(input, quantityColored, out result, p);

            string unit = modulo100 >= 11 && modulo100 <= 14 ? " драмов "
                : modulo100 % 10 == 1 ? " драм "
                : modulo100 % 10 >= 2 && modulo100 % 10 <= 4 ? " драма " : " драмов ";
            var builder = new StringBuilder(input.Length + 12);
            if (translatedPrefix != null)
            {
                builder.Append(input, 0, prefixStart).Append(translatedPrefix);
                builder.Append(input, prefixStart + prefixLen, unitStart - prefixStart - prefixLen);
            }
            else builder.Append(input, 0, unitStart);
            builder.Append(unit);
            int source = p;
            for (int i = 0; i < words.Count; ++i)
            {
                Lexeme word = words[i];
                builder.Append(input, source, word.Start - source);
                string ru = i == words.Count - 1 ? noun.Genitive : Modifiers[word.Value][noun.Gender == MorphGender.Fem ? 1 : 0];
                builder.Append(MatchInitialCase(word.Value, ru));
                source = word.End;
            }
            if (sealText != null)
            {
                builder.Append(input, source, sealStart - source).Append(sealText).Append(input, end, input.Length - end);
            }
            else builder.Append(input, source, input.Length - source);
            result = builder.ToString();
            return true;
        }

        private static readonly string[] Seals = { ", {{c|sealed}}", ", sealed", ", {{c|запечатано}}", ", запечатано" };
    }
}
