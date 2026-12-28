using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace RussianLocalization
{
    public enum MorphCase { Nom, Gen, Dat, Acc, Ins, Prep }
    public enum MorphGender { Masc, Fem, Neut }
    public enum MorphNumber { Singular, Plural }

    public class NounForms
    {
        public string Gender { get; set; } = "masc";
        public string[] Singular { get; set; } = new string[6];
        public string[] Plural { get; set; } = new string[6];

        public string Get(MorphCase c, MorphNumber n)
        {
            var forms = n == MorphNumber.Singular ? Singular : Plural;
            int idx = (int)c;
            if (forms != null && idx < forms.Length && !string.IsNullOrEmpty(forms[idx]))
                return forms[idx];
            return null;
        }
    }

    public class StemInfo
    {
        [JsonProperty("stem")]
        public string Stem { get; set; }
        [JsonProperty("type")]
        public string Type { get; set; }
        // Одушевлённость: влияет на винительный падеж (Acc = Gen для одушевлённых
        // мужского рода ед.ч. и всех родов во мн.ч.). По умолчанию false — старое поведение.
        [JsonProperty("anim")]
        public bool Anim { get; set; }
    }

    // ===== СГЕНЕРИРОВАННЫЙ СЛОВАРЬ ФОРМ (forms_dictionary.json, pymorphy3/OpenCorpora) =====
    // Записи трёх видов (поле "p"):
    //   "n" — существительное: g (род), a (одуш.), sg[6], pl[6]
    //   "a" — прилагательное/причастие: m[6], f[6], n[6] (ед.ч. по родам), pl[6]
    //   "r" — алиас: ref (лемма), n ("pl" если алиас — форма мн.ч.)
    public enum FormsKind { Noun, Adjective, Alias }

    public class FormsEntry
    {
        public FormsKind Kind;
        public string Gender;      // "masc"/"fem"/"neut" (только сущ.)
        public bool Anim;          // одушевлённость (только сущ.)
        public string[] Sg;        // сущ.: ед.ч. 6 падежей
        public string[] Pl;        // сущ./прил.: мн.ч. 6 падежей
        public string[] M;         // прил.: ед.ч. masc
        public string[] F;         // прил.: ед.ч. fem
        public string[] N;         // прил.: ед.ч. neut
        public string RefLemma;    // алиас: лемма
        public bool AliasPlural;   // алиас: форма мн.ч.
    }

    public static class MorphologyService
    {
        private static readonly ConcurrentDictionary<string, string> morphCache =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static Dictionary<string, NounForms> nounDictionary;
        private static Dictionary<string, StemInfo> stemDictionary;
        private static Dictionary<string, FormsEntry> formsDictionary;
        private static bool Initialized = false;
        private static readonly object initLock = new object();

        private const int MaxCacheSize = 50000;
        private static int cacheCallCounter;

        public static void Initialize(string modPath)
        {
            lock (initLock)
            {
                if (Initialized) return;

                nounDictionary = new Dictionary<string, NounForms>(StringComparer.OrdinalIgnoreCase);
                stemDictionary = new Dictionary<string, StemInfo>(StringComparer.OrdinalIgnoreCase);

                string morphPath = Path.Combine(modPath, "morphology_dictionary.json");
                if (File.Exists(morphPath))
                {
                    try
                    {
                        string json = File.ReadAllText(morphPath, Encoding.UTF8);
                        var loaded = JsonConvert.DeserializeObject<Dictionary<string, NounForms>>(json);
                        if (loaded != null)
                        {
                            foreach (var kvp in loaded)
                            {
                                if (!string.IsNullOrEmpty(kvp.Key) && kvp.Value != null)
                                    nounDictionary[kvp.Key] = kvp.Value;
                            }
                        }
                        try { TranslationEngine.LogInfo("[RussianLocalization] MorphologyService loaded " + nounDictionary.Count + " noun forms."); } catch { }
                    }
                    catch (Exception ex)
                    {
                        try { TranslationEngine.LogError("[RussianLocalization] MorphologyService failed to load morphology_dictionary.json: " + ex.Message); } catch { }
                    }
                }
                else
                {
                    try { TranslationEngine.LogInfo("[RussianLocalization] MorphologyService: no morphology_dictionary.json found, using rules only."); } catch { }
                }

                string stemPath = Path.Combine(modPath, "stem_dictionary.json");
                if (File.Exists(stemPath))
                {
                    try
                    {
                        string json = File.ReadAllText(stemPath, Encoding.UTF8);
                        var loaded = JsonConvert.DeserializeObject<Dictionary<string, StemInfo>>(json);
                        if (loaded != null)
                        {
                            foreach (var kvp in loaded)
                            {
                                if (!string.IsNullOrEmpty(kvp.Key) && kvp.Value != null)
                                    stemDictionary[kvp.Key] = kvp.Value;
                            }
                        }
                        try { TranslationEngine.LogInfo("[RussianLocalization] MorphologyService loaded " + stemDictionary.Count + " stem entries."); } catch { }
                    }
                    catch (Exception ex)
                    {
                        try { TranslationEngine.LogError("[RussianLocalization] MorphologyService failed to load stem_dictionary.json: " + ex.Message); } catch { }
                    }
                }

                // Сгенерированный словарь полных парадигм (pymorphy3/OpenCorpora).
                // Приоритет: morphology_dictionary.json (ручной) > forms_dictionary.json >
                // stem_dictionary.json > правила. Формат см. у FormsEntry.
                string formsPath = Path.Combine(modPath, "forms_dictionary.json");
                if (File.Exists(formsPath))
                {
                    try
                    {
                        string json = File.ReadAllText(formsPath, Encoding.UTF8);
                        string[] formsParts = null;
                        string[] formsPartTexts = null;
                        if (Directory.Exists(Path.Combine(modPath, "forms_dictionary_parts")))
                        {
                            formsParts = Directory.GetFiles(Path.Combine(modPath, "forms_dictionary_parts"), "forms_dictionary.part*");
                            if (formsParts.Length > 0)
                            {
                                Array.Sort(formsParts, StringComparer.Ordinal);
                                formsPartTexts = new string[formsParts.Length];
                                int totalLen = 0;
                                for (int pi = 0; pi < formsParts.Length; pi++)
                                {
                                    formsPartTexts[pi] = File.ReadAllText(formsParts[pi], Encoding.UTF8);
                                    totalLen += formsPartTexts[pi].Length;
                                }
                                var formsJsonBuilder = new System.Text.StringBuilder(totalLen);
                                for (int pi = 0; pi < formsPartTexts.Length; pi++) formsJsonBuilder.Append(formsPartTexts[pi]);
                                json = formsJsonBuilder.ToString();
                            }
                        }
                        Newtonsoft.Json.Linq.JObject root = null;
                        Exception formsParseError = null;
                        try { root = Newtonsoft.Json.Linq.JObject.Parse(json); }
                        catch (Exception exForms) { formsParseError = exForms; }
                        if (root == null && formsPartTexts != null && formsPartTexts.Length > 1)
                        {
                            int partLen = json.Length;
                            for (int take = formsPartTexts.Length - 1; take >= 1; take--)
                            {
                                partLen -= formsPartTexts[take].Length;
                                try
                                {
                                    var candidate = Newtonsoft.Json.Linq.JObject.Parse(json.Substring(0, partLen));
                                    if (candidate != null)
                                    {
                                        root = candidate;
                                        json = json.Substring(0, partLen);
                                        TranslationEngine.LogInfo("[RussianLocalization] Ignored " + (formsPartTexts.Length - take) + " stale trailing forms part(s).");
                                        formsParseError = null;
                                        break;
                                    }
                                }
                                catch { }
                            }
                        }
                        if (root == null && formsParseError != null) throw formsParseError;
                        formsDictionary = new Dictionary<string, FormsEntry>(StringComparer.OrdinalIgnoreCase);
                        foreach (var prop in root.Properties())
                        {
                            FormsEntry fe = ParseFormsEntry(prop.Value as Newtonsoft.Json.Linq.JObject);
                            if (fe != null && !string.IsNullOrEmpty(prop.Name))
                                formsDictionary[prop.Name] = fe;
                        }
                        try { TranslationEngine.LogInfo("[RussianLocalization] MorphologyService loaded " + formsDictionary.Count + " generated forms entries."); } catch { }
                    }
                    catch (Exception ex)
                    {
                        try { TranslationEngine.LogError("[RussianLocalization] MorphologyService failed to load forms_dictionary.json: " + ex.Message); } catch { }
                    }
                }

                // 2026-12-08: forms_extra.json — формы, вытащенные из основного словаря
                // (dictionary.json + word_dictionary.json). Заполняет дыры, где лемма
                // есть, а падежной формы/алиаса не было. Существующие записи не трогаем.
                string extraPath = Path.Combine(modPath, "forms_extra.json");
                if (File.Exists(extraPath))
                {
                    try
                    {
                        if (formsDictionary == null)
                            formsDictionary = new Dictionary<string, FormsEntry>(StringComparer.OrdinalIgnoreCase);
                        var extraRoot = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(extraPath, Encoding.UTF8));
                        int extraAdded = 0;
                        foreach (var prop in extraRoot.Properties())
                        {
                            if (string.IsNullOrEmpty(prop.Name) || formsDictionary.ContainsKey(prop.Name))
                                continue;
                            FormsEntry fe = ParseFormsEntry(prop.Value as Newtonsoft.Json.Linq.JObject);
                            if (fe != null)
                            {
                                formsDictionary[prop.Name] = fe;
                                extraAdded++;
                            }
                        }
                        try { TranslationEngine.LogInfo("[RussianLocalization] MorphologyService loaded " + extraAdded + " extra forms from forms_extra.json."); } catch { }
                    }
                    catch (Exception ex)
                    {
                        try { TranslationEngine.LogError("[RussianLocalization] MorphologyService failed to load forms_extra.json: " + ex.Message); } catch { }
                    }
                }

                // The legacy hand-written morphology_dictionary.json is authoritative
                // for nouns. Previously generated forms were consulted first, so manual
                // case fixes were silently ignored. Apply manual noun paradigms over
                // generated ones; keep generated adjective paradigms intact.
                if (nounDictionary != null && formsDictionary != null)
                {
                    int manualApplied = 0;
                    foreach (var kvp in nounDictionary)
                    {
                        FormsEntry existing;
                        if (formsDictionary.TryGetValue(kvp.Key, out existing)
                            && existing != null && existing.Kind == FormsKind.Adjective)
                            continue;
                        var nf = kvp.Value;
                        if (nf == null || nf.Singular == null || nf.Singular.Length < 6)
                            continue;
                        var fe = new FormsEntry
                        {
                            Kind = FormsKind.Noun,
                            Gender = nf.Gender,
                            Sg = nf.Singular,
                            Pl = (nf.Plural != null && nf.Plural.Length == 6) ? nf.Plural : nf.Singular,
                            Anim = nf.Singular.Length > 3 && string.Equals(nf.Singular[3], nf.Singular[1], StringComparison.OrdinalIgnoreCase)
                        };
                        formsDictionary[kvp.Key] = fe;
                        manualApplied++;
                    }
                    try { TranslationEngine.LogInfo("[RussianLocalization] MorphologyService applied " + manualApplied + " manual noun paradigms over generated forms."); } catch { }
                }

                // Hand-authored overrides win over generated forms. Keep them in a
                // separate optional file so regenerating forms_dictionary.json does
                // not wipe out fixes for DLC names and factions.
                string overridesPath = Path.Combine(modPath, "morphology_overrides.json");
                if (File.Exists(overridesPath))
                {
                    try
                    {
                        if (formsDictionary == null)
                            formsDictionary = new Dictionary<string, FormsEntry>(StringComparer.OrdinalIgnoreCase);
                        var overrides = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(overridesPath, Encoding.UTF8));
                        int count = 0;
                        foreach (var prop in overrides.Properties())
                        {
                            FormsEntry fe = ParseFormsEntry(prop.Value as Newtonsoft.Json.Linq.JObject);
                            if (fe != null && !string.IsNullOrEmpty(prop.Name))
                            {
                                formsDictionary[prop.Name] = fe;
                                count++;
                            }
                        }
                        try { TranslationEngine.LogInfo("[RussianLocalization] MorphologyService applied " + count + " manual overrides."); } catch { }
                    }
                    catch (Exception ex)
                    {
                        try { TranslationEngine.LogError("[RussianLocalization] MorphologyService failed to load morphology_overrides.json: " + ex.Message); } catch { }
                    }
                }
                Initialized = true;
            }
        }

        private static void MaybeResetCache()
        {
            int n = System.Threading.Interlocked.Increment(ref cacheCallCounter);
            if ((n & 2047) != 0) return;
            if (morphCache.Count < MaxCacheSize) return;
            morphCache.Clear();
        }

        private static readonly Regex TagPrefixRegex = new Regex(@"^(?:<color=[^>]+>|\{\{[a-zA-Z0-9_-]+\||&[a-zA-Z]|\{\{\[?[a-zA-Z]\]?\|)+", RegexOptions.Compiled);
        // 2026-07-31: в классической разметке Qud код "&R" сбрасывает цвет ПОСЛЕ слова
        // ("&wbrackish&R &Ktarry&R"), то есть является суффиксом, а не только префиксом.
        // Без него "солоноватый&R" не опознавалось как слово и оставалось несклонённым.
        private static readonly Regex TagSuffixRegex = new Regex(@"(?:</color>|\}\}|&[a-zA-Z]|[!?:.,;])+$", RegexOptions.Compiled);

        // Только цветовые коды Qud. Служит для снятия разметки перед проверками на латиницу
        // и сложность фразы — сами буквы кодов не должны считаться английским текстом.
        private static readonly Regex ColorCodeRegex = new Regex(@"&[a-zA-Z]", RegexOptions.Compiled);

        // Разбор одной записи forms_dictionary.json (форматы см. у FormsEntry).
        private static FormsEntry ParseFormsEntry(Newtonsoft.Json.Linq.JObject o)
        {
            if (o == null) return null;
            string p = o.Value<string>("p");
            if (string.IsNullOrEmpty(p)) return null;
            FormsEntry fe = new FormsEntry();
            if (p == "r")
            {
                fe.Kind = FormsKind.Alias;
                fe.RefLemma = o.Value<string>("ref");
                fe.AliasPlural = o.Value<string>("n") == "pl";
                return string.IsNullOrEmpty(fe.RefLemma) ? null : fe;
            }
            if (p == "n")
            {
                fe.Kind = FormsKind.Noun;
                fe.Gender = o.Value<string>("g") ?? "masc";
                fe.Anim = o.Value<int?>("a") == 1;
                fe.Sg = o["sg"] != null ? o["sg"].ToObject<string[]>() : null;
                fe.Pl = o["pl"] != null ? o["pl"].ToObject<string[]>() : null;
                return fe;
            }
            if (p == "a")
            {
                fe.Kind = FormsKind.Adjective;
                fe.M = o["m"] != null ? o["m"].ToObject<string[]>() : null;
                fe.F = o["f"] != null ? o["f"].ToObject<string[]>() : null;
                fe.N = o["n"] != null ? o["n"].ToObject<string[]>() : null;
                fe.Pl = o["pl"] != null ? o["pl"].ToObject<string[]>() : null;
                return fe;
            }
            return null;
        }

        // Поиск в forms_dictionary с разрешением алиаса.
        // aliasPlural=true, если входное слово — форма мн.ч. (алиас с n:"pl").
        private static FormsEntry ResolveForms(string word, out bool aliasPlural)
        {
            aliasPlural = false;
            if (string.IsNullOrEmpty(word) || formsDictionary == null) return null;
            FormsEntry e;
            if (!formsDictionary.TryGetValue(word, out e) || e == null) return null;
            if (e.Kind == FormsKind.Alias)
            {
                aliasPlural = e.AliasPlural;
                FormsEntry target;
                if (e.RefLemma != null && formsDictionary.TryGetValue(e.RefLemma, out target))
                    return target;
                return null;
            }
            return e;
        }

        // Проверка, что слово — известное прилагательное/причастие (не существительное).
        // Нужна пост-процессу согласования в именах предметов: иначе "плетение"
        // (существительное) принималось за прилагательное на -ие.
        public static bool IsKnownAdjective(string word)
        {
            if (string.IsNullOrEmpty(word) || formsDictionary == null) return false;
            FormsEntry e;
            if (!formsDictionary.TryGetValue(word, out e) || e == null) return false;
            if (e.Kind == FormsKind.Alias)
            {
                FormsEntry target;
                if (e.RefLemma != null && formsDictionary.TryGetValue(e.RefLemma, out target))
                    return target != null && target.Kind == FormsKind.Adjective;
                return false;
            }
            return e.Kind == FormsKind.Adjective;
        }

        private static string GetForm(string[] forms, int idx)
        {
            if (forms == null || idx < 0 || idx >= forms.Length) return null;
            string v = forms[idx];
            return string.IsNullOrEmpty(v) ? null : v;
        }

        // ===== Согласование числительных (2026-12-07) =====
        // Динамические строки игры собираются из числа и словарной формы:
        //   "Releases gas for 4 rounds" -> "Выпускает газ на 4 раунды"
        //   "1 parasangs ..."           -> "в 1 парасангах ..."
        //   "32 drams"                  -> "32 драм"
        // Здесь число и следующее за ним существительное согласуются по русским правилам.
        // Действуем только там, где форма однозначно неверна (им./вин. падеж), чтобы не
        // ломать правильные родительные контексты ("в течение 3 раундов", "более 2 раундов").
        private static readonly Regex NumeralNounRegex = new Regex(
            @"(?<![\p{L}\d.,-])(\d{1,5})((?:\s+|&[a-zA-Z]|<color=[^>]*>|</color>|\}\}|\{\{[^{}]*?\|)+)([А-Яа-яЁё][А-Яа-яЁё\-]{1,})",
            RegexOptions.Compiled);

        private static readonly Regex OnAbbrevRegex = new Regex(@"(\}\}|\d)ОН(?![а-яёА-ЯЁ])", RegexOptions.Compiled);

        private static readonly Regex BlizheRegex = new Regex(
            @"(?<![а-яёА-ЯЁ])ближем(?![а-яёА-ЯЁ])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Названия характеристик в требованиях навыков ("15 Интеллект") — это подписи,
        // а не счётные существительные; числительное их не склоняет.
        private static readonly HashSet<string> NumeralSkipNouns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "интеллект", "сила", "ловкость", "стойкость", "воля", "эго",
            "скорость", "быстрота", "броня", "уклонение", "мастерство", "уровень"
        };

        // A duration marker gives us grammatical context; never apply this to genitive
        // phrases such as "в течение 3 раундов" or to dice notation such as 6d6.
        private static readonly Regex DurationCountRegex = new Regex(
            @"(?<lead>(?<![\p{L}])(?:на|длится|продлится|(?:время\s+)?перезарядки:|перезарядка:?)\s+)" +
            @"(?<count>[0-9]{1,9}(?:[ \u00A0\u202F][0-9]{3})*(?:[.,][0-9]{1,3})?(?:[ \u00A0\u202F]*[–—-][ \u00A0\u202F]*[0-9]{1,9}(?:[.,][0-9]{1,3})?)?)" +
            @"(?<space>[ \u00A0\u202F]+)(?<unit>раунд(?:а|ов|ы)?|ход(?:а|ов|ы)?|клетк(?:у|и|а)|клеток)(?![\p{L}0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static string FixDurationCount(Match m)
        {
            string count = m.Groups["count"].Value;
            int range = count.LastIndexOfAny(new[] {'-', '–', '—'});
            string last = range < 0 ? count : count.Substring(range + 1);
            string unit = m.Groups["unit"].Value;
            string[] forms;
            if (unit.StartsWith("раунд", StringComparison.OrdinalIgnoreCase))
                forms = new[] { "раунд", "раунда", "раундов" };
            else if (unit.StartsWith("ход", StringComparison.OrdinalIgnoreCase))
                forms = new[] { "ход", "хода", "ходов" };
            else
                forms = new[] { "клетку", "клетки", "клеток" };
            // The cooldown label heads a nominative phrase, unlike «на одну клетку».
            if (forms[0] == "клетку" && m.Groups["lead"].Value.IndexOf("перезарядк", StringComparison.OrdinalIgnoreCase) >= 0)
                return m.Value;
            int index;
            if (last.IndexOf(',') >= 0 || last.IndexOf('.') >= 0) index = 1;
            else
            {
                last = last.Trim().Replace(" ", "").Replace("\u00A0", "").Replace("\u202F", "");
                long value;
                if (!long.TryParse(last, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value))
                    return m.Value;
                long lastTwo = value % 100;
                long lastDigit = value % 10;
                index = lastTwo >= 11 && lastTwo <= 14 ? 2 : lastDigit == 1 ? 0 : lastDigit >= 2 && lastDigit <= 4 ? 1 : 2;
            }
            string inflected = forms[index];
            if (char.IsUpper(unit[0])) inflected = char.ToUpperInvariant(inflected[0]) + inflected.Substring(1);
            return m.Groups["lead"].Value + count + m.Groups["space"].Value + inflected;
        }

        public static string TranslateFlightCaption(string command, string caption, bool enabled)
        {
            if (!enabled || !string.Equals(command, "CommandFlyToggle", StringComparison.Ordinal)) return caption;
            if (string.Equals(caption, "Fly", StringComparison.OrdinalIgnoreCase)) return "Взлететь";
            if (string.Equals(caption, "Stop flying", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(caption, "Land", StringComparison.OrdinalIgnoreCase)) return "Приземлиться";
            return caption;
        }

        // Some normalized dictionary hits already supply the closing punctuation.
        // Remove a repeated tail only when it is demonstrably an unmatched close.
        public static string FixDuplicatedClosingSentence(string source, string translated)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(translated)) return translated;
            int end = translated.Length;
            while (end > 0 && char.IsWhiteSpace(translated[end - 1])) end--;
            if (end < 4 || translated[end - 4] != ')' || translated[end - 3] != '.' ||
                translated[end - 2] != ')' || translated[end - 1] != '.' ||
                !source.TrimEnd().EndsWith(").", StringComparison.Ordinal)) return translated;
            if (RoundBracketBalance(source) != 0 || RoundBracketBalance(translated) != -1) return translated;
            return translated.Remove(end - 2, 2);
        }

        private static int RoundBracketBalance(string text)
        {
            int balance = 0;
            foreach (char ch in text)
            {
                if (ch == '(') balance++;
                if (ch == ')') balance--;
            }
            return balance;
        }

        public static string FixNumeralAgreement(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            try
            {
                bool hasDigit = false;
                for (int i = 0; i < text.Length; i++)
                {
                    if (char.IsDigit(text[i])) { hasDigit = true; break; }
                }
                if (!hasDigit) return text;

                if (formsDictionary != null)
                    text = NumeralNounRegex.Replace(text, FixNumeralMatch);

                text = DurationCountRegex.Replace(text, FixDurationCount);

                // Единица объёма "драм": словарь форм путает "драмы" с ж.р. "драма",
                // поэтому доводим числительное согласование для драм отдельным проходом.
                text = DramCountRegex.Replace(text, FixDramCountMatch);

                // "50ОН" -> "50 ОН" (стоимость навыка в дереве навыков).
                text = OnAbbrevRegex.Replace(text, "$1 ОН");

                // Сгенерированная парадигма "ближий" даёт просторечное "ближем";
                // в игре это "в ближнем бою" (штраф к попаданию у Спринта).
                text = BlizheRegex.Replace(text, m => m.Value[0] == 'Б' ? "Ближнем" : "ближнем");
                return text;
            }
            catch
            {
                return text;
            }
        }

        private static readonly Regex DramCountRegex = new Regex(
            @"(?<![\d.,])(?<num>\d+)(?<mid>(?:\}\}|</color>|&[A-Za-z])*\s*)(?<word>драм(?:а|ы|ов)?)(?![а-яёА-ЯЁ])",
            RegexOptions.Compiled);

        private static string FixDramCountMatch(Match m)
        {
            int num;
            if (!int.TryParse(m.Groups["num"].Value, out num)) return m.Value;
            int n100 = num % 100, n10 = num % 10;
            string form = (n100 >= 11 && n100 <= 14) || n10 == 0 || n10 >= 5
                ? "драмов" : (n10 == 1 ? "драм" : "драма");
            return m.Groups["num"].Value + m.Groups["mid"].Value + form;
        }

        private static string FixNumeralMatch(Match m)
        {
            string numStr = m.Groups[1].Value;
            string separator = m.Groups[2].Value;
            string word = m.Groups[3].Value;
            string fixedWord = TryFixNumeralWord(numStr, word);
            return fixedWord == null ? m.Value : numStr + separator + fixedWord;
        }

        private static string TryFixNumeralWord(string numStr, string word)
        {
            int num;
            if (!int.TryParse(numStr, out num)) return null;

            // Аббревиатуры и сокращения (ОН, кг, СП) не склоняем.
            bool allUpper = true;
            for (int i = 0; i < word.Length; i++)
            {
                if (char.IsLetter(word[i]) && !char.IsUpper(word[i])) { allUpper = false; break; }
            }
            if (allUpper) return null;
            if (NumeralSkipNouns.Contains(word)) return null;

            FormsEntry fe;
            if (!formsDictionary.TryGetValue(word, out fe) || fe == null) return null;
            if (fe.Kind == FormsKind.Alias)
            {
                FormsEntry target;
                if (string.IsNullOrEmpty(fe.RefLemma) || !formsDictionary.TryGetValue(fe.RefLemma, out target) || target == null)
                    return null;
                fe = target;
            }
            if (fe.Kind != FormsKind.Noun || fe.Sg == null || fe.Pl == null) return null;

            int caseIdx = -1;
            bool matchedSg = false;
            for (int i = 0; i < 6; i++)
            {
                if (fe.Sg.Length > i && string.Equals(fe.Sg[i], word, StringComparison.OrdinalIgnoreCase))
                {
                    caseIdx = i; matchedSg = true; break;
                }
            }
            if (caseIdx < 0)
            {
                for (int i = 0; i < 6; i++)
                {
                    if (fe.Pl.Length > i && string.Equals(fe.Pl[i], word, StringComparison.OrdinalIgnoreCase))
                    {
                        caseIdx = i; matchedSg = false; break;
                    }
                }
            }
            if (caseIdx < 0) return null;

            // Ловушка сгенерированного словаря: "раундов" есть как отдельное
            // существительное женского рода (фамилия), поэтому "10 раундов"
            // превращалось в "10 раундовых". Формы на -ов в им.п. у женского рода —
            // почти всегда фамилии; для счётных слов их не трогаем.
            if (matchedSg && caseIdx == 0 && fe.Gender == "fem" &&
                word.EndsWith("ов", StringComparison.OrdinalIgnoreCase))
                return null;

            bool nomOrAcc = caseIdx == (int)MorphCase.Nom || caseIdx == (int)MorphCase.Acc;
            int n2 = num % 100;
            int n1 = num % 10;
            string result = null;

            if (n1 == 1 && n2 != 11)
            {
                // "1 парасангах" -> "1 парасанге"; единственное число, тот же падеж.
                if (!matchedSg)
                    result = GetForm(fe.Sg, caseIdx);
            }
            else if (n1 >= 2 && n1 <= 4 && (n2 < 12 || n2 > 14))
            {
                // 2-4: именительный/винительный -> родительный ед.ч. ("4 раунда").
                // Родительный мн.ч. тоже переводим в родительный ед.ч.
                // ("2 порций" -> "2 порции"), иначе UI показывает неверную форму.
                if (nomOrAcc)
                    result = GetForm(fe.Sg, (int)MorphCase.Gen);
                else if (!matchedSg && caseIdx == (int)MorphCase.Gen)
                    result = GetForm(fe.Sg, (int)MorphCase.Gen);
            }
            else
            {
                // 5+, 0, 11-14: именительный/винительный -> родительный мн.ч. ("32 драмов").
                if (nomOrAcc)
                    result = GetForm(fe.Pl, (int)MorphCase.Gen);
            }

            if (string.IsNullOrEmpty(result)) return null;
            if (char.IsUpper(word[0]) && !char.IsUpper(result[0]))
                result = char.ToUpper(result[0]) + result.Substring(1);
            return result;
        }

        // Склонение существительного по сгенерированной парадигме.
        // Одушевлённость леммы уже "зашита" в хранимые формы (acc=gen для одуш.);
        // исключение — ср.род: pymorphy хранит acc=nom даже для одуш., поэтому
        // для одуш. ср.рода берём родительный ("существа", а не "существо").
        private static string DeclineFromNounForms(FormsEntry fe, MorphCase targetCase, MorphNumber number)
        {
            int idx = (int)targetCase;
            if (number == MorphNumber.Singular)
            {
                if (targetCase == MorphCase.Acc && fe.Anim &&
                    string.Equals(fe.Gender, "neut", StringComparison.OrdinalIgnoreCase))
                    idx = (int)MorphCase.Gen;
                return GetForm(fe.Sg, idx);
            }
            return GetForm(fe.Pl, idx);
        }

        // Склонение прилагательного/причастия по сгенерированной парадигме.
        // В хранимых формах acc для masc/pl — одушевлённый вариант (=род.п.);
        // для неодуш. контекста подставляем форму им.п.
        private static string DeclineFromAdjForms(string word, FormsEntry fe, MorphGender gender, MorphCase targetCase, MorphNumber number, bool animate, string reflexive, bool genderFromHead = false)
        {
            // Если вход совпадает с канонической формой рода — верим форме, а не угаданному роду
            // ("светящаяся" — это fem-форма, даже если вызывающий код угадал род иначе).
            // Исключение: род пришёл от главного слова словосочетания — там согласование
            // обязательно и важнее формы на входе ("солоноватый вода" -> "солоноватой воды").
            MorphGender g = gender;
            string w = word;
            if (!string.IsNullOrEmpty(reflexive) && w.EndsWith(reflexive, StringComparison.OrdinalIgnoreCase))
                w = w.Substring(0, w.Length - reflexive.Length);
            // 2026-08-03: genderFromHead действует ТОЛЬКО если слово стоит в мужском именительном.
            // Такую форму выдаёт пословный перевод (прилагательное и существительное берутся из
            // разных статей), и только её можно безопасно пересогласовать. Уже женская/средняя/
            // множественная форма пришла из готового перевода — переписывать её нельзя.
            string canonM = GetForm(fe.M, 0);
            bool isMascNomForm = CanonEquals(w, canonM, reflexive);
            if (isMascNomForm) g = genderFromHead ? gender : MorphGender.Masc;
            else
            {
                string canon = GetForm(fe.F, 0);
                if (CanonEquals(w, canon, reflexive)) g = MorphGender.Fem;
                else
                {
                    canon = GetForm(fe.N, 0);
                    if (CanonEquals(w, canon, reflexive)) g = MorphGender.Neut;
                }
            }

            string[] forms;
            if (number == MorphNumber.Plural)
                forms = fe.Pl;
            else if (g == MorphGender.Fem)
                forms = fe.F;
            else if (g == MorphGender.Neut)
                forms = fe.N;
            else
                forms = fe.M;

            int idx = (int)targetCase;
            if (targetCase == MorphCase.Acc && !animate)
            {
                // неодуш.: acc = nom (кроме жен.рода ед.ч. — там своя форма "мокрую")
                if (number == MorphNumber.Plural) idx = 0;
                else if (g != MorphGender.Fem) idx = 0;
            }
            else if (targetCase == MorphCase.Acc && animate)
            {
                // У прилагательного нет собственной одушевлённости: в сгенерированной
                // парадигме Acc часто совпадает с Nom. В составе именной группы
                // одушевлённый мужской/средний род и множественное число требуют
                // формы Gen ("вижу нового щелкуна", "вижу новых щелкунов").
                // Жен. ед. сохраняет отдельную Acc-форму ("вижу новую ...").
                if (number == MorphNumber.Plural || g == MorphGender.Masc || g == MorphGender.Neut)
                    idx = (int)MorphCase.Gen;
            }
            return GetForm(forms, idx);
        }

        private static bool CanonEquals(string word, string canon, string reflexive)
        {
            if (string.IsNullOrEmpty(canon)) return false;
            if (string.Equals(word, canon, StringComparison.OrdinalIgnoreCase)) return true;
            // Сравнение с учётом снятого возвратного постфикса: "светящая" == "светящаяся" - "ся"
            if (!string.IsNullOrEmpty(reflexive) && canon.EndsWith(reflexive, StringComparison.OrdinalIgnoreCase))
            {
                string stripped = canon.Substring(0, canon.Length - reflexive.Length);
                if (string.Equals(word, stripped, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // Токен, не содержащий ни одной буквы, но содержащий хотя бы одну цифру:
        // "5", "40%", "1d2", "(x3)", "12,5". Такие токены не склоняются ни в каком падеже.
        private static bool IsNumericToken(string word)
        {
            if (string.IsNullOrEmpty(word)) return false;
            bool hasDigit = false;
            for (int i = 0; i < word.Length; i++)
            {
                char c = word[i];
                if (char.IsLetter(c)) return false;
                if (char.IsDigit(c)) hasDigit = true;
            }
            return hasDigit;
        }

        private static bool IsAdjectiveBase(string word)
        {
            if (string.IsNullOrEmpty(word)) return false;
            string w = word.ToLower().Replace('\u0001', '-');
            if (w.EndsWith("-то")) w = w.Substring(0, w.Length - 3);
            else if (w.EndsWith("-либо")) w = w.Substring(0, w.Length - 5);
            else if (w.EndsWith("-нибудь")) w = w.Substring(0, w.Length - 7);
            return w.EndsWith("ый") || w.EndsWith("ий") || w.EndsWith("ой") ||
                   w.EndsWith("ая") || w.EndsWith("яя") ||
                   w.EndsWith("ое") || w.EndsWith("ее") ||
                   w.EndsWith("ые") || w.EndsWith("ие") ||
                   w.EndsWith("ья") || w.EndsWith("ье") || w.EndsWith("ьи") ||
                   w.EndsWith("ого") || w.EndsWith("его") || w.EndsWith("ому") || w.EndsWith("ему") ||
                   w.EndsWith("ым") || w.EndsWith("им") || w.EndsWith("ую") || w.EndsWith("юю") ||
                   w.EndsWith("ей") || w.EndsWith("их") || w.EndsWith("ых") ||
                   w.EndsWith("ими") || w.EndsWith("ыми");
        }

        // Возвратный постфикс -ся прячет прилагательное/причастное окончание: "светящаяся"
        // оканчивается на "ся", а не на "ая", поэтому раньше слово не опознавалось как
        // прилагательное. Из-за этого оно (а) могло стать «главным словом» фразы вместо
        // существительного и (б) склонялось как существительное: "светящаяся" -> "светящаяси".
        // Срезаем постфикс и проверяем основу. Режем только "ся" — "сь" трогать нельзя,
        // иначе пострадают существительные вроде "рысь".
        private static bool HasReflexivePostfix(string word)
        {
            if (string.IsNullOrEmpty(word) || word.Length <= 4) return false;
            if (!word.ToLower().EndsWith("ся")) return false;
            return IsAdjectiveBase(word.Substring(0, word.Length - 2));
        }

        private static bool IsAdjective(string word)
        {
            if (string.IsNullOrEmpty(word)) return false;
            if (HasReflexivePostfix(word)) return true;
            return IsAdjectiveBase(word);
        }

        // genderFromHead=true означает, что род пришёл от главного существительного словосочетания
        // и обязателен для согласования. Тогда прилагательное НЕ имеет права оставить свой род:
        // игра склеивает "brackish" + "water" из разных словарных статей, и на входе оказывается
        // рассогласованное "солоноватый вода" — по-русски определение обязано стать "солоноватой".
        private static readonly string[] ObliqueAdjSuffixes = new string[]
        {
            "ого", "его", "ому", "ему", "ыми", "ими", "ых", "их", "ую", "юю",
            "ым", "им", "ом", "ем", "ой", "ей", "ые", "ие", "ая", "яя", "ое", "ее"
        };

        // An already-declined adjective ("сострадательного", "сегментированной")
        // was not found in forms_dictionary by exact form key and got treated as a
        // lemma ("сострадательного" + "ого"). Recover the lemma from the paradigm
        // and remember the source gender/number, so the requested case is read
        // from the correct paradigm slot instead of applying an ending twice.
        private static bool TryResolveObliqueAdjective(string word, MorphGender preferredGender, out FormsEntry fe, out MorphGender sourceGender, out MorphNumber sourceNumber)
        {
            fe = null;
            sourceGender = preferredGender;
            sourceNumber = MorphNumber.Singular;
            if (string.IsNullOrEmpty(word) || word.Length < 5) return false;
            string lower = word.ToLowerInvariant();
            string stem = null;
            for (int s = 0; s < ObliqueAdjSuffixes.Length; s++)
            {
                string suf = ObliqueAdjSuffixes[s];
                if (lower.EndsWith(suf, StringComparison.Ordinal) && lower.Length - suf.Length >= 2)
                {
                    stem = word.Substring(0, word.Length - suf.Length);
                    break;
                }
            }
            if (stem == null) return false;
            string[] candidates = { stem + "ый", stem + "ий", stem + "ой" };
            for (int ci = 0; ci < candidates.Length; ci++)
            {
                string cand = candidates[ci];
                if (string.Equals(cand, word, StringComparison.OrdinalIgnoreCase)) continue;
                bool aliasPlural;
                FormsEntry candFe = ResolveForms(cand, out aliasPlural);
                if (candFe == null || candFe.Kind != FormsKind.Adjective) continue;
                string[][] arrays = { candFe.M, candFe.F, candFe.N, candFe.Pl };
                MorphGender[] genders = { MorphGender.Masc, MorphGender.Fem, MorphGender.Neut, MorphGender.Neut };
                bool found = false;
                bool foundPlural = false;
                var matchedGenders = new List<MorphGender>(3);
                for (int a = 0; a < arrays.Length; a++)
                {
                    string[] arr = arrays[a];
                    if (arr == null) continue;
                    for (int j = 0; j < arr.Length && j < 6; j++)
                    {
                        if (string.IsNullOrEmpty(arr[j])) continue;
                        if (!string.Equals(arr[j], word, StringComparison.OrdinalIgnoreCase)) continue;
                        found = true;
                        if (a == 3) foundPlural = true;
                        else if (!matchedGenders.Contains(genders[a])) matchedGenders.Add(genders[a]);
                        break;
                    }
                }
                if (!found) continue;
                fe = candFe;
                sourceNumber = foundPlural ? MorphNumber.Plural : MorphNumber.Singular;
                if (foundPlural) sourceGender = MorphGender.Masc;
                else if (matchedGenders.Contains(preferredGender)) sourceGender = preferredGender;
                else if (matchedGenders.Count > 0) sourceGender = matchedGenders[0];
                return true;
            }
            return false;
        }

        private static string DeclineSingleWord(string word, MorphGender gender, MorphCase targetCase, MorphNumber number, bool animate = false, bool genderFromHead = false)
        {
            if (string.IsNullOrEmpty(word)) return word;

            var preMatch = TagPrefixRegex.Match(word);
            string prefix = preMatch.Success ? preMatch.Value : "";
            var sufMatch = TagSuffixRegex.Match(word);
            string suffix = sufMatch.Success ? sufMatch.Value : "";

            // Токен целиком состоит из разметки ("&y", "</color>", "}}") — склонять нечего.
            // Префиксная и суффиксная маски здесь ПЕРЕКРЫВАЮТСЯ (обе матчат один и тот же "&y"),
            // и наивное Substring(0, clean.Length - suffix.Length) уходило в отрицательную длину
            // -> ArgumentOutOfRangeException. Исключение всплывало из MatchEvaluator'а в
            // Regex.Replace, ApplyMorphMarkers ловил его целиком и возвращал ВСЮ строку
            // нетронутой — игрок видел сырой "{{case:&wбронзовый &y длинный меч|acc|auto|sg}}".
            // Одиночные "&y" встречаются в цепочках жидкостей ("&rокровавленный &y &Kасфальт"),
            // поэтому падал каждый такой текст, а не редкий угол.
            if (prefix.Length + suffix.Length >= word.Length) return word;

            string clean = word;
            if (prefix.Length > 0) clean = clean.Substring(prefix.Length);
            if (suffix.Length > 0) clean = clean.Substring(0, clean.Length - suffix.Length);

            if (string.IsNullOrEmpty(clean)) return word;
            clean = clean.Replace('\u0001', '-');

            // Числовой токен склонению не подлежит НИКОГДА. Decline() уже отсекает строки,
            // целиком состоящие из цифр, но фраза вида "5 против 7" туда не попадает: она
            // уходит в разбор по частям, где "5" не опознаётся ни как существительное, ни
            // как прилагательное и потому становится «главным словом» группы. Дальше к нему
            // приклеивалось падежное окончание, и игрок видел "[5у против 7]" вместо
            // "[5 против 7]" (дательный приходил от предлога "по" в шаблоне промаха).
            // Проверяем именно clean — цифры могли быть обёрнуты в цветовые коды ("&C40").
            if (IsNumericToken(clean)) return word;

            // Возвратный постфикс -ся склонению не подлежит: склоняем основу, затем возвращаем
            // постфикс на место ("светящаяся" -> основа "светящая" -> род. "светящей" -> "светящейся").
            // Без этого движок принимал конечное "я" в "ся" за окончание и выдавал "светящаяси".
            string reflexive = "";
            if (HasReflexivePostfix(clean))
            {
                reflexive = clean.Substring(clean.Length - 2);
                clean = clean.Substring(0, clean.Length - 2);
            }

            // Неопределённые местоимения с постфиксом -то/-либо/-нибудь: уже косвенную форму
            // ("какого-то") не трогаем, именительную склоняем по основе и возвращаем постфикс.
            int indefIdx = clean.EndsWith("-то", StringComparison.OrdinalIgnoreCase) ? clean.Length - 3
                : clean.EndsWith("-либо", StringComparison.OrdinalIgnoreCase) ? clean.Length - 5
                : clean.EndsWith("-нибудь", StringComparison.OrdinalIgnoreCase) ? clean.Length - 8 : -1;
            if (indefIdx > 0)
            {
                string indefCore = clean.Substring(0, indefIdx);
                string indefSuffix = clean.Substring(indefIdx);
                string lowCore = indefCore.ToLowerInvariant();
                bool oblique = lowCore.EndsWith("ого") || lowCore.EndsWith("его") || lowCore.EndsWith("ому") ||
                    lowCore.EndsWith("ему") || lowCore.EndsWith("ым") || lowCore.EndsWith("им") ||
                    lowCore.EndsWith("ую") || lowCore.EndsWith("юю") || lowCore.EndsWith("ой") ||
                    lowCore.EndsWith("ей") || lowCore.EndsWith("их") || lowCore.EndsWith("ых") ||
                    lowCore.EndsWith("ими") || lowCore.EndsWith("ыми");
                if (oblique) return word;
                string declinedCore = DeclineSingleWord(indefCore, gender, targetCase, number, animate, genderFromHead);
                return prefix + declinedCore + indefSuffix + suffix;
            }

            // Числительные-кванторы: несколько/сколько/столько склоняются по адъективному типу,
            // но в словарях их парадигм нет, и правила давали «несколька».
            string qLow = clean.ToLowerInvariant();
            if (qLow == "несколько" || qLow == "сколько" || qLow == "столько")
            {
                string[] qForms = qLow == "несколько"
                    ? new[] { "несколько", "нескольких", "нескольким", "несколько", "несколькими", "нескольких" }
                    : qLow == "сколько"
                        ? new[] { "сколько", "скольких", "скольким", "сколько", "сколькими", "скольких" }
                        : new[] { "столько", "стольких", "стольким", "столько", "столькими", "стольких" };
                return prefix + qForms[(int)targetCase] + suffix;
            }

            string declined = null;

            // 0. Сгенерированный словарь полных парадигм (pymorphy3) — самый точный источник.
            // Алиас мн.ч. принудительно переключает число ("торговцы" склоняется как мн.ч.).
            // Для возвратных причастий пробуем и полную форму с -ся ("светящий" -> "светящийся").
            bool aliasPlural;
            FormsEntry fe = ResolveForms(clean, out aliasPlural);
            if (fe == null && reflexive.Length > 0)
            {
                fe = ResolveForms(clean + reflexive, out aliasPlural);
            }
            if (fe == null && IsAdjective(clean))
            {
                FormsEntry obliqueFe;
                MorphGender obliqueGender;
                MorphNumber obliqueNumber;
                if (TryResolveObliqueAdjective(clean, gender, out obliqueFe, out obliqueGender, out obliqueNumber))
                {
                    fe = obliqueFe;
                    aliasPlural = obliqueNumber == MorphNumber.Plural;
                    gender = obliqueGender;
                    if (number == MorphNumber.Singular && obliqueNumber == MorphNumber.Plural)
                        number = MorphNumber.Plural;
                }
            }
            if (fe != null && targetCase != MorphCase.Nom)
            {
                string targetExistingSg = GetForm(fe.Sg, (int)targetCase);
                string targetExistingPl = GetForm(fe.Pl, (int)targetCase);
                string targetExisting = number == MorphNumber.Plural ? targetExistingPl : targetExistingSg;
                if (!string.IsNullOrEmpty(targetExisting) &&
                    string.Equals(targetExisting, clean, StringComparison.OrdinalIgnoreCase))
                {
                    return word;
                }
            }
            if (fe != null)
            {
                MorphNumber effNumber = aliasPlural ? MorphNumber.Plural : number;
                if (fe.Kind == FormsKind.Noun)
                {
                    declined = MatchLeadingCase(DeclineFromNounForms(fe, targetCase, effNumber), clean);
                }
                else if (fe.Kind == FormsKind.Adjective)
                {
                    declined = MatchLeadingCase(DeclineFromAdjForms(clean, fe, gender, targetCase, effNumber, animate, reflexive, genderFromHead), clean);
                }
                // Запрошенной формы нет в парадигме (угадайка pymorphy для дефисных
                // композитов часто неполная) — отдаём слово как есть, а не гоним
                // дефисную строку через правила, которые выдадут мусор.
                if (declined == null)
                {
                    declined = clean;
                }
                // pluralia tantum: парадигма ед.ч. пуста — не ломаем слово, вернём как есть
                if (declined == null && effNumber == MorphNumber.Singular &&
                    fe.Kind == FormsKind.Noun && GetForm(fe.Pl, 0) != null && GetForm(fe.Sg, 0) == null)
                {
                    declined = clean;
                }
                // Формы из сгенерированного словаря уже корректны (в т.ч. для вымышленных
                // слов Qud вроде "агыр"→"агыра") — CorrectSpelling к ним НЕ применяем,
                // иначе правило жи-ши ломает фантазийные слова ("агыра"→"агира").
                if (declined != null)
                {
                    string spelledForms = prefix + declined + suffix;
                    if (reflexive.Length > 0 && !spelledForms.EndsWith(reflexive + suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        spelledForms = prefix + declined + reflexive + suffix;
                    }
                    return spelledForms;
                }
            }

            // 1. Попытка склонения по словарю основ.
            // Для существительных берём одушевлённость из самой записи (info.Anim),
            // для прилагательных — из переданного контекста фразы (animate).
            if (string.IsNullOrEmpty(declined) && stemDictionary != null && stemDictionary.TryGetValue(clean, out StemInfo info))
            {
                bool wordAnim = IsAdjective(clean) ? animate : (info.Anim || animate);
                declined = DeclineUsingStemDictionary(clean, info, targetCase, number, gender, wordAnim);
            }

            // 2. Если по словарям не найдено — используем старую логику правил/словарей
            if (string.IsNullOrEmpty(declined))
            {
                // Существительные на -ие/-ое/-ее ("здание", "навершие") по окончанию
                // похожи на прилагательные — словарям верим больше, чем окончанию.
                if (IsAdjective(clean) && !IsKnownNoun(clean))
                {
                    declined = DeclineAdjective(clean, gender, targetCase, number, animate);
                }
                else
                {
                    if (nounDictionary != null && nounDictionary.TryGetValue(clean, out NounForms forms))
                    {
                        string fromDict = forms.Get(targetCase, number);
                        if (!string.IsNullOrEmpty(fromDict))
                            declined = fromDict;
                        else
                            declined = ApplyNounRules(clean, DetectGender(forms.Gender), targetCase, number, animate);
                    }
                    else
                    {
                        MorphGender wGender = DetectGenderByEnding(clean);
                        declined = ApplyNounRules(clean, wGender, targetCase, number, animate);
                    }
                }
            }

            // CorrectSpelling применяли только в ветках словаря основ и прилагательных, из-за чего
            // ветка ApplyNounRules (самая частая — слов нет в stem_dictionary) отдавала формы,
            // нарушающие правило «жи-ши»: "кожаной кепкы" вместо "кожаной кепки". Правило
            // орфографическое и обязательное, поэтому прогоняем результат в любом случае;
            // для веток, где оно уже применялось, вызов идемпотентен.
            // Возвратный постфикс не дублируем: формы из сгенерированного словаря уже
            // содержат -ся ("светящейся"), а из правил — нет ("светящей" + "ся").
            string spelled = prefix + CorrectSpelling(declined) + suffix;
            if (reflexive.Length > 0 && !spelled.EndsWith(reflexive + suffix, StringComparison.OrdinalIgnoreCase))
            {
                spelled = prefix + CorrectSpelling(declined) + reflexive + suffix;
            }
            return spelled;
        }

        private static string DeclineUsingStemDictionary(string word, StemInfo info, MorphCase targetCase, MorphNumber number, MorphGender fallbackGender, bool animate = false)
        {
            if (info == null || string.IsNullOrEmpty(info.Stem) || string.IsNullOrEmpty(info.Type))
                return null;

            string stem = info.Stem;
            string type = info.Type.ToLower();

            // Прилагательные
            if (type == "adj_hard")
            {
                return MatchLeadingCase(CorrectSpelling(DeclineAdjectiveStem(stem, true, fallbackGender, targetCase, number, animate)), word);
            }
            if (type == "adj_soft")
            {
                return MatchLeadingCase(CorrectSpelling(DeclineAdjectiveStem(stem, false, fallbackGender, targetCase, number, animate)), word);
            }

            // Существительные
            string result = null;
            if (number == MorphNumber.Singular)
            {
                switch (type)
                {
                    case "m1":
                        switch (targetCase)
                        {
                            case MorphCase.Nom: result = word; break;
                            case MorphCase.Gen: result = stem + "а"; break;
                            case MorphCase.Dat: result = stem + "у"; break;
                            case MorphCase.Acc: result = animate ? stem + "а" : word; break; // одуш.: Acc = Gen
                            case MorphCase.Ins: result = stem + "ом"; break;
                            case MorphCase.Prep: result = stem + "е"; break;
                        }
                        break;
                    case "m2":
                        switch (targetCase)
                        {
                            case MorphCase.Nom: result = stem + "ь"; break;
                            case MorphCase.Gen: result = stem + "я"; break;
                            case MorphCase.Dat: result = stem + "ю"; break;
                            case MorphCase.Acc: result = animate ? stem + "я" : stem + "ь"; break; // одуш.: Acc = Gen
                            case MorphCase.Ins: result = stem + "ем"; break;
                            case MorphCase.Prep: result = stem + "е"; break;
                        }
                        break;
                    case "f1a":
                        switch (targetCase)
                        {
                            case MorphCase.Nom: result = stem + "а"; break;
                            case MorphCase.Gen: result = stem + "ы"; break;
                            case MorphCase.Dat: result = stem + "е"; break;
                            case MorphCase.Acc: result = stem + "у"; break;
                            case MorphCase.Ins: result = stem + "ой"; break;
                            case MorphCase.Prep: result = stem + "е"; break;
                        }
                        break;
                    case "f1b":
                        switch (targetCase)
                        {
                            case MorphCase.Nom: result = stem + "я"; break;
                            case MorphCase.Gen: result = stem + "и"; break;
                            case MorphCase.Dat: result = stem + "е"; break;
                            case MorphCase.Acc: result = stem + "ю"; break;
                            case MorphCase.Ins: result = stem + "ей"; break;
                            case MorphCase.Prep: result = stem + "е"; break;
                        }
                        break;
                    case "f2":
                        switch (targetCase)
                        {
                            case MorphCase.Nom: result = stem + "ь"; break;
                            case MorphCase.Gen: result = stem + "и"; break;
                            case MorphCase.Dat: result = stem + "и"; break;
                            case MorphCase.Acc: result = stem + "ь"; break;
                            case MorphCase.Ins: result = stem + "ью"; break;
                            case MorphCase.Prep: result = stem + "и"; break;
                        }
                        break;
                    case "n1":
                        switch (targetCase)
                        {
                            case MorphCase.Nom: result = stem + "о"; break;
                            case MorphCase.Gen: result = stem + "а"; break;
                            case MorphCase.Dat: result = stem + "у"; break;
                            case MorphCase.Acc: result = stem + "о"; break;
                            case MorphCase.Ins: result = stem + "ом"; break;
                            case MorphCase.Prep: result = stem + "е"; break;
                        }
                        break;
                    case "n2":
                        switch (targetCase)
                        {
                            case MorphCase.Nom: result = stem + "е"; break;
                            case MorphCase.Gen: result = stem + "я"; break;
                            case MorphCase.Dat: result = stem + "ю"; break;
                            case MorphCase.Acc: result = stem + "е"; break;
                            case MorphCase.Ins: result = stem + "ем"; break;
                            case MorphCase.Prep: result = stem + "е"; break;
                        }
                        break;
                }
            }
            else // Plural
            {
                result = DeclinePluralNoun(stem, type, targetCase, animate);
            }

            return result != null ? MatchLeadingCase(CorrectSpelling(result), word) : null;
        }

        // Приводит регистр первой буквы результата к регистру исходного слова.
        // Основы в словаре могут храниться с заглавной буквы; склонённая форма
        // должна повторять регистр слова, пришедшего из перевода (напр. "кабан" → "кабана", не "Кабана").
        private static string MatchLeadingCase(string result, string source)
        {
            if (string.IsNullOrEmpty(result) || string.IsNullOrEmpty(source)) return result;
            char r = result[0], s = source[0];
            if (char.IsUpper(s) && char.IsLower(r)) return char.ToUpper(r) + result.Substring(1);
            if (char.IsLower(s) && char.IsUpper(r)) return char.ToLower(r) + result.Substring(1);
            return result;
        }

        private static string DeclineAdjectiveStem(string stem, bool hard, MorphGender gender, MorphCase targetCase, MorphNumber number, bool animate = false)
        {
            if (number == MorphNumber.Plural)
            {
                switch (targetCase)
                {
                    case MorphCase.Nom: return stem + (hard ? "ые" : "ие");
                    case MorphCase.Gen: return stem + (hard ? "ых" : "их");
                    case MorphCase.Dat: return stem + (hard ? "ым" : "им");
                    case MorphCase.Acc: return stem + (animate ? (hard ? "ых" : "их") : (hard ? "ые" : "ие"));
                    case MorphCase.Ins: return stem + (hard ? "ыми" : "ими");
                    case MorphCase.Prep: return stem + (hard ? "ых" : "их");
                }
            }

            switch (gender)
            {
                case MorphGender.Fem:
                    switch (targetCase)
                    {
                        case MorphCase.Nom: return stem + (hard ? "ая" : "яя");
                        case MorphCase.Gen: return stem + (hard ? "ой" : "ей");
                        case MorphCase.Dat: return stem + (hard ? "ой" : "ей");
                        case MorphCase.Acc: return stem + (hard ? "ую" : "юю");
                        case MorphCase.Ins: return stem + (hard ? "ой" : "ей");
                        case MorphCase.Prep: return stem + (hard ? "ой" : "ей");
                    }
                    break;

                case MorphGender.Neut:
                    switch (targetCase)
                    {
                        case MorphCase.Nom: return stem + (hard ? "ое" : "ее");
                        case MorphCase.Gen: return stem + (hard ? "ого" : "его");
                        case MorphCase.Dat: return stem + (hard ? "ому" : "ему");
                        case MorphCase.Acc: return stem + (hard ? "ое" : "ее");
                        case MorphCase.Ins: return stem + (hard ? "ым" : "им");
                        case MorphCase.Prep: return stem + (hard ? "ом" : "ем");
                    }
                    break;

                default: // Masc
                    switch (targetCase)
                    {
                        case MorphCase.Nom: return stem + (hard ? "ый" : "ий");
                        case MorphCase.Gen: return stem + (hard ? "ого" : "его");
                        case MorphCase.Dat: return stem + (hard ? "ому" : "ему");
                        case MorphCase.Acc: return stem + (animate ? (hard ? "ого" : "его") : (hard ? "ый" : "ий"));
                        case MorphCase.Ins: return stem + (hard ? "ым" : "им");
                        case MorphCase.Prep: return stem + (hard ? "ом" : "ем");
                    }
                    break;
            }
            return stem;
        }

        private static string DeclinePluralNoun(string stem, string type, MorphCase targetCase, bool animate = false)
        {
            switch (targetCase)
            {
                case MorphCase.Nom:
                    if (type == "m1" || type == "f1a") return stem + "ы";
                    if (type == "m2" || type == "f1b" || type == "f2") return stem + "и";
                    if (type == "n1") return stem + "а";
                    if (type == "n2") return stem + "я";
                    break;
                case MorphCase.Gen:
                    if (type == "m1") return stem + "ов";
                    if (type == "m2" || type == "f2" || type == "n2") return stem + "ей";
                    if (type == "f1a" || type == "f1b" || type == "n1") return stem; // нулевое окончание
                    break;
                case MorphCase.Dat:
                    if (type == "m2" || type == "f1b" || type == "f2" || type == "n2") return stem + "ям";
                    return stem + "ам";
                case MorphCase.Acc:
                    if (animate)
                    {
                        // Одуш. мн.ч.: Acc = Gen
                        if (type == "m1") return stem + "ов";
                        if (type == "m2" || type == "f2" || type == "n2") return stem + "ей";
                        if (type == "f1a" || type == "f1b" || type == "n1") return stem;
                    }
                    if (type == "m1" || type == "f1a") return stem + "ы";
                    if (type == "m2" || type == "f1b" || type == "f2") return stem + "и";
                    if (type == "n1") return stem + "а";
                    if (type == "n2") return stem + "я";
                    break;
                case MorphCase.Ins:
                    if (type == "m2" || type == "f1b" || type == "f2" || type == "n2") return stem + "ями";
                    return stem + "ами";
                case MorphCase.Prep:
                    if (type == "m2" || type == "f1b" || type == "f2" || type == "n2") return stem + "ях";
                    return stem + "ах";
            }
            return stem;
        }

        private static string CorrectSpelling(string word)
        {
            if (string.IsNullOrEmpty(word)) return word;
            return word.Replace("гы", "ги").Replace("кы", "ки").Replace("хы", "хи")
                       .Replace("жы", "жи").Replace("чы", "чи").Replace("шы", "ши").Replace("щы", "щи");
        }

        // Предлоги и союзы: всё, что идёт ПОСЛЕ них, к главной именной группе уже не относится
        // ("навершие из шести лопастей", "бурдюк с водой"), поэтому поиск главного слова здесь
        // останавливается, а хвост замораживается.
        private static readonly Dictionary<string, MorphCase> PrepositionCases = new Dictionary<string, MorphCase>(StringComparer.OrdinalIgnoreCase)
        {
            { "из", MorphCase.Gen },
            { "от", MorphCase.Gen },
            { "до", MorphCase.Gen },
            { "без", MorphCase.Gen },
            { "для", MorphCase.Gen },
            { "у", MorphCase.Gen },
            { "около", MorphCase.Gen },
            { "возле", MorphCase.Gen },
            { "мимо", MorphCase.Gen },
            { "после", MorphCase.Gen },
            { "к", MorphCase.Dat },
            { "по", MorphCase.Dat },
            { "через", MorphCase.Acc },
            { "про", MorphCase.Acc },
            { "сквозь", MorphCase.Acc },
            { "над", MorphCase.Ins },
            { "под", MorphCase.Ins },
            { "перед", MorphCase.Ins },
            { "за", MorphCase.Ins },
            { "между", MorphCase.Ins },
            { "с", MorphCase.Ins },
            { "со", MorphCase.Ins },
            { "в", MorphCase.Prep },
            { "во", MorphCase.Prep },
            { "на", MorphCase.Prep },
            { "о", MorphCase.Prep },
            { "об", MorphCase.Prep },
            { "обо", MorphCase.Prep },
            { "при", MorphCase.Prep },
            { "ко", MorphCase.Dat },
            { "кроме", MorphCase.Gen },
            { "против", MorphCase.Gen },
            { "из-за", MorphCase.Gen },
            { "из-под", MorphCase.Gen }
        };

        private static readonly HashSet<string> MeasureHeadWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "драм", "дозы", "щепотка", "чуточка", "капля", "кусочек", "горстка", "горсть", "пригоршня",
            "чашка", "стакан", "ложка", "миска", "кувшин", "бутыль", "фляга", "бурдюк", "мешок",
            "связка", "пара", "куча", "порция", "глоток", "ломоть", "пучок", "щепоть"
        };

        private static readonly HashSet<string> HeadStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "из", "от", "до", "без", "для", "у", "около", "возле", "мимо", "после", "к", "по",
            "через", "про", "сквозь", "над", "под", "перед", "за", "между", "с", "со", "в", "во",
            "на", "о", "об", "обо", "при", "и", "или", "а", "но",
            "ко", "кроме", "против", "из-за", "из-под"
        };

        // ===== Списки исключений для fallback-правил =====
        // (служат только для слов ВНЕ всех словарей — неологизмов Qud;
        //  покрытые словарями слова склоняются по точным парадигмам)

        // Существительные только мн.ч. — ед.ч. не образуем и слово не ломаем.
        private static readonly HashSet<string> PluraliaTantum = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ножницы", "сумерки", "очки", "ворота", "щипцы", "санки", "часы", "брюки",
            "штаны", "носилки", "качели", "деньги", "дрова", "перила", "чернила",
            "каникулы", "будни", "хлопья", "макароны", "похороны", "проводы", "дебри"
        };

        // Жен. род на -ь, не определяемый по окончанию (мягкий знак не после шипящих).
        private static readonly HashSet<string> FemSoftSignNouns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "тень", "мишень", "дверь", "соль", "пыль", "мель", "фасоль", "мозоль",
            "степь", "цепь", "топь", "верфь", "гибель", "трель", "дрель", "мочь"
        };

        // Муж. род на -ь с творительным на -ём (короткие ударные): конём, дождём.
        private static readonly HashSet<string> MascSoftInsYo = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "конь", "дождь", "рубль", "гвоздь", "пень", "лёд", "лед"
        };

        // Муж. род на -ень с беглой гласной: день→дня, кремень→кремня.
        private static readonly HashSet<string> MascFleetingEn = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "день", "кремень", "камень", "пень", "лень"
        };

        // Притяжательные прилагательные на -ий со вставным ь: волчий→волчьего.
        private static readonly HashSet<string> PossessiveAdjStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "волч", "лис", "птич", "заяч", "медвеж", "собач", "кошач", "щуч", "барсуч", "овеч"
        };

        // Неопределённость рода для -ь: -ость/-есть/-сть/-знь/-вь/-зь → жен.род.
        private static bool LooksFeminineSoftSign(string word)
        {
            string w = word.ToLower();
            if (FemSoftSignNouns.Contains(w)) return true;
            if (w.EndsWith("ость") || w.EndsWith("есть") || w.EndsWith("сть") ||
                w.EndsWith("знь") || w.EndsWith("вь") || w.EndsWith("зь")) return true;
            return false;
        }

        // IsAdjective опознаёт часть речи только по окончанию, поэтому существительные на
        // -ие/-ое/-ее ("навершие", "оружие", "снаряжение") ошибочно считаются прилагательными.
        // Словари знают истину — если слово записано как существительное, верим им, а не окончанию.
        private static bool IsKnownNoun(string word)
        {
            if (string.IsNullOrEmpty(word)) return false;
            bool aliasPlural;
            FormsEntry fe = ResolveForms(word, out aliasPlural);
            if (fe != null) return fe.Kind == FormsKind.Noun;
            if (stemDictionary != null && stemDictionary.TryGetValue(word, out StemInfo si))
            {
                if (si != null && !string.IsNullOrEmpty(si.Type))
                    return !si.Type.ToLower().StartsWith("adj");
            }
            // ВНИМАНИЕ: morphology_dictionary.json — это рукописные ПАРАДИГМЫ, а не разметка частей
            // речи. Из 3432 записей ~2000 на деле прилагательные ("агрессивный", "обглоданный"), и
            // здесь они считаются существительными. Из-за этого определение может стать «главным
            // словом» группы, а настоящее существительное после него — замёрзнуть
            // ("обглоданного влагопаутинник"). Массовая правка проверялась (2026-07-31) и была
            // отклонена: она меняет 5100 форм, в том числе 16 в худшую сторону
            // ("солёной водой" -> "солёным водой"). Чинить надо данными, по одной записи.
            if (nounDictionary != null && nounDictionary.ContainsKey(word)) return true;
            return false;
        }

        // true, если часть с индексом idx соединена с главным словом ТОЛЬКО дефисами.
        // Дефисный композит склоняется целиком ("щелкун-охотник" -> "щелкуна-охотника"),
        // а вот отделённое пробелом слово после главного — уже зависимый родительный.
        private static bool IsHyphenBoundTo(string[] parts, int headIdx, int idx)
        {
            if (headIdx < 0 || idx <= headIdx) return false;
            for (int i = headIdx + 1; i < idx; i++)
            {
                string p = parts[i];
                if (string.IsNullOrEmpty(p)) continue;
                if (p == "-") continue;
                // Любой пробельный разделитель обрывает композит.
                if (string.IsNullOrWhiteSpace(p)) return false;
            }
            // Непосредственно перед idx должен стоять дефис.
            return idx - 1 >= 0 && parts[idx - 1] == "-";
        }

        // Наречная приставка дефисного композита ("кроваво-мокрый", "тёмно-зелёный"):
        // часть на -о/-е, за которой стоит дефис. Склонению не подлежит и не может
        // быть главным словом фразы (иначе "кроваво" склонялось как сущ. ср.рода → "кровава").
        private static bool IsAdverbCompoundPrefix(string[] parts, int idx)
        {
            if (idx < 0 || idx + 2 >= parts.Length) return false;
            if (parts[idx + 1] != "-") return false;
            string clean = TagPrefixRegex.Replace(parts[idx], "");
            clean = TagSuffixRegex.Replace(clean, "").Trim();
            if (clean.Length < 3) return false;
            char last = clean[clean.Length - 1];
            return last == 'о' || last == 'е';
        }

        private static string DeclinePronoun(string nominative, MorphCase targetCase)
        {
            if (string.IsNullOrEmpty(nominative)) return null;
            string w = nominative.Trim().ToLowerInvariant();
            string[] forms;
            switch (w)
            {
                case "вы": forms = new[] { "вы", "вас", "вам", "вас", "вами", "вас" }; break;
                case "ты": forms = new[] { "ты", "тебя", "тебе", "тебя", "тобой", "тебе" }; break;
                case "я": forms = new[] { "я", "меня", "мне", "меня", "мной", "мне" }; break;
                case "мы": forms = new[] { "мы", "нас", "нам", "нас", "нами", "нас" }; break;
                case "он": forms = new[] { "он", "его", "ему", "его", "им", "нём" }; break;
                case "она": forms = new[] { "она", "её", "ей", "её", "ей", "ней" }; break;
                case "оно": forms = new[] { "оно", "его", "ему", "его", "им", "нём" }; break;
                case "они": forms = new[] { "они", "их", "им", "их", "ими", "них" }; break;
                default: return null;
            }
            string res = forms[(int)targetCase];
            if (char.IsUpper(nominative.Trim()[0]) && res.Length > 0)
                res = char.ToUpperInvariant(res[0]) + res.Substring(1);
            return res;
        }

        private static string DeclinePossessivePronounForm(string pLower, MorphGender g, MorphNumber n, MorphCase c)
        {
            bool my = pLower.StartsWith("мо") || pLower.StartsWith("тв");
            bool nash = pLower.StartsWith("на");
            string stem = my ? "м" : (nash ? "наш" : "ваш");
            if (my)
            {
                if (n == MorphNumber.Plural)
                {
                    switch (c)
                    {
                        case MorphCase.Nom: case MorphCase.Acc: return "мои";
                        case MorphCase.Gen: case MorphCase.Prep: return "моих";
                        case MorphCase.Dat: return "моим";
                        case MorphCase.Ins: return "моими";
                    }
                }
                if (g == MorphGender.Fem)
                {
                    switch (c)
                    {
                        case MorphCase.Nom: return "моя";
                        case MorphCase.Gen: case MorphCase.Dat: case MorphCase.Ins: case MorphCase.Prep: return "моей";
                        case MorphCase.Acc: return "мою";
                    }
                }
                if (g == MorphGender.Neut)
                {
                    switch (c)
                    {
                        case MorphCase.Nom: case MorphCase.Acc: return "моё";
                        case MorphCase.Gen: return "моего";
                        case MorphCase.Dat: return "моему";
                        case MorphCase.Ins: return "моим";
                        case MorphCase.Prep: return "моём";
                    }
                }
                switch (c)
                {
                    case MorphCase.Nom: case MorphCase.Acc: return "мой";
                    case MorphCase.Gen: return "моего";
                    case MorphCase.Dat: return "моему";
                    case MorphCase.Ins: return "моим";
                    case MorphCase.Prep: return "моём";
                }
            }
            string b = nash ? "наш" : "ваш";
            string femN = nash ? "наша" : "ваша";
            if (n == MorphNumber.Plural)
            {
                switch (c)
                {
                    case MorphCase.Nom: case MorphCase.Acc: return b + "и";
                    case MorphCase.Gen: case MorphCase.Prep: return b + "их";
                    case MorphCase.Dat: return b + "им";
                    case MorphCase.Ins: return b + "ими";
                }
            }
            if (g == MorphGender.Fem)
            {
                switch (c)
                {
                    case MorphCase.Nom: return femN;
                    case MorphCase.Gen: case MorphCase.Dat: case MorphCase.Ins: case MorphCase.Prep: return b + "ей";
                    case MorphCase.Acc: return b + "у";
                }
            }
            if (g == MorphGender.Neut)
            {
                switch (c)
                {
                    case MorphCase.Nom: case MorphCase.Acc: return b + "е";
                    case MorphCase.Gen: return b + "его";
                    case MorphCase.Dat: return b + "ему";
                    case MorphCase.Ins: return b + "им";
                    case MorphCase.Prep: return b + "ем";
                }
            }
            switch (c)
            {
                case MorphCase.Nom: case MorphCase.Acc: return b;
                case MorphCase.Gen: return b + "его";
                case MorphCase.Dat: return b + "ему";
                case MorphCase.Ins: return b + "им";
                case MorphCase.Prep: return b + "ем";
            }
            return b;
        }

        private static bool TryDeclinePossessivePhrase(string phrase, MorphCase targetCase, MorphNumber number, out string result)
        {
            result = null;
            if (string.IsNullOrEmpty(phrase)) return false;
            Match m = Regex.Match(phrase,
                @"^(?<p>его|её|ее|их|ваш|ваша|ваше|ваши|мой|моя|моё|мое|мои|твой|твоя|твоё|твое|твои|наш|наша|наше|наши)\s+(?<rest>.+)$",
                RegexOptions.IgnoreCase);
            if (!m.Success) return false;
            string p = m.Groups["p"].Value;
            string pLower = p.ToLowerInvariant();
            string rest = m.Groups["rest"].Value.Trim();
            if (rest.Length == 0) return false;

            if (pLower == "его" || pLower == "её" || pLower == "ее" || pLower == "их")
            {
                MorphNumber rn = number;
                if (rn == MorphNumber.Singular)
                {
                    string lastClean = Regex.Replace(rest, @"<[^>]+>|&[A-Za-z]|[{}]", "").Trim();
                    string[] ws = lastClean.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (ws.Length > 0)
                    {
                        string lastW = ws[ws.Length - 1].Trim('!', ',', '.', '?', ':', ';');
                        if (lastW.Length > 1 && (lastW.EndsWith("ы", StringComparison.Ordinal) || lastW.EndsWith("и", StringComparison.Ordinal)))
                            rn = MorphNumber.Plural;
                    }
                }
                string declinedRest = Decline(rest, targetCase, rn, null);
                result = p + " " + declinedRest;
                return true;
            }

            string headClean = Regex.Replace(rest, @"<[^>]+>|&[A-Za-z]|[{}]", "").Trim();
            string[] headWords = headClean.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (headWords.Length == 0) return false;
            string head = headWords[headWords.Length - 1].Trim('!', ',', '.', '?', ':', ';');
            MorphGender g = DetectGenderForWord(head);
            MorphNumber n = number;
            if (pLower == "ваши" || pLower == "мои" || pLower == "твои" || pLower == "наши") n = MorphNumber.Plural;
            else if (n == MorphNumber.Singular && head.Length > 1 &&
                     (head.EndsWith("ы", StringComparison.Ordinal) || head.EndsWith("и", StringComparison.Ordinal)))
                n = MorphNumber.Plural;
            string pForm = DeclinePossessivePronounForm(pLower, g, n, targetCase);
            if (string.IsNullOrEmpty(pForm)) return false;
            if (targetCase == MorphCase.Nom && p.Length > 0 && char.IsUpper(p[0]))
                pForm = char.ToUpperInvariant(pForm[0]) + pForm.Substring(1);
            string restDecl = Decline(rest, targetCase, n, n == MorphNumber.Singular ? (MorphGender?)g : null);
            result = pForm + " " + restDecl;
            return true;
        }

        private static bool FormEqualsAt(string[] forms, int idx, string word)
        {
            return forms != null && idx >= 0 && idx < forms.Length &&
                   !string.IsNullOrEmpty(forms[idx]) &&
                   string.Equals(forms[idx], word, StringComparison.OrdinalIgnoreCase);
        }

        // Used by RepairYouSeeOutput to avoid declining an already-accusative
        // phrase a second time ("эквимакса" -> "эквимаксу"). Checks the first word
        // of the noun phrase against nominative slots of its paradigm.
        public static bool IsNominativeWord(string word)
        {
            if (string.IsNullOrEmpty(word)) return false;
            string w = TagPrefixRegex.Replace(word, "");
            w = TagSuffixRegex.Replace(w, "").Trim();
            if (string.IsNullOrEmpty(w)) return false;
            bool aliasPlural;
            FormsEntry fe = ResolveForms(w, out aliasPlural);
            if (fe != null)
            {
                if (fe.Kind == FormsKind.Noun)
                {
                    if (fe.Sg != null && fe.Sg.Length > 0 && string.Equals(fe.Sg[0], w, StringComparison.OrdinalIgnoreCase))
                        return !aliasPlural;
                    if (fe.Pl != null && fe.Pl.Length > 0 && string.Equals(fe.Pl[0], w, StringComparison.OrdinalIgnoreCase))
                        return true;
                    return false;
                }
                if (fe.Kind == FormsKind.Adjective)
                {
                    return FormEqualsAt(fe.M, 0, w) || FormEqualsAt(fe.F, 0, w) ||
                           FormEqualsAt(fe.N, 0, w) || FormEqualsAt(fe.Pl, 0, w);
                }
            }
            if (IsAdjective(w))
            {
                string lw = w.ToLowerInvariant();
                return lw.EndsWith("ый") || lw.EndsWith("ий") || lw.EndsWith("ой") ||
                       lw.EndsWith("ая") || lw.EndsWith("яя") || lw.EndsWith("ое") ||
                       lw.EndsWith("ее") || lw.EndsWith("ые") || lw.EndsWith("ие");
            }
            // Unknown word: assume nominative only when it has a consonantal
            // ending; an unresolved -а/-я/-у/-ю form is likely already declined.
            string lower = w.ToLowerInvariant();
            if (lower.Length == 0) return false;
            char last = lower[lower.Length - 1];
            if (last == 'а' || last == 'я' || last == 'у' || last == 'ю' || last == 'ы' || last == 'и')
                return false;
            return true;
        }

        public static string Decline(string nominative, MorphCase targetCase, MorphNumber number = MorphNumber.Singular, MorphGender? forcedGender = null)
        {
            if (string.IsNullOrEmpty(nominative)) return nominative;

            // Временно убираем суффиксы количества вида " x2", " x3", " (x2)", " x10" перед проверкой на латынь и склонением
            string quantitySuffix = "";
            string baseNominative = nominative;
            var suffixMatch = System.Text.RegularExpressions.Regex.Match(nominative, @"\s+\(?[xх]\d+\)?$");
            if (suffixMatch.Success)
            {
                quantitySuffix = suffixMatch.Value;
                baseNominative = nominative.Substring(0, suffixMatch.Index);
            }

            // Punctuation attached to a word must not break pronoun/declension logic:
            // decline "вы." as "вами." instead of treating it as an unknown noun "выом".
            var punctMatch = System.Text.RegularExpressions.Regex.Match(baseNominative, @"^(?<core>.*?)(?<punct>[.,!?;:]+)$");
            if (punctMatch.Success && punctMatch.Groups["core"].Length > 0)
            {
                string coreDeclined = Decline(punctMatch.Groups["core"].Value, targetCase, number, forcedGender);
                if (!string.IsNullOrEmpty(coreDeclined) && coreDeclined != punctMatch.Groups["core"].Value)
                    return coreDeclined + punctMatch.Groups["punct"].Value + quantitySuffix;
            }
            // Местоимения склоняем отдельно: иначе «по вам» превращается в «по выу».
            string pronounForm = DeclinePronoun(baseNominative, targetCase);
            if (pronounForm != null) return pronounForm + quantitySuffix;

            // Притяжательные связки: «его клыки», «Ваш фляга» — склоняем зависимую часть,
            // а местоимение ставим в нужную форму/род.
            string possessiveResult;
            if (TryDeclinePossessivePhrase(baseNominative, targetCase, number, out possessiveResult))
                return possessiveResult + quantitySuffix;

            // Проверки ниже смотрят на текст БЕЗ цветовых кодов и разметки Qud. Иначе буквы
            // тегов {{Y|...}}, <color=...> и &R принимались за английский текст, и вся
            // раскрашенная группа возвращалась несклонённой.
            string guardText = baseNominative;
            if (guardText.IndexOf('<') >= 0) guardText = Regex.Replace(guardText, @"<[^>]+>", "");
            if (guardText.IndexOf("{{") >= 0)
            {
                guardText = Regex.Replace(guardText, @"\{\{[A-Za-z0-9_&|\[\] -]+\|", "");
                guardText = guardText.Replace("}}", "").Replace("{{", "");
            }
            if (guardText.IndexOf('&') >= 0) guardText = ColorCodeRegex.Replace(guardText, "");
            guardText = Regex.Replace(guardText, @"\s+", " ").Trim();

            // Аббревиатуры (МЗ, ПБ, УК, СЭ и т.п.) не склоняем: «против МЗ», а не «против МЗа».
            if (Regex.IsMatch(guardText, @"^[А-ЯЁ]{1,4}$"))
            {
                return nominative;
            }

            // Не склоняем слова/фразы, содержащие латинские буквы (имена собственные, английские названия)
            if (System.Text.RegularExpressions.Regex.IsMatch(guardText, "[a-zA-Z]"))
            {
                return nominative;
            }

            // Не склоняем числа — иначе "7" превращается в "7ом"
            if (System.Text.RegularExpressions.Regex.IsMatch(guardText, @"^\d+$"))
            {
                return nominative;
            }

            // 2026-09-03: Не склоняем плейсхолдеры, переменные и макросы игры ({имя}, {месяц}, {год}, =name=, <spice...>)
            if ((guardText.StartsWith("{") && guardText.EndsWith("}")) ||
                (guardText.StartsWith("=") && guardText.EndsWith("=")) ||
                (guardText.StartsWith("<") && guardText.EndsWith(">")) ||
                (guardText.StartsWith("[") && guardText.EndsWith("]")))
            {
                return nominative;
            }

            // Защита от порчи сложных фраз (со знаками препинания, союзами, предлогами или слишком длинных).
            // Склонять автоматически по правилам можно только простые словосочетания (прилагательное + существительное).
            // Исключение: цельный дефисный композит, известный словарю форм ("а-ха-ха-ха-ха" —
            // это лексема, а не фраза), склоняем по его парадигме.
            bool wholeCompoundKnown = false;
            if (!baseNominative.Contains(" ") && baseNominative.Contains("-"))
            {
                bool tmpAliasPlural;
                wholeCompoundKnown = ResolveForms(baseNominative, out tmpAliasPlural) != null;
            }
            if (guardText.Contains(",") ||
                guardText.Contains(";") ||
                guardText.Contains(" и ") ||
                guardText.Contains(" или ") ||
                guardText.Contains(" которых ") ||
                guardText.Contains(" они ") ||
                guardText.Contains(" о ") ||
                guardText.Contains(" в ") ||
                guardText.Contains(" на ") ||
                (guardText.Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries).Length > 8 && !wholeCompoundKnown))
            {
                return nominative;
            }

            // Слова только мн.ч. (ножницы, сумерки): в ед.ч. не склоняем — вернём как есть.
            if (number == MorphNumber.Singular && PluraliaTantum.Contains(baseNominative))
            {
                return nominative;
            }

            // Явный род из {{case:...|...|gender|...}} должен проходить даже для им.п.:
            // иначе {{case:солоноватый|nom|fem|sg}} преждевременно возвращал мужскую форму.
            if (forcedGender == null && targetCase == MorphCase.Nom && number == MorphNumber.Singular && !baseNominative.Contains(" ") && !baseNominative.Contains("-"))
                return baseNominative + quantitySuffix;

            MaybeResetCache();

            // Род входит в ключ: один и тот же adjective может последовательно
            // склоняться для разных heads (например, masc и fem).
            string genderKey = forcedGender.HasValue ? ((int)forcedGender.Value).ToString() : "-";
            string cacheKey = baseNominative + "|" + (int)targetCase + "|" + (int)number + "|" + genderKey;
            if (morphCache.TryGetValue(cacheKey, out string cached))
                return cached + quantitySuffix;

            string result;

            if (baseNominative.Contains(" ") || baseNominative.Contains("-"))
            {
                // A whole multiword proper name can have its own paradigm (Бей Лах,
                // Кик Борозда). Check it before splitting the phrase into words.
                if (baseNominative.Contains(" "))
                {
                    bool wholeSpaceAlias;
                    if (ResolveForms(baseNominative, out wholeSpaceAlias) != null)
                    {
                        result = DeclineSingleWord(baseNominative, DetectGenderForWord(baseNominative),
                            targetCase, number, DetectAnimacyForWord(baseNominative));
                        morphCache[cacheKey] = result;
                        return result + quantitySuffix;
                    }
                }

                // Цельный дефисный композит, известный словарю форм (в т.ч. вымышленные
                // "голем-антилопа", "асподель-светский", "а-банджаг"), склоняем по его
                // парадигме целиком — pymorphy корректно замораживает префикс там, где
                // это нужно. Неизвестные композиты уходят в разбор по частям ниже.
                if (!baseNominative.Contains(" "))
                {
                    bool wholeAliasPlural;
                    if (ResolveForms(baseNominative, out wholeAliasPlural) != null)
                    {
                        result = DeclineSingleWord(baseNominative, DetectGenderForWord(baseNominative),
                            targetCase, number, DetectAnimacyForWord(baseNominative));
                        morphCache[cacheKey] = result;
                        return result + quantitySuffix;
                    }
                }

                string protectedNominative = Regex.Replace(baseNominative, @"-(то|либо|нибудь)\b", "\u0001$1");
                string[] rawParts = Regex.Split(protectedNominative, @"(\s+|-)", RegexOptions.IgnoreCase);

                // Фраза, НАЧИНАЮЩАЯСЯ с предлога/союза («с руками», «из кабаньей кожи»), —
                // предложная группа, а не именная: склонять в ней нечего, а поиск головы
                // ошибается (стоп-слово обрывает поиск сразу, запасная ветка берет последнее
                // слово: «с руками» -> Nom.Sg -> «с рука»). Возвращаем исходную строку.
                for (int i = 0; i < rawParts.Length; i++)
                {
                    string first = TagPrefixRegex.Replace(rawParts[i], "");
                    first = TagSuffixRegex.Replace(first, "").Trim();
                    if (string.IsNullOrEmpty(first) || first == "-") continue;
                    if (HeadStopWords.Contains(first))
                    {
                        morphCache[cacheKey] = baseNominative;
                        return nominative;
                    }
                    break;
                }

                // ГЛАВНОЕ СЛОВО ФРАЗЫ = ПЕРВОЕ существительное, а не последнее.
                // В русской именной группе всё, что стоит ПОСЛЕ главного существительного, —
                // это зависимый родительный, который при склонении НЕ меняется:
                //   "труп щелкуна"  -> род. "трупа щелкуна"   (а не "трупа щелкуны")
                //   "навершие из шести лопастей" -> "навершия из шести лопастей"
                // Прежний код брал ПОСЛЕДНЕЕ несклоняемое слово ("щелкуна") за главное, из-за чего
                // (а) род всей фразы определялся по зависимому слову ("мокрой трупа" вместо
                // "мокрого трупа") и (б) зависимый родительный сам склонялся ("щелкуна" -> "щелкуны",
                // т.к. по окончанию -а он выглядит как женский именительный).
                // Для "прилагательное + существительное" ("мокрая дикая собака") первое
                // существительное и есть последнее, поэтому этот случай работает как раньше.
                int headIdx = -1;
                int lastBeforeStop = -1;
                for (int i = 0; i < rawParts.Length; i++)
                {
                    string clean = TagPrefixRegex.Replace(rawParts[i], "");
                    clean = TagSuffixRegex.Replace(clean, "").Trim();
                    if (string.IsNullOrEmpty(clean) || clean == "-") continue;
                    // Наречная приставка дефисного композита ("кроваво-мокрый") — не главное слово.
                    if (IsAdverbCompoundPrefix(rawParts, i)) continue;
                    // Предлог/союз — главная группа закончилась, дальше зависимый хвост.
                    if (PrepositionCases.ContainsKey(clean) || clean == "и" || clean == "или" || clean == "а" || clean == "но") break;
                    lastBeforeStop = i;
                    if (IsKnownNoun(clean) || !IsAdjective(clean))
                    {
                        headIdx = i;
                        break;
                    }
                }
                // Существительное не опознано (например, "навершие" — по окончанию похоже на
                // прилагательное, и в словарях его нет): берём последнее слово до предлога.
                if (headIdx < 0) headIdx = lastBeforeStop;
                if (headIdx < 0)
                {
                    // Совсем ничего не нашли — главным считаем последнее слово фразы.
                    for (int i = rawParts.Length - 1; i >= 0; i--)
                    {
                        string clean = TagPrefixRegex.Replace(rawParts[i], "");
                        clean = TagSuffixRegex.Replace(clean, "").Trim();
                        if (!string.IsNullOrEmpty(clean) && clean != "-")
                        {
                            headIdx = i;
                            break;
                        }
                    }
                }

                string headWord = "";
                if (headIdx >= 0)
                {
                    headWord = TagPrefixRegex.Replace(rawParts[headIdx], "");
                    headWord = TagSuffixRegex.Replace(headWord, "").Trim();
                }

                MorphGender phraseGender = forcedGender ?? DetectGenderForWord(headWord);
                bool phraseAnim = DetectAnimacyForWord(headWord);
                bool measureHead = MeasureHeadWords.Contains(headWord);

                StringBuilder sb = new StringBuilder();
                int currentPrepIdx = -1;
                MorphCase currentPrepCase = MorphCase.Nom;

                for (int i = 0; i < rawParts.Length; i++)
                {
                    string part = rawParts[i];
                    if (string.IsNullOrWhiteSpace(part) || part == "-")
                    {
                        sb.Append(part);
                    }
                    else if (IsAdverbCompoundPrefix(rawParts, i))
                    {
                        // Наречная приставка дефисного композита ("кроваво-мокрый") — не склоняем.
                        sb.Append(part);
                    }
                    else if (i <= headIdx || IsHyphenBoundTo(rawParts, headIdx, i))
                    {
                        // Склоняем определения перед главным словом, само главное слово и части
                        // дефисного композита ("щелкун-охотник" -> "щелкуна-охотника").
                        // Определения (i < headIdx) обязаны согласоваться с родом главного слова.
                        // Ограничение на само согласование — в DeclineFromAdjForms: переписывается
                        // только форма мужского именительного. Дифференциальный прогон 03.08 по
                        // 474 378 формам: 646 изменений от базы, все в плюс.
                        sb.Append(DeclineSingleWord(part, phraseGender, targetCase, number, phraseAnim, i < headIdx));
                    }
                    else
                    {
                        // Зависимый хвост после главного слова.
                        // Проверяем, не предлог ли это
                        string clean = TagPrefixRegex.Replace(part, "");
                        clean = TagSuffixRegex.Replace(clean, "").Trim();
                        if (PrepositionCases.TryGetValue(clean, out MorphCase pCase))
                        {
                            currentPrepIdx = i;
                            currentPrepCase = pCase;
                            // Делаем предлог в середине фразы строчным ("Из" -> "из", "С" -> "с")
                            if (part.Equals("Из", StringComparison.Ordinal)) sb.Append("из");
                            else if (part.Equals("С", StringComparison.Ordinal)) sb.Append("с");
                            else if (part.Equals("Со", StringComparison.Ordinal)) sb.Append("со");
                            else sb.Append(part);
                        }
                        else if (currentPrepIdx >= 0 && currentPrepCase != MorphCase.Nom)
                        {
                            // Склоняем зависимые слова после предлога в нужный падеж (например, Gen для "из").
                            // Если это прилагательное, род берём у следующего существительного, а не у самого прилагательного.
                            MorphGender depGender = DetectGenderForWord(clean);
                            if (IsAdjective(clean))
                            {
                                for (int k = i + 1; k < rawParts.Length; k++)
                                {
                                    string nxt = TagPrefixRegex.Replace(rawParts[k], "");
                                    nxt = TagSuffixRegex.Replace(nxt, "").Trim();
                                    if (string.IsNullOrEmpty(nxt) || nxt == "-" || IsAdjective(nxt)) continue;
                                    depGender = IsKnownNoun(nxt) ? DetectGenderForWord(nxt) : phraseGender;
                                    break;
                                }
                            }
                            sb.Append(DeclineSingleWord(part, depGender, currentPrepCase, MorphNumber.Singular, DetectAnimacyForWord(clean), IsAdjective(clean)));
                        }
                        else if (measureHead)
                        {
                            string cleanTail = TagPrefixRegex.Replace(part, "");
                            cleanTail = TagSuffixRegex.Replace(cleanTail, "").Trim();
                            // Знаки препинания/разметка/числа после счётного слова («драм ──»,
                            // «драм <-> драм», «драм {{C|0}}») не являются существительными и
                            // не должны получать падежные окончания («──а»).
                            if (cleanTail.Length == 0 || !Regex.IsMatch(cleanTail, "[А-Яа-яЁё]"))
                            {
                                sb.Append(part);
                                continue;
                            }
                            MorphGender tailGender = DetectGenderForWord(cleanTail);
                            if (IsAdjective(cleanTail))
                            {
                                tailGender = phraseGender;
                                for (int k = i + 1; k < rawParts.Length; k++)
                                {
                                    string nxt = TagPrefixRegex.Replace(rawParts[k], "");
                                    nxt = TagSuffixRegex.Replace(nxt, "").Trim();
                                    if (string.IsNullOrEmpty(nxt) || nxt == "-" || IsAdjective(nxt)) continue;
                                    if (IsKnownNoun(nxt)) tailGender = DetectGenderForWord(nxt);
                                    break;
                                }
                            }
                            sb.Append(DeclineSingleWord(part, tailGender, MorphCase.Gen, MorphNumber.Singular, DetectAnimacyForWord(cleanTail), IsAdjective(cleanTail)));
                        }
                        else
                        {
                            sb.Append(part);
                        }
                    }
                }
                result = sb.ToString().Replace('\u0001', '-');
            }
            else
            {
                result = DeclineSingleWord(baseNominative, forcedGender ?? DetectGenderForWord(baseNominative), targetCase, number, DetectAnimacyForWord(baseNominative));
            }

            morphCache[cacheKey] = result;
            return result + quantitySuffix;
        }

        public static string DeclineAdjective(string adjective, MorphGender gender, MorphCase targetCase, MorphNumber number, bool animate = false)
        {
            if (string.IsNullOrEmpty(adjective)) return adjective;
            if (targetCase == MorphCase.Nom && number == MorphNumber.Singular) return adjective;

            string cacheKey = "adj|" + adjective + "|" + (int)gender + "|" + (int)targetCase + "|" + (int)number + "|" + (animate ? 1 : 0);
            if (morphCache.TryGetValue(cacheKey, out string cached))
                return cached;

            string result = ApplyAdjectiveRules(adjective, gender, targetCase, number, animate);
            morphCache[cacheKey] = result;
            return result;
        }

        // Совместимый публичный вход для AdjectivePatches.
        // В DescriptionBuilder род прилагательного приходит от главного существительного,
        // поэтому передаём genderFromHead=true и не даём внутреннему определению рода
        // переопределить согласование.
        public static string ForceDeclineAdjective(string adjective, MorphGender targetGender, MorphCase targetCase, MorphNumber targetNumber)
        {
            if (string.IsNullOrEmpty(adjective)) return adjective;
            return DeclineSingleWord(adjective, targetGender, targetCase, targetNumber, false, true);
        }

        public static MorphGender DetectGender(string genderStr)
        {
            if (string.IsNullOrEmpty(genderStr)) return MorphGender.Masc;
            switch (genderStr.ToLower().Trim())
            {
                case "fem":
                case "f":
                case "feminine": return MorphGender.Fem;
                case "neut":
                case "n":
                case "neuter": return MorphGender.Neut;
                default: return MorphGender.Masc;
            }
        }

        public static MorphGender DetectGenderByEnding(string word)
        {
            if (string.IsNullOrEmpty(word)) return MorphGender.Masc;
            char last = word[word.Length - 1];

            if (last == 'а' || last == 'я') return MorphGender.Fem;
            if (last == 'о' || last == 'е') return MorphGender.Neut;
            if (last == 'ь')
            {
                // -ость/-есть/-вь/-зь и список исключений — жен. род (тень, соль, любовь)
                if (LooksFeminineSoftSign(word)) return MorphGender.Fem;
                // -ь может быть masc или fem, проверяем предпоследнюю
                if (word.Length >= 2)
                {
                    char prev = word[word.Length - 2];
                    // Мягкий знак после шипящих — чаще fem
                    if (prev == 'ш' || prev == 'ч' || prev == 'щ' || prev == 'ж')
                        return MorphGender.Fem;
                }
                return MorphGender.Masc;
            }
            return MorphGender.Masc;
        }

        private static string ApplyNounRules(string word, MorphGender gender, MorphCase targetCase, MorphNumber number, bool animate = false)
        {
            if (string.IsNullOrEmpty(word)) return word;

            char last = word[word.Length - 1];
            string stem;

            // Определяем основу
            if (last == 'а' || last == 'я' || last == 'о' || last == 'е' || last == 'ь' || last == 'ы' || last == 'и')
                stem = word.Substring(0, word.Length - 1);
            else
                stem = word;

            if (number == MorphNumber.Plural)
                return ApplyPluralRules(word, stem, last, gender, targetCase, animate);

            // Singular
            switch (gender)
            {
                case MorphGender.Fem:
                    return ApplyFemSingular(word, stem, last, targetCase);
                case MorphGender.Neut:
                    return ApplyNeutSingular(word, stem, last, targetCase);
                default:
                    return ApplyMascSingular(word, stem, last, targetCase, animate);
            }
        }

        // Основа с учётом беглых гласных для муж. рода:
        // котёнок→котёнк-, отец→отц-, ковёр→ковр-, день→дн- (по списку).
        private static string MascFleetingStem(string word)
        {
            if (word.EndsWith("ёнок")) return word.Substring(0, word.Length - 2) + "к";    // котёнок→котёнк
            if (word.EndsWith("ец") && word.Length >= 4)
                return word.Substring(0, word.Length - 2) + "ц";                            // отец→отц, китайец→китайц
            if (word.EndsWith("ёр") && word.Length >= 4)
                return word.Substring(0, word.Length - 2) + "р";                            // ковёр→ковр
            if (word.EndsWith("ёк") && word.Length >= 4)
                return word.Substring(0, word.Length - 2) + "ьк";                           // играёк→играьк
            return null;
        }

        private static string ApplyMascSingular(string word, string stem, char last, MorphCase c, bool animate = false)
        {
            // Согласная или -ь (masc)
            bool soft = last == 'ь';
            bool sibilant = last == 'ж' || last == 'ш' || last == 'ч' || last == 'щ';

            // Беглые гласные (только для твёрдой основы): замок-не-трогаем, ковёр→ковр-.
            if (!soft && c != MorphCase.Nom)
            {
                string fleeting = MascFleetingStem(word);
                if (fleeting != null)
                {
                    switch (c)
                    {
                        case MorphCase.Gen: return fleeting + "а";
                        case MorphCase.Dat: return fleeting + "у";
                        case MorphCase.Acc: return animate ? fleeting + "а" : word;
                        case MorphCase.Ins: return fleeting + "ом";
                        case MorphCase.Prep: return fleeting + "е";
                    }
                }
            }

            if (soft)
            {
                // Тип m2 (конь, дождь, учитель): основа без -ь
                string s2 = word.Substring(0, word.Length - 1);
                // Беглая в -ень по списку: день→дн-, кремень→кремн-
                if (MascFleetingEn.Contains(word) && word.EndsWith("ень"))
                    s2 = word.Substring(0, word.Length - 3) + "н";
                switch (c)
                {
                    case MorphCase.Nom: return word;
                    case MorphCase.Gen: return s2 + "я";
                    case MorphCase.Dat: return s2 + "ю";
                    case MorphCase.Acc: return animate ? s2 + "я" : word;
                    case MorphCase.Ins:
                        if (MascSoftInsYo.Contains(word)) return s2 + "ём";
                        return s2 + "ем";
                    case MorphCase.Prep: return s2 + "е";
                    default: return word;
                }
            }

            switch (c)
            {
                case MorphCase.Nom: return word;
                case MorphCase.Gen:
                    return word + "а";
                case MorphCase.Dat:
                    return word + "у";
                case MorphCase.Acc:
                    return animate ? word + "а" : word; // одуш.: Acc = Gen
                case MorphCase.Ins:
                    if (sibilant) return word + "ем";
                    return word + "ом";
                case MorphCase.Prep:
                    return word + "е";
                default: return word;
            }
        }

        private static string ApplyFemSingular(string word, string stem, char last, MorphCase c)
        {
            bool soft = last == 'ь';
            bool sibilant = stem.Length > 0 && (stem[stem.Length - 1] == 'ж' || stem[stem.Length - 1] == 'ш' || stem[stem.Length - 1] == 'ч' || stem[stem.Length - 1] == 'щ');

            // Тип f2 (тень, ночь, мышь): ген/дат/пр. -и, тв. -ью
            if (soft)
            {
                string s2 = word.Substring(0, word.Length - 1);
                // Беглые в fem -ь: рожь→рж-, любовь→любов-, церковь→церков-
                if (word.EndsWith("ожь") && word.Length >= 4) s2 = word.Substring(0, word.Length - 3) + "ж";
                else if (word.EndsWith("овь") && word.Length >= 5) s2 = word.Substring(0, word.Length - 1);
                switch (c)
                {
                    case MorphCase.Nom: return word;
                    case MorphCase.Gen: return s2 + "и";
                    case MorphCase.Dat: return s2 + "и";
                    case MorphCase.Acc: return word;
                    case MorphCase.Ins: return s2 + "ью";
                    case MorphCase.Prep: return s2 + "и";
                    default: return word;
                }
            }

            // Слова на -ия (литания, мелодия): дат./пр. -ии
            bool endsIya = last == 'я' && stem.Length > 0 && stem[stem.Length - 1] == 'и';

            switch (c)
            {
                case MorphCase.Nom: return word;
                case MorphCase.Gen:
                    if (last == 'а')
                    {
                        // После г/к/х и шипящих пишется -и: руки, мухи, души.
                        bool iEnding = stem.Length > 0 &&
                            "гкхжчшщ".IndexOf(stem[stem.Length - 1]) >= 0;
                        return stem + (iEnding ? "и" : "ы");
                    }
                    if (last == 'я') return stem + "и";
                    return word;
                case MorphCase.Dat:
                    if (endsIya) return stem + "и";
                    if (last == 'а') return stem + "е";
                    if (last == 'я') return stem + "е";
                    return word;
                case MorphCase.Acc:
                    if (last == 'а') return stem + "у";
                    if (last == 'я') return stem + "ю";
                    return word;
                case MorphCase.Ins:
                    if (last == 'а')
                    {
                        // столица→столицей, мышца? — после ц и шипящих тв. на -ей
                        bool tsStem = stem.Length > 0 && stem[stem.Length - 1] == 'ц';
                        if (sibilant || tsStem) return stem + "ей";
                        return stem + "ой";
                    }
                    if (last == 'я') return stem + "ей";
                    return word;
                case MorphCase.Prep:
                    if (endsIya) return stem + "и";
                    if (last == 'а') return stem + "е";
                    if (last == 'я') return stem + "е";
                    return word;
                default: return word;
            }
        }

        // Неправильные существительные на -мя: время→времен-, имя→имен-.
        private static readonly HashSet<string> MyaNouns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "время", "имя", "пламя", "знамя", "семя", "бремя", "вымя", "темя", "племя", "стремя"
        };

        private static string ApplyNeutSingular(string word, string stem, char last, MorphCase c)
        {
            // -мя: основа на -ен (времен-, имен-)
            if (MyaNouns.Contains(word))
            {
                string s2 = word.Substring(0, word.Length - 2) + "ен";
                switch (c)
                {
                    case MorphCase.Nom:
                    case MorphCase.Acc:
                        return word;
                    case MorphCase.Gen: return s2 + "и";
                    case MorphCase.Dat: return s2 + "и";
                    case MorphCase.Ins: return s2 + "ем";
                    case MorphCase.Prep: return s2 + "и";
                    default: return word;
                }
            }

            // -ие (здание, снаряжение): предл. -ии
            bool endsIye = word.EndsWith("ие");

            switch (c)
            {
                case MorphCase.Nom:
                case MorphCase.Acc:
                    return word;
                case MorphCase.Gen:
                    if (last == 'о') return stem + "а";
                    if (last == 'е') return stem + "я";
                    return word;
                case MorphCase.Dat:
                    if (last == 'о') return stem + "у";
                    if (last == 'е') return stem + "ю";
                    return word;
                case MorphCase.Ins:
                    if (last == 'о') return stem + "ом";
                    if (last == 'е') return stem + "ем";
                    return word;
                case MorphCase.Prep:
                    if (endsIye) return stem + "и";
                    if (last == 'о') return stem + "е";
                    if (last == 'е') return stem + "е";
                    return word;
                default: return word;
            }
        }

        private static bool IsConsonant(char ch)
        {
            return "бвгджзйклмнпрстфхцчшщ".IndexOf(ch) >= 0;
        }

        // Род.мн.ч. с нулевым окончанием и вставной гласной:
        // кепка→кепок, девушка→девушек, песня→песен, капля→капель.
        private static string ZeroGenPlural(string stem)
        {
            if (stem.Length < 2) return stem;
            char c1 = stem[stem.Length - 2];
            char c2 = stem[stem.Length - 1];
            if (!IsConsonant(c1) || !IsConsonant(c2) || c1 == 'й') return stem;
            if (c2 == 'к' || c2 == 'г' || c2 == 'х')
            {
                // после шипящих/ц — е (девушек, кружек), иначе — о (кепок, досок)
                char ins = (c1 == 'ж' || c1 == 'ш' || c1 == 'ч' || c1 == 'щ' || c1 == 'ц') ? 'е' : 'о';
                return stem.Substring(0, stem.Length - 1) + ins + c2;
            }
            if (c2 == 'н' || c2 == 'л')
            {
                return stem.Substring(0, stem.Length - 1) + 'е' + c2; // песен, башен, капел
            }
            return stem;
        }

        private static string ApplyPluralRules(string word, string stem, char last, MorphGender gender, MorphCase c, bool animate = false)
        {
            // Слова только мн.ч. — не ломаем
            if (PluraliaTantum.Contains(word)) return word;

            switch (c)
            {
                case MorphCase.Acc:
                    if (animate)
                    {
                        // Одуш. мн.ч.: Acc = Gen — повторяем ветку Gen
                        goto case MorphCase.Gen;
                    }
                    goto case MorphCase.Nom;
                case MorphCase.Nom:
                    if (last == 'ы' || last == 'и') return word; // уже мн.ч.
                    if (last == 'а')
                    {
                        // После г/к/х и шипящих окончание -ы меняется на -и:
                        // рука→руки, река→реки, душа→души.
                        bool iEnding = stem.Length > 0 &&
                            "гкхжчшщ".IndexOf(stem[stem.Length - 1]) >= 0;
                        return stem + (iEnding ? "и" : "ы");
                    }
                    if (last == 'я') return stem + "и";
                    if (last == 'о' || last == 'е') return stem + "а";
                    if (last == 'ь') return stem + "и"; // конь→кони, тень→тени
                    return word + "ы";
                case MorphCase.Gen:
                    if (last == 'а' || last == 'я')
                    {
                        // -ия → -ий (литаний), иначе нулевое + вставная гласная
                        if (last == 'я' && stem.Length > 0 && stem[stem.Length - 1] == 'и')
                            return stem + "й";
                        return ZeroGenPlural(stem);
                    }
                    if (last == 'о' || last == 'е')
                    {
                        // существо→существ, стекло→стекол, число→чисел; одиночная согласная — +ов (облаков)
                        if (stem.Length >= 2 && IsConsonant(stem[stem.Length - 1]) && IsConsonant(stem[stem.Length - 2]))
                            return ZeroGenPlural(stem);
                        return stem + "ов";
                    }
                    // муж. род на согласную
                    if (last == 'й') return stem + "ев"; // героев
                    if (last == 'ь') return stem + "ей"; // коней, дождей, учителей
                    if (last == 'ж' || last == 'ш' || last == 'ч' || last == 'щ') return word + "ей"; // мечей, ножей
                    if (last == 'ц') return word + "ов"; // огурцов, концов
                    return word + "ов"; // пауков
                case MorphCase.Dat:
                    if (last == 'а') return stem + "ам";
                    if (last == 'я') return stem + "ям";
                    if (last == 'о' || last == 'е') return stem + "ам";
                    if (last == 'ь') return stem + "ям";
                    return word + "ам";
                case MorphCase.Ins:
                    if (last == 'а') return stem + "ами";
                    if (last == 'я') return stem + "ями";
                    if (last == 'о' || last == 'е') return stem + "ами";
                    if (last == 'ь') return stem + "ями";
                    return word + "ами";
                case MorphCase.Prep:
                    if (last == 'а') return stem + "ах";
                    if (last == 'я') return stem + "ях";
                    if (last == 'о' || last == 'е') return stem + "ах";
                    if (last == 'ь') return stem + "ях";
                    return word + "ах";
                default: return word;
            }
        }

        private static string ApplyAdjectiveRules(string adj, MorphGender gender, MorphCase targetCase, MorphNumber number, bool animate = false)
        {
            if (string.IsNullOrEmpty(adj)) return adj;

            char last = adj[adj.Length - 1];
            string stem;

            // Определяем основу прилагательного
            if (last == 'й' || adj.EndsWith("ый") || adj.EndsWith("ий") || adj.EndsWith("ой") || adj.EndsWith("ей"))
            {
                if (adj.EndsWith("ый") || adj.EndsWith("ий") || adj.EndsWith("ой") || adj.EndsWith("ей"))
                    stem = adj.Substring(0, adj.Length - 2);
                else
                    stem = adj.Substring(0, adj.Length - 1);
            }
            else if (adj.EndsWith("ая"))
                stem = adj.Substring(0, adj.Length - 2);
            else if (adj.EndsWith("ое"))
                stem = adj.Substring(0, adj.Length - 2);
            else if (adj.EndsWith("ые") || adj.EndsWith("ие"))
                stem = adj.Substring(0, adj.Length - 2);
            else if (adj.EndsWith("ую"))
                stem = adj.Substring(0, adj.Length - 2);
            else if (adj.EndsWith("ой") || adj.EndsWith("ей"))
                stem = adj.Substring(0, adj.Length - 2);
            else if (adj.EndsWith("ом") || adj.EndsWith("ем"))
                stem = adj.Substring(0, adj.Length - 2);
            else if (adj.EndsWith("ья") || adj.EndsWith("ье") || adj.EndsWith("ьи"))
                stem = adj.Substring(0, adj.Length - 1); // e.g. волч-ь
            else
                stem = adj;

            bool sibilantStem = stem.Length > 0 && (stem[stem.Length - 1] == 'ж' || stem[stem.Length - 1] == 'ш' || stem[stem.Length - 1] == 'ч' || stem[stem.Length - 1] == 'щ');
            bool kghcStem = stem.Length > 0 &&
                "гкхц".IndexOf(stem[stem.Length - 1]) >= 0;
            // Мягкие окончания: -ний (последний→последнем), но НЕ -ный (длинный→длинном).
            bool softStem = sibilantStem || stem.EndsWith("ь") || adj.EndsWith("ний");

            // 2026-08-03: до появления согласования в им.п. ветки Nom/Acc для жен. и ср. рода были
            // недостижимы, поэтому в них зашиты твёрдые окончания. Теперь они работают:
            //   щ/ш/ж/ч -> ср.р. "-ее" (командующее), жен.р. "-ая/-ую" (командующая);
            //   мягкая   -> ср.р. "-ее", жен.р. "-яя/-юю" (последняя);
            //   ударное окончание "-ой" (большой, чужой) ведёт себя как твёрдая основа:
            //   "большое", а НЕ "большее".
            bool stressedEnding = adj.EndsWith("ой");
            bool trulySoftStem = !sibilantStem && !stressedEnding && (stem.EndsWith("ь") || adj.EndsWith("ний"));
            bool neutSoftEnding = !stressedEnding && (sibilantStem || trulySoftStem);

            // Притяжательные прилагательные на -ий со вставным ь: волчий→волчьего.
            if (adj.EndsWith("ий") && PossessiveAdjStems.Contains(stem))
            {
                stem = stem + "ь";
                softStem = true;
            }

            if (number == MorphNumber.Plural)
            {
                // Для основ на г/к/х/ц множественное число также получает -ие/-их/-им:
                // русский→русские, тихий→тихие, немецкий→немецкие.
                bool pluralSoft = softStem || kghcStem;
                switch (targetCase)
                {
                    case MorphCase.Acc:
                        if (animate) return stem + (pluralSoft ? "их" : "ых");
                        return stem + (pluralSoft ? "ие" : "ые");
                    case MorphCase.Nom:
                        return stem + (pluralSoft ? "ие" : "ые");
                    case MorphCase.Gen:
                        return stem + (pluralSoft ? "их" : "ых");
                    case MorphCase.Dat:
                        return stem + (pluralSoft ? "им" : "ым");
                    case MorphCase.Ins:
                        return stem + (pluralSoft ? "ими" : "ыми");
                    case MorphCase.Prep:
                        return stem + (pluralSoft ? "их" : "ых");
                    default: return adj;
                }
            }

            switch (gender)
            {
                case MorphGender.Masc:
                    switch (targetCase)
                    {
                        case MorphCase.Nom: return adj;
                        case MorphCase.Gen: return stem + (softStem ? "его" : "ого");
                        case MorphCase.Dat: return stem + (softStem ? "ему" : "ому");
                        case MorphCase.Acc: return animate ? stem + (softStem ? "его" : "ого") : adj;
                        case MorphCase.Ins: return stem + ((softStem || kghcStem) ? "им" : "ым");
                        case MorphCase.Prep: return stem + (softStem ? "ем" : "ом");
                        default: return adj;
                    }

                case MorphGender.Fem:
                    switch (targetCase)
                    {
                        case MorphCase.Nom: return stem + (trulySoftStem ? "яя" : "ая");
                        case MorphCase.Gen: return stem + (softStem ? "ей" : "ой");
                        case MorphCase.Dat: return stem + (softStem ? "ей" : "ой");
                        case MorphCase.Acc: return stem + (trulySoftStem ? "юю" : "ую");
                        case MorphCase.Ins: return stem + (softStem ? "ей" : "ой");
                        case MorphCase.Prep: return stem + (softStem ? "ей" : "ой");
                        default: return adj;
                    }

                case MorphGender.Neut:
                    switch (targetCase)
                    {
                        case MorphCase.Nom:
                        case MorphCase.Acc:
                            return stem + (neutSoftEnding ? "ее" : "ое");
                        case MorphCase.Gen: return stem + (softStem ? "его" : "ого");
                        case MorphCase.Dat: return stem + (softStem ? "ему" : "ому");
                        case MorphCase.Ins: return stem + (softStem ? "им" : "ым");
                        case MorphCase.Prep: return stem + (softStem ? "ем" : "ом");
                        default: return adj;
                    }
            }

            return adj;
        }

        // Обработка маркеров морфологии в тексте
        // Формат: {{case:word|case|gender|number}}
        // Пример: {{case:щелкун|gen|masc|sg}} → щелкуна
        // "auto" для gender — автоматическое определение по словарю или окончанию
        private static string ReplaceNestedMarker(string text, string markerName, Func<string, string> evaluator)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string markerPrefix = "{{" + markerName + ":";
            int startIdx = 0;
            while (startIdx < text.Length)
            {
                int found = text.IndexOf(markerPrefix, startIdx, StringComparison.Ordinal);
                if (found < 0) break;

                int contentStart = found + markerPrefix.Length;
                int braceDepth = 1;
                int cur = contentStart;
                while (cur < text.Length - 1 && braceDepth > 0)
                {
                    if (text[cur] == '{' && text[cur + 1] == '{')
                    {
                        braceDepth++;
                        cur += 2;
                    }
                    else if (text[cur] == '}' && text[cur + 1] == '}')
                    {
                        braceDepth--;
                        if (braceDepth == 0) break;
                        cur += 2;
                    }
                    else
                    {
                        cur++;
                    }
                }

                if (braceDepth == 0)
                {
                    string payload = text.Substring(contentStart, cur - contentStart);
                    string replacement;
                    try
                    {
                        replacement = evaluator(payload);
                    }
                    catch
                    {
                        replacement = payload;
                    }
                    text = text.Substring(0, found) + replacement + text.Substring(cur + 2);
                    startIdx = found + (replacement != null ? replacement.Length : 0);
                }
                else
                {
                    startIdx = contentStart;
                }
            }
            return text;
        }

        // A pipe inside a Qud color node belongs to that node, not to the
        // case/agreement argument list. Keep the existing fast path for plain text.
        private static string[] SplitMorphArguments(string payload)
        {
            if (payload.Length > 8192) return null;
            if (payload.IndexOf("{{", StringComparison.Ordinal) < 0 &&
                payload.IndexOf("}}", StringComparison.Ordinal) < 0) return payload.Split('|');
            var parts = new List<string>(4);
            int depth = 0, start = 0;
            for (int i = 0; i < payload.Length; ++i)
            {
                char c = payload[i];
                if (c == '{' && i + 1 < payload.Length && payload[i + 1] == '{')
                { if (++depth > 12) return null; ++i; }
                else if (c == '}' && i + 1 < payload.Length && payload[i + 1] == '}')
                { if (--depth < 0) return null; ++i; }
                else if (c == '|' && depth == 0)
                { parts.Add(payload.Substring(start, i - start)); start = i + 1; }
            }
            if (depth != 0) return null;
            parts.Add(payload.Substring(start));
            return parts.ToArray();
        }

        private static bool IsCompactCaseArgument(string value)
        {
            switch (value)
            {
                case "nom": case "nominative": case "gen": case "genitive":
                case "dat": case "dative": case "acc": case "accusative":
                case "ins": case "instrumental": case "prep": case "prepositional":
                    return true;
                default: return false;
            }
        }

        public static string ApplyMorphMarkers(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (!text.Contains("{{case:") && !text.Contains("{{agree:")) return text;

            if (text.Contains("{{agree:"))
            {
                text = ReplaceNestedMarker(text, "agree", payload =>
                {
                    string[] parts = SplitMorphArguments(payload);
                    if (parts == null) return "{{agree:" + payload + "}}";
                    if (parts.Length < 4) return payload;
                    string number = parts[parts.Length - 1].Trim().ToLowerInvariant();
                    string caseStr = parts[parts.Length - 2].Trim().ToLowerInvariant();
                    string targetRaw = parts[parts.Length - 3].Trim();
                    string adjective = string.Join("|", parts, 0, parts.Length - 3).Trim();

                    try
                    {
                        string target = Regex.Replace(
                            targetRaw,
                            @"<[^>]+>|&[A-Za-z]|\{\{[^|]+\||\}\}",
                            "").Trim();
                        string[] p = target.Split(
                            new[] { ' ' },
                            StringSplitOptions.RemoveEmptyEntries);
                        string head = p.Length > 0 ? p[p.Length - 1] : target;
                        MorphGender gender = DetectGenderForWord(head);
                        MorphCase targetCase = ParseCase(caseStr);
                        MorphNumber morphNumber = (number == "pl" || number == "plural")
                            ? MorphNumber.Plural
                            : MorphNumber.Singular;
                        return DeclineAdjective(adjective, gender, targetCase, morphNumber, false);
                    }
                    catch
                    {
                        return adjective;
                    }
                });
            }

            if (text.Contains("{{case:"))
            {
                text = ReplaceNestedMarker(text, "case", payload =>
                {
                    string[] parts = SplitMorphArguments(payload);
                    if (parts == null) return "{{case:" + payload + "}}";
                    // Older stock rules omit the explicit number (singular). Do not
                    // mistake pipes in colored content for the optional number/gender.
                    bool compact = parts.Length == 3 && IsCompactCaseArgument(parts[1].Trim().ToLowerInvariant());
                    if (parts.Length < 4 && !compact)
                    {
                        return parts.Length > 0 ? parts[0].Trim() : payload;
                    }

                    int specs = compact ? 2 : 3;
                    string numberStr = compact ? "sg" : parts[parts.Length - 1].Trim().ToLowerInvariant();
                    string genderStr = parts[parts.Length - (compact ? 1 : 2)].Trim().ToLowerInvariant();
                    string caseStr = parts[parts.Length - specs].Trim().ToLowerInvariant();
                    string word = string.Join("|", parts, 0, parts.Length - specs).Trim();

                    try
                    {
                        MorphCase mc = ParseCase(caseStr);
                        MorphNumber mn = (numberStr == "pl" || numberStr == "plural") ? MorphNumber.Plural : MorphNumber.Singular;
                        MorphGender? forcedGender = genderStr == "auto" ? (MorphGender?)null : ParseGender(genderStr);
                        return Decline(word, mc, mn, forcedGender);
                    }
                    catch
                    {
                        return word;
                    }
                });
            }

            // A balanced marker left by a nested transformation can expose its
            // lexical payload. Never let a recovery regex consume an inner
            // color's close braces as the missing end of an unterminated marker.
            if (text.Contains("{{case:"))
                text = ReplaceNestedMarker(text, "case", payload => {
                    var args = SplitMorphArguments(payload);
                    return args == null ? "{{case:" + payload + "}}" : args[0].Trim();
                });
            if (text.Contains("{{agree:"))
                text = ReplaceNestedMarker(text, "agree", payload => {
                    var args = SplitMorphArguments(payload);
                    return args == null ? "{{agree:" + payload + "}}" : args[0].Trim();
                });

            return text;
        }
        
        // Определение рода слова для морфологических маркеров
        public static MorphGender DetectGenderForWord(string word)
        {
            if (string.IsNullOrEmpty(word)) return MorphGender.Masc;

            // Сначала сгенерированный словарь форм (точный род из OpenCorpora)
            bool aliasPlural;
            FormsEntry fe = ResolveForms(word, out aliasPlural);
            if (fe != null && fe.Kind == FormsKind.Noun && !string.IsNullOrEmpty(fe.Gender))
                return DetectGender(fe.Gender);

            // Затем ручной словарь
            if (nounDictionary != null && nounDictionary.TryGetValue(word, out NounForms forms))
            {
                return DetectGender(forms.Gender);
            }

            // Если нет в словарях — определяем по окончанию
            return DetectGenderByEnding(word);
        }

        // Определение числа существительного (Singular / Plural) для согласования прилагательных
        public static MorphNumber DetectNumberForWord(string word)
        {
            if (string.IsNullOrEmpty(word)) return MorphNumber.Singular;
            string[] parts = word.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string head = parts.Length > 0 ? parts[parts.Length - 1] : word.Trim();

            bool aliasPlural;
            FormsEntry fe = ResolveForms(head, out aliasPlural);
            if (fe != null)
            {
                if (aliasPlural) return MorphNumber.Plural;
                if (fe.Kind == FormsKind.Noun)
                {
                    string sgNom = GetForm(fe.Sg, 0);
                    string plNom = GetForm(fe.Pl, 0);
                    if (!string.IsNullOrEmpty(plNom) &&
                        string.Equals(head, plNom, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(head, sgNom, StringComparison.OrdinalIgnoreCase))
                        return MorphNumber.Plural;
                    if (string.IsNullOrEmpty(sgNom) && !string.IsNullOrEmpty(plNom))
                        return MorphNumber.Plural;
                }
                return MorphNumber.Singular;
            }

            if (nounDictionary != null && nounDictionary.TryGetValue(head, out NounForms forms))
            {
                string sgNom = forms.Get(MorphCase.Nom, MorphNumber.Singular);
                string plNom = forms.Get(MorphCase.Nom, MorphNumber.Plural);
                if (!string.IsNullOrEmpty(plNom) &&
                    string.Equals(head, plNom, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(head, sgNom, StringComparison.OrdinalIgnoreCase))
                    return MorphNumber.Plural;
            }

            return MorphNumber.Singular;
        }

        // Определение одушевлённости: сначала сгенерированный словарь форм,
        // затем словарь основ. Вне словарей — неодушевлённое (консервативно).
        private static bool DetectAnimacyForWord(string word)
        {
            if (string.IsNullOrEmpty(word)) return false;
            bool aliasPlural;
            FormsEntry fe = ResolveForms(word, out aliasPlural);
            if (fe != null && fe.Kind == FormsKind.Noun)
                return fe.Anim;
            if (stemDictionary != null && stemDictionary.TryGetValue(word, out StemInfo info))
                return info.Anim;
            return false;
        }

        private static MorphCase ParseCase(string s)
        {
            switch (s)
            {
                case "nom": case "nominative": return MorphCase.Nom;
                case "gen": case "genitive": return MorphCase.Gen;
                case "dat": case "dative": return MorphCase.Dat;
                case "acc": case "accusative": return MorphCase.Acc;
                case "ins": case "instrumental": return MorphCase.Ins;
                case "prep": case "prepositional": return MorphCase.Prep;
                default: return MorphCase.Nom;
            }
        }

        private static MorphGender ParseGender(string s)
        {
            switch (s)
            {
                case "masc": case "m": return MorphGender.Masc;
                case "fem": case "f": return MorphGender.Fem;
                case "neut": case "n": return MorphGender.Neut;
                default: return MorphGender.Masc;
            }
        }
    }
}
