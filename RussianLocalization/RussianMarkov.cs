using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace RussianLocalization
{
    /// <summary>
    /// Русская марковская цепь для процедурных книг, надписей, татуировок, урн и плит.
    ///
    /// Игра генерирует такой текст из LibraryCorpus.json (порядок 2: пары слов -> следующие
    /// слова). Вместо перевода уже сгенерированных английских фраз мы подменяем сам
    /// генератор: XRL.GameText.GenerateMarkovMessageParagraph/Sentence отдают текст,
    /// собранный из русского корпуса (LibraryCorpus.ru.json рядом с модом).
    ///
    /// Корпус грузится в фоне, чтобы не давать просадку при старте. Пока не загружен —
    /// работает оригинальный английский генератор.
    /// </summary>
    public static class RussianMarkov
    {
        private const string CorpusFileName = "LibraryCorpus.ru.json";
        private const char Separator = '\x01';
        private const int MaxSteps = 60;

        private static readonly object Sync = new object();
        private static readonly object RngLock = new object();
        private static readonly System.Random Rng = new System.Random();

        private static Dictionary<string, string> _chain;
        private static string[] _openings;
        private static string[] _sentences;
        private static volatile bool _started;
        private static volatile bool _failed;

        public static void StartLoad()
        {
            if (_started) return;
            _started = true;

            Thread t = new Thread(LoadWorker);
            t.IsBackground = true;
            t.Name = "RussianMarkovLoad";
            t.Start();
        }

        /// <summary>
        /// Строит марковскую цепь из словаря переводов. Нужен, когда файл корпуса
        /// не попал в сборку (например, Workshop) — словарь есть всегда.
        /// </summary>
        private static void BuildFromDictionary()
        {
            try
            {
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                var space = new Regex(@"\s+", RegexOptions.Compiled);
                var chain = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                var openings = new List<string>();
                var sentences = new List<string>();
                int texts = 0;

                foreach (var kv in TranslationEngine.staticDictionary)
                {
                    string value = kv.Value;
                    if (value == null || value.Length < 80) continue;
                    if (!ContainsCyrillicChar(value)) continue;
                    if (value.IndexOf("{{", StringComparison.Ordinal) >= 0) continue;
                    if (value.IndexOf('<') >= 0) continue;
                    if (value.IndexOf('=') >= 0) continue;

                    int latin = 0;
                    for (int i = 0; i < value.Length; i++)
                    {
                        char c = value[i];
                        if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
                        {
                            latin++;
                            if (latin > 2) break;
                        }
                    }
                    if (latin > 2) continue;

                    string normalized = space.Replace(value, " ").Trim();
                    string[] words = normalized.Split(' ');
                    if (words.Length < 5 || words.Length > 120) continue;

                    openings.Add(words[0] + " " + words[1]);
                    if (words.Length >= 8 && normalized.Length >= 60 && normalized.Length <= 260
                        && (normalized.EndsWith(".") || normalized.EndsWith("!") || normalized.EndsWith("?")))
                    {
                        sentences.Add(normalized);
                    }
                    for (int i = 0; i + 2 < words.Length; i++)
                    {
                        string key = words[i] + " " + words[i + 1];
                        List<string> next;
                        if (!chain.TryGetValue(key, out next))
                        {
                            next = new List<string>(4);
                            chain[key] = next;
                        }
                        next.Add(words[i + 2]);
                    }
                    texts++;
                }

                var flat = new Dictionary<string, string>(chain.Count, StringComparer.Ordinal);
                foreach (var kv in chain)
                {
                    flat[kv.Key] = string.Join(Separator.ToString(), kv.Value);
                }

                lock (Sync)
                {
                    _chain = flat;
                    _openings = openings.ToArray();
                    _sentences = sentences.ToArray();
                }

                TranslationEngine.LogInfo("[RussianLocalization] Markov corpus built from dictionary: " +
                                          texts + " texts, " + flat.Count + " contexts, " +
                                          openings.Count + " openings, " + stopwatch.ElapsedMilliseconds + " ms.");
            }
            catch (Exception ex)
            {
                _failed = true;
                TranslationEngine.LogInfo("[RussianLocalization] Markov corpus build failed: " + ex.Message);
            }
        }

        private static void LoadWorker()
        {
            try
            {
                string dir = TranslationEngine.CachedModPath;
                if (string.IsNullOrEmpty(dir))
                {
                    TranslationEngine.LogInfo("[RussianLocalization] Markov corpus skipped: mod path is unknown.");
                    return;
                }

                string path = Path.Combine(dir, CorpusFileName);
                if (!File.Exists(path))
                {
                    // Частая ошибка установки: архив распакован во вложенную папку
                    // Mods/RussianLocalization/RussianLocalization. Ищем корпус и там.
                    string nested = Path.Combine(dir, "RussianLocalization", CorpusFileName);
                    if (File.Exists(nested))
                    {
                        path = nested;
                    }
                }

                if (!File.Exists(path))
                {
                    // 2026-12-05: файл корпуса может не попасть в Workshop-сборку.
                    // Тогда строим цепь прямо из словаря переводов — он всегда на месте.
                    TranslationEngine.LogInfo("[RussianLocalization] Markov corpus file not found, building from dictionary...");
                    BuildFromDictionary();
                    return;
                }

                TranslationEngine.LogInfo("[RussianLocalization] Markov corpus file: " + path);

                string json = File.ReadAllText(path, Encoding.UTF8);
                JObject root = JObject.Parse(json);

                JArray keys = root["keys"] as JArray;
                JArray values = root["values"] as JArray;
                JArray openings = root["OpeningWords"] as JArray;
                JArray sentenceArray = root["Sentences"] as JArray;
                if (keys == null || values == null || keys.Count != values.Count || keys.Count == 0)
                {
                    TranslationEngine.LogInfo("[RussianLocalization] Markov corpus shape invalid, rebuilding from dictionary...");
                    BuildFromDictionary();
                    return;
                }

                Dictionary<string, string> chain = new Dictionary<string, string>(keys.Count, StringComparer.Ordinal);
                for (int i = 0; i < keys.Count; i++)
                {
                    string k = keys[i].ToString();
                    string v = values[i].ToString();
                    if (k.Length > 0 && v.Length > 0) chain[k] = v;
                }

                List<string> openingList = new List<string>();
                if (openings != null)
                {
                    for (int i = 0; i < openings.Count; i++)
                    {
                        string o = openings[i].ToString();
                        if (!string.IsNullOrEmpty(o)) openingList.Add(o);
                    }
                }

                List<string> sentenceList = new List<string>();
                if (sentenceArray != null)
                {
                    for (int i = 0; i < sentenceArray.Count; i++)
                    {
                        string s = sentenceArray[i].ToString();
                        if (!string.IsNullOrEmpty(s)) sentenceList.Add(s);
                    }
                }

                if (chain.Count == 0 || openingList.Count == 0)
                {
                    TranslationEngine.LogInfo("[RussianLocalization] Markov corpus is empty, rebuilding from dictionary...");
                    BuildFromDictionary();
                    return;
                }

                lock (Sync)
                {
                    _chain = chain;
                    _openings = openingList.ToArray();
                    _sentences = sentenceList.ToArray();
                }

                TranslationEngine.LogInfo("[RussianLocalization] Russian Markov corpus loaded: " +
                                          chain.Count + " contexts, " + openingList.Count + " openings.");
            }
            catch (Exception ex)
            {
                TranslationEngine.LogInfo("[RussianLocalization] Russian Markov corpus failed: " + ex.Message + "; rebuilding from dictionary...");
                try { BuildFromDictionary(); }
                catch { _failed = true; }
            }
        }

        public static bool IsReady
        {
            get { return !_failed && _chain != null && _openings != null && _openings.Length > 0; }
        }

        public static string GenerateParagraph()
        {
            if (!IsReady) return null;

            int sentences = Next(2, 5);
            StringBuilder sb = new StringBuilder(320);
            for (int i = 0; i < sentences; i++)
            {
                string s = GenerateSentenceCore();
                if (string.IsNullOrEmpty(s)) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(s);
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        public static string GenerateSentence()
        {
            if (!IsReady) return null;
            return GenerateSentenceCore();
        }

        private static string GenerateSentenceCore(System.Random seeded = null)
        {
            Dictionary<string, string> chain;
            string[] openings;
            lock (Sync)
            {
                chain = _chain;
                openings = _openings;
            }
            if (chain == null || openings == null || openings.Length == 0) return null;

            string[] sentences;
            lock (Sync) sentences = _sentences;
            if (sentences != null && sentences.Length > 0)
            {
                int idx = seeded == null ? Next(0, sentences.Length - 1) : seeded.Next(sentences.Length);
                return sentences[idx];
            }

            string opening = openings[seeded == null ? Next(0, openings.Length - 1) : seeded.Next(openings.Length)];
            string[] words = opening.Split(' ');
            if (words.Length < 2) return null;

            StringBuilder sb = new StringBuilder(160);
            sb.Append(words[0]).Append(' ').Append(words[1]);

            string prev2 = words[0];
            string prev1 = words[1];

            for (int step = 0; step < MaxSteps; step++)
            {
                string value;
                if (!chain.TryGetValue(prev2 + " " + prev1, out value)) break;

                string[] candidates = value.Split(Separator);
                if (candidates.Length == 0) break;

                string next = candidates[seeded == null ? Next(0, candidates.Length - 1) : seeded.Next(candidates.Length)];
                if (string.IsNullOrEmpty(next)) break;

                sb.Append(' ').Append(next);
                prev2 = prev1;
                prev1 = next;

                bool sentenceEnd = next.EndsWith(".") || next.EndsWith("!") || next.EndsWith("?");
                if (sentenceEnd && CountWords(sb) >= 4) break;
            }

            return sb.ToString();
        }

        private static int CountWords(StringBuilder sb)
        {
            int count = 0;
            for (int i = 0; i < sb.Length; i++)
            {
                if (sb[i] == ' ') count++;
            }
            return count + 1;
        }

        private static int Next(int min, int maxInclusive)
        {
            lock (RngLock)
            {
                if (maxInclusive <= min) return min;
                return Rng.Next(min, maxInclusive + 1);
            }
        }

        // ---- Harmony patches ----

        public static bool ParagraphPrefix(ref string __result)
        {
            if (!TranslationEngine.IsEnabled) return true;
            try
            {
                string text = GenerateParagraph();
                if (string.IsNullOrEmpty(text)) return true;
                __result = text;
                return false;
            }
            catch
            {
                return true;
            }
        }

        public static bool SentencePrefix(ref string __result)
        {
            if (!TranslationEngine.IsEnabled) return true;
            try
            {
                string text = GenerateSentence();
                if (string.IsNullOrEmpty(text)) return true;
                __result = text;
                return false;
            }
            catch
            {
                return true;
            }
        }

        // ---- Патчи на XRL.MarkovChain: книги, заголовки, фрагменты ----

        public static bool ChainParagraphPrefix(ref string __result)
        {
            if (!TranslationEngine.IsEnabled) return true;
            try
            {
                string text = GenerateParagraph();
                if (string.IsNullOrEmpty(text)) return true;
                __result = text;
                return false;
            }
            catch { return true; }
        }

        public static bool ChainSentencePrefix(ref string __result)
        {
            if (!TranslationEngine.IsEnabled) return true;
            try
            {
                string text = GenerateSentence();
                if (string.IsNullOrEmpty(text)) return true;
                __result = text;
                return false;
            }
            catch { return true; }
        }

        public static bool ChainTitlePrefix(ref string __result)
        {
            if (!TranslationEngine.IsEnabled) return true;
            try
            {
                string title = GenerateTitleText();
                if (string.IsNullOrEmpty(title)) return true;
                __result = title;
                return false;
            }
            catch { return true; }
        }

        public static string GenerateTitleFromSeed(string source)
        {
            if (!IsReady || string.IsNullOrEmpty(source)) return null;
            try
            {
                int h = 17;
                unchecked
                {
                    for (int i = 0; i < source.Length; i++) h = h * 31 + source[i];
                }
                string text = GenerateSentenceCore(new System.Random(h));
                if (string.IsNullOrEmpty(text)) return null;
                return ShortenTitle(text);
            }
            catch { return null; }
        }

        public static string GenerateTitleText()
        {
            string text = GenerateSentence();
            if (string.IsNullOrEmpty(text)) return null;

            return ShortenTitle(text);
        }

        private static string ShortenTitle(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            // Заголовок: короткая фраза без финальной точки.
            string[] words = text.Split(' ');
            int take = Math.Min(words.Length, 5);
            string title = string.Join(" ", words, 0, take).TrimEnd('.', '!', '?', ',');
            if (title.Length == 0) return null;

            return char.ToUpperInvariant(title[0]) + title.Substring(1);
        }

        public static bool ChainFragmentPrefix(ref string __result)
        {
            if (!TranslationEngine.IsEnabled) return true;
            try
            {
                string text = GenerateSentence();
                if (string.IsNullOrEmpty(text)) return true;
                __result = text;
                return false;
            }
            catch { return true; }
        }

        // ---- Миграция старых книг (сохранённый английский текст) ----

        /// <summary>
        /// Один раз при открытии книги: если страницы сохранены на английском,
        /// перегенерируем их из русской цепи (Title и Pages обновятся и останутся в сейве).
        /// </summary>
        // A short excerpt is cached in Sentence. The game's read action can show
        // it without calling BookUI or regenerating Pages.
        public static void PrepareBookForReading(XRL.World.Parts.MarkovBook book)
        {
            if (!IsReady || !TranslationEngine.IsEnabled || book == null) return;
            try
            {
                if (LooksLikeLegacyEnglish(book.Sentence))
                {
                    string replacement = GenerateCleanBookLine(book.BookSeed, 0x53454E54);
                    if (!string.IsNullOrEmpty(replacement)) book.Sentence = replacement;
                }

                string legacyTitle = book.Title;
                if (LooksLikeLegacyEnglish(legacyTitle))
                {
                    // Prefer a real localized title when one exists. A generated
                    // title is a fallback, not a replacement for curated wording.
                    string title = TranslationEngine.TranslateText(legacyTitle);
                    if (string.IsNullOrEmpty(title) || title == legacyTitle || !ContainsCyrillicChar(title)
                        || LatinWord.IsMatch(BookStyleControls.Replace(title, "")))
                        title = ShortenTitle(GenerateCleanBookLine(book.BookSeed, 0x5449544C, title: true));
                    if (!string.IsNullOrEmpty(title)) book.Title = title;
                }

                if (!string.IsNullOrEmpty(book.Title) && book.ParentObject != null)
                {
                    string display = book.ParentObject.DisplayName;
                    if ((display == legacyTitle || LooksLikeLegacyEnglish(display)) && display != book.Title)
                        book.ParentObject.DisplayName = book.Title;
                }

                if (!string.IsNullOrEmpty(legacyTitle) && legacyTitle != book.Title)
                    TranslationEngine.RegisterRuntimeTitle(legacyTitle, book.Title);
            }
            catch (Exception ex)
            {
                TranslationEngine.LogInfo("[RussianLocalization] Book excerpt migration failed: " + ex.Message);
            }
        }

        public static void ReadBookPrefix(XRL.World.Parts.MarkovBook __instance, XRL.World.InventoryActionEvent __0)
        {
            if (__0 != null && __0.Command == "Read" && __0.Actor != null && __0.Actor.IsPlayer())
                PrepareBookForReading(__instance);
        }

        public static void MigrateBook(XRL.World.Parts.MarkovBook book)
        {
            if (!IsReady || book == null) return;
            try
            {
                string englishTitle = book.Title;
                var pages = book.Pages;
                if (pages == null || pages.Count == 0) return;

                int cyrCount = 0, latCount = 0, latinWordCount = 0;
                for (int i = 0; i < pages.Count; i++)
                {
                    var page = pages[i];
                    if (page == null) continue;
                    CountLetters(page.Title, ref cyrCount, ref latCount);
                    latinWordCount += CountLatinWords(page.Title);
                    if (page.Lines != null)
                    {
                        for (int j = 0; j < page.Lines.Count; j++)
                        {
                            CountLetters(page.Lines[j], ref cyrCount, ref latCount);
                            latinWordCount += CountLatinWords(page.Lines[j]);
                        }
                    }
                }

                bool pagesHaveCyrillic = cyrCount > 0;
                // Старые книги могли быть частично переведены пословно: несколько русских
                // слов есть, а основное тело всё ещё английское. Такие книги надо
                // перегенерировать, иначе они навсегда остаются «английской простынёй».
                // 5+ латинских слов длиной от 4 букв — признак английского текста;
                // 1-2 латинских имени (Kyakukya, Joppa) книгу не перегенерируют.
                bool mostlyEnglish = (latCount > 0 && cyrCount * 2 < latCount) || latinWordCount >= 5;

                bool titleNeedsRussian = !string.IsNullOrEmpty(book.Title) && !ContainsCyrillicChar(book.Title);
                bool displayNeedsRussian = book.ParentObject != null &&
                                           !string.IsNullOrEmpty(book.ParentObject.DisplayName) &&
                                           !ContainsCyrillicChar(book.ParentObject.DisplayName);

                if (pagesHaveCyrillic && !mostlyEnglish && !titleNeedsRussian && !displayNeedsRussian) return;

                if (!pagesHaveCyrillic || mostlyEnglish)
                {
                    // Тело ещё английское (или почти всё английское) — перегенерируем книгу целиком.
                    book.GeneratePages();
                }
                else if (titleNeedsRussian)
                {
                    // Тело уже русское, но заголовок сохранён английским — меняем только его.
                    string title = GenerateTitleText();
                    if (!string.IsNullOrEmpty(title)) book.Title = title;
                }

                if (book.ParentObject != null && !string.IsNullOrEmpty(book.Title))
                {
                    book.ParentObject.DisplayName = book.Title;
                }

                if (!string.IsNullOrEmpty(englishTitle) && !string.IsNullOrEmpty(book.Title) &&
                    !string.Equals(englishTitle, book.Title, StringComparison.Ordinal))
                {
                    TranslationEngine.RegisterRuntimeTitle(englishTitle, book.Title);
                }

                TranslationEngine.LogInfo("[RussianLocalization] Migrated Markov book to Russian: " + book.Title);
            }
            catch (Exception ex)
            {
                TranslationEngine.LogInfo("[RussianLocalization] Book migration failed: " + ex.Message);
            }
        }

        private static void CountLetters(string s, ref int cyr, ref int lat)
        {
            if (string.IsNullOrEmpty(s)) return;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= 'а' && c <= 'я') || (c >= 'А' && c <= 'Я') || c == 'ё' || c == 'Ё') cyr++;
                else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) lat++;
            }
        }

        /// <summary>
        /// Длинный латинский «словесный» отрезок в странице марковской книги —
        /// верный признак непереведённого английского текста.
        /// </summary>
        private static int CountLatinWords(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int count = 0;
            int run = 0;
            for (int i = 0; i <= s.Length; i++)
            {
                char c = i < s.Length ? s[i] : ' ';
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) run++;
                else
                {
                    if (run >= 4) count++;
                    run = 0;
                }
            }
            return count;
        }

        private static readonly Regex BookStyleControls = new Regex(
            @"[&^][A-Za-z]|<[^>]+>|\{\{[^{}|]{0,40}\|", RegexOptions.CultureInvariant);
        private static readonly Regex LatinWord = new Regex(
            @"(?<![\p{L}\p{N}-])[A-Za-z]{2,}(?![\p{L}\p{N}-])", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> EnglishConnectives = new HashSet<string>(
            new[] { "the", "and", "that", "with", "from", "were", "they", "this", "their", "have", "when",
                    "into", "where", "but", "are", "was", "would", "could", "upon", "as", "of", "to", "you",
                    "your", "there", "will", "for", "his", "her", "not" }, StringComparer.OrdinalIgnoreCase);

        private static bool LooksLikeLegacyEnglish(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            string visible = BookStyleControls.Replace(value, "");
            var latin = LatinWord.Matches(visible);
            if (latin.Count == 0) return false;
            if (!ContainsCyrillicChar(visible)) return true;

            int grammar = 0;
            foreach (Match word in latin)
                if (EnglishConnectives.Contains(word.Value) && ++grammar >= 2) return true;
            return latin.Count >= 5;
        }

        private static readonly Regex BookTitleUiOpening = new Regex(
            @"^(?:При экипировке|Вы получаете|Этот предмет|Нажмите|Можно использовать|Уровень повышается)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static string GenerateCleanBookLine(int bookSeed, int salt, bool title = false)
        {
            var random = new System.Random(unchecked(bookSeed ^ salt));
            for (int i = 0; i < 6; i++)
            {
                string text = GenerateSentenceCore(random);
                if (!string.IsNullOrEmpty(text) && ContainsCyrillicChar(text) && !LooksLikeLegacyEnglish(text)
                    && (!title || !BookTitleUiOpening.IsMatch(text)))
                    return text;
            }
            return null;
        }

        private static bool ContainsCyrillicChar(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= 'а' && c <= 'я') || (c >= 'А' && c <= 'Я') || c == 'ё' || c == 'Ё') return true;
            }
            return false;
        }

        public static void ShowBookPrefix(XRL.World.Parts.MarkovBook __0)
        {
            if (!TranslationEngine.IsEnabled) return;
            MigrateBook(__0);
        }

        private static long _lastZoneSweepMs;

        /// <summary>
        /// Разовый обход книг при активации зоны: переводит названия старых книг
        /// на полках и в контейнерах, не дожидаясь, пока каждую откроют.
        /// Не чаще одного раза в 10 секунд.
        /// </summary>
        private static readonly Queue<XRL.World.GameObject> _zoneSweepQueue = new Queue<XRL.World.GameObject>();
        private static readonly HashSet<string> _sweptZoneIds = new HashSet<string>(StringComparer.Ordinal);
        private static string _queuedSweepZoneId;
        private const int MaxSweptZoneIds = 1000;

        public static int ZoneSweepQueueCount { get { return _zoneSweepQueue.Count; } }

        /// <summary>
        /// Очередь обхода текущей зоны: имена и описания объектов переводятся и попадают
        /// в кэш/лог заранее, не дожидаясь, пока игрок наведёт на них курсор.
        /// Сама обработка идёт порциями в ZoneTextSweepRunner.Update (бюджет на кадр).
        /// </summary>
        public static void QueueCurrentZoneSweep()
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
            var manager = XRL.World.ZoneManager.instance;
            if (manager == null) return;
            var zone = manager.ActiveZone;
            if (zone == null) return;
            string zid = null;
            try { zid = zone.ZoneID; } catch { }
            if (string.IsNullOrEmpty(zid)) return;
            if (string.Equals(_queuedSweepZoneId, zid, StringComparison.Ordinal)) return;
            if (_sweptZoneIds.Contains(zid)) return;
            List<XRL.World.GameObject> objects = null;
            try { objects = zone.GetObjects(); } catch { }
            if (objects == null || objects.Count == 0) return;

            _zoneSweepQueue.Clear();
            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                if (o != null) _zoneSweepQueue.Enqueue(o);
            }
            _queuedSweepZoneId = zid;
            if (_sweptZoneIds.Count >= MaxSweptZoneIds) _sweptZoneIds.Clear();
            _sweptZoneIds.Add(zid);
            try
            {
                TranslationEngine.LogInfo("[RussianLocalization] Zone text sweep queued: " + zid +
                                          " (" + _zoneSweepQueue.Count + " objects)");
            }
            catch { }
        }

        private static void SweepZoneObjectText(XRL.World.GameObject obj)
        {
            if (obj == null) return;
            try
            {
                string displayName = null;
                try { displayName = obj.GetDisplayName(); } catch { }
                if (!string.IsNullOrEmpty(displayName))
                {
                    try { TranslationEngine.Translate(displayName); } catch { }
                }
                XRL.World.Parts.Description desc = null;
                try { desc = obj.GetPart<XRL.World.Parts.Description>(); } catch { }
                if (desc != null)
                {
                    // Шорт и лонг сами переводятся Harmony-постфиксами Description_Patches.
                    try { string s = desc.Short; } catch { }
                }
            }
            catch { }
        }

        public static void TickZoneTextSweep(float budgetMs)
        {
            if (_zoneSweepQueue.Count == 0) return;
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int processed = 0;
            while (_zoneSweepQueue.Count > 0)
            {
                XRL.World.GameObject obj;
                try { obj = _zoneSweepQueue.Dequeue(); } catch { break; }
                SweepZoneObjectText(obj);
                processed++;
                if ((processed & 7) == 0 && sw.Elapsed.TotalMilliseconds >= budgetMs) break;
                if (processed >= 64) break;
            }
        }

        public static void ZoneActivatedPostfix()
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;

            long now = Environment.TickCount;
            if (IsReady && unchecked(now - _lastZoneSweepMs) >= 10000)
            {
                _lastZoneSweepMs = now;

                try
                {
                    var manager = XRL.World.ZoneManager.instance;
                    if (manager == null) return;

                    var books = manager.FindObjects(o => o != null && o.HasPart("MarkovBook"));
                    if (books == null) return;

                    for (int i = 0; i < books.Count; i++)
                    {
                        var part = books[i].GetPart<XRL.World.Parts.MarkovBook>();
                        if (part != null) MigrateBook(part);
                    }
                }
                catch (Exception ex)
                {
                    TranslationEngine.LogInfo("[RussianLocalization] Book title sweep failed: " + ex.Message);
                }
            }

            try { QueueCurrentZoneSweep(); } catch { }
        }

        public static void Patch()
        {
            try
            {
                Type gameText = typeof(XRL.GameText);
                var harmony = new Harmony("com.russianlocalization.markov");

                var paragraph = gameText.GetMethod("GenerateMarkovMessageParagraph",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                var sentence = gameText.GetMethod("GenerateMarkovMessageSentence",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                if (paragraph != null)
                {
                    harmony.Patch(paragraph, prefix: new HarmonyMethod(typeof(RussianMarkov).GetMethod("ParagraphPrefix")));
                }
                if (sentence != null)
                {
                    harmony.Patch(sentence, prefix: new HarmonyMethod(typeof(RussianMarkov).GetMethod("SentencePrefix")));
                }

                // Книги, заголовки, фрагменты и короткие фразы идут через XRL.MarkovChain.
                Type chain = typeof(XRL.MarkovChain);
                string[] chainMethods =
                {
                    "GenerateParagraph",
                    "GenerateSentence",
                    "GenerateShortSentence",
                    "GenerateTitle",
                    "GenerateFragment"
                };
                string[] chainPrefixes =
                {
                    "ChainParagraphPrefix",
                    "ChainSentencePrefix",
                    "ChainSentencePrefix",
                    "ChainTitlePrefix",
                    "ChainFragmentPrefix"
                };

                for (int i = 0; i < chainMethods.Length; i++)
                {
                    var target = chain.GetMethod(chainMethods[i],
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    if (target == null) continue;
                    harmony.Patch(target, prefix: new HarmonyMethod(typeof(RussianMarkov).GetMethod(chainPrefixes[i])));
                }

                // Миграция старых книг: при открытии перегенерируем английские страницы.
                try
                {
                    var readBook = typeof(XRL.World.Parts.MarkovBook).GetMethod("HandleEvent",
                        new[] { typeof(XRL.World.InventoryActionEvent) });
                    if (readBook != null)
                        harmony.Patch(readBook, prefix: new HarmonyMethod(typeof(RussianMarkov).GetMethod("ReadBookPrefix")));

                    var showBook = typeof(XRL.UI.BookUI).GetMethod("ShowBook", new Type[]
                    {
                        typeof(XRL.World.Parts.MarkovBook),
                        typeof(string),
                        typeof(Action<int>),
                        typeof(Action<int>)
                    });
                    if (showBook != null)
                    {
                        harmony.Patch(showBook, prefix: new HarmonyMethod(typeof(RussianMarkov).GetMethod("ShowBookPrefix")));
                    }

                    // Современный UI рисует книгу через RenderPage(MarkovBook, int).
                    var renderPage = typeof(XRL.UI.BookUI).GetMethod("RenderPage", new Type[]
                    {
                        typeof(XRL.World.Parts.MarkovBook),
                        typeof(int)
                    });
                    if (renderPage != null)
                    {
                        harmony.Patch(renderPage, prefix: new HarmonyMethod(typeof(RussianMarkov).GetMethod("ShowBookPrefix")));
                    }
                }
                catch (Exception exBook)
                {
                    TranslationEngine.LogError("[RussianLocalization] Book migration patch failed: " + exBook.Message);
                }

                // Разовый обход книг при смене зоны: названия на полках становятся русскими
                // без открытия каждой книги.
                try
                {
                    var zoneByObject = typeof(XRL.World.ZoneManager).GetMethod("SetActiveZone", new Type[] { typeof(XRL.World.Zone) });
                    if (zoneByObject != null)
                    {
                        harmony.Patch(zoneByObject, postfix: new HarmonyMethod(typeof(RussianMarkov).GetMethod("ZoneActivatedPostfix")));
                    }

                    var zoneById = typeof(XRL.World.ZoneManager).GetMethod("SetActiveZone", new Type[] { typeof(string) });
                    if (zoneById != null)
                    {
                        harmony.Patch(zoneById, postfix: new HarmonyMethod(typeof(RussianMarkov).GetMethod("ZoneActivatedPostfix")));
                    }
                }
                catch (Exception exZone)
                {
                    TranslationEngine.LogError("[RussianLocalization] Zone sweep patch failed: " + exZone.Message);
                }

                TranslationEngine.LogInfo("[RussianLocalization] Markov chain patch: " +
                                          string.Join(", ", chainMethods));
            }
            catch (Exception ex)
            {
                TranslationEngine.LogError("[RussianLocalization] Markov generator patch failed: " + ex);
            }
        }
    }

    /// <summary>
    /// Порционный обход текста зоны: не более ~1.5 мс на кадр, чтобы не давать фризов.
    /// Также раз в секунду проверяет активную зону на случай, если мод инициализировался
    /// уже после первой загрузки зоны.
    /// </summary>
    public class ZoneTextSweepRunner : UnityEngine.MonoBehaviour
    {
        private float _nextZoneCheck;

        private void Update()
        {
            try
            {
                if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
                if (UnityEngine.Time.unscaledTime >= _nextZoneCheck)
                {
                    _nextZoneCheck = UnityEngine.Time.unscaledTime + 1f;
                    if (RussianMarkov.ZoneSweepQueueCount == 0)
                        RussianMarkov.QueueCurrentZoneSweep();
                }
                RussianMarkov.TickZoneTextSweep(1.5f);
            }
            catch { }
        }
    }
}
