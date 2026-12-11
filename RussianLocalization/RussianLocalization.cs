using System;



using System.IO;



using System.Text;



using System.Collections.Generic;



using System.Collections.Concurrent;



using System.Reflection;



using HarmonyLib;



using Newtonsoft.Json;



using TMPro;



using UnityEngine;



using XRL;



using ConsoleLib.Console;







namespace RussianLocalization



{



    [HasModSensitiveStaticCache]



    public static class TranslationEngine



    {



        public static ConcurrentDictionary<string, string> staticDictionary = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);



        public static ConcurrentDictionary<string, string> wordDictionary = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);



        public static ConcurrentDictionary<string, string> translationCache = new ConcurrentDictionary<string, string>();



        public static List<string> sortedKeys = new List<string>();



        public static List<string> sortedWordKeys = new List<string>();



        public static List<KeyValuePair<System.Text.RegularExpressions.Regex, string>> patternDictionary = new List<KeyValuePair<System.Text.RegularExpressions.Regex, string>>();

        // 2026-12-04: параллельный списку шаблонов массив «обязательных» литералов.
        // Для шаблона вида "^You pass by ..." строка, где нет подстроки "You pass by",
        // физически не может совпасть — IndexOf в разы дешевле Regex.Match.
        // null означает «префильтр неприменим, вызываем Regex как раньше».
        private static readonly List<string> patternLiteralHints = new List<string>();

        private static bool patternTimeoutLogged;



        public static ConcurrentDictionary<string, string> normalizedKeyDictionary = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 2026-12-06: индекс ключей без разметки. Игра часто отдаёт книгу с &C-кодами
        // вместо {{C|...}} из XML (и наоборот), поэтому точный ключ не совпадает.
        public static ConcurrentDictionary<string, string> markuplessKeyDictionary = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Кэш переводов шаблонов имён (Naming.xml): "Banana Grove *Name*" -> "Банановая роща *Name*".
        public static ConcurrentDictionary<string, string> nameTemplateCache = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);



        public static Dictionary<string, Dictionary<string, string>> factionCases = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);



        public static object FileLock = new object();



        public static bool Initialized = false;



        // 2026-07-06 (v17): захватываем ID главного потока Unity при инициализации мода — нужно

        // проверить гипотезу, что после патча 1.0.5/211.45 XRL.UI.UITextSkin.SetText() стал

        // вызываться не только из главного потока (например, из воркера построения UI Toolkit),

        // и наш тяжёлый Translate() внутри Harmony-префикса небезопасен в этом контексте.

        public static int MainThreadId = -1;



        /// <summary>
        /// Флаг вкл/выкл перевода. Можно переключать хоткеем (F10).
        /// </summary>
        public static bool IsEnabled = true;

        public static void ToggleLocalization()
        {
            IsEnabled = !IsEnabled;
            string status = IsEnabled ? "Русификатор ВКЛЮЧЁН [F10]" : "Русификатор ОТКЛЮЧЁН [F10]";
            UnityEngine.Debug.Log("[RussianLocalization] " + status);
            try
            {
                RuntimeTranslator.TriggerRescan();
            }
            catch { }
            try
            {
                if (XRL.The.Game != null)
                {
                    XRL.Messages.MessageQueue.AddPlayerMessage("{{Y|" + status + "}}");
                }
                else
                {
                    XRL.UI.Popup.ShowBlock(status);
                }
            }
            catch
            {
                try { XRL.UI.Popup.ShowBlock(status); } catch { }
            }
        }

        /// <summary>
        /// Постоянное логирование всех игровых текстов ([RAW]/[RES] для проверки качества и выявления ошибок перевода).
        /// Включается автоматически ТОЛЬКО в локальной сборке (не из Steam Workshop).
        /// В Workshop по умолчанию выключено; включить можно файлом enable_text_logging.txt рядом с модом.
        /// </summary>
        public static bool EnableAllGameplayTextLogging = false;
        public static bool EnableReviewLogging { get => EnableAllGameplayTextLogging; set { } }

        public static void ToggleReviewLogging() { EnableAllGameplayTextLogging = !EnableAllGameplayTextLogging; }

        public static string CachedModPath = null;

        /// <summary>
        /// Регистрирует перевод названия книги, сгенерированного во время игры.
        /// Нужно, чтобы имя предмета в списках (полка, инвентарь) переводилось
        /// тем же путём, что и остальной текст.
        /// </summary>
        public static void RegisterRuntimeTitle(string english, string russian)
        {
            if (string.IsNullOrEmpty(english) || string.IsNullOrEmpty(russian)) return;
            if (string.Equals(english, russian, StringComparison.Ordinal)) return;
            translationCache[english] = russian;
        }



        // FIX B3 (2026-07-20): условный флаг файлового дебаг-логирования.

        // false (по умолчанию) — дебаг-файлы (popup_args_debug.txt, screenbuffer_text_debug.txt,

        // generate_tooltip_output.txt, screenbuffer_methods.txt, show_method_check.txt,

        // lambda_calls.txt) НЕ пишутся. true — поведение как раньше (для диагностики).

        // internal, а не private — флаг читается также из Look_Patch (отдельный класс).

        internal static readonly bool DebugFileLogging = false;

        // 2026-10-26: Умный легковесный лог ТОЛЬКО непереведённого геймплейного текста
        // (пишется в Documents\CavesOfQud_RU_Logs\untranslated_gameplay.txt без нагрузки на FPS)
        // 2026-12-04: в релизе выключено (каждый новый текст -> запись на диск + рост словаря).
        internal static bool EnableUntranslatedLogging = false;



        // FIX B1 (2026-07-20): методы Popup, чей string-результат — ВВОД ПОЛЬЗОВАТЕЛЯ

        // или служебное значение, а не отображаемый текст. На них postfix-перевод

        // __result не вешается (AskString — текст игрока, ShowColorPicker — код цвета).

        private static readonly System.Collections.Generic.HashSet<string> PopupPostfixSkipMethods =

            new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase)

            { "AskString", "AskStringAsync", "ShowColorPicker", "ShowColorPickerAsync" };



        // FIX B2 (2026-07-20): служебные параметры Popup-методов — ключи логики игры

        // (Commands/Hotkeys/CommandLine), их переводить НЕЛЬЗЯ. Переводим только

        // отображаемые тексты (Message, Title, Options и пр.).

        private static readonly System.Collections.Generic.HashSet<string> PopupServiceParamNames =

            new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase)

            { "Commands", "Hotkeys", "CommandLine" };



        // Имя файла лога с датой для записи в Documents

        public static string GameplayLogFileName => $"all_gameplay_texts_{DateTime.Now:dd_MM_yyyy}.txt";



        // 2026-07-06 (v19): диагностический флаг — пропускает весь блок regex-очистки внутри

        // Translate() (включая do/while со схлопыванием цветовых блоков через back-reference regex),

        // чтобы проверить гипотезу катастрофического backtracking как причины краша в торговле.

        // 2026-07-06 (v20): блок очистки НЕ был виноват (краш пережил его отключение) — возвращаем

        // обратно. Настоящий кандидат — рекурсия TranslateInternal без лимита глубины (см. выше).

        public const bool Translate_DIAG_SKIP_CLEANUP_REGEX = false;



        public static int disableWordReplacementCounter;



        public static bool EnableFileLogging = true;



        // Лимит кэша переводов. Сбрасываем только при превышении, не на каждом вызове.

        private const int TranslationCacheMaxEntries = 120000;

        // Сбрасываем кэш не чаще, чем раз в N мс, чтобы не нагружать GC.

        private static long lastCacheResetMs;

        private const long CacheResetIntervalMs = 30000;



        /// <summary>

        /// Периодически сбрасывает translationCache, чтобы избежать неограниченного роста.

        /// Использует Interlocked counter для дешёвой проверки на горячем пути.

        /// </summary>

        private static int cacheCallCounter;

        private static int memoryLogCounter;
        private static long lastMemoryLogMs;

        private static void MaybeResetTranslationCache()

        {

            int n = System.Threading.Interlocked.Increment(ref cacheCallCounter);

            // Проверяем размер и время только каждый 1024-й вызов.

            if ((n & 1023) != 0) return;

            if (translationCache.Count < TranslationCacheMaxEntries) return;

            // Environment.TickCount (int) переполняется через 24.8 дней; используем Interlocked для атомарного доступа.

            int nowMs = Environment.TickCount;

            int lastMs = (int)System.Threading.Interlocked.Read(ref lastCacheResetMs);

            if (lastMs != 0 && (uint)(nowMs - lastMs) < (uint)CacheResetIntervalMs) return;

            // Защита от гонки при сбросе: только один поток выполнит реальный сброс.

            if (System.Threading.Interlocked.CompareExchange(ref lastCacheResetMs, (long)nowMs, (long)lastMs) == (long)lastMs)

            {

                TrimTranslationCache();

                // Guard B (producedOutputs) НЕ чистим: он защищает уже выданные смешанные результаты
                // от повторного пословного прогона ("Steam Input" -> "Пар Ввод"). Множество ограничено
                // уникальными смешанными строками, поэтому неограниченного роста нет.

            }

        }



        /// <summary>
        /// 2026-12-04: вместо полного translationCache.Clear() (после которого весь UI
        /// пересчитывался заново и игра «висла») выкидываем только длинные процедурные
        /// строки — они уникальны и почти не переиспользуются. Если этого мало —
        /// освобождаем половину записей по хешу. Порядок и содержимое перевода не меняются.
        /// </summary>
        private static void TrimTranslationCache()
        {
            int before = translationCache.Count;
            int removed = 0;

            foreach (string key in translationCache.Keys)
            {
                if (key == null || key.Length <= 96) continue;
                string ignored;
                if (translationCache.TryRemove(key, out ignored)) removed++;
            }

            if (translationCache.Count >= TranslationCacheMaxEntries)
            {
                foreach (string key in translationCache.Keys)
                {
                    if (key == null || (key.GetHashCode() & 1) != 0) continue;
                    string ignored;
                    if (translationCache.TryRemove(key, out ignored)) removed++;
                }
            }

            LogInfo("[RussianLocalization] Translation cache trimmed: " + before + " -> " + translationCache.Count + " (removed " + removed + ").");
        }



        private static readonly System.Text.RegularExpressions.Regex RelationInterestRegex = new System.Text.RegularExpressions.Regex(@"^(?<subj>are|is)\s+interested\s+in\s+(?<verb>trading\s+secrets\s+about|sharing\s+secrets\s+about|learning\s+about|sharing\s+secrets\s+of|hearing\s+gossip\s+that\'s\s+about|hearing\s+gossip\s+about|the\s+resources\s+necessary\s+for\s+building\s+new\s+societies:)\s+(?<rest>.*)$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

        private static readonly System.Text.RegularExpressions.Regex RelationAlsoRegex = new System.Text.RegularExpressions.Regex(@"\.\s*They\'re\s+also\s+interested\s+in\s+(?<clause>.*)$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

        private static readonly System.Text.RegularExpressions.Regex RelationGossip1Regex = new System.Text.RegularExpressions.Regex(@"\.\s*They\'re\s+also\s+interested\s+in\s+(?:hearing\s+)?gossip\s+that\'s\s+about\s+them$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static readonly System.Text.RegularExpressions.Regex RelationGossip2Regex = new System.Text.RegularExpressions.Regex(@",\s*and\s+(?:hearing\s+)?gossip\s+that\'s\s+about\s+them$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static readonly System.Text.RegularExpressions.Regex RelationSultansRegex = new System.Text.RegularExpressions.Regex(@"\bsultans\s+they\s+admire\s+or\s+despise\b", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static readonly System.Text.RegularExpressions.Regex ColorWrapperRegex = new System.Text.RegularExpressions.Regex(@"^(?<pref><color=[^>]+>)(?<content>.*?)(?<suff></color>)$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static readonly System.Text.RegularExpressions.Regex ColorBlockRegex = new System.Text.RegularExpressions.Regex(@"(?<pref><color=[^>]+>)(?<content>.*?)(?<suff></color>)", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

        private static readonly System.Text.RegularExpressions.Regex ShadowRegex = new System.Text.RegularExpressions.Regex(@"(?<core>.+?)(?<deco>\s*(?:!|\.|\?)*\s*(?:\[?\d+(?:\s+vs\s+\d+)?\]?|\(unburnt\)|x\d+)(?:!|\.|\?)*)$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);



        private static readonly HashSet<string> InternalGameKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "BodyText", "DisplayName", "ConText", "LongDescription",
            "WoundLevel", "WoundLevel2", "Name",
            "PlainName", "ShortDescription",
            "RenderString", "RenderStringSimple", "DisplayNameShort",
            "DisplayNameLong", "DisplayNameStripped"
        };







        // Потокобезопасный сборщик непереведенных строк



        // Потокобезопасный сборщик непереведенных строк (без lock через ConcurrentDictionary)

        private static ConcurrentDictionary<string, byte> loggedStrings = new ConcurrentDictionary<string, byte>();







        // Потокобезопасный сборщик пословных автозамен (для отлова Франкенштейнов)

        private static ConcurrentDictionary<string, byte> loggedReplacements = new ConcurrentDictionary<string, byte>();







        // Потокобезопасный сборщик вообще всего игрового текста (и русского, и английского)

        // Оптимизация: используем ConcurrentDictionary вместо HashSet+lock, чтобы убрать contention на каждый вызов Translate.

        private static ConcurrentDictionary<string, byte> loggedAllTexts = new ConcurrentDictionary<string, byte>();

        // Дедупликация умного лога непереведённого геймплейного текста (в памяти, 0 дубликатов на диске)
        private static ConcurrentDictionary<string, byte> loggedUntranslatedTexts = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);



        // Runtime QA is deliberately diagnostic-only: it records defects for the

        // external audit and never changes the translated text or either dictionary.

        private static ConcurrentDictionary<string, byte> loggedTranslationDefects = new ConcurrentDictionary<string, byte>();



        private static readonly System.Text.RegularExpressions.Regex RuntimePlaceholderRegex =

            new System.Text.RegularExpressions.Regex(

                @"\{[A-Za-z0-9_]+(?::[a-z]+)?\}|\{\d+\}|%[0-9]+|%[A-Za-z_][A-Za-z0-9_]*",

                System.Text.RegularExpressions.RegexOptions.Compiled);



        // 2026-07-22 (Guard B — защита от двойного прогона): множество УЖЕ ВЫДАННЫХ нами

        // СМЕШАННЫХ переводов (кириллица + латиница). Игра иногда подаёт готовый перевод обратно

        // в Translate(); точного совпадения по ключу-ОРИГИНАЛУ нет (это результат, а не вход),

        // и пословный проход портит бренды/ключи внутри ("Steam Input"->"Пар Ввод",

        // "+Tab"->"+Вкладка"). Если строка на входе — наш прошлый результат, возвращаем её как есть.

        // Регистрируем ТОЛЬКО смешанные строки: чистый русский уже отсекается проверкой выше,

        // а составные имена предметов выходят чисто по-русски и сюда не попадают.

        private static ConcurrentDictionary<string, byte> producedOutputs = new ConcurrentDictionary<string, byte>();







        // 2026-07-30: класс символов ВНУТРИ тега исключает '<', иначе одиночный '<' съедается.

        // Панель способностей присылает хоткей разорванным по цветовым регионам:

        //   <color=#FFFFFFFF><</color><color=#98875FFF>6</color><color=#FFFFFFFF>></color>

        // Со старым @"<[^>]+>" подстрока "<</color>" целиком опознавалась как тег (потому что

        // [^>]+ поглощал "</color"), и '<' исчезал и из origStrip, и из карты цветов

        // ExtractColors. На экране выходило «Бурный рост 6>» вместо «Бурный рост <6>» —

        // 87 строк лога 30.07 (все способности: Sting, Toast, Telepathy, Deploy Turret...).

        // С @"<[^<>]+>" совпадение начинается со второго '<', и одиночный '<' остаётся текстом.

        //

        // 2026-08-04: та же болезнь в НЕразорванном виде. Когда панель присылает хоткей одним

        // блоком — "<color=#98875FFF><6></color>" — предыдущая правка не помогает: "<6>"

        // подходит под <[^<>]+> целиком и опознаётся как тег. Хоткей исчезал из origStrip, и

        // на экране оставалось «Бурный рост» без «<6>» (в логе 03.08 — 20 строк: Бурный рост,

        // Поджарить, Телепатия, Жалить, Установка турели, Луч замораживания, "<X> Photonic...",

        // "Some Ability Name <W>").

        // Негативный просмотр (?![A-Z0-9]>) исключает ОДИНОЧНЫЕ прописные буквы и цифры —

        // ими не бывает ни одного настоящего тега TextMeshPro. Разметочные "<b>", "<i>",

        // "<u>", "<s>" — строчные, под исключение не попадают и по-прежнему снимаются.

        private static readonly System.Text.RegularExpressions.Regex TagRegex = new System.Text.RegularExpressions.Regex(@"<(?![A-Z0-9]>)[^<>]+>");



        private static readonly System.Text.RegularExpressions.Regex ModernUIMenuRegex = new System.Text.RegularExpressions.Regex(@"^\[([^\]]+)\]\s*(.*)$");



        private static readonly System.Text.RegularExpressions.Regex InlineKeyRegex = 

            new System.Text.RegularExpressions.Regex(@"^<color=[^>]+>([^<]+)</color><color=[^>]+>(.*)</color>$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);



        private static readonly System.Text.RegularExpressions.Regex ColorBracketKeyRegex = 

            new System.Text.RegularExpressions.Regex(@"^<color=[^>]+>\[([^\]]+)\]</color>\s*(?:<color=[^>]+>)?(.*?)(?:</color>)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);



        private static readonly System.Text.RegularExpressions.Regex ParagraphSplitRegex = 

            new System.Text.RegularExpressions.Regex(@"(?:\r?\n)+(?:</?color(?:=#[0-9A-Fa-f]+)?>|\s+)*(?:\r?\n)+", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);



        private static readonly System.Text.RegularExpressions.Regex FactionSplitRegex = 

            new System.Text.RegularExpressions.Regex(@"(?=(?:</color>\s*)?<color=#[0-9A-Fa-f]+>[^<\r\n]+</color><color=#[0-9A-Fa-f]+>(?:[\s\r\n]|</color>\s*<color=#[0-9A-Fa-f]+>)*(?:are\s+interested|is\s+interested|don't\s+care|doesn't\s+care|despise|dislike|favor))|(?<=\.\s+)(?=[A-Za-z0-9_\- ']+?\s+(?:are\s+interested|is\s+interested|don't\s+care|doesn't\s+care|despise|dislike|favor))", System.Text.RegularExpressions.RegexOptions.IgnoreCase);







        public static string TryTranslateModernUI(string text, out bool success)

        {

            success = false;

            if (string.IsNullOrEmpty(text)) return text;



            string strippedForMatch = text.Contains("<color=") ? TagRegex.Replace(text, "") : text;



            // 0. Чистые хоткеи в скобках: [Esc], [Space], [PgUp] и т.д.

            // Восстанавливаем структуру цвета: [bracket-color]key-color[bracket-color]

            var pureHotkeyMatch = System.Text.RegularExpressions.Regex.Match(strippedForMatch, @"^\[([^\]]+)\]\s*$");

            if (pureHotkeyMatch.Success)

            {

                string rawKey = pureHotkeyMatch.Groups[1].Value.Trim();

                string key = MapCyrillicHotkeyToEnglish(rawKey);

                if (IsHotkey(key) && text.Contains("<color="))

                {

                    // Паттерн 3-сегментный: <color=C1>[</color><color=C2>key</color><color=C3>]</color>

                    // или 1-сегментный: <color=C>[key]</color>

                    var m3 = System.Text.RegularExpressions.Regex.Match(text,

                        @"^<color=(?<c1>[^>]+)>\[</color><color=(?<c2>[^>]+)>" + System.Text.RegularExpressions.Regex.Escape(rawKey) + @"</color><color=(?<c3>[^>]+)>\](?:</color>)?(?<trail>.*)$",

                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    if (m3.Success)

                    {

                        success = true;

                        string c1 = m3.Groups["c1"].Value;

                        string c2 = m3.Groups["c2"].Value;

                        string c3 = m3.Groups["c3"].Value;

                        string trail = m3.Groups["trail"].Value;

                        return "<color=" + c1 + ">[</color><color=" + c2 + ">" + key + "</color><color=" + c3 + ">]</color>" + trail;

                    }

                    // 1-сегментный

                    var m1 = System.Text.RegularExpressions.Regex.Match(text,

                        @"^<color=(?<c>[^>]+)>\[" + System.Text.RegularExpressions.Regex.Escape(rawKey) + @"\](?:</color>)?(?<trail>.*)$",

                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    if (m1.Success)

                    {

                        success = true;

                        return "<color=" + m1.Groups["c"].Value + ">[" + key + "]</color>" + m1.Groups["trail"].Value;

                    }

                    // Общий случай — доминантный цвет

                    success = true;

                    string dc = GetDominantColor(text);

                    if (dc != null) return "<color=" + dc + ">[" + key + "]</color>";

                    return "[" + key + "]";

                }

                if (IsHotkey(key))

                {

                    success = true;

                    return "[" + key + "]";

                }

            }



            // 0b. Хоткей + действие с цветами: реконструкция по сегментам

            if (text.Contains("<color="))

            {

                // Паттерн: <color=C1>[key]</color><color=C2> </color><color=C3>action</color>

                var hotkeyActionM = System.Text.RegularExpressions.Regex.Match(text,

                    @"^(?<pre><color=[^>]+>\[</color><color=[^>]+>[^\[]+?</color><color=[^>]+>\](?:</color>)?)(?<sp><color=[^>]+>\s*</color>)?(?<act><color=[^>]+>.+?</color>)(?<trail>.*)$",

                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

                if (hotkeyActionM.Success)

                {

                    string keySegment = hotkeyActionM.Groups["pre"].Value;

                    string spacerSeg = hotkeyActionM.Groups["sp"].Success ? hotkeyActionM.Groups["sp"].Value : "";

                    string actSegment = hotkeyActionM.Groups["act"].Value;

                    string trail = hotkeyActionM.Groups["trail"].Value;



                    string keyStripped = TagRegex.Replace(keySegment, "").Trim();

                    var keyM = System.Text.RegularExpressions.Regex.Match(keyStripped, @"^\[([^\]]+)\]$");

                    if (keyM.Success)

                    {

                        string rawKey = keyM.Groups[1].Value;

                        string key = MapCyrillicHotkeyToEnglish(rawKey);

                        if (IsHotkey(key))

                        {

                            string actionStripped = TagRegex.Replace(actSegment, "").Trim();

                            string translatedAction = TranslateTextStrict(actionStripped);
                            if (string.IsNullOrEmpty(translatedAction) || translatedAction == actionStripped)
                            {
                                translatedAction = Translate(actionStripped);
                            }

                            if ((translatedAction != actionStripped && !string.IsNullOrEmpty(translatedAction)) || key != rawKey)
                            {
                                success = true;

                                string finalAction = (translatedAction != actionStripped && !string.IsNullOrEmpty(translatedAction)) ? translatedAction : actionStripped;

                                string keySegmentMapped = ReplaceRawKeyInSegment(keySegment, rawKey, key);

                                string actColor = GetDominantColor(actSegment) ?? "#CFC041FF";
                                string actHighlighted = (key.Length == 1) ? HighlightHotkeyLetterHtml(finalAction, key[0], actColor, "#FFFFFFFF") : ("<color=" + actColor + ">" + finalAction + "</color>");

                                return keySegmentMapped + spacerSeg + actHighlighted + trail;

                            }

                        }

                    }

                }

            }



            // 1. Попытка перевода текста без тегов с последующим распределением цветов

            if (text.Contains("<color="))

            {

                string translatedStripped = TranslateTextStrict(strippedForMatch);

                if (translatedStripped != strippedForMatch && !string.IsNullOrEmpty(translatedStripped))

                {

                    // Хоткей в скобках + действие — пропускаем через ModernUIMenuRegex

                    var bracketM = ModernUIMenuRegex.Match(strippedForMatch);

                    if (bracketM.Success)

                    {

                        string rawKey = bracketM.Groups[1].Value;

                        string key = MapCyrillicHotkeyToEnglish(rawKey);

                        if (IsHotkey(key))

                        {

                            string translatedAction = bracketM.Groups[2].Value.Trim();

                            string translatedActionText = TranslateTextStrict(translatedAction);
                            if (string.IsNullOrEmpty(translatedActionText) || translatedActionText == translatedAction)
                            {
                                translatedActionText = Translate(translatedAction);
                            }

                            if ((translatedActionText != translatedAction && !string.IsNullOrEmpty(translatedActionText)) || key != rawKey)

                            {

                                success = true;

                                string finalAction = (translatedActionText != translatedAction && !string.IsNullOrEmpty(translatedActionText)) ? translatedActionText : translatedAction;

                                string actColor = "#CFC041FF";
                                string actHighlighted = (key.Length == 1) ? HighlightHotkeyLetterHtml(finalAction, key[0], actColor, "#FFFFFFFF") : ("<color=" + actColor + ">" + finalAction + "</color>");
                                return "<color=#FFFFFFFF>[" + key + "]</color> " + actHighlighted;
                            }

                        }

                    }



                    success = true;

                    return DistributeColors(text, translatedStripped);

                }

            }



            // 2. Безцветный хоткей + действие

            var bracketMatch = ModernUIMenuRegex.Match(strippedForMatch);

            if (bracketMatch.Success)

            {

                string rawKey = bracketMatch.Groups[1].Value;

                string key = MapCyrillicHotkeyToEnglish(rawKey);

                if (IsHotkey(key))

                {

                    string action = bracketMatch.Groups[2].Value.Trim();

                    string translatedAction = TranslateTextStrict(action);
                    if (string.IsNullOrEmpty(translatedAction) || translatedAction == action)
                    {
                        translatedAction = Translate(action);
                    }

                    if ((translatedAction != action && !string.IsNullOrEmpty(translatedAction)) || key != rawKey)

                    {

                        success = true;

                        string finalAction = (translatedAction != action && !string.IsNullOrEmpty(translatedAction)) ? translatedAction : action;

                        if (text.Contains("<color="))

                        {

                            string actColor = "#CFC041FF";
                            string actHighlighted = (key.Length == 1) ? HighlightHotkeyLetterHtml(finalAction, key[0], actColor, "#FFFFFFFF") : ("<color=" + actColor + ">" + finalAction + "</color>");
                            return "<color=#FFFFFFFF>[" + key + "]</color> " + actHighlighted;
                        }

                        return string.Format("[{0}] {1}", key, finalAction);

                    }

                }

            }



            return text;

        }



        private static string MapCyrillicHotkeyToEnglish(string key)

        {

            if (string.IsNullOrEmpty(key)) return key;

            if (key.Length == 1)

            {

                char ch = key[0];

                char mapped = MapCyrillicCharToEnglish(ch);

                if (mapped != ch) return mapped.ToString();

            }

            else

            {

                System.Text.StringBuilder sb = new System.Text.StringBuilder();

                foreach (char ch in key)

                {

                    sb.Append(MapCyrillicCharToEnglish(ch));

                }

                return sb.ToString();

            }

            return key;

        }



        private static char MapCyrillicCharToEnglish(char ch)

        {

            switch (ch)

            {

                case 'Й': return 'Q'; case 'й': return 'q';

                case 'Ц': return 'W'; case 'ц': return 'w';

                case 'У': return 'E'; case 'у': return 'e';

                case 'К': return 'R'; case 'к': return 'r';

                case 'Е': return 'T'; case 'е': return 't';

                case 'Н': return 'Y'; case 'н': return 'y';

                case 'Г': return 'U'; case 'г': return 'u';

                case 'Ш': return 'I'; case 'ш': return 'i';

                case 'Щ': return 'O'; case 'щ': return 'o';

                case 'З': return 'P'; case 'з': return 'p';

                case 'Х': return '['; case 'х': return '[';

                case 'Ъ': return ']'; case 'ъ': return ']';

                case 'Ф': return 'A'; case 'ф': return 'a';

                case 'Ы': return 'S'; case 'ы': return 's';

                case 'В': return 'D'; case 'в': return 'd';

                case 'А': return 'F'; case 'а': return 'f';

                case 'П': return 'G'; case 'п': return 'g';

                case 'Р': return 'H'; case 'р': return 'h';

                case 'О': return 'J'; case 'о': return 'j';

                case 'Л': return 'K'; case 'л': return 'k';

                case 'Д': return 'L'; case 'д': return 'l';

                case 'Ж': return ';'; case 'ж': return ';';

                case 'Э': return '\''; case 'э': return '\'';

                case 'Я': return 'Z'; case 'я': return 'z';

                case 'Ч': return 'X'; case 'ч': return 'x';

                case 'С': return 'C'; case 'с': return 'c';

                case 'М': return 'V'; case 'м': return 'v';

                case 'И': return 'B'; case 'и': return 'b';

                case 'Т': return 'N'; case 'т': return 'n';

                case 'Ь': return 'M'; case 'ь': return 'm';

                case 'Б': return ','; case 'б': return ',';

                case 'Ю': return '.'; case 'ю': return '.';

                default: return ch;

            }

        }



        private static string ReplaceRawKeyInSegment(string segment, string rawKey, string mappedKey)

        {

            int openBrac = segment.IndexOf('[');

            int closeBrac = segment.LastIndexOf(']');

            if (openBrac >= 0 && closeBrac > openBrac)

            {

                string before = segment.Substring(0, openBrac + 1);

                string after = segment.Substring(closeBrac);

                string middle = segment.Substring(openBrac + 1, closeBrac - openBrac - 1);

                string middleStripped = TagRegex.Replace(middle, "").Trim();

                if (middleStripped == rawKey)

                {

                    string middleMapped = middle.Replace(rawKey, mappedKey);

                    return before + middleMapped + after;

                }

            }

            return segment.Replace(rawKey, mappedKey);

        }



        private static string GetDominantColor(string textWithTags)

        {

            var colors = ExtractColors(textWithTags);

            if (colors.Count == 0) return null;

            var counts = new Dictionary<string, int>();

            foreach (var c in colors)

            {

                if (c == null) continue;

                if (counts.ContainsKey(c)) counts[c]++;

                else counts[c] = 1;

            }

            string best = null; int max = 0;

            foreach (var kvp in counts) { if (kvp.Value > max) { max = kvp.Value; best = kvp.Key; } }

            return best;

        }



        private static bool IsHotkey(string key)

        {

            if (string.IsNullOrEmpty(key)) return false;

            if (key.Length <= 5) return true;

            string lk = key.ToLower();

            if (lk == "space" || lk == "enter" || lk == "tab" || lk == "esc" || lk == "escape" || 

                lk == "backspace" || lk == "delete" || lk == "insert" || lk == "home" || lk == "end" || 

                lk == "pageup" || lk == "pagedown" || lk == "pgup" || lk == "pgdn" || 

                lk == "up" || lk == "down" || lk == "left" || lk == "right")

            {

                return true;

            }

            if (lk.StartsWith("ctrl") || lk.StartsWith("shift") || lk.StartsWith("alt") || 

                lk.StartsWith("num") || lk.StartsWith("mouse"))

            {

                return true;

            }

            return false;

        }



        private static int CountSubstring(string text, string sub)

        {

            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(sub)) return 0;

            int count = 0;

            int index = 0;

            while ((index = text.IndexOf(sub, index, StringComparison.OrdinalIgnoreCase)) != -1)

            {

                count++;

                index += sub.Length;

            }

            return count;

        }



        public static void LogInfo(string msg)

        {

            try

            {

                UnityEngine.Debug.Log(msg);

            }

            catch

            {

                // Console.WriteLine("[INFO] " + msg);

            }

        }



        public static void LogError(string msg)

        {

            try

            {

                UnityEngine.Debug.LogError(msg);

            }

            catch

            {

                // Console.WriteLine("[ERROR] " + msg);

            }

        }



        static TranslationEngine()

        {

            try

            {

                Initialize();

            }

            catch (Exception ex)

            {

                LogError("[RussianLocalization] Static constructor initialization failed: " + ex.ToString());

            }

        }



        // ============================================================

        // ЗАЩИТА ОТ ДВОЙНОЙ УСТАНОВКИ (2026-08-03)

        // ============================================================

        // Игроки ставят мод и подпиской в Workshop, и ручной копией в

        // CavesOfQud\Mods\RussianLocalization. Обе копии — РАЗНЫЕ СБОРКИ, поэтому

        // статик-флаг Initialized их не связывает: у каждой свой экземпляр. В логе

        // это выглядит так (Player.log игрока, 2026-08-02):

        //   INFO - Enabled mods: Русификатор 1.0.4 by memasevich, Русификатор 1.0.4 by memasevich

        //   ...десятки CS0436 (MorphCase/FormsEntry конфликтуют с 3728849656.dll)

        //   ...вся инициализация дважды, потом у второй копии Popup=0, ScreenBuffer=0

        // Двойной патч TextElement.text и два RuntimeTranslator прогоняют каждую строку

        // через перевод дважды — игра не доходит до главного меню.

        //

        // ОПОЗНАНИЕ ПО ТИПУ, А НЕ ПО ID. В manifest.json нет поля ID, а папки у копий

        // разные ("RussianLocalization" против "3728849656") — по ID их не сматчить.

        // Признак «это копия того же мода» — сборка определяет наш собственный тип.

        //

        // ИНВАРИАНТ: обе копии не отключаются НИКОГДА. При любой ошибке разбора копия

        // считает победителем себя. Отказ в сторону «работают обе» — это сегодняшнее

        // поведение: плохое, но известное. Отказ в сторону «не работает ни одна» дал бы

        // полностью английскую игру без всяких объяснений, что заметно хуже.

        private const string TranslationEngineTypeName = "RussianLocalization.TranslationEngine";



        // Слот в AppDomain — общая память процесса, видна обеим сборкам без общего типа.

        // Страховка второго уровня: если разбор через ModManager не сработает, деградируем

        // до «первый выиграл». ИМЯ СЛОТА МЕНЯТЬ НЕЛЬЗЯ — иначе разные версии мода перестанут

        // видеть друг друга.

        private const string ActiveInstanceSlot = "RussianLocalization.ActiveInstance";



        /// <summary>Сообщение о дубликате для показа игроку; заполняет ТОЛЬКО копия-победитель.</summary>

        private static string _duplicateInstallMessage;

        private static bool _duplicateInstallMessageShown;



        /// <summary>

        /// Возвращает true, если эта копия должна отключиться: рядом работает другая,

        /// более приоритетная. Заодно заполняет _duplicateInstallMessage у победителя.

        /// </summary>

        private static bool ShouldYieldToAnotherInstall()

        {

            System.Reflection.Assembly selfAssembly = typeof(TranslationEngine).Assembly;



            try

            {

                // 1. Собираем все активные моды, чья сборка определяет наш тип.

                var copies = new List<ModInfo>();

                foreach (var mod in ModManager.ActiveMods)

                {

                    if (mod == null || mod.Assembly == null) continue;

                    System.Type t = null;

                    try { t = mod.Assembly.GetType(TranslationEngineTypeName, false); } catch { }

                    if (t != null) copies.Add(mod);

                }



                if (copies.Count <= 1)

                {

                    // Единственная копия — обычный случай. Маркер всё равно ставим:

                    // он нужен, если ВТОРАЯ копия не сможет разобрать ModManager.

                    try { System.AppDomain.CurrentDomain.SetData(ActiveInstanceSlot, selfAssembly.FullName); } catch { }

                    return false;

                }



                // 2. Победитель: старшая версия -> Steam-источник -> первый путь по ordinal.

                // Правило детерминированное, поэтому каждая копия приходит к одному и тому

                // же выводу независимо, и порядок загрузки ни на что не влияет.

                ModInfo winner = null;

                foreach (var mod in copies)

                {

                    if (winner == null) { winner = mod; continue; }

                    if (ComparePriority(mod, winner) > 0) winner = mod;

                }



                bool iAmWinner = winner != null && ReferenceEquals(winner.Assembly, selfAssembly);



                if (iAmWinner)

                {

                    _duplicateInstallMessage = BuildDuplicateInstallMessage(winner, copies);

                    LogError("[RussianLocalization] Мод установлен дважды. Активна копия: " +

                             DescribeCopy(winner) + ". Остальные отключены.");

                    try { System.AppDomain.CurrentDomain.SetData(ActiveInstanceSlot, selfAssembly.FullName); } catch { }

                    return false;

                }



                LogError("[RussianLocalization] Обнаружена более приоритетная копия мода (" +

                         DescribeCopy(winner) + ") — эта копия (" +

                         DescribeCopy(ModManager.GetMod(selfAssembly)) +

                         ") отключается, чтобы не патчить игру дважды.");

                return true;

            }

            catch (Exception ex)

            {

                // Разбор через ModManager не удался — падаем на маркер в AppDomain.

                LogError("[RussianLocalization] Проверка двойной установки через ModManager не удалась (" +

                         ex.Message + "), переключаюсь на маркер AppDomain.");

                try

                {

                    object marker = System.AppDomain.CurrentDomain.GetData(ActiveInstanceSlot);

                    string owner = marker as string;

                    if (!string.IsNullOrEmpty(owner))

                    {

                        // Свой собственный маркер — это переинициализация нас же

                        // (Qud умеет перезапускать мод без перезапуска игры), не отключаемся.

                        if (string.Equals(owner, selfAssembly.FullName, StringComparison.Ordinal)) return false;

                        LogError("[RussianLocalization] Мод уже активен в сборке " + owner +

                                 " — эта копия отключается.");

                        return true;

                    }

                    System.AppDomain.CurrentDomain.SetData(ActiveInstanceSlot, selfAssembly.FullName);

                }

                catch { }

                return false;

            }

        }



        /// <summary>

        /// Страховка третьего уровня, на самом патчинге. 0Harmony.dll грузится из Managed

        /// один раз, поэтому его реестр патчей — общее состояние обеих копий мода: если

        /// наш Harmony ID уже кем-то занят, патчит не первый экземпляр и вставать поверх

        /// нельзя. Спасает, даже когда оба предыдущих уровня почему-то не сработали.

        /// </summary>

        private static bool AnotherInstallAlreadyPatched(string harmonyId, string what)

        {

            try

            {

                if (!Harmony.HasAnyPatches(harmonyId)) return false;

                UnityEngine.Debug.LogWarning("[RussianLocalization] " + what + ": патчи под ID " + harmonyId +

                    " уже установлены другой копией мода — пропускаем, чтобы не патчить дважды.");

                return true;

            }

            catch { return false; }

        }



        /// <summary>Больше нуля — приоритетнее. Версия, затем Steam-источник, затем путь.</summary>

        private static int ComparePriority(ModInfo a, ModInfo b)

        {

            // ModManifest.Version — это XRL.Version, и она СТРУКТУРА (проверено рефлексией

            // по Assembly-CSharp: IsValueType = true). Отсюда два следствия:

            //

            // 1. Сравнивать её с null бессмысленно — значение есть всегда, по умолчанию 0.0.0.0.

            //    «Версия неизвестна» выражается только через Manifest == null (сам манифест —

            //    ссылочный тип).

            // 2. Присваивать ей null НЕЛЬЗЯ ВООБЩЕ, даже просто "XRL.Version v = null;". Это

            //    компилируется через implicit-оператор из System.Version, то есть в

            //    op_Implicit(null) -> XRL.Version..ctor((System.Version)null), а тот кидает

            //    NullReferenceException. Первая редакция этого метода падала так на КАЖДОМ

            //    вызове; поймано офлайн-тестом ComparePriority на подставных ModInfo.

            bool hasA = a != null && a.Manifest != null;

            bool hasB = b != null && b.Manifest != null;

            if (hasA != hasB) return hasA ? 1 : -1;

            if (hasA)

            {

                int byVersion = a.Manifest.Version.CompareTo(b.Manifest.Version);

                if (byVersion != 0) return byVersion;

            }



            // Одинаковая версия в обеих папках — самый вероятный случай (подписался,

            // не удалив ручную установку). Workshop-копия каноничнее забытой ручной.

            bool sa = a != null && a.Source == ModSource.Steam;

            bool sb = b != null && b.Source == ModSource.Steam;

            if (sa != sb) return sa ? 1 : -1;



            string pa = a != null ? (a.Path ?? "") : "";

            string pb = b != null ? (b.Path ?? "") : "";

            return -string.Compare(pa, pb, StringComparison.Ordinal);

        }



        private static string DescribeCopy(ModInfo mod)

        {

            if (mod == null) return "неизвестная копия";

            // Version — структура, сравнивать её с null нельзя (см. ComparePriority):

            // признак «версия неизвестна» — это отсутствие самого манифеста.

            string version = mod.Manifest != null

                ? mod.Manifest.Version.ToString() : "версия неизвестна";

            return (mod.Path ?? "путь неизвестен") + " (" + version + ", " + mod.Source + ")";

        }



        private static string BuildDuplicateInstallMessage(ModInfo winner, List<ModInfo> copies)

        {

            var sb = new StringBuilder();

            sb.Append("{{R|Русификатор установлен дважды.}}\n\n");

            sb.Append("{{G|Активна:}}   ").Append(DescribeCopy(winner)).Append('\n');

            foreach (var mod in copies)

            {

                if (mod == null || ReferenceEquals(mod, winner)) continue;

                sb.Append("{{K|Отключена:}} ").Append(DescribeCopy(mod)).Append('\n');

            }

            sb.Append("\nУдалите лишнюю папку и перезапустите игру.");

            return sb.ToString();

        }



        /// <summary>

        /// Показывает окно о двойной установке — один раз за сессию. Зовётся из

        /// [CallAfterGameLoaded] (см. DuplicateInstallNotice): из статического

        /// конструктора Popup.Show звать нельзя, UI на той стадии ещё не живой —

        /// именно там игра и висла при двойной установке.

        /// </summary>

        public static void ShowDuplicateInstallNoticeOnce()

        {

            if (_duplicateInstallMessageShown) return;

            if (string.IsNullOrEmpty(_duplicateInstallMessage)) return;

            _duplicateInstallMessageShown = true;

            try { XRL.UI.Popup.Show(_duplicateInstallMessage); }

            catch (Exception ex)

            {

                LogError("[RussianLocalization] Не удалось показать окно о двойной установке: " + ex.Message);

            }

        }



                /// <summary>
        /// Ленивая инициализация словарей. Гарантирует загрузку словарей при первом обращении к переводу,
        /// если статический конструктор TranslationEngine отработал до полной инициализации ModManager.Mods.
        /// </summary>
        public static void EnsureInitialized()
        {
            if (Initialized) return;
            lock (FileLock)
            {
                if (Initialized) return;
                try
                {
                    Initialize();
                }
                catch (Exception ex)
                {
                    LogError("[RussianLocalization] EnsureInitialized exception: " + ex);
                }
            }
        }

        public static void Initialize()

        {

            lock (FileLock)



            {



                if (Initialized) return;







                try



                {



                    // Проверяем ДО загрузки словарей: у проигравшей копии это экономит

                    // ~10 секунд и вторые 165807 фраз + 49044 формы в памяти.

                    if (ShouldYieldToAnotherInstall())

                    {

                        IsEnabled = false;

                        return;

                    }



                    string modPath = GetModPath();



                    if (string.IsNullOrEmpty(modPath)) return;







                    // 1. Загрузка основного словаря фраз



                    string dictPath = Path.Combine(modPath, "dictionary.json");



                    if (File.Exists(dictPath))



                    {



                        string jsonText = File.ReadAllText(dictPath, Encoding.UTF8);



                        var dict = JsonConvert.DeserializeObject<Dictionary<string, string>>(jsonText);



                        if (dict != null)



                        {



                            staticDictionary.Clear();



                            foreach (var kvp in dict)



                            {



                                if (kvp.Key == null) continue;



                                string normKey = kvp.Key.Replace('\u00A0', ' ')



                                                        .Replace('\u2007', ' ')



                                                        .Replace('\u200B', ' ')



                                                        .Replace('\u202F', ' ')



                                                        .Trim();



                                if (!string.IsNullOrEmpty(normKey))



                                {



                                    // Фильтр безопасности: в основном словаре отбрасываем 1-2 буквенные записи,

                                    // которые НЕ являются игровыми сокращениями (HP, MP, SP, и т.д.).

                                    // Опасные 1-2 буквенные слова: 'St', 'To', 'Me', 'in', 'on' — ломают длинные строки

                                    // при разбиении движком на подстроки (например 'together' -> 'toвзятьher' из-за

                                    // записи 'et'->'взять' в word_dictionary, что было исправлено в коммите 080bf99).

                                    string trimmedKey = normKey.Trim();

                                    if (trimmedKey.Length > 0 && trimmedKey.Length <= 2 &&

                                        System.Text.RegularExpressions.Regex.IsMatch(trimmedKey, @"^[A-Za-z]+$") &&

                                        !IsGameAbbreviation(trimmedKey))

                                    {

                                        // Слишком короткое английское слово (не сокращение) — опасно.

                                        continue;

                                    }



                                    // 2026-07-23 (Guard C — «схлопнутые» записи словаря): если длинному ключу

                                    // (>= 150 символов без тегов — описание/проза) соответствует значение,

                                    // короче него в 4+ раза, запись отравлена при сборке словаря (кейс

                                    // 23.07: описание hyena tribeskin, 397 симв. -> "{{W|[t]}} {{y|цель}}}" —

                                    // целиковое совпадение детерминированно заменяло ВЕСЬ длинный текст

                                    // мусором из чужой строки меню). Такие записи пропускаем и пишем в

                                    // dict_suspicious.txt (Documents\CavesOfQud_RU_Logs) на вычистку словаря.

                                    if (normKey.Length >= 150 && kvp.Value != null)

                                    {

                                        string guardStrippedKey = TagRegex.Replace(normKey, "");

                                        string guardStrippedVal = TagRegex.Replace(kvp.Value.Trim(), "");

                                        if (guardStrippedKey.Length >= 150 && guardStrippedVal.Length * 4 < guardStrippedKey.Length)

                                        {

                                            LogSuspiciousDictionaryEntry(normKey, kvp.Value, "collapsed");

                                            continue;

                                        }

                                    }



                                    string valToStore = kvp.Value.IndexOf("&#xA;", StringComparison.Ordinal) >= 0 ? kvp.Value.Replace("&#xA;", "\n") : kvp.Value;
                                    staticDictionary[normKey] = valToStore;
                                    if (normKey.IndexOf("&#xA;", StringComparison.Ordinal) >= 0)
                                    {
                                        string normKeyClean = normKey.Replace("&#xA;", "\n");
                                        staticDictionary[normKeyClean] = valToStore;
                                    }



                                    // Индекс без разметки/цветовых кодов: игра иногда отдаёт
                                    // страницу с &C вместо {{C|...}}, из-за чего точный ключ не совпадает.
                                    if (normKey.IndexOf("{{", StringComparison.Ordinal) >= 0 || normKey.IndexOf('&') >= 0)
                                    {
                                        string mp = MarkuplessNormalize(normKey);
                                        if (!string.IsNullOrEmpty(mp))
                                        {
                                            if (!markuplessKeyDictionary.TryGetValue(mp, out string existingMp) || existingMp.Length < normKey.Length)
                                            {
                                                markuplessKeyDictionary[mp] = normKey;
                                            }
                                        }
                                    }

                                    string sn = SuperNormalize(normKey);



                                    if (!string.IsNullOrEmpty(sn))



                                    {



                                         if (!normalizedKeyDictionary.TryGetValue(sn, out string existingKey))

                                         {

                                             normalizedKeyDictionary[sn] = normKey;

                                         }

                                         else

                                         {

                                             int existingPenalty = existingKey.Length - sn.Length;

                                             int newPenalty = normKey.Length - sn.Length;

                                             if (newPenalty < existingPenalty)

                                             {

                                                 normalizedKeyDictionary[sn] = normKey;

                                             }

                                             // (индекс без разметки строится ниже, для всех ключей)

                                         }



                                    }



                                }



                            }







                            sortedKeys.Clear();



                            sortedKeys.AddRange(staticDictionary.Keys);



                            sortedKeys.Sort((x, y) => y.Length.CompareTo(x.Length));



                        }



                    }







                    // 2. Загрузка пословного словаря



                    string wordDictPath = Path.Combine(modPath, "word_dictionary.json");



                    if (File.Exists(wordDictPath))



                    {



                        string wordJsonText = File.ReadAllText(wordDictPath, Encoding.UTF8);



                        var wordDict = JsonConvert.DeserializeObject<Dictionary<string, string>>(wordJsonText);



                        if (wordDict != null)



                        {



                            wordDictionary.Clear();



                            foreach (var kvp in wordDict)



                            {



                                if (kvp.Key == null) continue;



                                // Фильтр безопасности: блокируем 1-буквенные английские слова (не сокращения).

                                // 2-буквенные слова (in, to, at, of, is, by, as, on, be, it) разрешены,

                                // так как TryWordReplacement ходит только по целым словам (split по пробелам),

                                // а не по подстрокам — 'together' не станет 'toвзятьher'.

                                string rawKey = kvp.Key;

                                string trimmedKey = rawKey.Trim();



                                if (trimmedKey.Length == 1 &&
                                    System.Text.RegularExpressions.Regex.IsMatch(trimmedKey, @"^[A-Za-z]+$") &&
                                    !IsGameAbbreviation(trimmedKey) &&
                                    !(string.IsNullOrEmpty(kvp.Value) && trimmedKey.Equals("a", StringComparison.OrdinalIgnoreCase)))
                                {
                                    // Слишком короткое английское слово (не сокращение) — опасно, пропускаем.
                                    // Единственное исключение — артикль "a" с ПУСТЫМ переводом («выбросить
                                    // артикль»). Именно "a", а не любой пустой ключ: "I" -> "" тихо съел бы
                                    // местоимение. Одиночные буквы-тайлы защищены раньше, в TranslateText.
                                    continue;
                                }



                                string normKey = rawKey.Replace('\u00A0', ' ')



                                                        .Replace('\u2007', ' ')



                                                        .Replace('\u200B', ' ')



                                                        .Replace('\u202F', ' ')



                                                        .Trim();



                                if (!string.IsNullOrEmpty(normKey))

                                {

                                    // wordDictionary использует OrdinalIgnoreCase, поэтому

                                    // старый словарь содержит много вариантов одного ключа

                                    // только с разным регистром (например, lower-case

                                    // перевод и устаревший English Title Case). Обычная запись

                                    // через индексатор оставляла последнее значение и могла

                                    // заменить русский перевод английским. Сохраняем русский

                                    // вариант, если новый кандидат явно хуже по языку; пары,

                                    // где оба значения русские, оставляем в исходном порядке.

                                    string existingValue;

                                    if (!wordDictionary.TryGetValue(normKey, out existingValue) ||

                                        IsHigherQualityWordTranslation(kvp.Value, existingValue))

                                    {

                                        wordDictionary[normKey] = kvp.Value;

                                    }

                                }



                            }







                            sortedWordKeys.Clear();



                            sortedWordKeys.AddRange(wordDictionary.Keys);



                            sortedWordKeys.Sort((x, y) => y.Length.CompareTo(x.Length));



                        }



                    }







                    // 3. Загрузка словаря паттернов (регулярных выражений)



                    string patternDictPath = Path.Combine(modPath, "pattern_dictionary.json");



                    if (File.Exists(patternDictPath))



                    {



                        string patternJsonText = File.ReadAllText(patternDictPath, Encoding.UTF8);



                        var patternObj = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(patternJsonText);



                        if (patternObj != null)



                        {



                            patternDictionary.Clear();



                            // Сначала собираем все валидные паттерны

                            var tempList = new List<KeyValuePair<System.Text.RegularExpressions.Regex, string>>();

                            foreach (var property in patternObj.Properties())



                            {



                                string patternKey = property.Name;



                                string patternValue = property.Value.ToString();



                                if (string.IsNullOrEmpty(patternKey)) continue;



                                try



                                {



                                    // 2026-12-04: без RegexOptions.Compiled. 7365 скомпилированных
                                    // выражений = ~78 МБ managed и ~15 с JIT при первом использовании
                                    // (замерено на .NET 7), на Mono в Unity — ещё хуже. Интерпретируемые
                                    // regex на этих шаблонах сканируются с той же скоростью.
                                    var regex = new System.Text.RegularExpressions.Regex(patternKey, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));



                                    tempList.Add(new KeyValuePair<System.Text.RegularExpressions.Regex, string>(regex, patternValue));



                                }



                                catch (Exception regexEx)



                                {



                                    LogError("[RussianLocalization] Failed to compile pattern regex '" + patternKey + "': " + regexEx.Message);



                                }



                            }



                            // 3b. Подмешиваем отдельный слой морфологических контекстов.

                            // Этот файл содержит правила для падежных маркеров {{case:...}},

                            // но раньше он существовал только как необязательный артефакт и

                            // runtime его не читал. Загружаем его в тот же список, чтобы

                            // готовые контекстные шаблоны реально участвовали в переводе.

                            string morphologyPatternPath = Path.Combine(modPath, "morphology_patterns.json");

                            if (File.Exists(morphologyPatternPath))

                            {

                                try

                                {

                                    string morphologyPatternJson = File.ReadAllText(morphologyPatternPath, Encoding.UTF8);

                                    var morphologyPatternObj = Newtonsoft.Json.Linq.JObject.Parse(morphologyPatternJson);

                                    int morphologyPatternCount = 0;

                                    foreach (var property in morphologyPatternObj.Properties())

                                    {

                                        morphologyPatternCount++;

                                        string patternKey = property.Name;

                                        string patternValue = property.Value.ToString();

                                        if (string.IsNullOrEmpty(patternKey)) continue;

                                        try

                                        {

                                            var regex = new System.Text.RegularExpressions.Regex(

                                                patternKey,

                                                System.Text.RegularExpressions.RegexOptions.IgnoreCase |

                                                System.Text.RegularExpressions.RegexOptions.CultureInvariant,

                                                TimeSpan.FromMilliseconds(200));

                                            tempList.Add(new KeyValuePair<System.Text.RegularExpressions.Regex, string>(

                                                regex, patternValue));

                                        }

                                        catch (Exception regexEx)

                                        {

                                            LogError("[RussianLocalization] Failed to compile morphology pattern regex '" +

                                                patternKey + "': " + regexEx.Message);

                                        }

                                    }

                                    LogInfo("[RussianLocalization] Loaded " + morphologyPatternCount +

                                        " morphology context patterns.");

                                }

                                catch (Exception morphPatternEx)

                                {

                                    LogError("[RussianLocalization] Failed to load morphology_patterns.json: " +

                                        morphPatternEx.Message);

                                }

                            }



                            // Сортируем по убыванию длины regex-строки: более специфичные паттерны

                            // (например, "You take the (?<item>.+?)$") проверяются раньше общих

                            // (например, "You pass by (?<item>.+?)$"). Это важно, потому что при матче

                            // строки "You take the bronze sword." оба паттерна матчатся — побеждает

                            // более длинный, что даёт правильный перевод.

                                                        tempList.Sort((a, b) => {

                                string strA = a.Key.ToString();

                                string strB = b.Key.ToString();

                                string cleanA = System.Text.RegularExpressions.Regex.Replace(strA, @"\(\?<[a-zA-Z0-9_]+>", "(");

                                string cleanB = System.Text.RegularExpressions.Regex.Replace(strB, @"\(\?<[a-zA-Z0-9_]+>", "(");

                                int lenA = cleanA.Length;

                                int lenB = cleanB.Length;

                                int comp = lenB.CompareTo(lenA);

                                if (comp != 0) return comp;

                                int groupsA = a.Key.GetGroupNames().Length;

                                int groupsB = b.Key.GetGroupNames().Length;

                                return groupsA.CompareTo(groupsB);

                            });



                            foreach (var kv in tempList)

                            {

                                patternDictionary.Add(kv);

                            }




                            BuildPatternLiteralHints();



                        }

                    }



                    // 4. Загрузка склонений фракций

                    string factionCasesPath = Path.Combine(modPath, "faction_cases.json");

                    if (File.Exists(factionCasesPath))

                    {

                        try

                        {

                            string factionJsonText = File.ReadAllText(factionCasesPath, Encoding.UTF8);

                            var loadedCases = JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, string>>>(factionJsonText);

                            if (loadedCases != null)

                            {

                                factionCases.Clear();

                                foreach (var kvp in loadedCases)

                                {

                                    if (!string.IsNullOrEmpty(kvp.Key))

                                    {

                                        factionCases[kvp.Key] = kvp.Value;

                                    }

                                }

                            }

                        }

                        catch (Exception ex)

                        {

                            LogError("[RussianLocalization] Failed to load faction_cases.json: " + ex.Message);

                        }

                    }

                    try

                    {

                        MorphologyService.Initialize(modPath);

                    }

                    catch (Exception ex)

                    {

                        LogError("[RussianLocalization] Failed to initialize MorphologyService: " + ex.Message);

                    }



                    Initialized = true;

                    MainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;

                    translationCache.Clear();

                    CachedModPath = modPath;

                    LogInfo("[RussianLocalization] Mod path: " + modPath);

                    ApplyTextLoggingPreference(modPath);

                    // 2026-12-04: русская марковская цепь для процедурных книг/надписей.
                    // Патч ставится сразу, корпус грузится в фоне.
                    try
                    {
                        RussianMarkov.Patch();
                        RussianMarkov.StartLoad();
                    }
                    catch (Exception exMarkov)
                    {
                        LogError("[RussianLocalization] Markov init failed: " + exMarkov.Message);
                    }

                    BuildTemplateDictionary();

                    // 2026-12-11: DLC-строки лежат отдельно и подключаются только при наличии
                    // Diaspora. Без DLC основной словарь остаётся базовым и ничего не ломает.
                    try
                    {
                        if (DiasporaSupport.HasDiaspora())
                        {
                            string dlcDictPath = Path.Combine(modPath, "dlc_dictionary.json");
                            if (File.Exists(dlcDictPath))
                            {
                                var dlcDict = JsonConvert.DeserializeObject<Dictionary<string, string>>(
                                    File.ReadAllText(dlcDictPath, Encoding.UTF8));
                                if (dlcDict != null)
                                {
                                    int n = 0;
                                    foreach (var kv in dlcDict)
                                    {
                                        if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                                        staticDictionary[kv.Key.Trim()] = kv.Value;
                                        n++;
                                    }
                                    // DLC-слова и паттерны — тоже только при Diaspora.
                                    string dlcWordPath = Path.Combine(modPath, "dlc_word_dictionary.json");
                                    if (File.Exists(dlcWordPath))
                                    {
                                        var dw = JsonConvert.DeserializeObject<Dictionary<string, string>>(
                                            File.ReadAllText(dlcWordPath, Encoding.UTF8));
                                        if (dw != null)
                                            foreach (var kv in dw)
                                                if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                                                    wordDictionary[kv.Key.Trim()] = kv.Value;
                                    }
                                    string dlcPatternPath = Path.Combine(modPath, "dlc_pattern_dictionary.json");
                                    if (File.Exists(dlcPatternPath))
                                    {
                                        var dp = JsonConvert.DeserializeObject<Dictionary<string, string>>(
                                            File.ReadAllText(dlcPatternPath, Encoding.UTF8));
                                        if (dp != null)
                                        {
                                            foreach (var kv in dp)
                                            {
                                                if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                                                try
                                                {
                                                    patternDictionary.Add(new KeyValuePair<System.Text.RegularExpressions.Regex, string>(
                                                        new System.Text.RegularExpressions.Regex(kv.Key,
                                                            System.Text.RegularExpressions.RegexOptions.Compiled),
                                                        kv.Value));
                                                }
                                                catch { }
                                            }
                                        }
                                    }
                                    BuildTemplateDictionary();
                                    LogInfo("[RussianLocalization] DLC dictionary merged: " + n + " entries.");
                                }
                            }
                        }
                    }
                    catch (Exception exDlc)
                    {
                        LogError("[RussianLocalization] DLC dictionary merge failed: " + exDlc.Message);
                    }

                    

                    // Генерируем имя файла лога с датой

                    // GameplayLogFileName evaluated dynamically

                    if (EnableAllGameplayTextLogging)
                    {
                        HydrateGameplayLogCache();
                    }
                    if (EnableUntranslatedLogging)
                    {
                        HydrateUntranslatedLogCache();
                    }



                    LogInfo("[RussianLocalization] Markupless key index: " + markuplessKeyDictionary.Count);

                    LogInfo("[RussianLocalization] Initialized successfully. Loaded " + staticDictionary.Count + " phrases, " + wordDictionary.Count + " words, " + patternDictionary.Count + " patterns, and " + factionCases.Count + " faction case entries.");

                    try
                    {
                        ExternalTemplateRestore.Subscribe();
                        ExternalTemplateRestore.Restore();
                    }
                    catch (Exception exTpl)
                    {
                        LogError("[RussianLocalization] External template restore init failed: " + exTpl.Message);
                    }

                    try
                    {
                        TranslationSelfTest.RunIfRequested();
                    }
                    catch (Exception exSelf)
                    {
                        LogError("[RussianLocalization] SELFTEST init failed: " + exSelf.Message);
                    }



                    string gameVersion = Application.version;

                    string manifestPath = Path.Combine(modPath, "manifest.json");

                    if (File.Exists(manifestPath))

                    {

                        try

                        {

                            string manifestJson = File.ReadAllText(manifestPath, Encoding.UTF8);

                            var manifest = JsonConvert.DeserializeObject<Dictionary<string, object>>(manifestJson);

                            if (manifest != null && manifest.TryGetValue("GameVersion", out object expectedVersionObj))

                            {

                                string expectedVersion = expectedVersionObj.ToString();

                                if (gameVersion != expectedVersion)

                                {

                                    LogError("[RussianLocalization] WARNING: Game version mismatch! Mod tested on " + expectedVersion + ", current game is " + gameVersion + ". Translation may be incomplete or broken.");

                                }

                                else

                                {

                                    LogInfo("[RussianLocalization] Game version " + gameVersion + " matches expected " + expectedVersion + ".");

                                }

                            }

                        }
                        catch { }

                        try
                        {
                            UpdateService.StartBackgroundCheck();
                        }
                        catch { }
                    }



                    // ВРЕМЕННО ОТКЛЮЧЕНО ДЛЯ ДИАГНОСТИКИ КРАША (2026-07-02): игра стабильно

                    // крашится (access violation в ntdll.dll, WER-код 0xc0000005) в момент

                    // старта "Loading object blueprints" — после того, как эти 5 хуков были

                    // добавлены 2026-07-01. Отключаем всё разом одним тестовым прогоном,

                    // чтобы подтвердить, что причина среди них, затем включим по одному.

                    // См. память ru-qud-crash-fix-20260702 (v2) за подробностями.

                    // 2026-07-02 (v3): бисекция показала, что 5 хуков НЕ виноваты (краш был при

                    // них отключённых), причина — RuntimeTranslator без лимита глубины рекурсии.

                    // Хуки снова включены (флаг = false).

                    // 2026-07-05: НОВЫЙ краш (0xc0000005 в ntdll.dll, тот же паттерн) при открытии

                    // торговли с большим ассортиментом. RuntimeTranslator уже отключён насовсем,

                    // отключение TranslateVisualTree в UIDocument_OnEnable_Postfix не помогло —

                    // значит причина этого краша НЕ там же, где была причина краша на загрузке.

                    // Бисекция для СТАРТОВОГО краша (выше) не покрывает этот кейс: отключение

                    // всех 5 хуков подтвердило (2026-07-05), что краш пропадает без них — то

                    // есть виноват один из них. Найдено: INotifyValueChanged_SetValueWithoutNotify_

                    // Prefix (часть PatchUIElements) переводит текст описания предмета через

                    // TranslateMarkup — рекурсия по вложенным {{color|...}} блокам БЕЗ лимита

                    // глубины. Добавлен MaxMarkupDepth=48 (см. TranslateMarkup), хуки включены

                    // обратно (флаг = false).

                    // 2026-07-05 (v7, ИСПРАВЛЕНО в v9): предыдущая версия этого комментария

                    // ошибочно заявляла, что все 5 хуков сняты с подозрения — Description_Patches

                    // действительно виноват в краше НА ОПИСАНИИ, но включение всех 5 хуков обратно

                    // вернуло ДРУГОЙ, ранее уже описанный краш (см. запись выше про

                    // INotifyValueChanged_SetValueWithoutNotify_Prefix/TranslateMarkup) — теперь

                    // на самом первом кадре после загрузки (хоткей-плашки способностей). Это ДВА

                    // независимых бага в разных хуках. Оставляем общий флаг выключенным (=false,

                    // группа включена), но добавляем отдельный переключатель ТОЛЬКО для

                    // PatchUIElements — самого подозреваемого по старому диагнозу — чтобы отключить

                    // именно его, сохранив QudTranslator/UITextSkin/Popup/GameText.

                    // 2026-07-05 (v11): отключение PatchUIElements НЕ остановило краш в торговле —

                    // гипотеза опровергнута. Реальная причина найдена через WinDbg-анализ дампа:

                    // gameoverlayrenderer64.dll (Steam Overlay), см. комментарий у

                    // UITextReentrancyGuard.DIAG_DISABLE_TMP_HOOKS выше. Флаг возвращён в false.

                    // 2026-07-06 (v22): ПЕРВОПРИЧИНА КРАША УСТРАНЕНА на уровне движка

                    // (числовые плейсхолдеры {0} в TryTranslatePattern → бесконечная рекурсия).

                    // Все хуки маршрутизируются через тот же Translate(), теперь он безопасен —

                    // возвращаем ВСЕ хуки для полного покрытия перевода.

                    const bool DIAG_DISABLE_20260701_HOOKS = false;

                    const bool DIAG_DISABLE_UIELEMENTS_HOOK = false;

                    // 2026-07-05 (v12): пользователь настаивает, что причина в коде мода (раньше тем

                    // же модом краша не было), и он прав закрывать вопрос на Steam-оверлее рано —

                    // порча памяти нашим кодом вполне может проявляться как краш в постороннем коде.

                    // Известный чистый результат (v8): Description + все 5 хуков выключены = НЕТ краша.

                    // Включение всех 4 оставшихся (QudTranslator/UITextSkin/Popup/GameText) разом

                    // вернуло краш в торговле (v10/v11). Сужаем по одному.

                    // v12 шаг 1: только PatchPopup — краша НЕТ. Popup очищен.

                    // v12 шаг 2: только PatchQudTranslator — краша НЕТ (подтверждено). Тоже чист.

                    // v12 шаг 3: только PatchUITextSkin — КРАШ ВОСПРОИЗВЁЛСЯ. Виновник найден.

                    // v13: добавлен EnsureSufficientExecutionStack() в UITextSkin_SetText_Prefix /

                    // UITextSkin_SetTheText_Prefix (см. их код ниже). Проверяем фикс с тем же

                    // изолированным набором (только UITextSkin), прежде чем включать остальные.

                    const bool DIAG_DISABLE_QUDTRANSLATOR_HOOK = false;

                    const bool DIAG_DISABLE_UITEXTSKIN_HOOK = false;

                    const bool DIAG_DISABLE_POPUP_HOOK = false;

                    const bool DIAG_DISABLE_GAMETEXT_HOOK = false;

                    if (!DIAG_DISABLE_20260701_HOOKS)

                    {

                    // Динамический патч для Modern UI (UI Toolkit / UIElements)



                    if (!DIAG_DISABLE_UIELEMENTS_HOOK) PatchUIElements();



                    // Динамический патч для встроенного транслятора QudTranslator (≥ 2.0.214).

                    // Запускаем ПОСЛЕ PatchUIElements, чтобы QudTranslator.dll уже был загружен.

                    if (!DIAG_DISABLE_QUDTRANSLATOR_HOOK) { try { PatchQudTranslator(); } catch (Exception exQ) { LogError("[RussianLocalization] PatchQudTranslator dispatch error: " + exQ.ToString()); } }



                    // Главный хук Modern UI: текст нового интерфейса рисуется через XRL.UI.UITextSkin.SetText().

                    if (!DIAG_DISABLE_UITEXTSKIN_HOOK) { try { PatchUITextSkin(); } catch (Exception exT) { LogError("[RussianLocalization] PatchUITextSkin dispatch error: " + exT.ToString()); } }



                    // Патч XRL.UI.Popup — popup-сообщения, меню выбора, запросы строки/числа.

                    // ~277 вызовов в коде (ShowYesNo=108, PickOption=84, AskString=23, AskNumber=13...).

                    if (!DIAG_DISABLE_POPUP_HOOK) { try { PatchPopup(); } catch (Exception exP) { LogError("[RussianLocalization] PatchPopup dispatch error: " + exP.ToString()); } }



                    // Патч XRL.UI.BookUI.AutoformatPages — перевод текста книги ДО нарезки

                    // на строки, иначе перенос считается по английской ширине (см. PatchBookUI).

                    try { PatchBookUI(); } catch (Exception exB) { LogError("[RussianLocalization] PatchBookUI dispatch error: " + exB.ToString()); }
                    try { PatchQuestWeddingText(); } catch (Exception exWedding) { LogInfo("[RussianLocalization] Optional wedding text unavailable: " + exWedding.Message); }
                    try { PatchQuestJournalPronouns(); } catch (Exception exJournal) { LogInfo("[RussianLocalization] Optional quest journal pronouns unavailable: " + exJournal.Message); }
                    try { PatchMutationDefectBadge(); } catch (Exception exBadge) { LogInfo("[RussianLocalization] Optional mutation badges unavailable: " + exBadge.Message); }
                    try { Patches.FlightAbilityLabels.Apply(); } catch (Exception exFlight) { LogInfo("[RussianLocalization] Optional flight UI labels unavailable: " + exFlight.Message); }

                    try { PatchNamingTemplates(); } catch (Exception exN) { LogError("[RussianLocalization] PatchNamingTemplates dispatch error: " + exN.ToString()); }



                    // Динамический патч ScreenBuffer для поддержки пропущенных методов рендеринга ретро-консоли

                    try { PatchScreenBufferDynamic(); } catch (Exception exSB) { LogError("[RussianLocalization] PatchScreenBufferDynamic dispatch error: " + exSB.ToString()); }

                    // Патч нормализации горячих клавиш: буквы клавиш (L, E, I, J, Q, K, Ctrl+F) всегда отображаются на латинице
                    try { PatchHotkeys(); } catch (Exception exH) { LogError("[RussianLocalization] PatchHotkeys dispatch error: " + exH.ToString()); }



                    // Патч XRL.GameText.VariableReplace — подстановка плейсхолдеров (=subject.X=, =verb:X=).

                    // 11 перегрузок, 78 вызовов в коде.

                    if (!DIAG_DISABLE_GAMETEXT_HOOK) { try { PatchGameText(); } catch (Exception exG) { LogError("[RussianLocalization] PatchGameText dispatch error: " + exG.ToString()); } }
                    try { PatchWelcomeWindow(); } catch (Exception exW) { LogError("[RussianLocalization] PatchWelcomeWindow dispatch error: " + exW.ToString()); }
                    try { PatchOpeningStory(); } catch (Exception exOS) { LogError("[RussianLocalization] PatchOpeningStory dispatch error: " + exOS.ToString()); }
                    try { PatchAbilityNames(); } catch (Exception exAN) { LogError("[RussianLocalization] PatchAbilityNames dispatch error: " + exAN.ToString()); }
                    try { PatchHistoryAPI(); } catch (Exception exH) { LogError("[RussianLocalization] PatchHistoryAPI dispatch error: " + exH.ToString()); }
                    try { PatchHistoryExpandQuery(); } catch (Exception exHQ) { LogError("[RussianLocalization] PatchHistoryExpandQuery dispatch error: " + exHQ.ToString()); }
                    try { MutationFactory_Patch.TranslateMutations(); } catch { }

                    }



                    // ДИАГНОСТИКА КРАША (2026-07-02, шаг 2): с отключёнными 5 хуками игра

                    // ВСЁ РАВНО крашится на "Loading object blueprints". PatchAll в моде нет,

                    // все аннотационные [HarmonyPatch]-классы инертны — значит единственный

                    // оставшийся активный per-frame код это RuntimeTranslator (LateUpdate →

                    // WalkVisualTree, рекурсия по дереву UI без ограничения глубины). Отключаем

                    // его этим прогоном, чтобы подтвердить/исключить как причину.

                    // 2026-07-02 (v3): подтверждено — он и был причиной. Включён обратно с лимитом

                    // MaxWalkDepth=512.

                    // 2026-07-02 (v5, ОКОНЧАТЕЛЬНО): даже С лимитом глубины игра ВСЁ РАВНО крашится

                    // (Player.log 13:11: сборка с фиксом в 13:11:37, краш на 00:00:07 — фикс был

                    // активен и не спас). Значит причина НЕ в глубине рекурсии: RuntimeTranslator.

                    // LateUpdate дёргает Resources.FindObjectsOfTypeAll<TMP_Text>() и

                    // FindObjectsOfType(UIDocument) из кадра ПОСРЕДИ фазы "Loading object blueprints",

                    // когда объектная система Unity ещё наполовину построена → обращение к

                    // полупостроенному нативному объекту → access violation 0xc0000005 в ntdll.dll

                    // (нативный, без managed-исключения — потому в логе пусто). Диаг-строка

                    // "RuntimeTranslator scan: docs=" в логе так и не появилась = смерть в первом же

                    // скане. RuntimeTranslator — лишь ДУБЛИРУЮЩИЙ fallback для Modern UI, а сам

                    // Modern UI уже покрыт хуком PatchUIElements (UIElements.TextElement.text). Поэтому

                    // отключаем RT НАСОВСЕМ: 5 хуков остаются и дают почти весь перевод, а краша нет.

                    const bool DIAG_DISABLE_RUNTIME_TRANSLATOR = false;

                    if (!DIAG_DISABLE_RUNTIME_TRANSLATOR)

                    {

                        try { EnsureRuntimeTranslator(); } catch (Exception exR) { LogError("[RussianLocalization] EnsureRuntimeTranslator error: " + exR.ToString()); }

                    }



                }



                catch (Exception ex)



                {



                    LogError("[RussianLocalization] Init Error: " + ex.ToString());



                }



            }



        }







        private static string GetModPath()
        {
            if (!string.IsNullOrEmpty(CachedModPath) && Directory.Exists(CachedModPath) && File.Exists(Path.Combine(CachedModPath, "dictionary.json")))
            {
                return CachedModPath;
            }

            // 1. Поиск через ModManager по сборке этого мода
            try
            {
                var selfMod = ModManager.GetMod(typeof(TranslationEngine).Assembly);
                if (selfMod != null && !string.IsNullOrEmpty(selfMod.Path) && File.Exists(Path.Combine(selfMod.Path, "dictionary.json")))
                {
                    return selfMod.Path;
                }
            }
            catch {}

            // 2. Поиск через стек вызова ModManager.TryGetCallingMod
            try
            {
                ModInfo callingMod = null;
                System.Diagnostics.StackFrame stack = null;
                if (ModManager.TryGetCallingMod(out callingMod, out stack))
                {
                    if (callingMod != null && !string.IsNullOrEmpty(callingMod.Path) && File.Exists(Path.Combine(callingMod.Path, "dictionary.json")))
                    {
                        return callingMod.Path;
                    }
                }
            }
            catch {}

            // 3. Поиск по ModManager.ActiveMods и ModManager.Mods (любой зарегистрированный мод с dictionary.json)
            try
            {
                if (ModManager.ActiveMods != null)
                {
                    foreach (var mod in ModManager.ActiveMods)
                    {
                        if (mod != null && !string.IsNullOrEmpty(mod.Path) && File.Exists(Path.Combine(mod.Path, "dictionary.json")))
                        {
                            return mod.Path;
                        }
                    }
                }
                if (ModManager.Mods != null)
                {
                    foreach (var mod in ModManager.Mods)
                    {
                        if (mod != null && !string.IsNullOrEmpty(mod.Path) && File.Exists(Path.Combine(mod.Path, "dictionary.json")))
                        {
                            return mod.Path;
                        }
                    }
                }
            }
            catch {}

            // 4. Поиск в стандартных директориях игры (включая локальные папки игры для DRM-free/Linux сборок)
            try
            {
                var searchRoots = new List<string>();
                try
                {
                    string p = UnityEngine.Application.persistentDataPath;
                    if (!string.IsNullOrEmpty(p)) searchRoots.Add(Path.Combine(p, "Mods"));
                }
                catch {}
                try
                {
                    string sp = DataManager.SavePath("Mods");
                    if (!string.IsNullOrEmpty(sp) && !searchRoots.Contains(sp)) searchRoots.Add(sp);
                }
                catch {}
                try
                {
                    string lp = DataManager.LocalPath("Mods");
                    if (!string.IsNullOrEmpty(lp) && !searchRoots.Contains(lp)) searchRoots.Add(lp);
                }
                catch {}
                try
                {
                    string cur = Directory.GetCurrentDirectory();
                    if (!string.IsNullOrEmpty(cur))
                    {
                        string curMods = Path.Combine(cur, "Mods");
                        if (!searchRoots.Contains(curMods)) searchRoots.Add(curMods);
                    }
                }
                catch {}

                foreach (string root in searchRoots)
                {
                    if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;

                    foreach (string dir in Directory.GetDirectories(root))
                    {
                        if (File.Exists(Path.Combine(dir, "dictionary.json")))
                        {
                            return dir;
                        }

                        // Проверяем 1 уровень вложенности на случай распаковки архива папка-в-папке
                        try
                        {
                            foreach (string sub in Directory.GetDirectories(dir))
                            {
                                if (File.Exists(Path.Combine(sub, "dictionary.json")))
                                {
                                    return sub;
                                }
                            }
                        }
                        catch {}
                    }
                }
            }
            catch {}

            // 5. Фоллбэк на persistentDataPath/Mods/RussianLocalization
            try
            {
                string defaultPath = Path.Combine(
                    UnityEngine.Application.persistentDataPath,
                    Path.Combine("Mods", "RussianLocalization")
                );
                if (Directory.Exists(defaultPath) && File.Exists(Path.Combine(defaultPath, "dictionary.json")))
                {
                    return defaultPath;
                }
            }
            catch {}

            return null;
        }

        public static void ExtractRussianPrefix(string text, out string prefix, out string englishPart)



        {



            prefix = "";



            englishPart = text;



            if (string.IsNullOrEmpty(text)) return;







            int firstEnglishIdx = -1;



            for (int i = 0; i < text.Length; i++)



            {



                char c = text[i];



                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))



                {



                    firstEnglishIdx = i;



                    break;



                }



            }



            if (firstEnglishIdx <= 0) return;







            string candidatePrefix = text.Substring(0, firstEnglishIdx);



            if (!ContainsCyrillic(candidatePrefix)) return;







            prefix = candidatePrefix;



            englishPart = text.Substring(firstEnglishIdx);



        }







        // Хоткей-обёртки нового UI: игра вставляет {{hotkey|X}} ВНУТРЬ слова (X — подсвеченная

        // буква-клавиша), напр. {{hotkey|c}}ollect liquid, drin{{hotkey|k}}. Если оставить обёртку,

        // получается «cсобрать»/«выпитьk». Просто убираем обёртку, возвращая букву X на место —

        // тогда обычный конвейер переводит слово/фразу целиком. Клавиша остаётся в соседней

        // [X]-скобке и привязана командой, так что хоткеи продолжают работать.

        private static readonly System.Text.RegularExpressions.Regex HotkeyWrapperRegex =
            new System.Text.RegularExpressions.Regex(@"\{\{hotkey\|(?<k>[^|}]+)\}\}", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static bool IsCyrillic(char c)
        {
            return (c >= 'а' && c <= 'я') || (c >= 'А' && c <= 'Я') || c == 'ё' || c == 'Ё';
        }

        // Таблица соответствий между клавишами латиницы/раскладки и русскими буквами
        // для аккуратной подсветки горячих клавиш в русских названиях действий
        private static readonly Dictionary<char, char> QwertyToRussian = new Dictionary<char, char>
        {
            { 'q', 'й' }, { 'w', 'ц' }, { 'e', 'у' }, { 'r', 'к' }, { 't', 'е' },
            { 'y', 'н' }, { 'u', 'г' }, { 'i', 'ш' }, { 'o', 'щ' }, { 'p', 'з' },
            { 'a', 'ф' }, { 's', 'ы' }, { 'd', 'в' }, { 'f', 'а' }, { 'g', 'п' },
            { 'h', 'р' }, { 'j', 'о' }, { 'k', 'л' }, { 'l', 'д' },
            { 'z', 'я' }, { 'x', 'ч' }, { 'c', 'с' }, { 'v', 'м' }, { 'b', 'и' },
            { 'n', 'т' }, { 'm', 'ь' }
        };

        private static readonly Dictionary<char, char[]> PhoneticCandidates = new Dictionary<char, char[]>
        {
            { 'a', new[] { 'а', 'я' } },
            { 'b', new[] { 'б', 'в' } },
            { 'c', new[] { 'с', 'ц', 'к' } },
            { 'd', new[] { 'д' } },
            { 'e', new[] { 'э', 'е', 'ё' } },
            { 'f', new[] { 'ф' } },
            { 'g', new[] { 'г', 'ж' } },
            { 'h', new[] { 'х', 'г' } },
            { 'i', new[] { 'и', 'й' } },
            { 'j', new[] { 'й', 'ж', 'д' } },
            { 'k', new[] { 'к' } },
            { 'l', new[] { 'л' } },
            { 'm', new[] { 'м' } },
            { 'n', new[] { 'н' } },
            { 'o', new[] { 'о' } },
            { 'p', new[] { 'п' } },
            { 'q', new[] { 'к' } },
            { 'r', new[] { 'р' } },
            { 's', new[] { 'с', 'ш', 'з' } },
            { 't', new[] { 'т' } },
            { 'u', new[] { 'у', 'ю' } },
            { 'v', new[] { 'в' } },
            { 'w', new[] { 'в' } },
            { 'x', new[] { 'х' } },
            { 'y', new[] { 'ы', 'й', 'у' } },
            { 'z', new[] { 'з', 'ц' } }
        };

        private static readonly System.Text.RegularExpressions.Regex PopupOptionPattern =
            new System.Text.RegularExpressions.Regex(
                @"^(?<prefix>(?:\s*(?:>|▶)?\s*)?(?:\{\{[a-zA-Z0-9]+\|(?=\s*\{\{[A-Za-z0-9]+\|\[))?)(?<bracket>(?:\{\{[A-Za-z0-9]+\|)?\[(?<k>[a-zA-Z0-9\+\-]+)\](?:\}\})?\s*)(?<inner>(?:\{\{[a-zA-Z0-9]+\|)?)(?<action>[\s\S]*)$",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex WaterRitualTagRegex =
            new System.Text.RegularExpressions.Regex(
                @"\[begin water ritual(?:;\s*(?:\{\{[A-Za-z0-9]+\|)?(?<amt>\d+)(?:\}\})?\s*drams?\s*of\s*(?:\{\{[A-Za-z0-9]+\|)?(?<liq>[^\]]+)(?:\}\})?)?\]",
                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// Подсвечивает соответствующую букву горячей клавиши в переведённом русском тексте ({{W|Буква}}).
        /// </summary>
        public static string HighlightHotkeyLetter(string text, char key)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return HighlightHotkeyLetterDirect(text, key);
        }

        private static int FindBestHotkeyIndex(string text, char key)
        {
            if (string.IsNullOrEmpty(text) || key == '\0' || key == ' ') return -1;

            char keyLower = char.ToLowerInvariant(key);

            var candidateTiers = new List<List<char>>();

            // Tier 1: Прямой фонетический кандидат (k -> к, s -> с, e -> э/е)
            var tier1 = new List<char>();
            if (PhoneticCandidates.TryGetValue(keyLower, out var phonetics) && phonetics.Length > 0)
            {
                tier1.Add(phonetics[0]);
                if (keyLower == 'e' && phonetics.Length > 1) tier1.Add(phonetics[1]);
            }
            candidateTiers.Add(tier1);

            // Tier 2: Буква на русской клавиатуре ЙЦУКЕН (k -> л, n -> т, f -> а, w -> ц, t -> е, p -> з)
            var tier2 = new List<char>();
            if (QwertyToRussian.TryGetValue(keyLower, out var kbKey) && !tier1.Contains(kbKey))
            {
                tier2.Add(kbKey);
            }
            candidateTiers.Add(tier2);

            // Tier 3: Вторичные фонетические (c -> ц, g -> ж, s -> з)
            var tier3 = new List<char>();
            if (phonetics != null)
            {
                for (int i = 1; i < phonetics.Length; i++)
                {
                    if (!tier1.Contains(phonetics[i]) && !tier2.Contains(phonetics[i]))
                        tier3.Add(phonetics[i]);
                }
            }
            candidateTiers.Add(tier3);

            int firstLetterIdx = -1;
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsLetter(text[i])) { firstLetterIdx = i; break; }
            }

            foreach (var tier in candidateTiers)
            {
                foreach (var cand in tier)
                {
                    if (firstLetterIdx >= 0 && char.ToLowerInvariant(text[firstLetterIdx]) == cand)
                    {
                        return firstLetterIdx;
                    }

                    for (int i = 0; i < text.Length; i++)
                    {
                        if (char.ToLowerInvariant(text[i]) == cand)
                        {
                            return i;
                        }
                    }
                }
            }

            return -1;
        }

        private static string CapitalizeActionText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsLetter(text[i]))
                {
                    if (char.IsUpper(text[i])) return text;
                    return text.Substring(0, i) + char.ToUpperInvariant(text[i]) + text.Substring(i + 1);
                }
            }
            return text;
        }

        /// <summary>
        /// Возвращает индекс первого символа закрывающей пары "}}" для блока,
        /// начинающегося с openIndex (например, "{{y|...}}"). Учитывает вложенность.
        /// </summary>
        private static bool IsAsciiLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        /// <summary>
        /// Снимает застрявшую латинскую букву хоткея в начале действия:
        /// "r читать" -> "читать", "{{W|r}} читать" -> "читать".
        /// </summary>
        private static string StripStrayHotkeyPrefix(string action, char key)
        {
            if (string.IsNullOrEmpty(action)) return action;

            // "{{W|r}} читать"
            if (action.Length >= 8 && action[0] == '{' && action[1] == '{' &&
                (action[2] == 'W' || action[2] == 'w') && action[3] == '|')
            {
                int close = action.IndexOf("}}", 4, StringComparison.Ordinal);
                if (close > 4)
                {
                    string inner = action.Substring(4, close - 4);
                    if (inner.Length == 1 && IsAsciiLetter(inner[0]))
                    {
                        int rest = close + 2;
                        while (rest < action.Length && action[rest] == ' ') rest++;
                        if (rest < action.Length && IsCyrillic(action[rest]))
                        {
                            return action.Substring(rest);
                        }
                    }
                }
            }

            // "r читать"
            if (action.Length >= 3 && IsAsciiLetter(action[0]) && action[1] == ' ' && IsCyrillic(action[2]))
            {
                return action.Substring(2);
            }

            return action;
        }

        // Страховка на финальной сборке строки: убирает одиночную латинскую букву
        // перед кириллицей в формах "{{W|r}} читать", "{{y|r читать", "[r] r читать".
        private static readonly System.Text.RegularExpressions.Regex StrayHotkeyRegex =
            new System.Text.RegularExpressions.Regex(
                @"(?:\{\{[Ww]\|[A-Za-z]\}\}|(?<=\{\{[yY]\|)[A-Za-z]|(?<=\]\s)[A-Za-z])\s+(?=[А-Яа-яЁё])" +
                @"|(?<=\s)[A-Za-z]\s+[-—]\s+(?=[А-Яа-яЁё])",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static string RemoveStrayHotkeyLetters(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (text.IndexOf("{{W|", StringComparison.Ordinal) < 0 &&
                text.IndexOf("{{w|", StringComparison.Ordinal) < 0 &&
                text.IndexOf("{{y|", StringComparison.Ordinal) < 0 &&
                text.IndexOf("] ", StringComparison.Ordinal) < 0)
            {
                return text;
            }
            return StrayHotkeyRegex.Replace(text, "");
        }

        private static int FindMarkupBlockEnd(string text, int openIndex)
        {
            if (string.IsNullOrEmpty(text) || openIndex < 0 || openIndex >= text.Length) return -1;

            int depth = 0;
            for (int i = openIndex; i < text.Length - 1; i++)
            {
                if (text[i] == '{' && text[i + 1] == '{')
                {
                    depth++;
                    i++;
                    continue;
                }
                if (text[i] == '}' && text[i + 1] == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                    i++;
                }
            }
            return -1;
        }

        private static string HighlightHotkeyLetterDirect(string text, char key)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (text.Contains("{{hotkey|")) text = CleanHotkeyWrappers(text);

            // 2026-12-04: меню опций вида "{{c|{{W|[e]}} {{y|экипировать (авто)}}}}".
            // Раньше функция выходила по проверке text.Contains("{{W|") ниже — а это {{W|}}
            // принадлежит бейджу клавиши [e], не тексту действия. В итоге русская буква
            // оставалась без подсветки. Подсвечиваем букву только внутри {{y|...}}.
            int actionTag = text.IndexOf("{{y|", StringComparison.Ordinal);
            if (actionTag < 0) actionTag = text.IndexOf("{{Y|", StringComparison.Ordinal);

            if (actionTag >= 0)
            {
                int actionEnd = FindMarkupBlockEnd(text, actionTag);
                int actionStart = actionTag + 4; // длина "{{y|" — 4 символа

                if (actionEnd >= actionStart)
                {
                    string action = text.Substring(actionStart, actionEnd - actionStart);

                    // 2026-12-04: в действие иногда попадает застрявшая латинская буква
                    // хоткея ("r читать", "{{W|r}} читать"). Снимаем её до анализа.
                    action = StripStrayHotkeyPrefix(action, key);

                    bool alreadyHighlighted =
                        action.IndexOf("{{W|", StringComparison.Ordinal) >= 0 ||
                        action.IndexOf("{{w|", StringComparison.Ordinal) >= 0 ||
                        action.IndexOf("<color", StringComparison.OrdinalIgnoreCase) >= 0;

                    bool validKey = key != '\0' && key != ' ' && char.IsLetter(key);

                    if (validKey && !alreadyHighlighted && ContainsCyrillic(action))
                    {
                        int letterIndex = FindBestHotkeyIndex(action, key);
                        if (letterIndex < 0)
                        {
                            for (int i = 0; i < action.Length; i++)
                            {
                                if (char.IsLetter(action[i])) { letterIndex = i; break; }
                            }
                        }

                        if (letterIndex >= 0)
                        {
                            string highlighted = action.Substring(0, letterIndex) +
                                                 "{{W|" + action[letterIndex] + "}}" +
                                                 action.Substring(letterIndex + 1);
                            return text.Substring(0, actionStart) + highlighted + text.Substring(actionEnd);
                        }
                    }

                    // Сегмент уже оформлен (или ключ не буквенный) — не трогаем строку целиком,
                    // чтобы не сломать бейдж клавиши и внешнюю рамку цвета.
                    return text;
                }
            }

            text = CapitalizeActionText(text);
            if (key == '\0' || key == ' ' || !char.IsLetter(key)) return text;
            if (text.Contains("<color=") || text.Contains("{{W|") || text.Contains("{{w|")) return text;

            int idx = FindBestHotkeyIndex(text, key);
            if (idx >= 0)
            {
                return InsertHotkeyHighlight(text, idx, char.IsUpper(key));
            }

            // Фолбэк: если прямого фонетического или клавиатурного соответствия нет (например, [k] Выпить, [l] Осмотреть, [p] Вылить, [w] Показать),
            // подсвечиваем первую букву действия, чтобы пункт меню имел полноценную цветовую разметку и не выглядел неоформленным.
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsLetter(text[i]))
                {
                    return InsertHotkeyHighlight(text, i, true);
                }
            }

            return text;
        }

        private static string InsertHotkeyHighlight(string text, int index, bool isUpperKey)
        {
            char ch = text[index];
            char highlightedChar = (index == 0) ? char.ToUpperInvariant(ch) : char.ToLowerInvariant(ch);
            string before = text.Substring(0, index);
            string after = text.Substring(index + 1);
            if (after.Length > 0)
            {
                // 2026-12-11: не оборачиваем хвост в {{y|...}}. Если строка уже находится
                // внутри {{y|...}}, получался невалидный вложенный блок
                // "{{y|Повто{{W|р}}{{y|ить}}}}" — игра рисовала лишние скобки и ломала цвет.
                return before + "{{W|" + highlightedChar + "}}" + after;
            }
            return before + "{{W|" + highlightedChar + "}}";
        }

        public static string HighlightHotkeyLetterHtml(string text, char key, string actColor = "#CFC041FF", string highlightColor = "#FFFFFFFF")
        {
            if (string.IsNullOrEmpty(text) || key == '\0' || key == ' ')
                return string.IsNullOrEmpty(actColor) ? text : "<color=" + actColor + ">" + text + "</color>";

            int matchIdx = FindBestHotkeyIndex(text, key);
            if (matchIdx != -1)
            {
                bool isUpperKey = char.IsUpper(key);
                string before = text.Substring(0, matchIdx);
                char ch = text[matchIdx];
                string hChar = isUpperKey ? char.ToUpperInvariant(ch).ToString() : ch.ToString();
                string after = text.Substring(matchIdx + 1);

                var sb = new StringBuilder();
                if (before.Length > 0)
                    sb.Append("<color=").Append(actColor).Append(">").Append(before).Append("</color>");
                sb.Append("<color=").Append(highlightColor).Append(">").Append(hChar).Append("</color>");
                if (after.Length > 0)
                    sb.Append("<color=").Append(actColor).Append(">").Append(after).Append("</color>");
                return sb.ToString();
            }

            return string.IsNullOrEmpty(actColor) ? text : "<color=" + actColor + ">" + text + "</color>";
        }

        public static string CleanHotkeyWrappers(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf("{{hotkey|", StringComparison.Ordinal) < 0)
                return text;

            return HotkeyWrapperRegex.Replace(text, m =>
            {
                string key = m.Groups["k"].Value;
                int afterIdx = m.Index + m.Length;

                // Удаляем хоткей ТОЛЬКО если это однобуквенный префикс действия, слитный со следующим русским словом:
                // например, "{{hotkey|c}}Собрать" -> "Собрать", но НЕ "Нажмите {{hotkey|Space}} или" и НЕ "Нажмите {{hotkey|c}} чтобы"
                if (key.Length == 1 && afterIdx < text.Length && !char.IsWhiteSpace(text[afterIdx]))
                {
                    int scan = afterIdx;
                    while (scan < text.Length && (text[scan] == '<' || text[scan] == '{'))
                    {
                        if (text[scan] == '<') { while (scan < text.Length && text[scan] != '>') scan++; if (scan < text.Length) scan++; }
                        else if (text[scan] == '{' && scan + 1 < text.Length && text[scan + 1] == '{') { while (scan < text.Length && text[scan] != '}') scan++; if (scan < text.Length) scan++; if (scan < text.Length && text[scan] == '}') scan++; }
                        else scan++;
                    }
                    if (scan < text.Length && IsCyrillic(text[scan]))
                    {
                        return "";
                    }
                }

                // Для английских слов: {{hotkey|c}}ollect -> collect, drin{{hotkey|k}} -> drink
                return key;
            });
        }

        // Маркер hotkey нельзя безусловно превращать в видимую букву. Для английского
        // "{{hotkey|l}}ook" это действительно часть слова, но после перевода слово
        // становится "Осмотреть" и маркер нужно вернуть перед уже переведённым действием.
        // Важно: восстановление ограничено компактными action-словами и маркерами в начале
        // action-строки; в обычной фразе вроде "Press {{hotkey|Д}} ..." позиция маркера
        // определяется специальным переводом целого предложения, а не этой эвристикой.
        private static List<string> CaptureHotkeyMarkers(string text)
        {
            var markers = new List<string>();
            if (string.IsNullOrEmpty(text) || text.IndexOf("{{hotkey|", StringComparison.Ordinal) < 0)
                return markers;

            var matches = HotkeyWrapperRegex.Matches(text);
            for (int i = 0; i < matches.Count; i++)
                markers.Add(matches[i].Value);
            return markers;
        }

        private static bool IsCompactHotkeyAction(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf("{{hotkey|", StringComparison.Ordinal) < 0)
                return false;

            // Меню опций всплывающего окна: "{{W|[c]}} {{y|{{hotkey|c}}ollect liquid}}"
            if (text.IndexOf("{{W|[", StringComparison.Ordinal) >= 0 || text.IndexOf("{{y|", StringComparison.Ordinal) >= 0)
                return true;

            string stripped = HotkeyWrapperRegex.Replace(text, "");
            if (stripped.Length == 0) return true;

            // Встроенный хоткей внутри одного английского action-слова: c[h]at,
            // attac[k], l[ook]. Не распространяем правило на предложения и описания.
            if (stripped.IndexOfAny(new[] { ' ', '\r', '\n', '\t' }) < 0)
            {
                for (int i = 0; i < stripped.Length; i++)
                {
                    char ch = stripped[i];
                    if (!char.IsLetter(ch) && ch != '-' && ch != '_') return false;
                }
                return true;
            }

            // Отдельная команда может иметь пояснение: "{{hotkey|e}}quip (auto)".
            // Разрешаем только маркер в начале и короткий UI-хвост.
            int markerEnd = text.IndexOf("}}", StringComparison.Ordinal);
            if (markerEnd <= 0 || !text.StartsWith("{{hotkey|", StringComparison.Ordinal)) return false;
            string tail = stripped.TrimStart();
            return tail.Length > 0 && tail.Length <= 48 &&
                   (char.IsLetter(tail[0]) || tail[0] == '[');
        }

        private static string RestoreCompactHotkeyMarkers(string original, string translated)
        {
            if (string.IsNullOrEmpty(original) || string.IsNullOrEmpty(translated) ||
                original.IndexOf("{{hotkey|", StringComparison.Ordinal) < 0 ||
                translated.IndexOf("{{hotkey|", StringComparison.Ordinal) >= 0)
                return translated;

            if (!IsCompactHotkeyAction(original)) return translated;

            // 2026-08-31: если после снятия обёртки вся строка — имя физической клавиши
            // ({{hotkey|PgUp}} -> "PgUp"), восстановление маркера давало дубль
            // "{{hotkey|PgUp}}PgUp". Возвращаем оригинал с маркером без дублирования.
            if (IsHotkeyLiteralKey(translated.Trim()))
            {
                return original;
            }

            var markers = CaptureHotkeyMarkers(original);
            if (markers.Count == 0) return translated;

            // Если переведённый текст на русском языке:
            // Вместо приклеивания английского маркера в начало слова (что давало "cСобрать", "fНаполнить"),
            // подсвечиваем подходящую букву в русском слове через HighlightHotkeyLetter.
            if (ContainsCyrillic(translated))
            {
                var match = HotkeyWrapperRegex.Match(original);
                if (match.Success)
                {
                    string keyStr = match.Groups["k"].Value;
                    if (keyStr.Length == 1)
                    {
                        return HighlightHotkeyLetter(translated, keyStr[0]);
                    }
                }
                return HighlightHotkeyLetter(translated, '\0');
            }

            string leading = translated.Substring(0, translated.Length - translated.TrimStart().Length);
            string body = translated.TrimStart();
            var prefix = new StringBuilder(leading);
            for (int i = 0; i < markers.Count; i++) prefix.Append(markers[i]);
            prefix.Append(body);
            return prefix.ToString();
        }

        private static bool TryTranslateBulletDelimitedText(string text, out string result)
        {
            result = text;
            if (string.IsNullOrEmpty(text) || text.IndexOf(" · ", StringComparison.Ordinal) < 0)
                return false;

            string[] parts = text.Split(new[] { " · " }, StringSplitOptions.None);
            if (parts.Length <= 1) return false;

            bool anyChanged = false;
            var translatedParts = new string[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (string.IsNullOrEmpty(part))
                {
                    translatedParts[i] = parts[i];
                    continue;
                }

                int pStart = parts[i].IndexOf(part, StringComparison.Ordinal);
                string prefix = pStart > 0 ? parts[i].Substring(0, pStart) : "";
                string suffix = parts[i].Substring(prefix.Length + part.Length);

                bool hasBullet = false;
                if (part.StartsWith("· "))
                {
                    hasBullet = true;
                    part = part.Substring(2).Trim();
                }

                string trans = TranslateInternal(part);
                if (trans != part) anyChanged = true;

                translatedParts[i] = prefix + (hasBullet ? "· " : "") + trans + suffix;
            }

            if (anyChanged)
            {
                result = string.Join(" · ", translatedParts);
                return true;
            }
            return false;
        }

        // 2026-07-06 (v23): распознаёт технические ID-строки без пробелов вида "Xxx:571",

        // "InventoryActionMenu:(noid)" — идентификатор, затем ':' , затем цифры или "(...)".

        // Такие строки не переводим и не логируем как непереведённые.

        private static bool IsInternalIdString(string text)

        {

            int colon = text.IndexOf(':');

            // Требуем длинный идентификатор-класс (≥8 символов) до двоеточия, чтобы НЕ задеть

            // короткие статус-префиксы с паттернами перевода: "T:5ø", "HP:10/20", "XP:5/10".

            if (colon < 8 || colon >= text.Length - 1) return false;

            for (int i = 0; i < colon; i++)

            {

                char c = text[i];

                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return false;

            }

            char after = text[colon + 1];

            return (after >= '0' && after <= '9') || after == '(';

        }



        // 2026-07-06 (v24): формат меню Modern UI "{{W|N}}ew game" — первая буква-хоткей выделена

        // цветом в {{X|N}}, а остаток слова ("ew game") идёт СНАРУЖИ разметки. Раньше markup-парсер

        // дробил их и переводил порознь → "Новаяновая игра", "Qкостюм", "Mкоэффициенты". Собираем

        // слово целиком, переводим через словарь ("New game"→"Новая игра"), затем выделяем первую

        // букву перевода той же цветовой разметкой → "{{W|Н}}овая игра".

        private static readonly System.Text.RegularExpressions.Regex MenuHotkeyWordRegex =

            new System.Text.RegularExpressions.Regex(

                @"^\{\{(?<c>[A-Za-z0-9])\|(?<L>[A-Za-z])\}\}(?<rest>[A-Za-z][A-Za-z ]*)$",

                System.Text.RegularExpressions.RegexOptions.Compiled);



        // Procedurally generated character lists use a stable structural context:

        // "Name :: Level N [Role]". Only this context is safe for transliteration.

        // An isolated Latin token is deliberately left alone: it can be an ID,

        // a hotkey, a brand, an intentional neologism, or ordinary English prose.

        private static readonly System.Text.RegularExpressions.Regex GeneratedNameLevelRegex =

            new System.Text.RegularExpressions.Regex(

                @"(?<prefix>(?:\{\{[A-Za-z0-9]+\||<color=[^>]+>)*)" +

                @"(?<name>[A-Za-z][A-Za-z0-9]*(?:[ '\-][A-Za-z][A-Za-z0-9]*)*)" +

                @"(?<beforeColon>\s*)::(?<afterColon>\s*)Level(?<levelSpace>\s+)(?<level>\d+)" +

                @"(?<roleSpace>\s*)\[(?<role>[A-Za-z][A-Za-z \-]*)\]",

                System.Text.RegularExpressions.RegexOptions.Compiled);



        // Контекст процедурного имени предмета. В логе такие строки часто приходят уже

        // частично переведёнными: "electric цепь of 26th Point Shash". Общая пословная

        // замена не знает, что первое слово — прилагательное, последнее — название места,

        // а "of" задаёт родительный падеж. Обрабатываем только строгую форму

        // adjective + item + of + generated-place, чтобы не затронуть обычную прозу.

        private static readonly System.Text.RegularExpressions.Regex GeneratedItemNameRegex =

            new System.Text.RegularExpressions.Regex(

                @"^(?<modifier>[A-Za-zА-Яа-яЁё-]+)\s+(?<item>[A-Za-zА-Яа-яЁё-]+)\s+of\s+(?<place>[A-Za-zА-Яа-яЁё0-9'\- ]{1,35})$",

                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);



        private static string TranslateGeneratedPlace(string place)

        {

            if (string.IsNullOrEmpty(place)) return place;

            string value = place.Trim();

            value = System.Text.RegularExpressions.Regex.Replace(value, @"^The\s+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);



            var ordinal = System.Text.RegularExpressions.Regex.Match(

                value, @"^(?<n>\d+)(?:st|nd|rd|th)\s+(?<rest>.+)$",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (ordinal.Success)

            {

                string rest = ordinal.Groups["rest"].Value.Trim();

                string[] parts = rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length >= 2)

                {

                    string kind = TranslateInternal(parts[0]);

                    if (string.IsNullOrEmpty(kind) || !ContainsCyrillic(kind)) kind = TransliterateLatinName(parts[0]);

                    kind = MorphologyService.Decline(kind, MorphCase.Gen, MorphNumber.Singular);

                    string name = TransliterateLatinName(string.Join(" ", parts, 1, parts.Length - 1));

                    return ordinal.Groups["n"].Value + "-го " + kind + " " + name;

                }

                string ordinalName = TransliterateLatinName(rest);

                return ordinal.Groups["n"].Value + "-го " + MorphologyService.Decline(ordinalName, MorphCase.Gen, MorphNumber.Singular);

            }



            string translated = TranslateInternal(value);

            if (string.IsNullOrEmpty(translated) || !ContainsCyrillic(translated))

                translated = TransliterateLatinName(value);

            return MorphologyService.Decline(translated, MorphCase.Gen, MorphNumber.Singular);

        }



        public static bool TryTranslateGeneratedItemName(string text, out string translated)

        {

            translated = text;

            if (string.IsNullOrEmpty(text)) return false;

            var match = GeneratedItemNameRegex.Match(text.Trim());

            if (!match.Success) return false;



            string translatedModifier = TranslateInternal(match.Groups["modifier"].Value);

            string translatedItem = TranslateInternal(match.Groups["item"].Value);

            if (string.IsNullOrEmpty(translatedModifier) || string.IsNullOrEmpty(translatedItem) ||

                !ContainsCyrillic(translatedModifier) || !ContainsCyrillic(translatedItem))

                return false;



            bool plural = translatedItem.EndsWith("ы", StringComparison.OrdinalIgnoreCase) ||

                          translatedItem.EndsWith("и", StringComparison.OrdinalIgnoreCase) ||

                          translatedItem.EndsWith("а", StringComparison.OrdinalIgnoreCase) ||

                          translatedItem.EndsWith("я", StringComparison.OrdinalIgnoreCase);

            MorphNumber number = plural ? MorphNumber.Plural : MorphNumber.Singular;

            MorphGender gender = MorphologyService.DetectGenderForWord(translatedItem);

            string adjective = MorphologyService.DeclineAdjective(

                translatedModifier, gender, MorphCase.Nom, number, false);

            string place = TranslateGeneratedPlace(match.Groups["place"].Value);

            if (string.IsNullOrEmpty(adjective) || string.IsNullOrEmpty(place)) return false;



            translated = adjective + " " + translatedItem + " из " + place;

            return translated != text;

        }



        private static string ApplyTransliterationCase(string mapped, string source)

        {

            if (string.IsNullOrEmpty(mapped) || string.IsNullOrEmpty(source)) return mapped;



            bool allUpper = true;

            for (int i = 0; i < source.Length; i++)

            {

                if (char.IsLetter(source[i]) && !char.IsUpper(source[i]))

                {

                    allUpper = false;

                    break;

                }

            }



            if (allUpper) return mapped.ToUpperInvariant();

            if (!char.IsUpper(source[0])) return mapped;

            return char.ToUpperInvariant(mapped[0]) + mapped.Substring(1);

        }



        private static string TransliterateLatinName(string name)

        {

            if (string.IsNullOrEmpty(name)) return name;



            var result = new System.Text.StringBuilder(name.Length + 4);

            int i = 0;

            while (i < name.Length)

            {

                char current = name[i];

                if (!char.IsLetter(current))

                {

                    result.Append(current);

                    i++;

                    continue;

                }



                bool atNameStart = i == 0 || name[i - 1] == ' ' || name[i - 1] == '-' || name[i - 1] == '\'';

                string pair = i + 1 < name.Length

                    ? name.Substring(i, 2).ToLowerInvariant()

                    : "";

                string mapped = null;

                int consumed = 1;



                if (pair == "sh") { mapped = "ш"; consumed = 2; }

                else if (pair == "ch") { mapped = "ч"; consumed = 2; }

                else if (pair == "kh") { mapped = "х"; consumed = 2; }

                else if (pair == "zh") { mapped = "ж"; consumed = 2; }

                else if (pair == "yu") { mapped = "ю"; consumed = 2; }

                else if (pair == "ya") { mapped = "я"; consumed = 2; }

                else if (pair == "yo") { mapped = "ё"; consumed = 2; }

                else if (pair == "ts") { mapped = "ц"; consumed = 2; }

                else if (pair == "th") { mapped = "т"; consumed = 2; }

                else if (pair == "ph") { mapped = "ф"; consumed = 2; }

                else if (pair == "qu") { mapped = "кв"; consumed = 2; }

                else if (pair == "ck") { mapped = "к"; consumed = 2; }



                if (mapped == null)

                {

                    switch (char.ToLowerInvariant(current))

                    {

                        case 'a': mapped = "а"; break;

                        case 'b': mapped = "б"; break;

                        case 'c': mapped = "к"; break;

                        case 'd': mapped = "д"; break;

                        case 'e': mapped = atNameStart ? "э" : "е"; break;

                        case 'f': mapped = "ф"; break;

                        case 'g': mapped = "г"; break;

                        case 'h': mapped = "х"; break;

                        case 'i': mapped = "и"; break;

                        case 'j': mapped = "дж"; break;

                        case 'k': mapped = "к"; break;

                        case 'l': mapped = "л"; break;

                        case 'm': mapped = "м"; break;

                        case 'n': mapped = "н"; break;

                        case 'o': mapped = "о"; break;

                        case 'p': mapped = "п"; break;

                        case 'q': mapped = "к"; break;

                        case 'r': mapped = "р"; break;

                        case 's': mapped = "с"; break;

                        case 't': mapped = "т"; break;

                        case 'u': mapped = "у"; break;

                        case 'v': mapped = "в"; break;

                        case 'w': mapped = "в"; break;

                        case 'x': mapped = "кс"; break;

                        case 'y': mapped = "й"; break;

                        case 'z': mapped = "з"; break;

                        default: mapped = current.ToString(); break;

                    }

                }



                string source = name.Substring(i, consumed);

                result.Append(ApplyTransliterationCase(mapped, source));

                i += consumed;

            }



            return result.ToString();

        }



        private static string TranslateGeneratedNameContextLabel(string label)

        {

            string normalized = (label ?? "").Trim();

            switch (normalized.ToLowerInvariant())

            {

                case "level": return "Уровень";

                case "roleplay": return "Ролевая игра";

                case "wander": return "Странник";

                case "tutorial": return "Обучение";

            }



            string translated;

            if (staticDictionary.TryGetValue(normalized, out translated) && ContainsCyrillic(translated))

                return translated;

            return normalized;

        }



        public static bool TryTranslateGeneratedNameLine(string text, out string translated)

        {

            translated = text;

            if (string.IsNullOrEmpty(text) || text.IndexOf("::", StringComparison.Ordinal) < 0) return false;



            bool changed = false;

            string result = GeneratedNameLevelRegex.Replace(

                text,

                delegate (System.Text.RegularExpressions.Match match)

                {

                    string name = match.Groups["name"].Value;

                    string role = match.Groups["role"].Value;

                    string translatedName = TransliterateLatinName(name);

                    string translatedRole = TranslateGeneratedNameContextLabel(role);

                    if (translatedName == name && translatedRole == role) return match.Value;

                    changed = true;

                    return match.Groups["prefix"].Value + translatedName +

                           match.Groups["beforeColon"].Value + "::" +

                           match.Groups["afterColon"].Value + "Уровень" +

                           match.Groups["levelSpace"].Value + match.Groups["level"].Value +

                           match.Groups["roleSpace"].Value + "[" + translatedRole + "]";

                },

                1);



            if (!changed) return false;

            translated = result;

            return true;

        }



        private static string TryTranslateMenuHotkeyWord(string text, out bool success)

        {

            success = false;

            if (string.IsNullOrEmpty(text) || text.IndexOf("{{", System.StringComparison.Ordinal) != 0) return text;

            var m = MenuHotkeyWordRegex.Match(text);

            if (!m.Success) return text;

            string plain = m.Groups["L"].Value + m.Groups["rest"].Value; // "New game"

            string translated = TranslateInternal(plain);

            if (string.IsNullOrEmpty(translated) || translated == plain || !ContainsCyrillic(translated)) return text;

            success = true;

            string color = m.Groups["c"].Value;
            return "{{" + color + "|" + translated.Substring(0, 1) + "}}" + translated.Substring(1);
        }

        // A lowercase "sp" is a unit only next to a numeric skill cost, not inside
        // words such as "Crisp" or generated names such as "Mumasp".
        private static readonly System.Text.RegularExpressions.Regex SkillPointAmountRegex =
            new System.Text.RegularExpressions.Regex(@"(?<amount>\d(?:\}\}|</color>)?[ \t]+)sp(?=[\s}\]<]|$)",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static bool TryTranslateSkillRequirements(string text, out string result)
        {
            result = null;
            if (string.IsNullOrEmpty(text)) return false;
            if (text.IndexOf("sp", StringComparison.Ordinal) < 0 || !SkillPointAmountRegex.IsMatch(text))
                return false;

            string s = SkillPointAmountRegex.Replace(text, "${amount}ОН");
            s = s.Replace("Starting Cost", "Начальная стоимость")
                 .Replace("Cost:", "Стоимость:")
                 .Replace("Cost", "Стоимость");
            s = s.Replace("Strength", "Сила").Replace("Agility", "Ловкость")
                 .Replace("Toughness", "Стойкость").Replace("Intelligence", "Интеллект")
                 .Replace("Willpower", "Сила воли").Replace("Ego", "Эго")
                 .Replace(" or ", " или ");

            if (s.IndexOf("{{R|", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("{{G|", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                s = System.Text.RegularExpressions.Regex.Replace(s, @"\{\{([RGrg])\|([A-Za-z0-9_ ']+)\}\}", match =>
                {
                    string clr = match.Groups[1].Value;
                    string name = match.Groups[2].Value;
                    if (staticDictionary.TryGetValue(name, out string ruName))
                        return "{{" + clr + "|" + ruName + "}}";
                    return match.Value;
                });
            }

            result = s;
            return true;
        }

        private static bool TryTranslateGameRecord(string input, out string output)

        {

            output = input;

            if (string.IsNullOrEmpty(input)) return false;



            bool looksLikeRecord =

                input.IndexOf("This game ended on", StringComparison.OrdinalIgnoreCase) >= 0 ||

                input.IndexOf("This game was played in ", StringComparison.OrdinalIgnoreCase) >= 0 ||

                input.IndexOf("You survived for ", StringComparison.OrdinalIgnoreCase) >= 0 ||

                input.IndexOf("On the ", StringComparison.OrdinalIgnoreCase) >= 0 ||

                input.IndexOf("You discovered the location of ", StringComparison.OrdinalIgnoreCase) >= 0 ||

                input.IndexOf("You convinced ", StringComparison.OrdinalIgnoreCase) >= 0 ||

                input.IndexOf("In sacred ritual you shared your ", StringComparison.OrdinalIgnoreCase) >= 0 ||

                input.IndexOf("you were killed by", StringComparison.OrdinalIgnoreCase) >= 0 ||

                input.IndexOf("You journeyed to ", StringComparison.OrdinalIgnoreCase) >= 0 ||

                input.IndexOf("The most advanced artifact in your possession was", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!looksLikeRecord) return false;



            string result = input;

            bool changed = false;



            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"This game ended on (?<weekday>Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday), (?<day>\d{1,2}) (?<month>January|February|March|April|May|June|July|August|September|October|November|December) (?<year>\d{4}) at (?<time>\d{1,2}:\d{2}:\d{2})\.",

                m =>

                {

                    changed = true;

                    string weekday;

                    switch (m.Groups["weekday"].Value)

                    {

                        case "Monday": weekday = "в понедельник"; break;

                        case "Tuesday": weekday = "во вторник"; break;

                        case "Wednesday": weekday = "в среду"; break;

                        case "Thursday": weekday = "в четверг"; break;

                        case "Friday": weekday = "в пятницу"; break;

                        case "Saturday": weekday = "в субботу"; break;

                        default: weekday = "в воскресенье"; break;

                    }

                    string month;

                    switch (m.Groups["month"].Value)

                    {

                        case "January": month = "января"; break;

                        case "February": month = "февраля"; break;

                        case "March": month = "марта"; break;

                        case "April": month = "апреля"; break;

                        case "May": month = "мая"; break;

                        case "June": month = "июня"; break;

                        case "July": month = "июля"; break;

                        case "August": month = "августа"; break;

                        case "September": month = "сентября"; break;

                        case "October": month = "октября"; break;

                        case "November": month = "ноября"; break;

                        default: month = "декабря"; break;

                    }

                    return "Эта игра закончилась " + weekday + ", " +

                           m.Groups["day"].Value + " " + month + " " +

                           m.Groups["year"].Value + " года в " +

                           m.Groups["time"].Value + ".";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);



            result = System.Text.RegularExpressions.Regex.Replace(

                result, @"\bYou quit\.", "Вы вышли из игры.",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));

            result = System.Text.RegularExpressions.Regex.Replace(

                result, @"\bYou abandoned all hope\.", "Вы оставили всякую надежду.",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));



            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"\bYou were level (?<value>\{\{[^{}\r\n]+\}\}|\d+)\.",

                m =>

                {

                    changed = true;

                    return "Ваш уровень: " + m.Groups["value"].Value + ".";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));

            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"\bYou scored (?<value>\{\{[^{}\r\n]+\}\}|\-?\d+) points\.",

                m =>

                {

                    changed = true;

                    return "Вы набрали " + m.Groups["value"].Value + " очков.";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));

            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"\bYou survived for (?<value>\{\{[^{}\r\n]+\}\}|\d+) turns\.",

                m =>

                {

                    changed = true;

                    return "Вы прожили " + m.Groups["value"].Value + " ходов.";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));



            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"\bThis game was played in (?<mode>Roleplay|Daily|Tutorial|Classic|Ironman) mode\.",

                m =>

                {

                    changed = true;

                    string mode;

                    switch (m.Groups["mode"].Value)

                    {

                        case "Daily": mode = "ежедневном"; break;

                        case "Tutorial": mode = "учебном"; break;

                        case "Classic": mode = "классическом"; break;

                        case "Ironman": mode = "режиме железной воли"; break;

                        default: mode = "ролевом"; break;

                    }

                    return mode == "режиме железной воли"

                        ? "Эта игра проходила в режиме железной воли."

                        : "Эта игра проходила в " + mode + " режиме.";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));



            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"(?<prefix>\{\{[A-Za-z&]+\|[^{}\r\n]*\}\}\s*)?On the (?<day>\d+)(?:st|nd|rd|th) of (?<date>[^,\r\n]+), you arrived at (?<place>[^.\r\n]+)\.",

                m =>

                {

                    changed = true;

                    string date = TranslateRecordProperName(m.Groups["date"].Value.Trim());

                    string place = TranslateRecordProperName(m.Groups["place"].Value.Trim());

                    return m.Groups["prefix"].Value + "В " + m.Groups["day"].Value +

                           "-й день " + date + " вы прибыли в " + place + ".";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));

            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                @"(?<prefix>(?:\{\{[A-Za-z&]+\|[^{}\r\n]*\}\}|[·•*])\s*)?On the (?<day>\d+)(?:st|nd|rd|th) of (?<date>[^,\r\n]+), you were killed by (?:a |an )?(?<killer>[^.\r\n]+)\.",
                m =>
                {
                    changed = true;
                    string date = TranslateRecordProperName(m.Groups["date"].Value.Trim());
                    string killer = TranslateRecordFinalName(m.Groups["killer"].Value.Trim());
                    if (ContainsCyrillic(killer))
                    {
                        killer = MorphologyService.Decline(killer, MorphCase.Nom);
                    }
                    return m.Groups["prefix"].Value + "В " + m.Groups["day"].Value +
                           "-й день " + date + " вас убил " + killer + ".";
                },
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(100));

            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                @"(?<prefix>(?:\{\{[A-Za-z&]+\|[^{}\r\n]*\}\}|[·•*])\s*)?You journeyed to (?<place>[^.\r\n]+)\.",
                m =>
                {
                    changed = true;
                    string place = TranslateRecordProperName(m.Groups["place"].Value.Trim());
                    return m.Groups["prefix"].Value + "Вы отправились в " + place + ".";
                },
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(100));

            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                @"^(\s*)You were killed by (?:a |an )?(?<killer>[^.\r\n]+)\.",
                m =>
                {
                    changed = true;
                    string killer = TranslateRecordFinalName(m.Groups["killer"].Value.Trim());
                    return m.Groups[1].Value + "Вас убил " + killer + ".";
                },
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline,
                TimeSpan.FromMilliseconds(100));



            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"(?<prefix>\{\{[A-Za-z&]+\|[^{}\r\n]*\}\}\s*)?You discovered the location of (?<place>[^.\r\n]+)\.",

                m =>

                {

                    changed = true;

                    return m.Groups["prefix"].Value + "Вы обнаружили местоположение " +

                           TranslateRecordProperName(m.Groups["place"].Value.Trim()) + ".";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));



            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"(?<prefix>\{\{[A-Za-z&]+\|[^{}\r\n]*\}\}\s*)?You read (?<title>[^.\r\n]+)\.",

                m =>

                {

                    changed = true;

                    return m.Groups["prefix"].Value + "Вы прочитали «" +

                           TranslateRecordBookTitle(m.Groups["title"].Value.Trim()) + "».";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));



            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"(?<prefix>\{\{[A-Za-z&]+\|[^{}\r\n]*\}\}\s*)?You convinced (?<article>a )?(?<target>\{\{(?<tag>[A-Za-z&]+)\|(?<word>[^{}\r\n]+)\}\}|[A-Za-z][A-Za-z-]*) to join your cause\.",

                m =>

                {

                    changed = true;

                    string word = TranslateRecordAccusative(m.Groups["word"].Success

                        ? m.Groups["word"].Value

                        : m.Groups["target"].Value);

                    string target = m.Groups["word"].Success

                        ? "{{" + m.Groups["tag"].Value + "|" + word + "}}"

                        : word;

                    return m.Groups["prefix"].Value + "Вы убедили " + target +

                           " присоединиться к вашему делу.";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));



            result = System.Text.RegularExpressions.Regex.Replace(

                result,

                @"(?<prefix>\{\{[A-Za-z&]+\|[^{}\r\n]*\}\}\s*)?In sacred ritual you shared your (?<water>\{\{(?<waterTag>[A-Za-z&]+)\|(?<waterWord>[^{}\r\n]+)\}\}|water) with (?<person>\{\{(?<personTag>[A-Za-z&]+)\|(?<personWord>[^{}\r\n]+)\}\}|[A-Za-z][A-Za-z-]*)\.",

                m =>

                {

                    changed = true;

                    string water = m.Groups["waterWord"].Success ? "водой" : "водой";

                    string waterResult = m.Groups["waterWord"].Success

                        ? "{{" + m.Groups["waterTag"].Value + "|" + water + "}}"

                        : water;

                    string personValue = m.Groups["personWord"].Success

                        ? TranslateRecordProperName(m.Groups["personWord"].Value)

                        : TranslateRecordProperName(m.Groups["person"].Value);

                    string personResult = m.Groups["personWord"].Success

                        ? "{{" + m.Groups["personTag"].Value + "|" + personValue + "}}"

                        : personValue;

                    return m.Groups["prefix"].Value + "В священном ритуале вы поделились своей " +

                           waterResult + " с " + personResult + ".";

                },

                System.Text.RegularExpressions.RegexOptions.IgnoreCase,

                TimeSpan.FromMilliseconds(100));



            // После специальных замен отдельные строки (например, название артефакта)

            // всё ещё могут быть обычными словарными ключами. Переводим их по одной строке,

            // не отдавая весь блок в опасный пословный fallback.

            string[] lines = result.Replace("\r\n", "\n").Split('\n');

            for (int i = 0; i < lines.Length; i++)

            {

                bool finalLineChanged;

                string translatedFinalLine = TranslateRecordFinalLine(lines[i], out finalLineChanged);

                if (finalLineChanged)

                {

                    lines[i] = translatedFinalLine;

                    changed = true;

                }

                else if (lines[i].IndexOf("The most advanced artifact", StringComparison.OrdinalIgnoreCase) >= 0)

                {

                    lines[i] = TranslateInternal(lines[i]);

                }

            }

            if (!changed) return false;

            output = string.Join("\n", lines);

            output = EnsureVersionBannerAttribution(output);

            return true;

        }



        private static string TranslateRecordFinalLine(string line, out bool changed)

        {

            changed = false;

            if (string.IsNullOrEmpty(line)) return line;

            string result = line;

            result = System.Text.RegularExpressions.Regex.Replace(result, "Game summary for", "Итоги игры для",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            result = System.Text.RegularExpressions.Regex.Replace(result, "Chronology for", "Хронология для",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            result = System.Text.RegularExpressions.Regex.Replace(result, "Final messages for", "Последние сообщения для",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (result != line) changed = true;



            // В старом формате журнала перед сообщением стоят &K^k>^k &y... .

            // Отделяем эту служебную оболочку и ищем обычный словарный ключ внутри неё.

            var sentence = System.Text.RegularExpressions.Regex.Match(

                result,

                @"^(?<prefix>(?:&[a-zA-Z]|\^[a-zA-Z]>[^\s]*\s*|\^[a-zA-Z]|::\s*|▶|\{\{[^}]+\}\}|\s)*)(?<core>.+)$");

            if (!sentence.Success) return result;



            string prefix = sentence.Groups["prefix"].Value;

            string core = sentence.Groups["core"].Value.TrimEnd();

            string direct;

            if (staticDictionary.TryGetValue(core, out direct) && ContainsCyrillic(direct))

            {

                changed = true;

                return prefix + direct;

            }

            bool patSuccess;

            string patTrans = TryTranslatePattern(core, out patSuccess);

            if (patSuccess && ContainsCyrillic(patTrans))

            {

                changed = true;

                return prefix + patTrans;

            }

            string strictTrans = TranslateTextStrict(core);

            if (!string.IsNullOrEmpty(strictTrans) && strictTrans != core && ContainsCyrillic(strictTrans))

            {

                changed = true;

                return prefix + strictTrans;

            }



            var quest = System.Text.RegularExpressions.Regex.Match(

                core,

                @"^You have received a new quest, &W(?<name>.*?)&y!$",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (quest.Success)

            {

                changed = true;

                return prefix + "Вы получили новый квест, &W" +

                       TranslateRecordFinalName(quest.Groups["name"].Value) + "&y!";

            }



            var finished = System.Text.RegularExpressions.Regex.Match(

                core,

                @"^You have finished the step, &G(?<step>.*?)&y, of the quest &W(?<quest>.*?)&y!$",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (finished.Success)

            {

                changed = true;

                return prefix + "Вы завершили этап, &G" +

                       TranslateRecordFinalName(finished.Groups["step"].Value) +

                       "&y, квеста &W" +

                       TranslateRecordFinalName(finished.Groups["quest"].Value) + "&y!";

            }



            var excerpt = System.Text.RegularExpressions.Regex.Match(

                core,

                @"^You read one of the few legible excerpts from &Y(?<title>.*?)&y:$",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (excerpt.Success)

            {

                changed = true;

                return prefix + "Вы читаете один из немногих разборчивых отрывков из «&Y" +

                       TranslateRecordFinalName(excerpt.Groups["title"].Value) + "&y»:";

            }



            var take = System.Text.RegularExpressions.Regex.Match(

                core,

                @"^You take the (?<item>.+?) from the (?<direction>northwest|northeast|southwest|southeast|north|south|east|west)\.$",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (take.Success)

            {

                changed = true;

                string direction;

                switch (take.Groups["direction"].Value.ToLowerInvariant())

                {

                    case "northwest": direction = "с северо-запада"; break;

                    case "northeast": direction = "с северо-востока"; break;

                    case "southwest": direction = "с юго-запада"; break;

                    case "southeast": direction = "с юго-востока"; break;

                    case "north": direction = "с севера"; break;

                    case "south": direction = "с юга"; break;

                    case "east": direction = "с востока"; break;

                    default: direction = "с запада"; break;

                }

                return prefix + "Вы берёте " +

                       TranslateRecordFinalName("the " + take.Groups["item"].Value) +

                       " " + direction + ".";

            }



            var wade = System.Text.RegularExpressions.Regex.Match(

                core,

                @"^You wade through a pool of (?<gel>.+?)\.$",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (wade.Success)

            {

                changed = true;

                return prefix + "Вы идёте вброд через бассейн с " +

                       TranslateRecordFinalName(wade.Groups["gel"].Value) + ".";

            }



            var pass = System.Text.RegularExpressions.Regex.Match(

                core,

                @"^You pass by (?<article>a|an) (?<object>.+?)\.$",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (pass.Success)
            {
                changed = true;
                string rawObj = pass.Groups["object"].Value;
                string transObj = TranslateRecordFinalName(pass.Groups["article"].Value + " " + rawObj);
                if (ContainsCyrillic(transObj))
                {
                    transObj = MorphologyService.Decline(transObj, MorphCase.Gen);
                }
                return prefix + "Вы проходите мимо " + transObj + ".";
            }



            return result;

        }



        private static string TranslateRecordFinalName(string value)

        {

            string translated = TranslateInternal(value.Trim());

            return ContainsCyrillic(translated) ? translated : TransliterateLatinName(value.Trim());

        }



        internal static string TranslateProceduralProperName(string value) => TranslateRecordProperName(value);

        private static string TranslateRecordProperName(string value)

        {

            if (string.IsNullOrEmpty(value)) return value;

            string translated = TranslateInternal(value);

            return ContainsCyrillic(translated) ? translated : TransliterateLatinName(value);

        }



        private static string TranslateRecordAccusative(string value)

        {

            if (string.Equals(value, "salamander", StringComparison.OrdinalIgnoreCase) ||

                string.Equals(value, "саламандра", StringComparison.OrdinalIgnoreCase))

                return "саламандру";



            string translated = TranslateRecordProperName(value);

            return ContainsCyrillic(translated)

                ? MorphologyService.Decline(translated, MorphCase.Acc)

                : translated;

        }



        private static string TranslateRecordBookTitle(string title)

        {

            switch (title.Trim())

            {

                case "Stopped at a Burning Grease": return "Остановка у горящей смазки";

                case "Unable to Learn": return "Невозможно научиться";

                case "They Owe Us a Dying Animal": return "Они должны нам умирающее животное";

                case "The Underearth Tools One Needs": return "Необходимые инструменты Подземья";

                default:

                    string translated = TranslateInternal(title.Trim());

                    return ContainsCyrillic(translated) ? translated : TransliterateLatinName(title.Trim());

            }

        }



        // Единая внешняя точка логирования. Раньше LogAllGameplayText находился внизу

        // основного конвейера, поэтому его обходили кэш, ранние return (Records/имена/

        // уже русский текст) и часть специальных веток. Обёртка гарантирует, что любой

        // результат Translate — включая результат из кэша — попадёт в RAW/RES.

        private static readonly System.Text.RegularExpressions.Regex ShrineJourney = new System.Text.RegularExpressions.Regex(
            @"Deep in the wilds of the Market Oligarchy of (?<country>[\p{L} '-]{1,60}), (?<sultan>[\p{L} '-]{1,60}) discovered the Shrine at (?<shrine>[\p{L} '-]{1,60})\. There he befriended highly entropic beings and recorded the events of the last year of his life\.",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static readonly System.Text.RegularExpressions.Regex CrocRevelation = new System.Text.RegularExpressions.Regex(
            @"(?:(?:The foulness|foulness) of |грязь )(?<sultan>[\p{L} .'-]{1,65}) was revealed to the people (?:(?:of (?<village>[\p{L} '-]{1,60}) through (?<croc>[\p{L} '-]{1,60}), (?:legendary|легендарный) croc\.)|(?:""(?<village>[\p{L} '-]{1,60}) через (?<croc>[\p{L} '-]{1,60}), легендарный крокодил\.""))",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // These are display-only repairs for emitted prose and known legacy save
        // text. Do not edit historical objects, saved names, or game identifiers.
        private static string LoreName(string value)
        {
            var suffix = System.Text.RegularExpressions.Regex.Match(value, @" [IVXLCDM]+$");
            if (suffix.Success)
                return TransliterateLatinName(value.Substring(0, suffix.Index)) + suffix.Value;
            return TransliterateLatinName(value);
        }

        private static bool TryTranslateCuratedBookExcerpt(string source, out string translated)
        {
            translated = source;
            if (string.IsNullOrEmpty(source)
                || source.IndexOf("Creature from Raw Nuggets", StringComparison.Ordinal) < 0)
                return false;
            const string opening = "You read one of the few legible excerpts from ";
            const string passage = "\"I imagine you're off to do this only because similar objects are already familiar to all.\"";
            const string oldPassage = "\"Я мало что осталось, еще меньше похож на деревню, но ты волен отдыхать здесь, когда захочешь.\"";
            if (source.IndexOf(opening, StringComparison.Ordinal) < 0
                || (source.IndexOf(passage, StringComparison.Ordinal) < 0 && source.IndexOf(oldPassage, StringComparison.Ordinal) < 0))
                return false;
            translated = source.Replace(opening, "Вам удалось разобрать один из немногих уцелевших отрывков книги ")
                .Replace("Creature from Raw Nuggets", "«Существо из необработанных самородков»")
                .Replace(passage, "«Полагаю, ты берёшься за это только потому, что всем уже знакомы похожие предметы.»")
                .Replace(oldPassage, "«От меня мало что осталось, и я уже почти не похож на деревню. Но можешь отдыхать здесь, когда захочешь.»");
            return true;
        }

        // These exact creature descriptions use only English grammar tokens, not
        // dynamic names or game state. Russian neutral phrasing avoids emitting them.
        // Also recognize the exact mixed strings emitted by earlier versions.
        private static readonly Dictionary<string, string> CuratedCreatureDescriptions =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "The dog tutor's lips are slick from =pronouns.possessive= constant stream of gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "The dog tutor's lips are slick from his constant stream of gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "The dog tutor's lips are slick from his constant stream gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "dog tutor's lips are slick from his constant stream of gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "dog tutor's lips are slick from his constant stream gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "The dog tutor's lips are slick from her constant stream of gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "The dog tutor's lips are slick from her constant stream gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "dog tutor's lips are slick from her constant stream of gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "dog tutor's lips are slick from her constant stream gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "The dog tutor's lips are slick from their constant stream of gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "The dog tutor's lips are slick from their constant stream gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "dog tutor's lips are slick from their constant stream of gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "dog tutor's lips are slick from their constant stream gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "The dog tutor's lips are slick from its constant stream of gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "The dog tutor's lips are slick from its constant stream gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "dog tutor's lips are slick from its constant stream of gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "dog tutor's lips are slick from its constant stream gematrial growling, phonemes spun through numerological sieves, which the hounds are trained on.", "Губы псаря лоснятся от непрерывного гематриального рычания. Фонемы, просеянные сквозь нумерологические сита, служат для дрессировки гончих." },
                { "=pronouns.Possessive= leafy lobes flush and dampen with liquid.", "Мясистые доли листьев краснеют и покрываются влагой." },
                { "=pronouns.Possessive= ringed stems are bruised and discolored where the memory of rejection has swelled the sap in =pronouns.possessive= fruiting spurs. =pronouns.Subjective= =verb:slink:afterpronoun= across the vertical plane, greasing =pronouns.possessive= canes in lubricant and then dissolving them with a frying hiss.", "Кольчатые стебли покрыты вмятинами и пятнами: память об отвержении заставила сок вздуть плодовые отростки. Существо скользит по вертикальной поверхности, смазывает свои побеги, а затем растворяет их с шипением." },
                { "=pronouns.Subjective= =verb:are:afterpronoun= Spindle-limbed and skittish. Bits of =pronouns.possessive= silk home are stuck to =pronouns.possessive= underhairs.", "Тонкие, как веретёна, конечности выдают пугливое существо. К подшёрстку прилипли клочки шёлка из гнезда." },
                { "A greebled egg of metal and circuited glass was fished from the chromefall to be welded on and serve as spiritual center mass for a minyan of woodsprogs. =pronouns.Possessive= sensory pane remains unplanished, and so =pronouns.subjective= have yet to show the growth rings of communal meaning.", "Из хромового водопада выловили ребристое яйцо из металла и стекла с печатными дорожками. Его приварили, чтобы оно стало духовным центром общины древесных отпрысков. Сенсорная панель всё ещё не отполирована и пока не являет годичных колец общего смысла." },
                { "A slender figure is apparelled in wispy chrome beaten by hammer and vice to appear as bunched fabric and approximate the body politic. =pronouns.Possessive= faceplate is stamped with a neutral visage.", "Тонкий хром на стройной фигуре молотком и тисками превратили в подобие драпированной ткани, чтобы фигура напоминала тело Политии. На лицевой пластине выштамповано бесстрастное лицо." },
                { "Though yet young, =pronouns.subjective= =verb:have:afterpronoun= gathered wits beyond a hatchling's and now also =verb:gather:afterpronoun= tinsel trinkets to horde. By crushing polyps of coral in =pronouns.possessive= mouth and rolling the bits in sticky spit, =pronouns.subjective= =verb:craft:afterpronoun= gobbets of razor-sharp shrapnel to launch at those who threaten =pronouns.objective=.", "Существо ещё молодо, но куда смышлёнее птенца и уже копит блестящие безделушки. Оно дробит коралловых полипов зубами и скатывает осколки в липкой слюне: получаются острые комки, которыми можно обстрелять обидчиков." },
                { "Though yet young, =pronouns.subjective= =verb:have:afterpronoun= gathered wits beyond a hatchling's and now also =verb:gather:afterpronoun= weapons for better hunting. By breaking a chunk of coral along its shear lines and chewing it down, =pronouns.subjective= =verb:shape:afterpronoun= the debris into a fragile but deadly edge.", "Существо ещё молодо, но уже куда смышлёнее птенца и добывает себе оружие для охоты. Оно раскалывает коралл вдоль трещин и обгрызает осколки, придавая им хрупкую, но смертоносную кромку." },
                { "=pronouns.Possessive= sensory pane remains unplanished, and so =pronouns.subjective= have yet to show the growth rings of communal meaning.", "Сенсорная панель всё ещё не отполирована и пока не являет годичных колец общего смысла." },
                { "=pronouns.Possessive= faceplate is stamped with a neutral visage.", "На лицевой пластине выштамповано бесстрастное лицо." },
                { "By breaking a chunk of coral along its shear lines and chewing it down, =pronouns.subjective= =verb:shape:afterpronoun= the debris into a fragile but deadly edge.", "Существо раскалывает коралл вдоль трещин и обгрызает осколки, придавая им хрупкую, но смертоносную кромку." },
                { "A greebled egg of metal and circuited glass was fished from the chromefall to be welded on and serve as spiritual center mass for a minyan of woodsprogs. =pronouns.Possessive= sensory pane is fused at junction points to the selfsame mask of =pronouns.possessive= creator/minions, tied with ribbons of mossgrowth and wire.", "Из хромового водопада выловили ребристое яйцо из металла и стекла с печатными дорожками. Его приварили, чтобы оно стало духовным центром общины древесных отпрысков. Сенсорная панель спаяна с общей маской создателя и его слуг, перетянутой полосками мха и проволокой." },
                { "=pronouns.Possessive= sensory pane is fused at junction points to the selfsame mask of =pronouns.possessive= creator/minions, tied with ribbons of mossgrowth and wire.", "Сенсорная панель спаяна с общей маской создателя и его слуг, перетянутой полосками мха и проволокой." },
                { "Their кольцевидные стебли повреждены и обесцвечены там, где память об отказе привела к набуханию сока в плодовых шпорах their. They slink по вертикальной плоскости, смазывая their трости смазкой, а затем растворяя их с жарким шипением.", "Кольчатые стебли покрыты вмятинами и пятнами: память об отвержении заставила сок вздуть плодовые отростки. Существо скользит по вертикальной поверхности, смазывает свои побеги, а затем растворяет их с шипением." },
                { "их кольцевидные стебли повреждены и обесцвечены там, где память об отказе привела к набуханию сока в плодовых шпорах their. They slink по вертикальной плоскости, смазывая их трости смазкой, а затем растворяя их с жарким шипением.", "Кольчатые стебли покрыты вмятинами и пятнами: память об отвержении заставила сок вздуть плодовые отростки. Существо скользит по вертикальной поверхности, смазывает свои побеги, а затем растворяет их с шипением." },
                { "Their листовые доли краснеют и увлажняются жидкостью.", "Мясистые доли листьев краснеют и покрываются влагой." },
                { "Their остаётся неотполированной, поэтому they ещё не показала годичные кольца общего смысла.", "Сенсорная панель всё ещё не отполирована и пока не являет годичных колец общего смысла." },
                { "Из хромфолла было выловлено жёсткое яйцо из металла и узорчатого стекла, чтобы его приварить и сделать духовным центром миньяна из древесных ростков. Сенсорная панель Their остаётся неотполированной, поэтому they ещё не показала годичные кольца общего смысла.", "Из хромового водопада выловили ребристое яйцо из металла и стекла с печатными дорожками. Его приварили, чтобы оно стало духовным центром общины древесных отпрысков. Сенсорная панель всё ещё не отполирована и пока не являет годичных колец общего смысла." },
                { "Из хромфолла было выловлено жёсткое яйцо из металла и узорчатого стекла, чтобы его приварить и сделать духовным центром миньяна из древесных ростков. Сенсорная панель их остаётся неотполированной, поэтому they ещё не показала годичные кольца общего смысла.", "Из хромового водопада выловили ребристое яйцо из металла и стекла с печатными дорожками. Его приварили, чтобы оно стало духовным центром общины древесных отпрысков. Сенсорная панель всё ещё не отполирована и пока не являет годичных колец общего смысла." },
                { "he has еще молод, gathers ум, превосходящий разум птенца, а теперь еще и оружие для лучшей охоты. Разломав кусок коралла по линиям сдвига и пережевав его, he shapes обломки в хрупкую, но смертельную кромку.", "Существо ещё молодо, но уже куда смышлёнее птенца и добывает себе оружие для охоты. Оно раскалывает коралл вдоль трещин и обгрызает осколки, придавая им хрупкую, но смертоносную кромку." },
                { "Хотя he has еще молод, gathers ум, превосходящий разум птенца, а теперь еще и оружие для лучшей охоты. Разломав кусок коралла по линиям сдвига и пережевав его, he shapes обломки в хрупкую, но смертельную кромку.", "Существо ещё молодо, но уже куда смышлёнее птенца и добывает себе оружие для охоты. Оно раскалывает коралл вдоль трещин и обгрызает осколки, придавая им хрупкую, но смертоносную кромку." },
                { "Their соединена в точках соединения с той же маской создателя/миньона their, привязанной лентами из мха и проволокой.", "Сенсорная панель спаяна с общей маской создателя и его слуг, перетянутой полосками мха и проволокой." },
                { "Из хромфолла было выловлено жёсткое яйцо из металла и узорчатого стекла, чтобы его приварить и послужить духовным центром миньяна из древесных ростков. Сенсорная панель Their соединена в точках соединения с той же маской создателя/миньона their, привязанной лентами из мха и проволокой.", "Из хромового водопада выловили ребристое яйцо из металла и стекла с печатными дорожками. Его приварили, чтобы оно стало духовным центром общины древесных отпрысков. Сенсорная панель спаяна с общей маской создателя и его слуг, перетянутой полосками мха и проволокой." },
                { "Из хромфолла было выловлено жёсткое яйцо из металла и узорчатого стекла, чтобы его приварить и послужить духовным центром миньяна из древесных ростков. Сенсорная панель их соединена в точках соединения с той же маской создателя/миньона their, привязанной лентами из мха и проволокой.", "Из хромового водопада выловили ребристое яйцо из металла и стекла с печатными дорожками. Его приварили, чтобы оно стало духовным центром общины древесных отпрысков. Сенсорная панель спаяна с общей маской создателя и его слуг, перетянутой полосками мха и проволокой." },
                { "It is с веретенообразными конечностями и пугливы. Кусочки домашнего шёлка its прилипли к подшёрстку its.", "Тонкие, как веретёна, конечности выдают пугливое существо. К подшёрстку прилипли клочки шёлка из гнезда." },
                { "Anxious legs, grown longer in the vacated space around =pronouns.objective=, ply the mineral dirt. A drop of gastric flux sloshes inside =pronouns.possessive= stomach-orb, powering =pronouns.possessive= instinctual rotation of the local ley.", "Беспокойные ноги вытянулись в расступившемся пространстве и бороздят минеральный грунт. В шарообразном желудке плещется капля желудочного флюса, приводя в движение местную силовую линию." },
                { "Тревожные ноги, удлинившиеся на освободившемся пространстве вокруг it, бороздят минеральную грязь. Капля желудочного потока плещется внутри its сферы желудка, вызывая its инстинктивное вращение локального лей.", "Беспокойные ноги вытянулись в расступившемся пространстве и бороздят минеральный грунт. В шарообразном желудке плещется капля желудочного флюса, приводя в движение местную силовую линию." },
                { "A hood shades =pronouns.possessive= face from the salt sun and the halogen lamps of the vacated underearth. =pronouns.Possessive= cloak bulges around a scrapbag slung about =pronouns.possessive= waist, and =pronouns.possessive= core is tense with the promise of the chase.", "Капюшон укрывает лицо от соляного солнца и галогенных ламп заброшенного подземелья. Под плащом на поясе топорщится мешок для лома. Всё тело напряжено в предвкушении погони." },
                { "Капюшон закрывает лицо his от соленого солнца и галогенных ламп опустевшего подземелья. Плащ His выпирает вокруг мешка для мусора, висящего на талии his, и ядро his напрягается от предвкушения погони.", "Капюшон укрывает лицо от соляного солнца и галогенных ламп заброшенного подземелья. Под плащом на поясе топорщится мешок для лома. Всё тело напряжено в предвкушении погони." },
                { "Shot ink decorates the dulla on =pronouns.possessive= long neck in one of the thousand patterns of the camelfolk. =pronouns.Possessive= ears are arrayed with gilded rings, and eyelashes flow down =pronouns.possessive= face like watervine fronds. Across =pronouns.possessive= back, a hump of moistured and healthy fat pushes =pronouns.possessive= center of mass skyward.", "На дулле длинной шеи выведен чернилами один из тысячи узоров верблюжьего народа. В ушах поблёскивают позолоченные кольца, а ресницы спускаются по лицу, словно листья водяной лозы. Упитанный горб на спине высоко поднимает центр тяжести." },
                { "Чернила украшают дуллу на длинной шее his в одном из тысяч узоров верблюжьего народа. His уши украшены позолоченными кольцами, а ресницы стекают по his лицу, как листья водяной лозы. На спине his горб влажного и здорового жира толкает центр массы his вверх.", "На дулле длинной шеи выведен чернилами один из тысячи узоров верблюжьего народа. В ушах поблёскивают позолоченные кольца, а ресницы спускаются по лицу, словно листья водяной лозы. Упитанный горб на спине высоко поднимает центр тяжести." },
                { "Leathery wings bat smoke off =pronouns.possessive= shimmering aura, and =pronouns.possessive= S-shape bod ripples across their waves of air. =pronouns.Possessive= plumage is bright with the singe of carnelian breath.", "Кожистые крылья разгоняют дым вокруг мерцающего ореола. Изогнутое буквой S тело покачивается на поднятых крыльями волнах воздуха. Оперение ярко горит подпалинами от сердоликового дыхания." },
                { "Кожистые крылья отбрасывают дым от мерцающей ауры his, а тело his S-образной формы колеблется по волнам воздуха. Оперение His ярко опалено сердоликовым дыханием.", "Кожистые крылья разгоняют дым вокруг мерцающего ореола. Изогнутое буквой S тело покачивается на поднятых крыльями волнах воздуха. Оперение ярко горит подпалинами от сердоликового дыхания." },
                { "Кожистые крылья отбрасывают дым от мерцающей ауры его, а тело his S-образной формы колеблется по волнам воздуха. Оперение His ярко опалено сердоликовым дыханием.", "Кожистые крылья разгоняют дым вокруг мерцающего ореола. Изогнутое буквой S тело покачивается на поднятых крыльями волнах воздуха. Оперение ярко горит подпалинами от сердоликового дыхания." },
                { "A pair of spitdrool snouts snap at each other's hairy ear. =pronouns.Possessive= hocks are widened to bear more weight than =pronouns.possessive= one-headed cousins, and =pronouns.subjective= =verb:squeal:afterpronoun= with the choler of a twice-hungry animal.", "Две слюнявые морды так и норовят цапнуть друг друга за волосатое ухо. Мощные скакательные суставы выдерживают больший вес, чем у одноголовых сородичей. Зверь визжит с яростью вдвойне голодной твари." },
                { "Пара слюнявых морд щелкает друг друга за волосатые уши. His скакательные суставы расширены, чтобы выдерживать больший вес, чем his одноголовые сородичи, а he squeals - с раздражительностью дважды голодного животного.", "Две слюнявые морды так и норовят цапнуть друг друга за волосатое ухо. Мощные скакательные суставы выдерживают больший вес, чем у одноголовых сородичей. Зверь визжит с яростью вдвойне голодной твари." },
                { "Пара слюнявых морд щелкает друг друга за волосатые уши. His скакательные суставы расширены, чтобы выдерживать больший вес, чем his одноголовые сородичи, а he визги — с раздражительностью дважды голодного животного.", "Две слюнявые морды так и норовят цапнуть друг друга за волосатое ухо. Мощные скакательные суставы выдерживают больший вес, чем у одноголовых сородичей. Зверь визжит с яростью вдвойне голодной твари." },
                { "Tongs clip between =pronouns.possessive= soot-seared apron and the barrel of =pronouns.possessive= chest. =pronouns.Subjective= =verb:clasp:afterpronoun= a swivel knife and hammer for working leather and metal.", "Между закопчённым фартуком и широкой грудью зажаты щипцы. В руках — поворотный нож и молоток для работы с кожей и металлом." },
                { "Щипцы зажаты между пропитанным сажей фартуком his и грудью his. He clasps поворотный нож и молоток для обработки кожи и металла.", "Между закопчённым фартуком и широкой грудью зажаты щипцы. В руках — поворотный нож и молоток для работы с кожей и металлом." },
                { "Oiled and brushed mail hang across =pronouns.possessive= crooked spine and salient jaw. The color too was sucked out of =pronouns.possessive= irises by =pronouns.possessive= tangled lineage, and =pronouns.possessive= wet rosy lips catch the light and toss it back across a sharp sneer. =pronouns.Possessive= chest is exploded upward in emulation of =pronouns.possessive= advanced peerage.", "На сутулой спине и выступающей челюсти поблёскивает начищенная, смазанная маслом кольчуга. Причудливая родословная точно вымыла цвет из радужек, а влажные розовые губы вспыхивают на свету, кривясь в усмешке. Грудь выставлена колесом, как подобает знати." },
                { "Промасленная и отполированная кольчуга висит на изогнутом позвоночнике his и выдающейся челюсти. Цвет также был высосан из his ирисов his запутанной родословной, и his влажные розовые губы ловят свет и отбрасывают его обратно в резкой усмешке. His грудь выпячена вперёд в подражание his знатным предкам.", "На сутулой спине и выступающей челюсти поблёскивает начищенная, смазанная маслом кольчуга. Причудливая родословная точно вымыла цвет из радужек, а влажные розовые губы вспыхивают на свету, кривясь в усмешке. Грудь выставлена колесом, как подобает знати." },
                { "Oiled and brushed mail hang across =pronouns.possessive= crooked spine and salient jaw. The color too was sucked out of =pronouns.possessive= irises by =pronouns.possessive= tangled lineage, and =pronouns.possessive= wet rosy lips catch the light and toss it back across a sharp sneer. =pronouns.Subjective==verb:'re:afterpronoun= puffed up in emulation of =pronouns.possessive= peerage and the symbol of =pronouns.possessive= sword.", "На сутулой спине и выступающей челюсти поблёскивает начищенная, смазанная маслом кольчуга. Причудливая родословная точно вымыла цвет из радужек, а влажные розовые губы вспыхивают на свету, кривясь в усмешке. В напыщенной осанке читаются и знатный титул, и знаки на мече." },
                { "Промасленная и отполированная кольчуга висит на изогнутом позвоночнике his и выступающей челюсти. Цвет также был высосан из his ирисов his запутанным родом, и his влажные розовые губы ловят свет и отбрасывают его обратно в резкой усмешке. He's напыщенный, подражая пэрству his и символу меча his.", "На сутулой спине и выступающей челюсти поблёскивает начищенная, смазанная маслом кольчуга. Причудливая родословная точно вымыла цвет из радужек, а влажные розовые губы вспыхивают на свету, кривясь в усмешке. В напыщенной осанке читаются и знатный титул, и знаки на мече." },
                { "Oiled and brushed mail hang across =pronouns.possessive= crooked spine and salient jaw. The color too was sucked out of =pronouns.possessive= irises by =pronouns.possessive= tangled lineage, and =pronouns.possessive= wet rosy lips catch the light and toss it back across a sharp sneer. =pronouns.Subjective==verb:'re:afterpronoun= saddled under the weight of the Holy Rhombus.", "На сутулой спине и выступающей челюсти поблёскивает начищенная, смазанная маслом кольчуга. Причудливая родословная точно вымыла цвет из радужек, а влажные розовые губы вспыхивают на свету, кривясь в усмешке. На плечи давит тяжесть Священного Ромба." },
                { "Oiled and brushed mail hang across =pronouns.possessive= crooked spine and salient jaw. The color too was sucked out of =pronouns.possessive= irises by =pronouns.possessive= tangled lineage, and =pronouns.possessive= wet rosy lips catch the light and toss it back across a sharp sneer. =pronouns.Possessive= hands stick to the cold barrel of =pronouns.possessive= gun.", "На сутулой спине и выступающей челюсти поблёскивает начищенная, смазанная маслом кольчуга. Причудливая родословная точно вымыла цвет из радужек, а влажные розовые губы вспыхивают на свету, кривясь в усмешке. Ладони прижаты к холодному стволу ружья." },
                { "Oiled and brushed mail hang across =pronouns.possessive= crooked spine and salient jaw. The color too was sucked out of =pronouns.possessive= irises by =pronouns.possessive= tangled lineage, and =pronouns.possessive= wet rosy lips catch the light and toss it back across a sharp sneer.", "На сутулой спине и выступающей челюсти поблёскивает начищенная, смазанная маслом кольчуга. Причудливая родословная точно вымыла цвет из радужек, а влажные розовые губы вспыхивают на свету, кривясь в усмешке." },
                { "At a register under the falsetto chiming of =pronouns.possessive= choralers, the priest intones verses from the Canticles Chromaic. Arm gestures of emphasis blow the sleeves of =pronouns.possessive= robe out to great sails, swelling on the ecstatic air.", "Чуть ниже звонкого фальцета хора священник выводит стихи из Хроматических песнопений. Выразительные взмахи рук расправляют рукава рясы: те вздуваются, как паруса на волне восторга." },
                { "В регистре под фальцетные перезвоны his хоралистов священник поет стихи из Хроматических песнопений. Подчеркивающими жестами рук рукава мантии his распускаются в огромные паруса, раздуваясь от восторженного воздуха.", "Чуть ниже звонкого фальцета хора священник выводит стихи из Хроматических песнопений. Выразительные взмахи рук расправляют рукава рясы: те вздуваются, как паруса на волне восторга." },
                { "The goat herder slouches in the heat. A beaten, leather hat is pulled low over =pronouns.possessive= eyes and sweat glistens on the scruffs of hair on =pronouns.possessive= cheeks. =pronouns.Possessive= hands are caked in mud and salt.", "Пастух сутулится от зноя. Потёртая кожаная шляпа надвинута на самые глаза, на волосках щёк блестит пот. Руки покрыты коркой грязи и соли." },
                { "Пастух коз сутулится от жары. Потертая кожаная шляпа низко надвинута на глаза his, а на загривках волос на щеках his блестит пот. His руки в грязи и соли.", "Пастух сутулится от зноя. Потёртая кожаная шляпа надвинута на самые глаза, на волосках щёк блестит пот. Руки покрыты коркой грязи и соли." },
                { "Пастух коз сутулится от жары. Потертая кожаная шляпа низко надвинута на глаза его, а на загривках волос на щеках his блестит пот. His руки в грязи и соли.", "Пастух сутулится от зноя. Потёртая кожаная шляпа надвинута на самые глаза, на волосках щёк блестит пот. Руки покрыты коркой грязи и соли." },
                { "A giant, spotted keel pushes against =pronouns.possessive= acid-moist membrane. Burnt air puffs down the radula, and =pronouns.possessive= pores leak a digestive liquor.", "Гигантский пятнистый киль напирает на влажную от кислоты перепонку. По радуле проходит горячий воздух, а из пор сочится пищеварительная жидкость." },
                { "Гигантский пятнистый киль упирается в кислотно-влажную мембрану its. Сгоревший воздух попадает в радулу, и из its пор выходит пищеварительная жидкость.", "Гигантский пятнистый киль напирает на влажную от кислоты перепонку. По радуле проходит горячий воздух, а из пор сочится пищеварительная жидкость." },
                { "Braided tassels spill out of the shadows to frame a blank countenance, and the pleats of a sarong thrash to an unfelt wind. =pronouns.Possessive= goatish stirring is refracted on the boundaries of sight's prism; =pronouns.possessive= horned figure appears underlaid to reality, like a grayscale dream.", "Из тени выступают плетёные кисточки, обрамляющие безликую голову. Складки саронга хлопают на неощутимом ветру. Козлиные движения преломляются на грани видимого: рогатая фигура проступает за реальностью, словно чёрно-белый сон." },
                { "Плетеные кисточки выступают из тени, обрамляя пустое лицо, а складки саронга развеваются на неощутимом ветру. His козлиное шевеление преломляется на границах призмы зрения; his рогатая фигура предстаёт подложенной реальности, словно сон в оттенках серого.", "Из тени выступают плетёные кисточки, обрамляющие безликую голову. Складки саронга хлопают на неощутимом ветру. Козлиные движения преломляются на грани видимого: рогатая фигура проступает за реальностью, словно чёрно-белый сон." },
                { "The patchwork of ash and dirt-caked hides make a gradient of flesh across the hermit's body. =pronouns.Possessive= hair has knotted into a rat's nest. =pronouns.Subjective= =verb:scream:afterpronoun= in a tongue of =pronouns.possessive= own invention.", "На теле отшельника зола и корки грязных шкур сливаются с кожей. Волосы спутались в крысиное гнездо. Отшельник вопит на языке собственного изобретения." },
                { "Лоскутное одеяло из пепла и грязных шкур образует градиент плоти по телу отшельника. His волосы сплелись в крысиное гнездо. He screams на языке his собственного изобретения.", "На теле отшельника зола и корки грязных шкур сливаются с кожей. Волосы спутались в крысиное гнездо. Отшельник вопит на языке собственного изобретения." },
                { "=pronouns.Possessive= cylindric head is embellished with a frilly crest whose symbolism is unknown. =pronouns.Subjective= dutifully =verb:march:afterpronoun= on a pair of chrome pistons toward =pronouns.possessive= final purpose.", "На цилиндрической голове красуется гофрированный гребень неизвестного значения. На двух хромированных поршнях машина исправно шагает к конечной цели." },
                { "Цилиндрическая голова Its украшена оборчатым гребнем, символика которого неизвестна. It послушно marches на паре хромированных поршней в направлении its конечной цели.", "На цилиндрической голове красуется гофрированный гребень неизвестного значения. На двух хромированных поршнях машина исправно шагает к конечной цели." },
                { "Цилиндрическая голова Его украшена оборчатым гребнем, символика которого неизвестна. It послушно marches на паре хромированных поршней в направлении its конечной цели.", "На цилиндрической голове красуется гофрированный гребень неизвестного значения. На двух хромированных поршнях машина исправно шагает к конечной цели." },
                { "Bonnet blue wings contour to =pronouns.possessive= abdominal balloon, puffed out to blimpish volume by the garbage =pronouns.subjective= =verb:have:afterpronoun= eaten.", "Чепчик синих крыльев огибает раздутый живот. Проглоченный мусор раздувает его до размеров дирижабля." },
                { "Синие крылья шляпки очерчены its брюшным баллоном, раздутым до размеров дирижабля из-за съеденного мусора it has.", "Чепчик синих крыльев огибает раздутый живот. Проглоченный мусор раздувает его до размеров дирижабля." },
                { "Wet nostrils flare at the seat of =pronouns.possessive= dropped snout, and furry arms wave in unpredicted motions. =pronouns.Possessive= eyes are full of stony mischief.", "Над опущенной мордой раздуваются влажные ноздри. Мохнатые руки то и дело взмахивают невпопад. В каменных глазах таится озорство." },
                { "Влажные ноздри раздуваются у основания his опущенной морды, а мохнатые руки машут непредсказуемыми движениями. His глаза полны каменного озорства.", "Над опущенной мордой раздуваются влажные ноздри. Мохнатые руки то и дело взмахивают невпопад. В каменных глазах таится озорство." },
                { "Влажные ноздри раздуваются у основания его опущенной морды, а мохнатые руки машут непредсказуемыми движениями. His глаза полны каменного озорства.", "Над опущенной мордой раздуваются влажные ноздри. Мохнатые руки то и дело взмахивают невпопад. В каменных глазах таится озорство." },
                { "An avalanche of salt off a pretender dune reveals something out of the late world's aching dream: a living iodine grotto, nurtured to =pronouns.possessive= implausible size by the vast and buoyant waveplain of Moghra'yi. A rain curtain of glass streams across the inflow of =pronouns.possessive= filter feed, and behind, the ingested planet is laid in pulverized tracts.", "С ложной дюны сходит соляная лавина. Из-под неё проступает видение из тревожного сна уходящего мира: живой йодный грот, разросшийся до немыслимых размеров на зыбких просторах Мограйи. Дождь из стекла струится поперёк потока, из которого грот отцеживает пищу. Позади полосами тянется съеденная планета, растёртая в прах." },
                { "Соляная лавина с дюной-претендента открывает нечто из мучительной мечты позднего мира: живой йодный грот, взращенный до its невероятных размеров обширной и плавучей волновой равниной Мограйи. Дождевая завеса из стекла струится поперек притока its фильтрующего материала, а за ним в виде измельченных кусков лежит поглощённая планета.", "С ложной дюны сходит соляная лавина. Из-под неё проступает видение из тревожного сна уходящего мира: живой йодный грот, разросшийся до немыслимых размеров на зыбких просторах Мограйи. Дождь из стекла струится поперёк потока, из которого грот отцеживает пищу. Позади полосами тянется съеденная планета, растёртая в прах." },
                { "A ternion of transformations are given sharp shape against the fuzzy physics of earth-time. The triangle is inert and of an algebraic substance, but stillness slides off =pronouns.possessive= colorless arms; objects around =pronouns.objective= are forced into sets unfamiliar.", "Три превращения обретают чёткий контур на фоне зыбкой физики земного времени. Треугольник неподвижен, его вещество алгебраично. Но покой соскальзывает с бесцветных рук, и всё вокруг поневоле складывается в незнакомые множества." },
                { "Тернион преобразований обретает четкую форму на фоне нечеткой физики земного времени. Треугольник инертен и имеет алгебраическую субстанцию, но неподвижность соскальзывает с its бесцветных рук; объекты вокруг it помещаются в незнакомые наборы.", "Три превращения обретают чёткий контур на фоне зыбкой физики земного времени. Треугольник неподвижен, его вещество алгебраично. Но покой соскальзывает с бесцветных рук, и всё вокруг поневоле складывается в незнакомые множества." },
                { "A mane courses over =pronouns.possessive= large and sloping beast shoulders and spends its weight in auburn locks. =pronouns.Possessive= bone and velvet antlers fork into fractals.", "Густая грива ниспадает каштановыми локонами на широкие покатые плечи зверя. Рога из кости и бархата ветвятся фракталами." },
                { "Грива лежит на his больших и покатых плечах зверя и проводит свой вес в каштановых локонах. His кость и бархатные рога разветвляются на фракталы.", "Густая грива ниспадает каштановыми локонами на широкие покатые плечи зверя. Рога из кости и бархата ветвятся фракталами." },
                { "=pronouns.Possessive= curling horns are incised with the weathering script of time, and =pronouns.subjective= =verb:chew:afterpronoun= cud without a care for the mess in =pronouns.possessive= hairknot beard.", "На витых рогах время высекло свои письмена. Существо жуёт жвачку, не обращая внимания на спутанную бороду." },
                { "His вьющиеся рога прорезаны следами выветривания времени, а он жующий жвачку, не обращая внимания на беспорядок в бороде his.", "На витых рогах время высекло свои письмена. Существо жуёт жвачку, не обращая внимания на спутанную бороду." },
                { "=pronouns.Subjective==verb:'ve:afterpronoun= woven a leather chin strap between =pronouns.possessive= fingers. Pelts of a dozen animals hang from =pronouns.possessive= shoulder.", "Между пальцами переплетён кожаный ремешок для подбородка. С плеча свисают шкуры дюжины зверей." },
                { "She's сплёл кожаный ремешок для подбородка между her пальцами. Шкуры дюжины животных свисают с плеча her.", "Между пальцами переплетён кожаный ремешок для подбородка. С плеча свисают шкуры дюжины зверей." },
                { "A dyad of ladder braids frame =pronouns.possessive= face like circuit marginalia in the Canticles Chromaic. =pronouns.Possessive= broad shoulders and traps bear the imprint signature of plying the soldering beam and egis, tools of craft that dual as sacred armaments.", "Две ступенчатые косы обрамляют лицо, словно дорожки на полях Хроматических песнопений. На широких плечах и мышцах шеи заметен след работы с паяльным лучом и эгидой: это и ремесленные инструменты, и священное оружие." },
                { "Диада лестничных кос обрамляет his лицо, как контурные маргиналии в Хроматических Песнопениях. His широкие плечи и трапеции несут отпечаток работы с паяльным лучом и эгисом — инструментами ремесла, что служат и священным оружием.", "Две ступенчатые косы обрамляют лицо, словно дорожки на полях Хроматических песнопений. На широких плечах и мышцах шеи заметен след работы с паяльным лучом и эгидой: это и ремесленные инструменты, и священное оружие." },
                { "Диада лестничных кос обрамляет его лицо, как контурные маргиналии в Хроматических Песнопениях. His широкие плечи и трапеции несут отпечаток работы с паяльным лучом и эгисом — инструментами ремесла, что служат и священным оружием.", "Две ступенчатые косы обрамляют лицо, словно дорожки на полях Хроматических песнопений. На широких плечах и мышцах шеи заметен след работы с паяльным лучом и эгидой: это и ремесленные инструменты, и священное оружие." },
                { "A greasy sac of ooze gyres over the floor in spiral-step. Under =pronouns.possessive= membrane, a shoal of spitbright eels slither for freedom.", "Жирный мешок слизи кружит по полу, описывая спираль. Под оболочкой мечется косяк ярких угрей, ищущих выход." },
                { "Жирный мешок слизи кружится по полу спиральными шагами. Под мембраной its стая ярких угрей скользит в поисках свободы.", "Жирный мешок слизи кружит по полу, описывая спираль. Под оболочкой мечется косяк ярких угрей, ищущих выход." },
                { "A greasy sac of goo gyres over the floor in spiral-step. Under =pronouns.possessive= membrane, a shoal of spitbright eels slither for freedom.", "Жирный мешок студенистой массы кружит по полу, описывая спираль. Под оболочкой мечется косяк ярких угрей, ищущих выход." },
                { "Long fur-dressed limbs spring =pronouns.possessive= slender frame across the brachiated world. One eye breaks the plane of =pronouns.possessive= naked face; a lack of depth perception might inhibit =pronouns.possessive= throwing efficacy were =pronouns.subjective= not able to triangulate a target with =pronouns.possessive= duplicates.", "Длинные мохнатые конечности пружинисто несут гибкое тело по ветвистому миру. Единственный глаз выступает над плоскостью голого лица. Без объёмного зрения трудно метко бросать, но двойники позволяют определить положение цели по нескольким линиям взгляда." },
                { "Длинные, покрытые мехом конечности весят his стройное тело по плечистому миру. Один глаз выходит за плоскость обнаженного лица his; отсутствие восприятия глубины могло бы снизить эффективность броска his, если бы he не смог триангулировать цель с помощью his дубликатов.", "Длинные мохнатые конечности пружинисто несут гибкое тело по ветвистому миру. Единственный глаз выступает над плоскостью голого лица. Без объёмного зрения трудно метко бросать, но двойники позволяют определить положение цели по нескольким линиям взгляда." },
                { "A figure is marked by star orchid robes as a votary of the Gyre and reveler in the metamorphic numen. Nails filth-black flash from out =pronouns.possessive= sleeve in a gesture-poem to say that plague is but transmutation, death is the ladder to life, and the existence of children proves the prelacy of raw growth. The rhythm of =pronouns.possessive= steps contain no pattern.", "Одеяние из звёздных орхидей выдаёт служителя Вихря, почитателя божественного преображения. Из рукава мелькают чёрные от грязи ногти. Они складываются в поэму жестов: чума лишь меняет облик, смерть ведёт к жизни, а появление детей доказывает власть необузданного роста. В поступи нет ни малейшей закономерности." },
                { "Фигура отмечена облачением звездчатой орхидеи как приверженец Круговорота и гуляка в метаморфическом нумене. Гвозди грязно-черной вспышки из рукава his в жесте-поэме, в котором говорится, что чума - это всего лишь трансмутация, смерть - это лестница в жизнь, а существование детей доказывает господство сырого роста. Ритм his шагов не содержит закономерностей.", "Одеяние из звёздных орхидей выдаёт служителя Вихря, почитателя божественного преображения. Из рукава мелькают чёрные от грязи ногти. Они складываются в поэму жестов: чума лишь меняет облик, смерть ведёт к жизни, а появление детей доказывает власть необузданного роста. В поступи нет ни малейшей закономерности." },
                { "Фигура отмечена облачением звездчатой орхидеи как приверженец Круговорота и гуляка в метаморфическом нумене. Гвозди грязно-черной вспышки из рукава his в жесте-поэме, в котором говорится, что чума — это всего лишь трансмутация, смерть — это лестница в жизнь, а существование детей доказывает господство сырого роста. Ритм his шагов не содержит закономерностей.", "Одеяние из звёздных орхидей выдаёт служителя Вихря, почитателя божественного преображения. Из рукава мелькают чёрные от грязи ногти. Они складываются в поэму жестов: чума лишь меняет облик, смерть ведёт к жизни, а появление детей доказывает власть необузданного роста. В поступи нет ни малейшей закономерности." },
                { "A braid of roasted frogskin stretches taut over =pronouns.possessive= swollen pectorals and fastens a satchel to =pronouns.possessive= hip. =pronouns.Possessive= hooves are stained with an unclassified mixture of blood, and spittle flies from =pronouns.possessive= bleating mouth into a tuft of scraggle chin-hair.", "Плетёный ремень из жареной лягушачьей кожи туго перетягивает вздутую грудь и держит сумку на бедре. Копыта в пятнах непонятно чьей крови. Слюна из блеющего рта летит на клочковатую бороду." },
                { "Коса из жареной лягушачьей кожи туго натягивается на his раздутые грудные мышцы и пристегивает сумку к бедру his. Копыта His испачканы неклассифицированной смесью крови, а слюна летит из блеющего рта his в пучок всклокоченных волос на подбородке.", "Плетёный ремень из жареной лягушачьей кожи туго перетягивает вздутую грудь и держит сумку на бедре. Копыта в пятнах непонятно чьей крови. Слюна из блеющего рта летит на клочковатую бороду." },
                { "A chiliad chitter-totters bugcrawl the S-shaped lifething across the ground. =pronouns.Possessive= chitin discs sharpen to quill points in tufts along =pronouns.possessive= back, outnumbering even =pronouns.possessive= legs by hundreds.", "Тысяча мелких жуков, стрекоча и пошатываясь, тащит по земле S-образную тварь. Хитиновые пластинки на спине стягиваются в пучки острых игл: их на сотни больше, чем ног." },
                { "Тысяча мелких жучков, шатаясь, ползает по земле, образуя S-образное живое существо. Its хитиновые диски заостряются до игольчатых кончиков пучками вдоль its спины, превосходя по численности даже its ноги на сотни.", "Тысяча мелких жуков, стрекоча и пошатываясь, тащит по земле S-образную тварь. Хитиновые пластинки на спине стягиваются в пучки острых игл: их на сотни больше, чем ног." },
                { "This svardym has done what so few others have: =pronouns.subjective==verb:'ve:afterpronoun= aged. Wart-brained and weightier than =pronouns.possessive= kin, =pronouns.subjective= =verb:roam:afterpronoun= the country with =pronouns.possessive= underlings, cloak-swathed, looking for prey vulnerable to =pronouns.possessive= psychal deviations.", "Этот свардим достиг того, что удаётся немногим: дожил до старости. Бородавчатый, тяжеловесный даже по меркам сородичей, он бродит по округе со свитой в плащах и высматривает добычу, уязвимую для его психических аномалий." },
                { "Этот свардым сделал то, что смогли сделать немногие: he's постарел. Бородавок и весомее, чем his родственник, he roams страна с his подчиненными, закутанными в плащи, ищущими добычу, уязвимую к his психическим отклонениям.", "Этот свардим достиг того, что удаётся немногим: дожил до старости. Бородавчатый, тяжеловесный даже по меркам сородичей, он бродит по округе со свитой в плащах и высматривает добычу, уязвимую для его психических аномалий." },
                { "Этот свардым сделал то, что смогли сделать немногие: he's постарел. Бородавок и весомее, чем его родственник, he roams страна с his подчиненными, закутанными в плащи, ищущими добычу, уязвимую к егу психическим отклонениям.", "Этот свардим достиг того, что удаётся немногим: дожил до старости. Бородавчатый, тяжеловесный даже по меркам сородичей, он бродит по округе со свитой в плащах и высматривает добычу, уязвимую для его психических аномалий." },
                { "Tussocks of fur dress skin stretched over taut muscle. Upright =pronouns.subjective= =verb:stand:afterpronoun=, but =pronouns.subjective= =verb:look:afterpronoun= ready to drop onto fours. =pronouns.Possessive= snout snarls and =pronouns.possessive= ears twitch. =pronouns.Subjective= =verb:bark:afterpronoun=, and =pronouns.possessive= hyena tribeskin answer.", "Клочья шерсти покрывают кожу, натянутую на тугие мышцы. Существо стоит на двух ногах, но вот-вот опустится на четвереньки. Из оскаленной пасти рвётся рычание, уши подрагивают. На короткий лай отзываются сородичи из племени гиен." },
                { "Кочки меховой кожи натянулись на тугие мышцы. В вертикальном положении he stands, но he looks готов упасть на четвереньки. His морда рычит, а _his уши дергаются. He barks и his ответ из кожи племени гиены.", "Клочья шерсти покрывают кожу, натянутую на тугие мышцы. Существо стоит на двух ногах, но вот-вот опустится на четвереньки. Из оскаленной пасти рвётся рычание, уши подрагивают. На короткий лай отзываются сородичи из племени гиен." },
                { "Кочки меховой кожи натянулись на тугие мышцы. В вертикальном положении он стоит, но he looks готов упасть на четвереньки. His морда рычит, а _his уши дергаются. He barks и his ответ из кожи племени гиены.", "Клочья шерсти покрывают кожу, натянутую на тугие мышцы. Существо стоит на двух ногах, но вот-вот опустится на четвереньки. Из оскаленной пасти рвётся рычание, уши подрагивают. На короткий лай отзываются сородичи из племени гиен." },
                { "Rotting pipe milk has soaked =pronouns.possessive= wings and stuck them permanently to =pronouns.possessive= sides as a second skin. Pus-moist barbs mitten a matched pair of fly-like fore and midlegs, while a third set crooks under =pronouns.possessive= ass, skinny and naked.", "Прокисшее трубочное молоко пропитало крылья и навсегда приклеило их к бокам, точно вторую кожу. Влажные от гноя зазубрины покрывают переднюю и среднюю пары мушиных лап. Третья пара, голая и тощая, подогнута под зад." },
                { "Гниющее трубочное молоко пропитало its крылья и навсегда приклеило их к its бокам в качестве второй кожи. Влажные гнойные зазубрины украшают пару одинаковых мушиных передних и средних ног, а третья скрючивается под задницей its, тощая и голая.", "Прокисшее трубочное молоко пропитало крылья и навсегда приклеило их к бокам, точно вторую кожу. Влажные от гноя зазубрины покрывают переднюю и среднюю пары мушиных лап. Третья пара, голая и тощая, подогнута под зад." },
                { "White lips hang from =pronouns.possessive= hooded and overly jawed face in the asymmetry of disappointment. =pronouns.Possessive= brow crunches the softness out of =pronouns.possessive= color-sucked eyes. =pronouns.Subjective= looks at =pronouns.possessive= newchildren with a mixture of sharp fondness and disgust. To =pronouns.objective=, they are small puppets; their limbs must be curled around their joints with loving precision, or they are splayed open by their own wills, useless and broken.", "Бледные губы свисают с укрытого капюшоном лица. Массивная челюсть перекошена от разочарования, нахмуренный лоб лишает выцветшие глаза всякой мягкости. На новорождённых он смотрит с острой нежностью вперемешку с отвращением: для него они маленькие марионетки. Их конечности надо с любовной точностью сгибать в суставах, иначе они распластаются по собственной воле, сломанные и бесполезные." },
                { "Белые губы свисают с закрытого лица his с чрезмерно открытой челюстью в асимметрии разочарования. His бровь придает мягкость his выцветшим глазам. He смотрит на his новорожденных со смесью резкой нежности и отвращения. Для him они — маленькие марионетки; их конечности должны быть скручены вокруг суставов с любовной точностью, иначе они раскроются по собственной воле, станут бесполезными и сломанными.", "Бледные губы свисают с укрытого капюшоном лица. Массивная челюсть перекошена от разочарования, нахмуренный лоб лишает выцветшие глаза всякой мягкости. На новорождённых он смотрит с острой нежностью вперемешку с отвращением: для него они маленькие марионетки. Их конечности надо с любовной точностью сгибать в суставах, иначе они распластаются по собственной воле, сломанные и бесполезные." },
                { "Grand white lips hang from =pronouns.possessive= hooded and overly jawed face in the asymmetry of disappointment. =pronouns.Possessive= brow crunches the softness out of =pronouns.possessive= old, color-sucked eyes. =pronouns.Subjective= looks at =pronouns.possessive= grand newchildren with a mixture of sharp fondness and disgust. To =pronouns.objective=, they are small puppets; their limbs must be curled around their joints with loving precision, or they are splayed open by their own wills, useless and broken.", "Большие бледные губы свисают с укрытого капюшоном лица. Массивная челюсть перекошена от разочарования, нахмуренный лоб лишает старые выцветшие глаза всякой мягкости. На новорождённых внуков он смотрит с острой нежностью вперемешку с отвращением: для него они маленькие марионетки. Их конечности надо с любовной точностью сгибать в суставах, иначе они распластаются по собственной воле, сломанные и бесполезные." },
                { "A full-scale continental shelf of half-calcified, star-orchid body mass creeps over the earth, sending stone, chrome, wood, and brass to quivers. Hundreds of thousands of underspines convey =pronouns.possessive= quincunx of cyclopean arms into motion, and a delta of subducting stomach muscle sticks and subsumes matter into =pronouns.possessive= somatic star-bounds. In =pronouns.possessive= wake an arcology of disarranged world-fragments is raised.", "Целый континентальный шельф полуокаменевшей плоти звёздной орхидеи ползёт по земле. Дрожат камень, хром, дерево и латунь. Сотни тысяч нижних шипов приводят в движение пять циклопических рук, расположенных пятёркой, как точки на игральной кости. Подворачивающиеся мышцы брюха захватывают материю и вбирают её в звёздные пределы тела. Вслед вырастает аркология из хаотичных обломков мира." },
                { "Полномасштабный континентальный шельф полукальцинированных тел звездообразной орхидеи ползет по земле, заставляя дрожать камень, хром, дерево и латунь. Сотни тысяч нижних шипов приводят в движение its квинкунс циклопических рук, а дельта опускающихся мышц живота застревает и поглощает материю в its соматические звездные связи. В its следе поднимается аркология беспорядочных фрагментов мира.", "Целый континентальный шельф полуокаменевшей плоти звёздной орхидеи ползёт по земле. Дрожат камень, хром, дерево и латунь. Сотни тысяч нижних шипов приводят в движение пять циклопических рук, расположенных пятёркой, как точки на игральной кости. Подворачивающиеся мышцы брюха захватывают материю и вбирают её в звёздные пределы тела. Вслед вырастает аркология из хаотичных обломков мира." },
                { "Длинные, покрытые мехом конечности весят her стройное тело по плечистому миру. Один глаз выходит за плоскость обнаженного лица her; отсутствие восприятия глубины могло бы снизить эффективность броска her, если бы she не смог триангулировать цель с помощью her дубликатов.", "Длинные мохнатые конечности пружинисто несут гибкое тело по ветвистому миру. Единственный глаз выступает над плоскостью голого лица. Без объёмного зрения трудно метко бросать, но двойники позволяют определить положение цели по нескольким линиям взгляда." },
                { "Длинные, покрытые мехом конечности весят её стройное тело по плечистому миру. Один глаз выходит за плоскость обнаженного лица её; отсутствие восприятия глубины могло бы снизить эффективность броска её, если бы she не смог триангулировать цель с помощью её дубликатов.", "Длинные мохнатые конечности пружинисто несут гибкое тело по ветвистому миру. Единственный глаз выступает над плоскостью голого лица. Без объёмного зрения трудно метко бросать, но двойники позволяют определить положение цели по нескольким линиям взгляда." },
                { "Gears and rondures of all sizes are inked in the margins of =pronouns.possessive= body, and =pronouns.possessive= lips quiver in recitation of the chromaic litgury.", "По краям тела выведены тушью шестерёнки и кольца всех размеров. Губы дрожат, читая хроматическую литургию." },
                { "По краям тела his_ нарисованы шестерни и рондуры всех размеров, а губы his дрожат при чтении хроматической лигурии.", "По краям тела выведены тушью шестерёнки и кольца всех размеров. Губы дрожат, читая хроматическую литургию." },
                { "Orbed goggles smeared with blood impart an insectoid aspect to =pronouns.possessive= face. =pronouns.Possessive= apron is stained with a rainbow of pinks, tans, and nickel -- the palette of machine and folk guts -- and spare wire shoots from =pronouns.possessive= sleeves like cuffs.", "Круглые очки в пятнах крови придают лицу насекомоподобный вид. На фартуке вся радуга розового, бурого и никелевого: палитра машинных и человеческих потрохов. Из рукавов, как манжеты, торчат запасные провода." },
                { "Wet skin scintillates behind =pronouns.possessive= ears. =pronouns.Possessive= spine cambers in anticipation of its blood-fated curvature, and =pronouns.subjective= =verb:poke:afterpronoun= out =pronouns.possessive= chin in emulation of =pronouns.possessive= elders. Wood polish stains =pronouns.possessive= hands, which =pronouns.subjective= =verb:struggle:afterpronoun= to keep dead still.", "За ушами поблёскивает влажная кожа. Спина выгибается в ожидании изгиба, предначертанного кровью. Подбородок выставлен вперёд, как у старейшин. На руках пятна полироли для дерева; изо всех сил приходится держать их неподвижно." },
                { "Fat was shorn from =pronouns.possessive= spindle-limbs on the psychic lathe. The irises of =pronouns.possessive= eyes are patterned on shapes that cannot be drawn in the geometries of the natural world, and =pronouns.subjective= =verb:wear:afterpronoun= a blindfold to guard their secrets. =pronouns.Possessive= weapon is immaterial but inseparable; it was spun from the same thoughtstuff as =pronouns.possessive= ego. Around =pronouns.possessive= neck =pronouns.subjective= =verb:wear:afterpronoun= the ornamental ruff; =pronouns.possessive= mastery of combat has given =pronouns.objective= access to a sight older than sight.", "На психическом токарном станке с тонких, как веретёна, конечностей сняли жир. Узор радужек невозможно начертить в геометрии природного мира; повязка на глазах хранит эту тайну. Неотделимое от владельца оружие нематериально: оно спрядено из той же мысли, что и его «я». На шее красуется нарядный воротник. Мастерство боя открыло зрение древнее самого зрения." },
                { "Fat was shorn from =pronouns.possessive= spindle-limbs on the psychic lathe. The irises of =pronouns.possessive= eyes are patterned on shapes that cannot be drawn in the geometries of the natural world. =pronouns.Possessive= weapon is immaterial but inseparable; it was spun from the same thoughtstuff as =pronouns.possessive= ego.", "На психическом токарном станке с тонких, как веретёна, конечностей сняли жир. Узор радужек невозможно начертить в геометрии природного мира. Неотделимое от владельца оружие нематериально: оно спрядено из той же мысли, что и его «я»." },
                { "Fat was shorn from =pronouns.possessive= Spindle-limbs on the psychic lathe. The irises of =pronouns.possessive= eyes are patterned on shapes that cannot be drawn in the geometries of the natural world, and =pronouns.subjective= =verb:wear:afterpronoun= a blindfold to guard their secrets and mark =pronouns.possessive= ken. =pronouns.Possessive= weapon is immaterial but inseparable; it was spun from the same thoughtstuff as =pronouns.possessive= ego.", "На психическом токарном станке с веретенообразных конечностей сняли жир. Узор радужек невозможно начертить в геометрии природного мира. Повязка на глазах хранит его тайну и отмечает посвящённость. Неотделимое от владельца оружие нематериально: оно спрядено из той же мысли, что и его «я»." },
                { "=pronouns.Possessive= hunch-back is meadowed in tattered robes the color of slate. Strands of matted chin hair splay against =pronouns.possessive= chapped lips, and =pronouns.possessive= eyes dart at nearish trinkets.", "Горбатую спину покрывают ветхие одежды сланцевого цвета. Пряди свалявшейся бороды топорщатся у потрескавшихся губ, а взгляд так и мечется к безделушкам поблизости." },
                { "A body time-fit to living in the smalls of spiral roots is kept warm by a layer of symbiotic moss-fur. Bright, scanning eyes peer out the selfsame mask of =pronouns.possessive= minyan, making =pronouns.possessive= face a blazing portrait of togetherness- laced, burned, and painted to point.", "Тело, приспособленное к жизни в тесноте спиральных корней, согревает слой симбиотического мха. Яркие, внимательные глаза глядят из-под маски, общей для всей общины. Лицо становится пылающим портретом единства: переплетённым, обожжённым и до тонкости расписанным." },
                { "=pronouns.Possessive= tendons were wound over ragwheels and sheathed in fiberglass. A bio-clock metronome causes =pronouns.possessive= muscles to spasm and eyes to snap at regular intervals, leveling out the intrusive Song, and recentering the concentration of =pronouns.possessive= mutant mind.", "Сухожилия намотаны на тряпичные колёса и заключены в стекловолокно. Метроном биологических часов через равные промежутки заставляет мышцы содрогаться, а глаза резко двигаться. Это глушит назойливую Песню и возвращает ясность мутантному разуму." },
                { "her инсектоидный вид. Фартук Her окрашен всеми оттенками розового", "насекомоподобный вид. Фартук окрашен во все оттенки розового" },
                { "her инсектоидный вид. Фартук Her окрашен всеми оттенками розового, коричневого и никелевого — палитра внутренностей машин и людей, — а из рукавов her, точно манжеты, торчат запасные провода.", "насекомоподобный вид. На фартуке вся радуга розового, бурого и никелевого: палитра машинных и человеческих потрохов. Из рукавов, как манжеты, торчат запасные провода." },
                { "her ушами сверкает влажная кожа. Her позвоночник выгибается в ожидании своего кровавого изгиба", "ушами поблёскивает влажная кожа. Спина выгибается в ожидании изгиба, предначертанного кровью" },
                { "а she pokes выдвигает her подбородок", "а подбородок выставлен вперёд" },
                { "подражая her старейшинам. Полироль для дерева оставляет пятна на her руках", "подражая старейшинам. На руках пятна полироли для дерева" },
                { "her ушами сверкает влажная кожа. Her позвоночник выгибается в ожидании своего кровавого изгиба, а she pokes выдвигает her подбородок, подражая her старейшинам. Полироль для дерева оставляет пятна на her руках, которые she struggles удерживают неподвижными.", "ушами поблёскивает влажная кожа. Спина выгибается в ожидании изгиба, предначертанного кровью. Подбородок выставлен вперёд, как у старейшин. На руках пятна полироли для дерева; изо всех сил приходится держать их неподвижно." },
                { "her на психическом токарном станке. Радужная оболочка глаз her имеет форму", "на психическом токарном станке. Узор радужек повторяет фигуры" },
                { "охраняющая их секреты. Her оружие нематериально", "хранящая эту тайну. Оружие нематериально" },
                { "что и эго her. Вокруг her шеи she wears орнаментальный воротник; her мастерство боя дало her доступ к зрению", "что и его «я». На шее красуется нарядный воротник; мастерство боя открыло зрение" },
                { "her на психическом токарном станке. Радужная оболочка глаз her имеет форму, которую невозможно нарисовать в геометрии мира природы, а she wears — повязка на глаза, охраняющая их секреты. Her оружие нематериально, но неотделимо; оно было создано из той же мысли, что и эго her. Вокруг her шеи she wears орнаментальный воротник; her мастерство боя дало her доступ к зрению, что древнее самого зрения.", "на психическом токарном станке. Узор радужек невозможно начертить в геометрии природного мира; повязка на глазах хранит эту тайну. Неотделимое от владельца оружие нематериально: оно спрядено из той же мысли, что и его «я». На шее красуется нарядный воротник. Мастерство боя открыло зрение древнее самого зрения." },
                { "превращая her лицо в пылающий портрет единения — переплетенный", "превращая лицо в пылающий портрет единства: переплетённый" },
                { "her миньяна, превращая her лицо в пылающий портрет единения — переплетенный, обожженный и расписанный до совершенства.", "общины. Лицо становится пылающим портретом единства: переплетённым, обожжённым и до тонкости расписанным." },
                { "His сгорбленная спина укрыта лохматыми одеждами цвета сланца. Пряди спутанных волос на подбородке падают на потрескавшиеся губы his", "Горбатую спину покрывают ветхие одежды сланцевого цвета. Пряди свалявшейся бороды топорщатся у потрескавшихся губ" },
                { "а глаза his устремляются на ближайшие безделушки", "а взгляд так и мечется к безделушкам поблизости" },
                { "His сгорбленная спина укрыта лохматыми одеждами цвета сланца. Пряди спутанных волос на подбородке падают на потрескавшиеся губы his, а глаза his устремляются на ближайшие безделушки.", "Горбатую спину покрывают ветхие одежды сланцевого цвета. Пряди свалявшейся бороды топорщатся у потрескавшихся губ, а взгляд так и мечется к безделушкам поблизости." },
                { "Her были намотаны на тряпичные колеса и покрыты стекловолокном. Метроном с биочасами вызывает спазм мышц her и щелканье глаз через определенные промежутки времени", "намотаны на тряпичные колёса и заключены в стекловолокно. Метроном биологических часов через равные промежутки заставляет мышцы содрогаться, а глаза резко двигаться" },
                { "Her были намотаны на тряпичные колеса и покрыты стекловолокном. Метроном с биочасами вызывает спазм мышц her и щелканье глаз через определенные промежутки времени, выравнивая навязчивую Песню и возвращая концентрацию мутантного разума her.", "намотаны на тряпичные колёса и заключены в стекловолокно. Метроном биологических часов через равные промежутки заставляет мышцы содрогаться, а глаза резко двигаться. Это глушит назойливую Песню и возвращает ясность мутантному разуму." },
                { "бороздят минеральную грязь. Капля желудочного потока плещется внутри its сферы желудка", "бороздят минеральный грунт. В шарообразном желудке плещется капля желудочного флюса" },
                { "вызывая its инстинктивное вращение локального лей", "приводя в движение местную силовую линию" },
                { "it, бороздят минеральную грязь. Капля желудочного потока плещется внутри its сферы желудка, вызывая its инстинктивное вращение локального лей.", "существа, бороздят минеральный грунт. В шарообразном желудке плещется капля желудочного флюса, приводя в движение местную силовую линию." },
                { "his от соленого солнца и галогенных ламп опустевшего подземелья. Плащ His выпирает вокруг мешка для мусора", "от соляного солнца и галогенных ламп заброшенного подземелья. Под плащом топорщится мешок для лома" },
                { "и ядро his напрягается от предвкушения погони", "а всё тело напряжено в предвкушении погони" },
                { "his от соленого солнца и галогенных ламп опустевшего подземелья. Плащ His выпирает вокруг мешка для мусора, висящего на талии his, и ядро his напрягается от предвкушения погони.", "от соляного солнца и галогенных ламп заброшенного подземелья. Под плащом на поясе топорщится мешок для лома. Всё тело напряжено в предвкушении погони." },
                { "а тело his S-образной формы колеблется по волнам воздуха. Оперение His ярко опалено сердоликовым дыханием", "а изгибающееся буквой S тело покачивается на волнах воздуха. Оперение ярко горит подпалинами от сердоликового дыхания" },
                { "his, а тело his S-образной формы колеблется по волнам воздуха. Оперение His ярко опалено сердоликовым дыханием.", "существа, а изгибающееся буквой S тело покачивается на волнах воздуха. Оперение ярко горит подпалинами от сердоликового дыхания." },
                { "his и выдающейся челюсти. Цвет также был высосан из his ирисов his запутанной родословной", "и выступающей челюсти. Причудливая родословная точно вымыла цвет из радужек" },
                { "и his влажные розовые губы ловят свет и отбрасывают его обратно в резкой усмешке. His грудь выпячена вперёд в подражание his знатным предкам", "а влажные розовые губы вспыхивают на свету, кривясь в усмешке. Грудь выставлена колесом, как подобает знати" },
                { "his и выдающейся челюсти. Цвет также был высосан из his ирисов his запутанной родословной, и his влажные розовые губы ловят свет и отбрасывают его обратно в резкой усмешке. His грудь выпячена вперёд в подражание his знатным предкам.", "и выступающей челюсти. Причудливая родословная точно вымыла цвет из радужек, а влажные розовые губы вспыхивают на свету, кривясь в усмешке. Грудь выставлена колесом, как подобает знати." },
                { "Пара слюнявых морд щелкает друг друга за волосатые уши. His скакательные суставы расширены, чтобы выдерживать больший вес, чем his одноголовые сородичи, а he squeals", "Две слюнявые морды так и норовят цапнуть друг друга за волосатое ухо. Мощные скакательные суставы выдерживают больший вес, чем у одноголовых сородичей, а зверь визжит" },
                { "his хоралистов священник поет стихи из Хроматических песнопений. Подчеркивающими жестами рук рукава мантии his распускаются в огромные паруса", "хора священник выводит стихи из Хроматических песнопений. Выразительные взмахи рук расправляют рукава рясы: те вздуваются, как паруса" },
                { "his хоралистов священник поет стихи из Хроматических песнопений. Подчеркивающими жестами рук рукава мантии his распускаются в огромные паруса, раздуваясь от восторженного воздуха.", "хора священник выводит стихи из Хроматических песнопений. Выразительные взмахи рук расправляют рукава рясы: те вздуваются, как паруса на волне восторга." },
                { "his и грудью his. He clasps поворотный нож и молоток для обработки кожи и металла.", "и широкой грудью. В руках — поворотный нож и молоток для работы с кожей и металлом." },
                { "а на загривках волос на щеках his блестит пот. His руки в грязи и соли", "а на волосках щёк блестит пот. Руки покрыты коркой грязи и соли" },
                { "his, а на загривках волос на щеках his блестит пот. His руки в грязи и соли.", "а на волосках щёк блестит пот. Руки покрыты коркой грязи и соли." },
                { "а на загривках волос на щеках her блестит пот. Her руки в грязи и соли", "а на волосках щёк блестит пот. Руки покрыты коркой грязи и соли" },
                { "her, а на загривках волос на щеках her блестит пот. Her руки в грязи и соли.", "а на волосках щёк блестит пот. Руки покрыты коркой грязи и соли." },
                { "и из its пор выходит пищеварительная жидкость", "а из пор сочится пищеварительная жидкость" },
                { "its. Сгоревший воздух попадает в радулу, и из its пор выходит пищеварительная жидкость.", "этого существа. По радуле проходит горячий воздух, а из пор сочится пищеварительная жидкость." },
                { "her в одном из тысяч узоров верблюжьего народа. Her уши украшены позолоченными кольцами", "одним из тысячи узоров верблюжьего народа. В ушах поблёскивают позолоченные кольца" },
                { "а ресницы стекают по her лицу", "а ресницы спускаются по лицу" },
                { "как листья водяной лозы. На спине her горб влажного и здорового жира толкает центр массы her вверх", "словно листья водяной лозы. Упитанный горб на спине высоко поднимает центр тяжести" },
                { "her в одном из тысяч узоров верблюжьего народа. Her уши украшены позолоченными кольцами, а ресницы стекают по her лицу, как листья водяной лозы. На спине her горб влажного и здорового жира толкает центр массы her вверх.", "одним из тысячи узоров верблюжьего народа. В ушах поблёскивают позолоченные кольца, а ресницы спускаются по лицу, словно листья водяной лозы. Упитанный горб на спине высоко поднимает центр тяжести." },
                { "its брюшным баллоном, раздутым до размеров дирижабля из-за съеденного мусора it has.", "раздутым животом: проглоченный мусор раздувает его до размеров дирижабля." },
                { "His козлиное шевеление преломляется на границах призмы зрения; his рогатая фигура предстаёт подложенной реальности", "Козлиные движения преломляются на грани видимого: рогатая фигура проступает за реальностью" },
                { "His козлиное шевеление преломляется на границах призмы зрения; his рогатая фигура предстаёт подложенной реальности, словно сон в оттенках серого.", "Козлиные движения преломляются на грани видимого: рогатая фигура проступает за реальностью, словно чёрно-белый сон." },
                { "а мохнатые руки машут непредсказуемыми движениями. His глаза полны каменного озорства", "а мохнатые руки то и дело взмахивают невпопад. В каменных глазах таится озорство" },
                { "his опущенной морды, а мохнатые руки машут непредсказуемыми движениями. His глаза полны каменного озорства.", "опущенной морды, а мохнатые руки то и дело взмахивают невпопад. В каменных глазах таится озорство." },
                { "his раздутые грудные мышцы и пристегивает сумку к бедру his. Копыта His испачканы неклассифицированной смесью крови", "вздутую грудь и держит сумку на бедре. Копыта в пятнах непонятно чьей крови" },
                { "а слюна летит из блеющего рта his в пучок всклокоченных волос на подбородке", "а слюна из блеющего рта летит на клочковатую бороду" },
                { "his раздутые грудные мышцы и пристегивает сумку к бедру his. Копыта His испачканы неклассифицированной смесью крови, а слюна летит из блеющего рта his в пучок всклокоченных волос на подбородке.", "вздутую грудь и держит сумку на бедре. Копыта в пятнах непонятно чьей крови. Слюна из блеющего рта летит на клочковатую бороду." },
                { "its бесцветных рук; объекты вокруг it помещаются в незнакомые наборы.", "бесцветных рук, и всё вокруг поневоле складывается в незнакомые множества." },
                { "His волосы сплелись в крысиное гнездо. He screams на языке his собственного изобретения.", "Волосы спутались в крысиное гнездо. Отшельник вопит на языке собственного изобретения." },
                { "his больших и покатых плечах зверя и проводит свой вес в каштановых локонах. His кость и бархатные рога разветвляются на фракталы.", "широких покатых плечах зверя каштановыми локонами. Рога из кости и бархата ветвятся фракталами." },
                { "He maneuvers под хитоном из вретища и заплетённой козьей шерсти. His оливковая кожа и соломенные волосы блестят от пыли Веретена.", "Он движется в тунике из мешковины и плетёной козьей шерсти. На оливковой коже и соломенных волосах поблёскивает пыль Веретена." },
                { "her раздутые грудные мышцы и пристегивает сумку к бедру her. Копыта Her испачканы неклассифицированной смесью крови", "вздутую грудь и держит сумку на бедре. Копыта в пятнах непонятно чьей крови" },
                { "а слюна мух летит из блеющего рта her в пучок всклокоченных волос на подбородке", "а слюна из блеющего рта летит на клочковатую бороду" },
                { "her раздутые грудные мышцы и пристегивает сумку к бедру her. Копыта Her испачканы неклассифицированной смесью крови, а слюна мух летит из блеющего рта her в пучок всклокоченных волос на подбородке.", "вздутую грудь и держит сумку на бедре. Копыта в пятнах непонятно чьей крови. Слюна из блеющего рта летит на клочковатую бороду." },
                { "his с чрезмерно открытой челюстью в асимметрии разочарования. His бровь придает мягкость his выцветшим глазам. He смотрит на his новорожденных со смесью резкой нежности и отвращения. Для him они — маленькие марионетки; их конечности должны быть скручены вокруг суставов с любовной точностью", "с тяжёлой челюстью и кривой гримасой разочарования. Нахмуренные брови лишают выцветшие глаза мягкости. Он глядит на новорождённых с резкой нежностью пополам с отвращением. Для него они всего лишь марионетки: их конечности надо с любовной точностью сгибать в суставах" },
                { "his с чрезмерно открытой челюстью в асимметрии разочарования. His бровь придает мягкость his выцветшим глазам. He смотрит на his новорожденных со смесью резкой нежности и отвращения. Для him они — маленькие марионетки; их конечности должны быть скручены вокруг суставов с любовной точностью, иначе они раскроются по собственной воле, станут бесполезными и сломанными.", "с тяжёлой челюстью и кривой гримасой разочарования. Нахмуренные брови лишают выцветшие глаза мягкости. Он глядит на новорождённых с резкой нежностью пополам с отвращением. Для него они всего лишь марионетки: их конечности надо с любовной точностью сгибать в суставах, иначе те распрямятся по собственной воле, сломанные и ни на что не годные." },
                { "her хоралистов священник поет стихи из Хроматических песнопений. Подчеркивающими жестами рук рукава мантии her распускаются в огромные паруса", "в окружении певчих жрица поёт стихи из Хроматических песнопений. От широких жестов рукава её мантии разворачиваются, словно огромные паруса" },
                { "her хоралистов священник поет стихи из Хроматических песнопений. Подчеркивающими жестами рук рукава мантии her распускаются в огромные паруса, раздуваясь от восторженного воздуха.", "в окружении певчих жрица поёт стихи из Хроматических песнопений. От широких жестов рукава её мантии разворачиваются, словно огромные паруса, и вздуваются от восторженного дыхания." },
                { "his в одном из тысяч узоров верблюжьего народа. His уши украшены позолоченными кольцами", "одним из тысячи узоров верблюжьего народа. В ушах поблёскивают позолоченные кольца" },
                { "а ресницы стекают по his лицу", "а ресницы спускаются по лицу" },
                { "как листья водяной лозы. На спине his горб влажного и здорового жира толкает центр массы his вверх", "словно листья водяной лозы. Упитанный горб на спине высоко поднимает центр тяжести" },
                { "his в одном из тысяч узоров верблюжьего народа. His уши украшены позолоченными кольцами, а ресницы стекают по his лицу, как листья водяной лозы. На спине his горб влажного и здорового жира толкает центр массы his вверх.", "одним из тысячи узоров верблюжьего народа. В ушах поблёскивают позолоченные кольца, а ресницы спускаются по лицу, словно листья водяной лозы. Упитанный горб на спине высоко поднимает центр тяжести." },
                { "his стройное тело по плечистому миру. Один глаз выходит за плоскость обнаженного лица his; отсутствие восприятия глубины могло бы снизить эффективность броска his", "стройное тело по миру, где всё будто состоит из сочленений. Один глаз выдаётся над голым лицом. Без объёмного зрения его броски были бы менее точными" },
                { "если бы he не смог триангулировать цель с помощью his дубликатов", "если бы он не мог определять положение цели с помощью своих двойников" },
                { "his стройное тело по плечистому миру. Один глаз выходит за плоскость обнаженного лица his; отсутствие восприятия глубины могло бы снизить эффективность броска his, если бы he не смог триангулировать цель с помощью his дубликатов.", "стройное тело по миру, где всё будто состоит из сочленений. Один глаз выдаётся над голым лицом. Без объёмного зрения его броски были бы менее точными, если бы он не мог определять положение цели с помощью своих двойников." },
                { "а дельта опускающихся мышц живота застревает и поглощает материю в its соматические звездные связи. В its следе поднимается аркология беспорядочных фрагментов мира", "а дельта подныривающих мышц желудка захватывает вещество и впитывает его в звёздные связи тела. Следом вырастает аркология из перемешанных обломков мира" },
                { "its квинкунс циклопических рук, а дельта опускающихся мышц живота застревает и поглощает материю в its соматические звездные связи. В its следе поднимается аркология беспорядочных фрагментов мира.", "пять исполинских рук, сложенных пятернёй, а дельта подныривающих мышц желудка захватывает вещество и впитывает его в звёздные связи тела. Следом вырастает аркология из перемешанных обломков мира." },
                { "а существование детей доказывает господство сырого роста. Ритм his шагов не содержит закономерностей", "а само существование детей доказывает верховенство первозданного роста. В ритме его шагов нет никакого узора" },
                { "his в жесте-поэме, в котором говорится, что чума - это всего лишь трансмутация, смерть - это лестница в жизнь, а существование детей доказывает господство сырого роста. Ритм his шагов не содержит закономерностей.", "в стихотворении из жестов: чума лишь превращение, смерть ведёт к жизни, а само существование детей доказывает верховенство первозданного роста. В ритме его шагов нет никакого узора." },
                { "а существование детей доказывает господство сырого роста. От her исходит неприятный и едкий запах", "а само существование детей доказывает верховенство первозданного роста. Неприятный едкий запах следует за ней повсюду" },
                { "her в жесте-поэме, говорящем, что чума - это всего лишь трансмутация, смерть - это лестница в жизнь, а существование детей доказывает господство сырого роста. От her исходит неприятный и едкий запах.", "в стихотворении из жестов: чума лишь превращение, смерть ведёт к жизни, а само существование детей доказывает верховенство первозданного роста. Неприятный едкий запах следует за ней повсюду." },
                { "her стройное тело по плечистому миру. Один глаз выходит за плоскость обнаженного лица her; отсутствие восприятия глубины могло бы снизить эффективность броска her", "стройное тело по миру, где всё будто состоит из сочленений. Один глаз выдаётся над голым лицом. Без объёмного зрения её броски были бы менее точными" },
                { "если бы she не смог триангулировать цель с помощью her дубликатов", "если бы она не могла определять положение цели с помощью своих двойников" },
                { "her стройное тело по плечистому миру. Один глаз выходит за плоскость обнаженного лица her; отсутствие восприятия глубины могло бы снизить эффективность броска her, если бы she не смог триангулировать цель с помощью her дубликатов.", "стройное тело по миру, где всё будто состоит из сочленений. Один глаз выдаётся над голым лицом. Без объёмного зрения её броски были бы менее точными, если бы она не могла определять положение цели с помощью своих двойников." },
                { "а губы his дрожат при чтении хроматической лигурии", "а губы его дрожат, пока он читает хроматическую литургию" },
                { "his_ нарисованы шестерни и рондуры всех размеров, а губы his дрожат при чтении хроматической лигурии.", "нарисованы шестерни и кольца всех размеров, а губы его дрожат, пока он читает хроматическую литургию." },
                { "her веретенообразных конечностей на психическом токарном станке. Радужная оболочка глаз her имеет форму форм", "её веретенообразных конечностей на мысленном токарном станке. Узор на радужках складывается из фигур" },
                { "охраняющая их секреты и отмечающая her кен. Her оружие несущественно", "скрывающую их тайны и обозначающую пределы её познания. Её оружие бесплотно" },
                { "her веретенообразных конечностей на психическом токарном станке. Радужная оболочка глаз her имеет форму форм, которые невозможно нарисовать в геометрии природного мира, а she wears — повязка на глазах, охраняющая их секреты и отмечающая her кен. Her оружие несущественно, но неотделимо; оно было создано из той же мысли, что и эго her.", "её веретенообразных конечностей на мысленном токарном станке. Узор на радужках складывается из фигур, невозможных в геометрии природного мира, а повязка на глазах скрывает их тайны и обозначает пределы её познания. Её оружие бесплотно, но неотделимо от неё: оно соткано из той же мысли, что и её «я»." },
                { "Her и мускулистое туловище демонстрируют четкую человеческую нить", "По выразительному лицу и мускулистому торсу явно угадывается человеческая кровь" },
                { "мерцающие заостренные уши и величавые рога her говорят о другой генетической цепочке", "подрагивающие острые уши и горделивые рога выдают другую ветвь её родословной" },
                { "Her и мускулистое туловище демонстрируют четкую человеческую нить, но густой мех на пятнистых боках, мерцающие заостренные уши и величавые рога her говорят о другой генетической цепочке.", "По выразительному лицу и мускулистому торсу явно угадывается человеческая кровь, но густая шерсть на пятнистых боках, подрагивающие острые уши и горделивые рога выдают другую ветвь её родословной." },
                { "а на загривках волос на щеках her блестит пот. Her руки покрыты грязью", "а на прядях волос у щёк блестит пот. Её руки покрыты засохшей грязью" },
                { "her, а на загривках волос на щеках her блестит пот. Her руки покрыты грязью, кровью и солью.", "её, а на прядях волос у щёк блестит пот. Её руки покрыты засохшей грязью, кровью и солью." },
                { "her корявой коричневой руке сжимается изогнутый железный жнец", "её узловатой смуглой руке зажат изогнутый железный серп" },
                { "her корявой коричневой руке сжимается изогнутый железный жнец, с помощью которого she culls набухшие от влаги облатки из виридового растения, называемого водяной лозой.", "её узловатой смуглой руке зажат изогнутый железный серп, которым она срезает набухшие от влаги лепёшки с ярко-зелёной водяной лозы." },
                { "its невероятных размеров обширной и плавучей волновой равниной Мограйи. Дождевая завеса из стекла струится поперек притока its фильтрующего материала", "невиданных размеров его вырастила обширная зыбкая равнина Мограйи. Завеса стеклянного дождя струится поперёк потока, из которого грот отфильтровывает пищу" },
                { "its невероятных размеров обширной и плавучей волновой равниной Мограйи. Дождевая завеса из стекла струится поперек притока its фильтрующего материала, а за ним в виде измельченных кусков лежит поглощённая планета.", "невиданных размеров его вырастила обширная зыбкая равнина Мограйи. Завеса стеклянного дождя струится поперёк потока, из которого грот отфильтровывает пищу, а позади простираются перемолотые участки поглощённой планеты." },
                { "his и выступающей челюсти. Цвет также был высосан из his ирисов his запутанным родом", "искривлённой спине и выступающей челюсти. Запутанная родословная точно вымыла цвет из его радужек" },
                { "и his влажные розовые губы ловят свет и отбрасывают его обратно в резкой усмешке. He's напыщенный", "а влажные розовые губы вспыхивают на свету, кривясь в усмешке. Он важничает" },
                { "подражая пэрству his и символу меча his", "словно олицетворяет титул и гербовый меч" },
                { "his и выступающей челюсти. Цвет также был высосан из his ирисов his запутанным родом, и his влажные розовые губы ловят свет и отбрасывают его обратно в резкой усмешке. He's напыщенный, подражая пэрству his и символу меча his.", "искривлённой спине и выступающей челюсти. Запутанная родословная точно вымыла цвет из его радужек, а влажные розовые губы вспыхивают на свету, кривясь в усмешке. Он важничает, словно олицетворяет титул и гербовый меч." },
                { "символика которого неизвестна. It послушно marches на паре хромированных поршней в направлении its конечной цели", "чьё значение неизвестно. Оно исправно шагает на двух хромированных поршнях к своей конечной цели" },
                { "Its украшена оборчатым гребнем, символика которого неизвестна. It послушно marches на паре хромированных поршней в направлении its конечной цели.", "Цилиндрическая голова украшена волнистым гребнем, чьё значение неизвестно. Оно исправно шагает на двух хромированных поршнях к своей конечной цели." },
                { "her мины загадочными узорами по земле. Когда her топографические инстинкты удовлетворены", "её мины по земле замысловатыми узорами. Когда чутьё подсказывает ей, что место найдено" },
                { "открывается люк и she lays her взрывное яйцо", "открывается люк, и она откладывает взрывное яйцо" },
                { "her мины загадочными узорами по земле. Когда her топографические инстинкты удовлетворены, открывается люк и she lays her взрывное яйцо.", "её мины по земле замысловатыми узорами. Когда чутьё подсказывает ей, что место найдено, открывается люк, и она откладывает взрывное яйцо." },
                { "her и грудью her. She clasps поворотный нож и молоток для обработки кожи и металла.", "её обожжённым сажей фартуком и широкой грудью. В руках у неё поворотный нож и молоток для работы с кожей и металлом." },
                { "S-образное живое существо. Its хитиновые диски заостряются до игольчатых кончиков пучками вдоль its спины", "существо, изогнутое буквой S. Вдоль его спины рядами торчат хитиновые пластинки с острыми, как иглы, кончиками" },
                { "превосходя по численности даже its ноги на сотни", "и этих игл на сотни больше, чем ног" },
                { "S-образное живое существо. Its хитиновые диски заостряются до игольчатых кончиков пучками вдоль its спины, превосходя по численности даже its ноги на сотни.", "существо, изогнутое буквой S. Вдоль его спины рядами торчат хитиновые пластинки с острыми, как иглы, кончиками, и этих игл на сотни больше, чем ног." },
                { "he roams страна с his подчиненными", "он бродит по округе со своими прислужниками" },
                { "he's постарел. Бородавок и весомее, чем his родственник, he roams страна с his подчиненными, закутанными в плащи, ищущими добычу, уязвимую к his психическим отклонениям.", "он дожил до старости. С мозгом в бородавках и грузнее сородичей, он бродит по округе с закутанными в плащи прислужниками в поисках добычи, уязвимой для его пси-способностей." },
                { "но he looks готов упасть на четвереньки. His морда рычит", "но, кажется, вот-вот опустится на четвереньки. Морда оскалилась" },
                { "а _his уши дергаются. He barks и his ответ из кожи племени гиены", "а уши подрагивают. Он лает, и гиены из его племени отвечают" },
                { "he stands, но he looks готов упасть на четвереньки. His морда рычит, а _his уши дергаются. He barks и his ответ из кожи племени гиены.", "он стоит прямо, но, кажется, вот-вот опустится на четвереньки. Морда оскалилась, уши подрагивают. Он лает, и гиены из его племени отвечают." },
                { "His вьющиеся рога прорезаны следами выветривания времени", "На загнутых рогах время вырезало свои письмена" },
                { "His вьющиеся рога прорезаны следами выветривания времени, а he chews жвачку, не обращая внимания на беспорядок в бороде his.", "На загнутых рогах время вырезало свои письмена. Он жуёт жвачку, не обращая внимания на спутанную бороду." },
                { "а her лапы стучат по земле от рабочего зуда", "а её лапы нетерпеливо постукивают по земле" },
                { "her, а her лапы стучат по земле от рабочего зуда.", "неё, а её лапы нетерпеливо постукивают по земле." },
                { "its крылья и навсегда приклеило их к its бокам в качестве второй кожи. Влажные гнойные зазубрины украшают пару одинаковых мушиных передних и средних ног", "крылья и навсегда приклеило их к бокам, словно вторую кожу. Передние и средние мушиные ноги покрыты влажными от гноя шипами" },
                { "its крылья и навсегда приклеило их к its бокам в качестве второй кожи. Влажные гнойные зазубрины украшают пару одинаковых мушиных передних и средних ног, а третья скрючивается под задницей its, тощая и голая.", "крылья и навсегда приклеило их к бокам, словно вторую кожу. Передние и средние мушиные ноги покрыты влажными от гноя шипами, а под задом поджата третья пара, тощая и голая." },
                { "как контурные маргиналии в Хроматических Песнопениях. His широкие плечи и трапеции несут отпечаток работы с паяльным лучом и эгисом — инструментами ремесла", "словно схемы на полях Хроматических песнопений. На широких плечах и мощной шее виден след работы с паяльным лучом и эгидой" },
                { "his лицо, как контурные маргиналии в Хроматических Песнопениях. His широкие плечи и трапеции несут отпечаток работы с паяльным лучом и эгисом — инструментами ремесла, что служат и священным оружием.", "его лицо, словно схемы на полях Хроматических песнопений. На широких плечах и мощной шее виден след работы с паяльным лучом и эгидой: эти инструменты служат и священным оружием." },
                { "her с тяжелыми веками янтарных глаз.", "её янтарные глаза с тяжёлыми веками." },
                { "its стая ярких угрей скользит в поисках свободы.", "под её перепонкой стайка блестящих угрей извивается в поисках выхода." },
                { "His желудок жирный и раздутый из-за свернувшейся гемолимфы, а his конечности сморщены и складчаты. He is сосуд метаморфического нумена сейчас; шрамы генома his яичницы-болтуньи покрывают his обвисшее тело яркими струпьями.", "Его сальный живот вздулся от свернувшейся гемолимфы, а конечности усохли и собрались в складки. Теперь он сосуд нумена превращений: шрамы взбаламученного генома проступают на обвисшем теле яркими струпьями." },
                { "she longs хватает добычу her липкими передними лапами и перегрызает ее до костей.", "она жаждет схватить добычу липкими передними лапами и обглодать её до костей." },
            };

        private static bool TryTranslateCuratedCreatureDescription(string source, out string translated)
        {
            translated = source;
            if (string.IsNullOrEmpty(source) || source.Length < 25 || source.Length > 750) return false;
            if (CuratedCreatureDescriptions.TryGetValue(source, out string exact))
            {
                translated = exact;
                return true;
            }

            // Preserve a leading journal marker and a single enclosing Qud color span.
            int start = source[0] == '▶' ? 1 : 0;
            int end = source.Length;
            if (source.Length > start + 5 && source[start] == '{' && source[start + 1] == '{'
                && source.EndsWith("}}", StringComparison.Ordinal))
            {
                int bar = source.IndexOf('|', start + 2);
                if (bar > start + 2 && bar < start + 26)
                {
                    start = bar + 1;
                    end -= 2;
                }
            }

            if (start == 0 || !CuratedCreatureDescriptions.TryGetValue(source.Substring(start, end - start), out string inner))
                return false;
            translated = source.Substring(0, start) + inner + source.Substring(end);
            return true;
        }

        // Whole lines observed in dialogue, engravings and chronicles. Key the
        // repair to the original input so that later word substitutions cannot
        // alter names, event dates, reputation values, or surviving color markup.
        private static readonly Dictionary<string, string> CuratedDialogueAndChronicles =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "&y engulfing you melts through the floor! You fall to the level below.", "&y, охватив вас, прожигает пол! Вы падаете на уровень ниже." },
                { "&y engulfing you melts through the floor", "&y, охватив вас, прожигает пол" },
                { "&quot;An thou art swallowed by the Gyre, sing thee to the last.&quot;", "&quot;Коль поглотит тебя Вихрь, пой до последнего вздоха.&quot;" },
                { "&quot;Ease the pain, addle the brain.&quot; Be careful when you chew witchwood bark.", "&quot;Боль уйдёт, разум помутится.&quot; Осторожнее, когда жуёте кору ведьминого дерева." },
                { "&RWARNING: You have the Disable Zone Caching option enabled, this will cause massive memory use over time.", "&RВНИМАНИЕ: включён параметр «Отключить кэширование зон». Со временем игра будет расходовать всё больше памяти." },
                { "<color=#0096FFFF>fresh water from the hookah here in your waterskin.", "<color=#0096FFFF>пресной воды из этого кальяна в свой бурдюк." },
                { "<color=#B1C9C3FF>, and the Consortium of Phyta", "<color=#B1C9C3FF>, и Консорциум Фиты" },
                { "<color=#77BFCFFF>Spindle rises above the fray and pierces the cloud-ribboned sky.", "<color=#77BFCFFF>Веретено возвышается над сумятицей и пронзает небо, исчерченное лентами облаков." },
                { "<color=#77BFCFFF>Spindle rises above the fray and pierces the cloud-ribboned sky", "<color=#77BFCFFF>Веретено возвышается над сумятицей и пронзает небо, исчерченное лентами облаков" },
                { "&amp;B[&amp;CVoice transmitting through panel&amp;B]&amp;y Be gone, wayfarer. This is no place for you.", "&amp;B[&amp;CГолос из панели&amp;B]&amp;y Ступай прочь, путник. Здесь тебе не место." },
                { "<color=#B1C9C3FF>The жук has some witchwood bark. That's useful — it исцеляет you when you съесть it. Let's тОРГОВЛЯ for it.", "<color=#B1C9C3FF>У жука есть немного коры ведьминого дерева. Если её пожевать, она восстановит здоровье. Давайте выменяем её." },
                { "<color=#B1C9C3FF>The тОРГОВЛЯ is uneven, so we'll have to pony up some money.", "<color=#B1C9C3FF>Обмен неравноценный, так что нам придётся доплатить." },
                { "<color=#B1C9C3FF>We don't need this кинжал any more, so we can тОРГОВЛЯ it away.", "<color=#B1C9C3FF>Этот кинжал нам больше не нужен, так что можем его выменять." },
                { "<color=#B1C9C3FF>This time you hit, but you оШИБКА to penetrate the bear's armor.", "<color=#B1C9C3FF>На этот раз вы попали, но не пробили броню медведя." },
                { "<color=#B1C9C3FF>Whew! You killed the челюсть and earned some experience. It looks like they dropped a piece of экипировка, too.", "<color=#B1C9C3FF>Фух! Вы убили челюстекуса и получили немного опыта. Похоже, он ещё и обронил предмет снаряжения." },
                { "<color=#B1C9C3FF>Let's not be rude. Говорить to the жук.", "<color=#B1C9C3FF>Не будем грубить. Поговорите с жуком." },
                { "<color=#B1C9C3FF>You don't have enough water containers to carry that many drams! Do you want", "<color=#B1C9C3FF>В ваших ёмкостях не хватит места для такого количества драмов воды! Хотите" },
                { "&W'Angels of whom you have heard, or of whose names you have heard'", "&W'Ангелы, о которых вы слышали или чьи имена знаете'" },
                { "&W'Let me tell you the true power of a proper cloth'", "&W'Позвольте рассказать вам об истинной силе добротной ткани'" },
                { "&W'Or have your garments failed you? Torn, ripped, tattered apart?'", "&W'Или ваша одежда вас подвела? Порвалась, износилась, разошлась по швам?'" },
                { "&W'Spread the word of pants and peace'", "&W'Несите весть о штанах и мире'" },
                { "&W'The galgalim? The seraphim? The cherubim? The erelim?'", "&W'Галгалимы? Серафимы? Херувимы? Эрелимы?'" },
                { "&W'There are angels too within these vestments I wear'", "&W'И в этих одеждах, что я ношу, обитают ангелы'" },
                { "&W'They have borne the weight of these legs and a billion billion others'", "&W'Они выдержали вес этих ног и миллиарда миллиардов других'" },
                { "&mQ Girl&y, discovered it while rigging a long wave detector. Unfortunately, it's encrypted, and we do not have the means here to decrypt it. You may be of some help in this matter, however", "&mКью-Гёрл&y обнаружила это, когда настраивала длинноволновый детектор. К сожалению, сообщение зашифровано, а у нас нет средств его расшифровать. Возможно, вы сможете нам помочь" },
                { "{{emote|*Barathrum heaves a great sigh upon the moist air of the control pit.*}} {{emote|*Barathrum stumbles to the floor with paws to his face.*}}", "{{emote|*Баратрум тяжело вздыхает во влажном воздухе командной ямы.*}} {{emote|*Баратрум падает на пол, закрыв лапами морду.*}}" },
                { "▶{{emote|*Barathrum heaves a great sigh upon the moist air of the control pit.*}} {{emote|*Barathrum stumbles to the floor with paws to his face.*}}", "▶{{emote|*Баратрум тяжело вздыхает во влажном воздухе командной ямы.*}} {{emote|*Баратрум падает на пол, закрыв лапами морду.*}}" },
                { "{{r|Now I confer upon myself sovereignty over the artifice of language, that the Other may possess sight of the path along which I lead my thralls. Toward Amaranth! O Deathless City! Whence my cloven-hoofed children dream themselves into being. Hear Mamon! Their beneficent Father! He who is wrought of his own dream stuff. Amaranthine Mamon. Amaranthine Father. Amaranthine dream. {{K|inscrutable ramblings inscrutable ramblings inscrutable ramblings inscrutable ramblings}} Yet feast upon the goat hearts!}}", "{{r|Отныне я дарую себе власть над искусством языка, дабы Иной узрел путь, коим я веду своих рабов. К Амаранту! О Бессмертный Град! Там мои раздвоеннокопытные дети во сне обретают бытие. Услышьте Мамона! Их благодетельного Отца! Того, кто сотворён из материи собственных снов. Амарантовый Мамон. Амарантовый Отец. Амарантовый сон. {{K|непостижимые бредни непостижимые бредни непостижимые бредни непостижимые бредни}} Но пируйте же козлиными сердцами!}}" },
                { "▶{{r|Now I confer upon myself sovereignty over the artifice of language, that the Other may possess sight of the path along which I lead my thralls. Toward Amaranth! O Deathless City! Whence my cloven-hoofed children dream themselves into being. Hear Mamon! Their beneficent Father! He who is wrought of his own dream stuff. Amaranthine Mamon. Amaranthine Father. Amaranthine dream. {{K|inscrutable ramblings inscrutable ramblings inscrutable ramblings inscrutable ramblings}} Yet feast upon the goat hearts!}}", "▶{{r|Отныне я дарую себе власть над искусством языка, дабы Иной узрел путь, коим я веду своих рабов. К Амаранту! О Бессмертный Град! Там мои раздвоеннокопытные дети во сне обретают бытие. Услышьте Мамона! Их благодетельного Отца! Того, кто сотворён из материи собственных снов. Амарантовый Мамон. Амарантовый Отец. Амарантовый сон. {{K|непостижимые бредни непостижимые бредни непостижимые бредни непостижимые бредни}} Но пируйте же козлиными сердцами!}}" },
                { "{{y|Живи и пей, водобрат. ----- Your reputation with the Fellowship \"Wardens is 100. Une can award an additional 100 reputation.\"}}", "{{y|Живи и пей, водобрат. ----- Твоя репутация в Товариществе Стражей: 100. Унэ может прибавить ещё 100.}}" },
                { "{{y|Живи и пей, водобрат. ----- Ваш reputation with the Fellowship \"Wardens is 100. Une can award an additional 100 reputation.\"}}", "{{y|Живи и пей, водобрат. ----- Твоя репутация в Товариществе Стражей: 100. Унэ может прибавить ещё 100.}}" },
                { "&yYou collect 1 dram of &Bfresh water&y from the hookah to the southeast in your camel bladder.", "&yВы набрали 1 драм &Bпресной воды&y из кальяна к юго-востоку в бурдюк." },
                { "&yВы подобрали 1 драм &Bпресной воды&y из hookah to the southeast in your camel bladder.", "&yВы набрали 1 драм &Bпресной воды&y из кальяна к юго-востоку в бурдюк." },
                { "On the 29th Киса Укс , you arrive at the village", "29-го числа месяца Киса Укс вы прибываете в деревню" },
                { "foulness of Suxerпатер I was revealed to the people", "О гнусных делах Суксерпатера I стало известно жителям" },
                { "foulness of Суксерпатер I was revealed to the people", "О гнусных делах Суксерпатера I стало известно жителям" },
                { "locations of Girsh lairs, sultans they admire or despise, and gossip that's about them", "расположении логов Гирша, султанах, которых они почитают или презирают, и слухах о самой фракции" },
                { "местоположениях Girsh lairs, sultans they admire or despise, and gossip that's about them", "расположении логов Гирша, султанах, которых они почитают или презирают, и слухах о самой фракции" },
                { "{{C|The Gyre wights}} are interested in sharing secrets about the locations of Girsh lairs, the locations of nephilims, and sultans they admire or despise.\n\n{{C|The Gyre wights}} are interested in learning about the locations of Girsh lairs, sultans they admire or despise, and gossip that's about them.", "{{C|Умертвия Вихря}} готовы поделиться сведениями о логовах Гирша, местах обитания нефилимов и султанах, которых они почитают или презирают.\n\n{{C|Умертвия Вихря}} хотят узнать о логовах Гирша, об этих султанах и о слухах про самих умертвий." },
                { "Умертвия Вихря заинтересованы в обмене секретами о расположении of Girsh lairs, the locations of nephilims, and sultans they admire or despise.\n\nУмертвия Вихря хотят узнать больше о: местоположениях Girsh lairs, sultans they admire or despise, and gossip that's about them.", "{{C|Умертвия Вихря}} готовы поделиться сведениями о логовах Гирша, местах обитания нефилимов и султанах, которых они почитают или презирают.\n\n{{C|Умертвия Вихря}} хотят узнать о логовах Гирша, об этих султанах и о слухах про самих умертвий." },
                { "дети Мамон заинтересованы в обмене секретами о расположении of goatfolk settlements, locations in the jungle, and sultans they admire or despise.\n\nдети Мамон хотят узнать больше о: местоположениях goatfolk settlements, sultans they admire or despise, and gossip that's about them.", "Дети Мамона готовы поделиться сведениями о поселениях козлоногих, местах в джунглях и султанах, которых они почитают или презирают.\n\nИм интересны сведения о поселениях козлоногих, об этих султанах и слухи о самих Детях Мамона." },
                { "дети Мамон заинтересованы в обмене секретами о расположении \"goatfolk settlements, locations in the jungle, and sultans they admire or despise.\"\n\nдети Мамон хотят узнать больше о: местоположениях поселения козлоногих, султаны, которых они почитают или презирают, и слухи о них.", "Дети Мамона готовы поделиться сведениями о поселениях козлоногих, местах в джунглях и султанах, которых они почитают или презирают.\n\nИм интересны сведения о поселениях козлоногих, об этих султанах и слухи о самих Детях Мамона." },
                { "Efumboya Ka penned the influential cookbook, {{|&gОбжигающий: Steely Death Chute}}.", "Эфумбоя Ка написал знаменитую поваренную книгу «{{|&gОбжигающий стальной жёлоб смерти}}»." },
                { "Efumboya Ka penned the influential cookbook, {{|&gОбжигающий: Steely Смерть Жёлоб}}.", "Эфумбоя Ка написал знаменитую поваренную книгу «{{|&gОбжигающий стальной жёлоб смерти}}»." },
                { "In the month of Iyur Ut of 1002, Efumboya Ka penned the influential cookbook, {{|&gОбжигающий: Steely Death Chute}}.", "В месяце Июр Ут 1002 года Эфумбоя Ка написал знаменитую поваренную книгу «{{|&gОбжигающий стальной жёлоб смерти}}»." },
                { "В месяце Июре Ут 1002 года, Efumboya Ka penned the influential cookbook, {{|&gОбжигающий: Steely Смерть Жёлоб}}…", "В месяце Июр Ут 1002 года Эфумбоя Ка написал знаменитую поваренную книгу «{{|&gОбжигающий стальной жёлоб смерти}}»." },
                { "At a remote library near Teshan, Efumboya Ka met with a group of tongueless kippers and together they penned the beloved cookbook {{|&gОбжигающий: Steely Death Chute}}.", "В глухой библиотеке близ Тешана Эфумбоя Ка встретил безъязыких рыбокопов. Вместе они написали прославленную поваренную книгу «{{|&gОбжигающий стальной жёлоб смерти}}»." },
                { "At a remote library near Teshan, Efumboya Ka met with a group of tongueless kippers and together they penned the beloved cookbook {{|&gОбжигающий: Steely Смерть Жёлоб}}.", "В глухой библиотеке близ Тешана Эфумбоя Ка встретил безъязыких рыбокопов. Вместе они написали прославленную поваренную книгу «{{|&gОбжигающий стальной жёлоб смерти}}»." },
                { "Efumboya Ka penned the influential cookbook, {{|&gКипящий with Congealed Love}}.", "Эфумбоя Ка написал знаменитую поваренную книгу «{{|&gКипящая застывшая любовь}}»." },
                { "Efumboya Ka penned the influential cookbook, {{|&gКипящий with Застывшая любовь}}.", "Эфумбоя Ка написал знаменитую поваренную книгу «{{|&gКипящая застывшая любовь}}»." },
                { "In the month of Iyur Ut of 1002, Efumboya Ka penned the influential cookbook, {{|&gКипящий with Congealed Love}}.", "В месяце Июр Ут 1002 года Эфумбоя Ка написал знаменитую поваренную книгу «{{|&gКипящая застывшая любовь}}»." },
                { "В месяце Июре Ут 1002 года, Efumboya Ka penned the influential cookbook, {{|&gКипящий with Застывшая любовь}}…", "В месяце Июр Ут 1002 года Эфумбоя Ка написал знаменитую поваренную книгу «{{|&gКипящая застывшая любовь}}»." },
                { "At a remote library near Teshan, Efumboya Ka met with a group of tongueless kippers and together they penned the beloved cookbook {{|&gКипящий with Congealed Love}}.", "В глухой библиотеке близ Тешана Эфумбоя Ка встретил безъязыких рыбокопов. Вместе они написали прославленную поваренную книгу «{{|&gКипящая застывшая любовь}}»." },
                { "At a remote library near Teshan, Efumboya Ka met with a group of tongueless kippers и together they penned the beloved cookbook {{|&gКипящий с Застывшей любовью}}", "В глухой библиотеке близ Тешана Эфумбоя Ка встретил безъязыких рыбокопов. Вместе они написали прославленную поваренную книгу «{{|&gКипящая застывшая любовь}}»." },
                { "Woe to Cozca-Ci, легендарный croc, who supports attacking grains", "Горе Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна" },
                { "Woe to Cozca-Ci, легендарный croc, who supports attacking grains of the earth!}}", "Горе Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!" },
                { "Woe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"}}", "Горе Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!" },
                { "Это открытый портал из сложенного камня.\n\n{{C|Engraved: This object is engraved with a scene from the history of the village {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"}}", "Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!" },
                { "Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"}}", "Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!" },
                { "{{y|Это открытый портал из сложенного камня.\n\n{{C|Engraved: This object is engraved with a scene from the history of the village {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"}}\n\n\n{{Y|Perfect}}}}", "{{y|Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!\n\n\n{{Y|Невредим}}}}" },
                { "{{y|Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"}}\n\n\n{{Y|Невредим}}}}", "{{y|Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!\n\n\n{{Y|Невредим}}}}" },
                { "{{y|Это открытый портал из сложенного камня.\n\n{{C|Engraved: This object is engraved with a scene from the history of the village {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"}}\n\n{{Y|Невредим}}}}", "{{y|Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!\n\n{{Y|Невредим}}}}" },
                { "{{y|Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"}}\n\n{{Y|Невредим}}}}", "{{y|Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!\n\n{{Y|Невредим}}}}" },
                { "Woe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"", "Горе Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!" },
                { "Это открытый портал из сложенного камня.\n\n{{C|Engraved: This object is engraved with a scene from the history of the village {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"", "Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!" },
                { "Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"", "Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!" },
                { "{{y|Это открытый портал из сложенного камня.\n\n{{C|Engraved: This object is engraved with a scene from the history of the village {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"\n\n{{Y|Perfect}}}}", "{{y|Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!\n\n{{Y|Невредим}}}}" },
                { "{{y|Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Hamrid}}:}}\n\nWoe to Cozca-Ci, легендарный croc, who supports attacking grains \"земля!\"\n\n{{Y|Невредим}}}}", "{{y|Это открытый портал из сложенного камня.\n\n{{C|Гравировка: этот объект украшен сценой из истории деревни {{M|Хамрид}}:}}\n\nГоре Козке-Ци, легендарному крокодилу, который призывает нападать на зёрна земли!\n\n{{Y|Невредим}}}}" },
            };

        // A recipe can wrap after "it's" or "enhanced" and add an &y control
        // on the next line. Only these known effects are safe to rephrase.
        private static readonly System.Text.RegularExpressions.Regex CookedMutationEffect =
            new System.Text.RegularExpressions.Regex(
                @"Can use (?<ability>Pyrokinesis|Freezing Ray|Ice Breath) at level (?<level>\d{1,2}(?:-\d{1,2})?)\. If you already have \k<ability>, it's(?:[ ]|(?<br>\r?\n&y))(?:(?:enhanced(?:[ ]|(?<br>\r?\n&y)))|(?:усиленный ))by (?<bonus>\d{1,2}(?:-\d{1,2})?) (?:levels?\b|выравнивает(?:ов)?)(?<period>\.)?",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static string PolishCookedEffects(string text)
        {
            if (text.IndexOf("Can use ", StringComparison.Ordinal) >= 0)
                text = CookedMutationEffect.Replace(text, m =>
                {
                    string ability = m.Groups["ability"].Value == "Pyrokinesis" ? "Пирокинез"
                        : m.Groups["ability"].Value == "Freezing Ray" ? "Замораживающий луч" : "Дыхание льда";
                    string bonus = m.Groups["bonus"].Value;
                    int numeral = int.Parse(bonus.Substring(bonus.LastIndexOf('-') + 1));
                    string form = numeral % 100 >= 11 && numeral % 100 <= 14 ? "уровней"
                        : numeral % 10 == 1 ? "уровень"
                        : numeral % 10 >= 2 && numeral % 10 <= 4 ? "уровня" : "уровней";
                    string separator = m.Groups["br"].Success ? m.Groups["br"].Value : " ";
                    return "Даёт способность «" + ability + "» уровня " + m.Groups["level"].Value
                        + "." + separator + "Если способность уже есть, её уровень повышается на "
                        + bonus + " " + form + ".";
                });
            if (text.IndexOf("to saves vs. forced movement, knockdown, and being restrained", StringComparison.Ordinal) >= 0)
                text = text.Replace("to saves vs. forced movement, knockdown, and being restrained",
                    "к спасброскам против принудительного перемещения, сбивания с ног и обездвиживания");
            if (text.IndexOf("Whenever you phase in, you beguile a creature as per Beguiling at rank ", StringComparison.Ordinal) >= 0)
                text = text.Replace("Whenever you phase in, you beguile a creature as per Beguiling at rank ",
                    "Всякий раз, когда вы возвращаетесь в обычную фазу, вы очаровываете существо, как способностью «Очарование» ранга ")
                    .Replace("for the duration of this effect.", "до окончания действия эффекта.");
            if (text.IndexOf("«Очарование» ранга ", StringComparison.Ordinal) >= 0)
                text = text.Replace("for the duration of this effect.", "до окончания действия эффекта.");
            return text;
        }

        private static readonly System.Text.RegularExpressions.Regex NonWaterRitualKinship = new System.Text.RegularExpressions.Regex(
            @",\s+(?<liquid>oil|blood|slime)-(?<kin>brother|sister|sib)(?=[.!?,;\s]|$)",
            System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // Checked against the installed Skills.xml; do not retranslate matched mechanics.
        private static readonly Dictionary<string, string> CuratedSkillDescriptions =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "Whenever you hit with a cudgel, there's a 50% chance to daze your opponent (-4 int, -4 agi, -10 movespeed) for 3-4 rounds. If you daze a dazed opponent, they're stunned for 1 round instead (cannot take actions and 0 DV).", "При попадании дубиной с шансом 50% вы ошеломляете противника на 3–4 раунда (−4 к Интеллекту, −4 к Ловкости и −10 к скорости перемещения). Повторное ошеломление вместо этого оглушает цель на 1 раунд: она не может действовать, а её УК падает до 0." },
                { "Activated; cooldown 100. For the next 5 rounds, your chance to daze with cudgel attacks is 100% and Slam has no cooldown. To use Demolish, Slam must be off cooldown, and using Demolish puts Slam on cooldown.", "Активируемый навык. Перезарядка: 100 раундов.\nВ течение 5 раундов попадания дубиной гарантированно ошеломляют цель, а «Мощный удар» не требует перезарядки. «Сокрушение» можно применить, только если «Мощный удар» готов. Применение «Сокрушения» запускает его перезарядку." },
                { "As long as your target is flaming, luminous, or phosphorescent, Sure Fire is upgraded to Beacon Fire. Beacon Fire shots are also treated as critical hits.", "Пока цель горит, светится или фосфоресцирует, «Верный огонь» превращается в «Огонь по маяку». Попадания «Огнём по маяку» считаются критическими." },
                { "As long as your target is surrounded by 6 or more solid obstacles, Suppressive Fire is upgraded to Flattening Fire. Flattening Fire also knocks your target prone and disarms them.", "Если цель окружена как минимум 6 твёрдыми препятствиями, «Подавляющий огонь» превращается в «Сглаживающий огонь». Он также сбивает цель с ног и обезоруживает её." },
                { "You are skilled at multiweapon fighting. Your chance to attack with offhand weapons is increased.", "Вы умеете сражаться с оружием в нескольких руках. Шанс атаковать оружием в дополнительных руках увеличивается." },
                { "Activated; cooldown 15. Aggressive stance: Make an attack against all adjacent opponents. Defensive stance: Push all adjacent creatures back 1 space and attempt to trip opponents (strength/agility save; difficulty 30). Dueling stance: Attack an opponent and attempt to disarm them (strength save; difficulty 25 + your Agi modifier). The attack is guaranteed to hit and penetrate at least once.", "Активируемый навык. Перезарядка: 15 раундов.\nАгрессивная стойка: атакуйте всех соседних противников.\nЗащитная стойка: оттолкните всех соседних существ на 1 клетку и попытайтесь сбить противников с ног (спасбросок Силы или Ловкости, сложность 30).\nДуэльная стойка: атакуйте противника и попытайтесь его обезоружить (спасбросок Силы, сложность 25 + модификатор Ловкости). Атака гарантированно попадает и пробивает броню хотя бы один раз." },
                { "You are 5% more likely to score critical hits with pistols (standard chance is 5%).", "Шанс критического попадания из пистолета увеличивается на 5 процентных пунктов. Базовый шанс — 5%." },
                { "For the next three rounds, you automatically block all incoming melee attacks (may not be used with bucklers).", "Следующие 3 раунда вы автоматически блокируете все атаки ближнего боя. Навык недоступен с баклером." },
                { "You make an attack with a short blade in your primary hand, looking for a weak spot in your opponent's armor. If you hit, you penetrate exactly once and hobble them (-50% movespeed for 16-20 rounds).", "Вы атакуете коротким клинком в основной руке, целясь в слабое место брони. При попадании вы пробиваете броню ровно один раз и снижаете скорость перемещения противника на 50% на 16–20 раундов." },
                { "You may block an additional attack per round per shield.", "Каждый щит может заблокировать на одну атаку за раунд больше." },
                { "Whenever you make an offhand attack with a short blade, you immediately make another attack with that same weapon. Flurry attacks do not trigger this.", "Атакуя коротким клинком во вспомогательной руке, вы сразу наносите ещё один удар тем же оружием. Атаки «Шквала» не вызывают этот эффект." },
                { "Whenever you disassemble an item, you have a 25% chance to learn how to build the item. If the item was modded, you also have a 15% chance per mod to learn the mod.", "При разборе предмета с шансом 25% вы узнаёте, как его собрать. Если у предмета есть модификации, для каждой из них есть отдельный шанс 15% узнать, как её установить." },
                { "Activated; cooldown 30. Axe attack. If you hit and penetrate, you dismember one of their limbs at random and they start bleeding (1-2 damage per turn. toughness save; difficulty 35). Additionally, your axe attacks that penetrate have a percentage chance to dismember: 3% for one-handed axes and 6% for two-handed axes.", "Активируемый навык. Перезарядка: 30 раундов. Если удар топором попадает и пробивает броню, вы отсекаете случайную конечность, и у цели начинается кровотечение (1–2 урона за ход; спасбросок Стойкости, сложность 35). Любой пробивший броню удар топором тоже может отсечь конечность: шанс 3% для одноручного топора и 6% для двуручного." },
                { "Heads are added to the list of possible limbs you can dismember. Chopping off the only head of a creature kills them instantly. If the creature has multiple heads, they start bleeding profusely (2-3 damage per turn. toughness save; difficulty 35).", "«Расчленить» может отсекать и головы. Потеря единственной головы мгновенно убивает существо. Если голов несколько, начинается сильное кровотечение (2–3 урона за ход; спасбросок Стойкости, сложность 35)." },
                { "Activated; cooldown 100. You enter a blood frenzy, and for 5 rounds your chance to dismember with axe attacks is 100%. To use Berserk, Dismember must be off cooldown, and using Berserk puts Dismember on cooldown.", "Активируемый навык. Перезарядка: 100 раундов.\nНа 5 раундов вы впадаете в ярость, и шанс отсечь конечность ударом топора вырастает до 100%. «Берсерк!» можно применить, только если «Расчленить» уже восстановился. Применение «Берсерка!» запускает перезарядку «Расчленить»." },
                { "You spend a turn to draw a bead on a target and mark it. Whenever you fire at a marked target with a bow or rifle, your agility is treated as if it were 2 points higher for the purpose of determining your accuracy. You may only mark one target at a time. Targets get unmarked if you lose vision of them.", "Вы тратите один ход, чтобы прицелиться и отметить противника. При стрельбе по нему из лука или винтовки точность рассчитывается так, словно ваша Ловкость на 2 пункта выше. Одновременно можно отметить только одну цель. Если потеряете её из виду, метка исчезнет." },
                { "As long as your target can't see or hear any faction allies, Wounding Fire is upgraded to Disorienting Fire. Disorienting Fire also reduces your target's DV and MA by 4.", "Если цель не видит и не слышит ни одного союзника по фракции, «Ранящий огонь» превращается в «Дезориентирующий огонь». Он дополнительно снижает Уклонение и ментальную броню цели на 4." },
                { "You can butcher fresh ingredients and other usable parts from animal corpses.", "Вы можете добывать свежие ингредиенты и другие полезные материалы, разделывая туши животных." },
                { "Activated; cooldown 10. You make an attack with a cudgel at an adjacent opponent. If you hit, you automatically daze them for 3-4 rounds. Dazing a dazed opponent stuns them. Conking a stunned opponent instead knocks them unconscious for 30-40 rounds (unconscious opponents wake up dazed when they take damage).", "Активируемый навык. Перезарядка: 10 раундов.\nВы бьёте дубиной по соседнему противнику. При попадании цель ошеломлена на 3–4 раунда. Повторное ошеломление оглушает цель. Удар по уже оглушённой цели лишает её сознания на 30–40 раундов. Если бессознательная цель получает урон, она приходит в себя ошеломлённой." },
                { "Whenever you begin the water ritual with a new creature, you gain 25 bonus reputation. If you purchase this power after you treat with a creature, you gain 25 bonus reputation the next time you treat with them.", "Первый водный ритуал с каждым существом приносит 25 дополнительных очков репутации. Если вы освоили навык уже после ритуала с этим существом, бонус начислится при следующем ритуале с ним." },
                { "You may choose not to make offhand attacks in exchange for mastery with a single weapon.", "Вы можете отказаться от атак оружием во вспомогательной руке, чтобы лучше владеть одним оружием." },
                { "Whenever you score a critical hit with a melee weapon while single-weapon fighting, the cooldowns of up to two random weapon or shield skills are immediately refreshed.", "В режиме боя одним оружием критическое попадание оружием ближнего боя сразу завершает перезарядку до двух случайных навыков оружия или щита." },
                { "Activated; cooldown 15. Aggressive stance: Lunge through an empty space at an opponent and attack with +2 to your penetration roll. You must move through the empty space. Defensive stance: Attack an opponent then lunge backward 2 spaces. Dueling stance: Attack an opponent with +1 to your penetration roll. The attack is guaranteed to hit and penetrate at least once.", "Активируемый навык. Перезарядка: 15 раундов.\nАгрессивная стойка: преодолейте пустую клетку и атакуйте противника с бонусом +2 к броску пробития.\nЗащитная стойка: атакуйте противника, затем отступите на 2 клетки.\nДуэльная стойка: атакуйте с бонусом +1 к броску пробития. Атака гарантированно попадёт и пробьёт броню хотя бы один раз." },
                { "Your penetration bonus in aggressive stance is increased to +2, but your to-hit penalty is increased to -3.", "В агрессивной стойке бонус к броску пробития увеличивается до +2, а штраф к точности попадания вырастает до −3." },
                { "Activated; cooldown 100. For the next 10 rounds, Lunge and Swipe have no cooldown.", "Активируемый навык. Перезарядка: 100 раундов. Следующие 10 раундов «Выпад» и «Взмах» не требуют перезарядки." },
            };

        private static string RitualDramUnit(string amount)
        {
            int.TryParse(amount, out int count);
            int last = count % 10, lastTwo = count % 100;
            return lastTwo >= 11 && lastTwo <= 14 ? "драмов" :
                last == 1 ? "драм" : last >= 2 && last <= 4 ? "драма" : "драмов";
        }

        private static readonly System.Text.RegularExpressions.Regex RitualDramInLabel =
            new System.Text.RegularExpressions.Regex(
                @"(?<=\[начать водный ритуал; )(?<amt>\d+) драм(?:а|ы|ов)?(?= (?:воды|масла|крови|слизи)\])",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        // Exact XML ability paragraphs; retain the UI stance color tag.
        private static readonly Dictionary<string, string> CuratedAbilityDescriptions =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "You move fast and leave behind a fiery exhaustfor a short duration.", "Вы быстро бежите, ненадолго оставляя за собой огненный след." },
                { "{{W|Aggressive stance}}: Lunges through an empty space at an opponent and attacks with +2 to your penetration roll. You must lunge through the empty space.", "{{W|Агрессивная стойка}}: Выпад через пустую клетку с атакой противника. К броску пробития прибавляется +2. Между вами и целью должна быть пустая клетка." },
                { "{{W|Defensive stance}}: Attacks an opponent then lunges backward 2 spaces.", "{{W|Защитная стойка}}: Атакуете противника, затем отступаете на 2 клетки." },
                { "{{W|Dueling stance}}: Attacks an opponent with +1 to your penetration roll. The attack is guaranteed to hit and penetrate at least once.", "{{W|Дуэльная стойка}}: Атакуете противника с бонусом +1 к броску пробития. Атака гарантированно попадает и пробивает броню хотя бы один раз." },
                { "{{W|Aggressive stance}}: Makes an attack against all adjacent opponents.", "{{W|Агрессивная стойка}}: Атакуете всех соседних противников." },
                { "{{W|Defensive stance}}: Pushes all adjacent creatures back 1 space and attempts to trip opponents. (Strength / Agility save; difficulty 30)", "{{W|Защитная стойка}}: Отталкиваете всех соседних существ на 1 клетку и пытаетесь сбить противников с ног (спасбросок Силы или Ловкости, сложность 30)." },
                { "{{W|Dueling stance}}: Attacks an opponent and attempts to disarm them (Strength save; difficulty 25 + Agility modifier). The attack is guaranteed to hit and penetrate at least once.", "{{W|Дуэльная стойка}}: Атакуете противника и пытаетесь его обезоружить (спасбросок Силы, сложность 25 + модификатор Ловкости). Атака гарантированно попадает и пробивает броню хотя бы один раз." },
            };

        // The game builds these tooltips before translation. Keep its paragraph
        // separators, markup and numeric stats; only replace a recognized tooltip.
        private static readonly System.Text.RegularExpressions.Regex AbilityParagraphBreak =
            new System.Text.RegularExpressions.Regex(@"((?:\\n|\r?\n)+)", System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Text.RegularExpressions.Regex AbilityNumericText =
            new System.Text.RegularExpressions.Regex(@"\A(?:Each round, there is a (?<fly>[0-9]{1,6})% chance you crash to the ground\.|There is a (?<swoop>[0-9]{1,6})% chance you crash to the ground \(doubled if your attack is blocked by a shield\)\.|You gain total visibility in a radius of (?<radar>[0-9]{1,6}) around you, blocked only by force fields and spacetime anomalies\.|Cooldown: (?<cooldown>[0-9]{1,6}) rounds?)\z", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex AbilityImplantText =
            new System.Text.RegularExpressions.Regex(
                @"\A(?:You gain \+(?<quick>[0-9]{1,6}) Quickness for (?<quickDuration>[0-9]{1,6}) rounds?, then you become sluggish for 10 rounds\.|"
                + @"Gain \+(?<agility>[0-9]{1,6}) Agility and \+(?<move>[0-9]{1,6}) move speed for (?<nightDuration>[0-9]{1,6})(?: rounds?){1,2}\.|"
                + @"You choose one creature in line of sight\. All other creatures are put into stasis fields for (?<entangle>[0-9]{1,6}) rounds?\.|"
                + @"Creates up to (?<coverage>[0-9]{1,6}) squares of stasis field that last for (?<stasis>[0-9]{1,6}(?:[-–][0-9]{1,6})?) rounds?\.|"
                + @"You generate (?<decoys>a|[0-9]{1,6}) holographic decoys? of yourself\.|"
                + @"Range: (?<range>[0-9]{1,6})|(?<draw>Low|Medium|High) charge draw per round\.)\z",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static string AbilityCount(string value, string one, string few, string many)
        {
            int n = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            return value + " " + (n % 100 >= 11 && n % 100 <= 14 ? many :
                n % 10 == 1 ? one : n % 10 >= 2 && n % 10 <= 4 ? few : many);
        }

        private static string AbilityRounds(string value) => AbilityCount(value, "раунд", "раунда", "раундов");

        private static bool TryTranslateImplantParagraph(string source, out string translated)
        {
            translated = null;
            var m = AbilityImplantText.Match(source);
            if (!m.Success) return false;
            if (m.Groups["quick"].Success)
                translated = "Вы получаете +" + m.Groups["quick"].Value + " к Быстроте на "
                    + AbilityRounds(m.Groups["quickDuration"].Value) + ". Затем на 10 раундов вы замедляетесь.";
            else if (m.Groups["agility"].Success)
                translated = "Вы получаете +" + m.Groups["agility"].Value + " к Ловкости и +"
                    + m.Groups["move"].Value + " к скорости перемещения на " + AbilityRounds(m.Groups["nightDuration"].Value) + ".";
            else if (m.Groups["entangle"].Success)
                translated = "Выберите одно существо в пределах видимости. Все остальные существа окажутся в полях стазиса на "
                    + AbilityRounds(m.Groups["entangle"].Value) + ".";
            else if (m.Groups["coverage"].Success)
            {
                string duration = m.Groups["stasis"].Value.Replace('-', '–');
                int dash = duration.IndexOf('–');
                string unit = dash < 0 ? AbilityRounds(duration) : duration.Substring(0, dash + 1) + AbilityRounds(duration.Substring(dash + 1));
                string coverage = m.Groups["coverage"].Value;
                string cells = coverage.EndsWith("1", StringComparison.Ordinal)
                    && !coverage.EndsWith("11", StringComparison.Ordinal) ? " клетки" : " клеток";
                translated = "Создаёт поле стазиса площадью до " + coverage + cells + " на " + unit + ".";
            }
            else if (m.Groups["decoys"].Success)
            {
                string value = m.Groups["decoys"].Value;
                translated = value == "a" ? "Создаёте свою голографическую копию."
                    : "Создаёте " + AbilityCount(value, "голографическую копию", "голографические копии", "голографических копий") + " себя.";
            }
            else if (m.Groups["range"].Success)
                translated = "Дальность: " + m.Groups["range"].Value;
            else
            {
                string level = m.Groups["draw"].Value;
                translated = "Расход заряда за раунд: " + (level == "Low" ? "низкий" : level == "Medium" ? "средний" : "высокий") + ".";
            }
            return true;
        }

        // A narrow match for the digger's generated tooltip, including already translated object names.
        private static readonly System.Text.RegularExpressions.Regex AbilityExcavationText =
            new System.Text.RegularExpressions.Regex(
                @"\A(?:You excavate +(?:a |an )? *(?<stone>boulder|medium boulder|large boulder|валун|средний валун|огромный валун) from the substance of your body\.|Batch size: (?<batch>[0-9]{1,6})|Hitpoints per batch: (?<hp>[0-9]{1,6})|Cooldown: (?<minimum>[0-9]{1,6})[-–](?<maximum>[0-9]{1,6}) rounds?)\z",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static bool TryTranslateExcavationParagraph(string source, out string translated)
        {
            translated = null;
            if (source == "Cooldown: 1d2+1 round" || source == "Cooldown: 1d2+1 rounds")
            {
                translated = "Перезарядка: 2–3 раунда";
                return true;
            }
            var m = AbilityExcavationText.Match(source);
            if (!m.Success) return false;
            if (m.Groups["stone"].Success)
            {
                string stone = m.Groups["stone"].Value;
                string name = stone == "medium boulder" || stone == "средний валун" ? "средний валун"
                    : stone == "large boulder" || stone == "огромный валун" ? "огромный валун" : "валун";
                translated = "Вы отделяете от своего тела " + name + ".";
            }
            else if (m.Groups["batch"].Success)
                translated = "Валунов за раз: " + m.Groups["batch"].Value;
            else if (m.Groups["hp"].Success)
                translated = "Расход здоровья: " + m.Groups["hp"].Value + " ОЗ";
            else
                translated = "Перезарядка: " + m.Groups["minimum"].Value + "–" + AbilityRounds(m.Groups["maximum"].Value);
            return true;
        }

        private static readonly Dictionary<string, string> TurretTooltipNames =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "turret", "турель" },
                { "random turret", "турель со случайным оружием" },
                { "dynamic turret", "турель с автоматически подбираемым оружием" },
                { "Issachar rifle turret", "турель с винтовкой Иссахара" },
                { "chaingun turret", "турель с цепным пулемётом" },
                { "laser pistol turret", "турель с лазерным пистолетом" },
                { "laser rifle turret", "турель с лазерной винтовкой" },
                { "missile launcher turret", "турель с ракетной установкой" },
                { "blast cannon turret", "турель со взрывной пушкой" },
                { "eigenrifle turret", "турель с эйген-винтовкой" },
                { "phase cannon turret", "турель с фазовой пушкой" },
            };

        private static readonly System.Text.RegularExpressions.Regex TurretCooldownText =
            new System.Text.RegularExpressions.Regex(
                @"\ACooldown: (?:(?:\{\{(?<color>[A-Za-z])\|(?<lo>[0-9]{1,6})(?:-(?<hi>[0-9]{1,6}))?\}\})|(?<lo>[0-9]{1,6})(?:-(?<hi>[0-9]{1,6}))?) rounds?\z",
                System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Text.RegularExpressions.Regex TurretWillpowerText =
            new System.Text.RegularExpressions.Regex(
                @"\ACooldown (?:(?<increased>increased) by (?<change>[0-9]{1,3})% due to low Willpower|reduced by (?<change>[0-9]{1,3})% due to high Willpower)\.\z",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static bool TryTranslateTurretParagraph(string source, out string translated)
        {
            translated = null;
            const string begin = "You tinker ";
            const string end = " in an adjacent space.";
            if (source.StartsWith(begin, StringComparison.Ordinal) && source.EndsWith(end, StringComparison.Ordinal))
            {
                string name = source.Substring(begin.Length, source.Length - begin.Length - end.Length).Trim();
                if (name.StartsWith("an ", StringComparison.Ordinal)) name = name.Substring(3).TrimStart();
                else if (name.StartsWith("a ", StringComparison.Ordinal)) name = name.Substring(2).TrimStart();
                if (!TurretTooltipNames.TryGetValue(name, out string noun)) return false;
                translated = "Вы собираете " + noun + " на соседней клетке.";
                return true;
            }
            var cd = TurretCooldownText.Match(source);
            if (cd.Success)
            {
                string lo = cd.Groups["lo"].Value;
                string hi = cd.Groups["hi"].Value;
                string last = hi.Length > 0 ? hi : lo;
                string value = hi.Length > 0 ? lo + "–" + hi : lo;
                string color = cd.Groups["color"].Value;
                if (color.Length > 0) value = "{{" + color + "|" + value + "}}";
                translated = "Перезарядка: " + value + AbilityRounds(last).Substring(last.Length);
                return true;
            }
            if (source == "Cooldown cannot be reduced below 5 rounds.")
            {
                translated = "Перезарядка не может быть короче 5 раундов.";
                return true;
            }
            var will = TurretWillpowerText.Match(source);
            if (!will.Success) return false;
            translated = will.Groups["increased"].Success
                ? "Из-за низкой Силы воли перезарядка длится на " + will.Groups["change"].Value + "% дольше."
                : "Высокая Сила воли сокращает перезарядку на " + will.Groups["change"].Value + "%.";
            return true;
        }

        private static bool TryTranslateBuiltAbilityTooltip(string source, out string translated)
        {
            translated = null;
            if (string.IsNullOrEmpty(source) || source.Length > 2400
                || (source.IndexOf("chance you crash to the ground", StringComparison.Ordinal) < 0
                    && source.IndexOf("blocked only by force fields and spacetime anomalies", StringComparison.Ordinal) < 0
                    && source.IndexOf("Must be wielding a long blade in your primary hand to use Lunge.", StringComparison.Ordinal) < 0
                    && !source.StartsWith("You gain +", StringComparison.Ordinal)
                    && !source.StartsWith("Gain +", StringComparison.Ordinal)
                    && !source.StartsWith("You choose one creature in line of sight.", StringComparison.Ordinal)
                    && !source.StartsWith("Creates up to ", StringComparison.Ordinal)
                    && !source.StartsWith("You generate ", StringComparison.Ordinal)
                    && !source.StartsWith("You are quickened with creative energy.", StringComparison.Ordinal)
                    && !source.StartsWith("You excavate ", StringComparison.Ordinal)
                    && !source.StartsWith("You tinker ", StringComparison.Ordinal)))
                return false;
            bool excavation = source.StartsWith("You excavate ", StringComparison.Ordinal);
            bool turret = source.StartsWith("You tinker ", StringComparison.Ordinal);
            var parts = AbilityParagraphBreak.Split(source);
            bool matched = false;
            for (int i = 0; i < parts.Length; i += 2)
            {
                string key = parts[i];
                if (key.Length == 0) continue;
                if (CuratedAbilityDescriptions.TryGetValue(key, out string curated))
                {
                    parts[i] = curated;
                    matched = true;
                    continue;
                }
                switch (key)
                {
                    case "You are quickened with creative energy.":
                        parts[i] = "Вас переполняет творческая энергия.";
                        matched = true;
                        continue;
                    case "Refreshes a random cooldown.":
                        parts[i] = "Завершает перезарядку одной случайной способности.";
                        continue;
                    case "Refreshes all your cooldowns.":
                        parts[i] = "Завершает перезарядку всех ваших способностей.";
                        continue;
                    case "You pass over ground terrain and cannot be attacked by ground creatures in melee.":
                        parts[i] = "Вы летите над землёй. Наземные существа не могут атаковать вас в ближнем бою.";
                        continue;
                    case "You can only fly above ground.":
                        parts[i] = "Летать можно только на поверхности.";
                        continue;
                    case "You swoop down to attack a target on the ground, using one turn to attack and one to return to the air.":
                        parts[i] = "Вы пикируете на наземную цель: один ход на атаку, ещё один на возвращение в воздух.";
                        continue;
                    case "Must be wielding a long blade in your primary hand to use Lunge.":
                        parts[i] = "Для этой атаки держите длинный клинок в основной руке.";
                        continue;
                    case "Cooldown: once per night":
                    case "Cooldown: once per night round":
                        parts[i] = "Доступно раз за ночь";
                        continue;
                    case "Decoys move in reflection to you and draw aggro.":
                        parts[i] = "Приманки повторяют ваши движения и отвлекают врагов.";
                        continue;
                }
                if (turret && TryTranslateTurretParagraph(key, out string turretPart))
                {
                    parts[i] = turretPart;
                    matched = true;
                    continue;
                }
                if (excavation && TryTranslateExcavationParagraph(key, out string stone))
                {
                    parts[i] = stone;
                    matched = true;
                    continue;
                }
                if (TryTranslateImplantParagraph(key, out string implant))
                {
                    parts[i] = implant;
                    matched = true;
                    continue;
                }
                var m = AbilityNumericText.Match(key);
                if (!m.Success) return false;
                matched = true;
                if (m.Groups["fly"].Success)
                    parts[i] = "В каждом раунде шанс упасть на землю — " + m.Groups["fly"].Value + "%.";
                else if (m.Groups["swoop"].Success)
                    parts[i] = "Шанс упасть на землю — " + m.Groups["swoop"].Value + "%. Если атаку заблокируют щитом, шанс удваивается.";
                else if (m.Groups["radar"].Success)
                    parts[i] = "Вы видите всё в радиусе " + m.Groups["radar"].Value + ". Обзору мешают только силовые поля и пространственно-временные аномалии.";
                else
                {
                    parts[i] = "Перезарядка: " + AbilityRounds(m.Groups["cooldown"].Value);
                }
            }
            if (!matched) return false;
            translated = string.Concat(parts);
            return true;
        }

        private static readonly Dictionary<string,string> CuratedQuestTexts =
            new Dictionary<string,string>(StringComparer.Ordinal)
            {
                ["In the month of =month= of =year=, =name= walked below the chrome arches, beat back the throng of girshlings, and healed the wilting crops."] = "=month=, =year=. =name= проходит под хромовыми арками, отражает натиск гиршлингов и спасает увядающие посевы.",
                ["While wandering in the jungle near Kyakukya, =name= dreamed =player.subjective= orbited a darkling star and in its vast accretion disk piled the building blocks of self. From then on, =name= kept a starless, triangular prism on =player.possessive= person."] = "В джунглях близ Киякукии =name= видит сон: =player.subjective= на орбите тусклой звезды, а по её огромному аккреционному диску рассыпаны осколки собственного «я». С тех пор =name= носит при себе беззвёздную треугольную призму. Она стала =player.possessive= талисманом.",
                ["<spice.elements.entity$elements[random].weddingConditions.!random.capitalize>, =name= cemented =player.possessive= friendship with the Tinkers' Guild by marrying Argyve."] = "<spice.elements.entity$elements[random].weddingConditions.!random.capitalize>, =name= вступает в брак с Аргивом. Так крепнет =player.possessive= дружба с Гильдией жестянщиков.",
                ["<spice.elements.entity$elements[random].weddingConditions.!random.capitalize>, =name= cemented =player.possessive= friendship with the Tinkers' Guild by marrying Argyve for a second time."] = "<spice.elements.entity$elements[random].weddingConditions.!random.capitalize>, =name= вступает в брак с Аргивом во второй раз. Так крепнет =player.possessive= дружба с Гильдией жестянщиков.",
                ["Raising Indrix"] = "Помощь Индриксу",
                ["Repair the Waydroid"] = "Почините вейдроида",
                ["Repair the waydroid."] = "Почините вейдроида.",
                ["Find a dysfunctional waydroid among the ruins of Golgotha."] = "Найдите неисправного вейдроида среди руин Голгофы.",
                ["The Earl of Omonporch"] = "Граф Омонпорча",
                ["In the month of =month= of =year=, =name= appointed Asphodel the Lovely earl of Omonporch and Protector of the Spindle Gjaus."] = "=month=, =year=. =name= назначает Асфоделя Прекрасного графом Омонпорча и защитником Веретена Гьяус.",
                ["In an extradimensional cathedral made of coral and fungus flesh, =name= cemented =player.possessive= relationship with fungi by marrying Pax Klanq."] = "В соборе из коралла и грибной плоти за пределами нашего измерения состоялся брак: =name= и Пакс Кланк. Так укрепилась =player.possessive= связь с грибами.",
                ["In the burnt out core of a tree stump, =name= cemented =player.possessive= friendship with the hindren of Bey Lah by marrying Eskhind and the Warden Neelahind."] = "В выгоревшей сердцевине пня =name=, Эскхинд и стражница Нилахинд заключили брак. Так укрепилась =player.possessive= дружба с хиндренами Бей Лах.",
                ["Find Eskhind"] = "Найдите Эскхинд",
                ["Find Eskhind and retrieve Kindrish."] = "Найдите Эскхинд и верните реликвию Киндриш.",
                ["Speak to Warden Neelahind, who was close friends with Eskhind."] = "Поговорите со стражницей Нилахинд, близкой подругой Эскхинд.",
                ["Speak to Warden Neelahind with evidence of the event and accuse the thief that took Kindrish."] = "Предъявите улики стражнице Нилахинд и назовите того, кто похитил Киндриш.",
                ["Bring 20 drams of primordial soup to Pax Klanq."] = "Принесите Паксу Кланку 20 драмов первозданного супа.",
                ["Provide 3 drams of a pure liquid."] = "Дайте 3 драма чистой жидкости.",
                ["Provide an item that weights 5 lbs. or less."] = "Предоставьте предмет весом не более 5 фунтов.",
            };

        // Restrict the repair to complete quantity labels, not narrative or mixtures.
        // Match the native bracket and the standalone sub-label, preserving rich-text colors.
        private static readonly System.Text.RegularExpressions.Regex ObservedLiquidQuantity =
            new System.Text.RegularExpressions.Regex(
                @"(?:^|(?<=\[))(?<quantity>(?:\{\{rules\|)?(?<amount>\d+)(?:\}\})?) драм(?:а|ы|ов)? (?:(?<color>\{\{[A-Za-z0-9_]+?\|))?(?<liquid>пресные воды|пресная вода|пресной воды|соль|соли|слизь|слизи|мёд|мёда)(?(color)\}\})(?=$|\])",
                System.Text.RegularExpressions.RegexOptions.Compiled);


        private static readonly System.Text.RegularExpressions.Regex ObservedVinewaferQuantity =
            new System.Text.RegularExpressions.Regex(
                @"^(?<prefix>▶?\s*(?:\{\{g\||<color=#[0-9A-Fa-f]+>)?)(?:vinewafer sheaf|сноп лозолепёшек|сноп виноградных вафель|сноп лозовики|сноп винолиста|связка виноградных пластин)(?<numberFormat>(?:\}\}|</color>)?\s*(?:\{\{y\||<color=#[0-9A-Fa-f]+>)?\s*\[(?:\{\{C\||</color><color=#[0-9A-Fa-f]+>)?(?<amount>\d{1,9})(?:\}\}|</color><color=#[0-9A-Fa-f]+>)? )(?:servings?|порция|порции|порций)(?<suffix>\](?:\}\}|</color>)?)$",
                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static string FixVinewaferQuantity(string text)
        {
            if (text.IndexOf('[') < 0 || text.IndexOf("порц", StringComparison.OrdinalIgnoreCase) < 0
                && text.IndexOf("serving", StringComparison.OrdinalIgnoreCase) < 0) return text;
            return ObservedVinewaferQuantity.Replace(text, match =>
            {
                int n = int.Parse(match.Groups["amount"].Value);
                string unit = n % 100 >= 11 && n % 100 <= 14 ? "порций" :
                    n % 10 == 1 ? "порция" : n % 10 >= 2 && n % 10 <= 4 ? "порции" : "порций";
                return match.Groups["prefix"].Value + "сноп лозолепёшек" + match.Groups["numberFormat"].Value + unit + match.Groups["suffix"].Value;
            });
        }

        private static string FixMeasuredLiquidLabel(string text)
        {
            if (text.IndexOf(" драм", StringComparison.Ordinal) < 0) return text;
            return ObservedLiquidQuantity.Replace(text, match =>
            {
                string liquid = match.Groups["liquid"].Value;
                if (liquid.StartsWith("пресн", StringComparison.Ordinal)) liquid = "пресной воды";
                else if (liquid == "соль") liquid = "соли";
                else if (liquid == "слизь") liquid = "слизи";
                else if (liquid == "мёд") liquid = "мёда";
                var color = match.Groups["color"];
                if (color.Success) liquid = color.Value + liquid + "}}";
                return match.Groups["quantity"].Value + " " + RitualDramUnit(match.Groups["amount"].Value) + " " + liquid;
            });
        }

        private static readonly System.Text.RegularExpressions.Regex ObservedSaltwaterWade =
            new System.Text.RegularExpressions.Regex(
                @"Вы бредёте через источник (?<adjOpen>\{\{[A-Za-z0-9_]+\|)?солёные(?<adjClose>\}\})? (?<waterOpen>\{\{[A-Za-z0-9_]+\|)?воды(?<waterClose>\}\})?(?=\.)",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        // Procedural villagers can return two directions separated by "or"; parts of the
        // reply may already be translated. Keep the names as shown on the map.
        private static readonly System.Text.RegularExpressions.Regex ObservedVillageDirections =
            new System.Text.RegularExpressions.Regex(
                @"^(?:Talk to |Поговорите с )(?<one>[A-Za-z][A-Za-z' -]*), (?:to the |на )(?<d1>northwest|northeast|southwest|southeast|north|south|east|west|северо-западе|северо-востоке|юго-западе|юго-востоке|севере|юге|востоке|западе), (?:or |или (?:с )?)(?<two>[A-Za-z][A-Za-z' -]*), (?:to the |на )(?<d2>northwest|northeast|southwest|southeast|north|south|east|west|северо-западе|северо-востоке|юго-западе|юго-востоке|севере|юге|востоке|западе)(?<dot>\.?)$",
                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static string VillageDirectionCase(string direction)
        {
            switch (direction.ToLowerInvariant())
            {
                case "northwest": return "северо-западе";
                case "northeast": return "северо-востоке";
                case "southwest": return "юго-западе";
                case "southeast": return "юго-востоке";
                case "north": return "севере";
                case "south": return "юге";
                case "west": return "западе";
                case "east": return "востоке";
                default: return direction.ToLowerInvariant();
            }
        }

        private static string PolishVillageWalkthrough(string source, string text)
        {
            if (string.Equals(text, "фермер водяные лозы", StringComparison.Ordinal))
                return "фермер водяной лозы";
            if (text.IndexOf("лужи из слабого соли", StringComparison.Ordinal) >= 0)
                text = text.Replace("мимо покрытой соли Водяная лоза и лужи из слабого соли",
                    "мимо покрытой солью водяной лозы и лужи слабого рассола")
                    .Replace("мимо Водяные лозы и лужи из слабого соли",
                    "мимо водяной лозы и лужи слабого рассола");
            if ((source != null && source.StartsWith("Talk to ", StringComparison.OrdinalIgnoreCase)) ||
                text.StartsWith("Поговорите с ", StringComparison.OrdinalIgnoreCase))
            {
                var m = ObservedVillageDirections.Match(text);
                // Keep a complete, curated Russian reply (including localized names).
                if (!m.Success && source != null &&
                    (text.IndexOf(", to the ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     text.IndexOf(", or ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     !ContainsCyrillic(text)))
                    m = ObservedVillageDirections.Match(source);
                if (m.Success)
                    return "Поговорите с " + m.Groups["one"].Value + " на " +
                        VillageDirectionCase(m.Groups["d1"].Value) + " или с " + m.Groups["two"].Value + " на " +
                        VillageDirectionCase(m.Groups["d2"].Value) + m.Groups["dot"].Value;
            }
            return text;
        }

        private const string ShupparSiteEn = "Ivory Polygon Shuppar";
        private const string ShupparSiteRu = "Костяной многоугольник Шуппара";
        private const string ShupparOffer = "Drifter, we've been sharing stories with each other and we learned of a nearby location forgotten to our people, Ivory Polygon Shuppar. What treasures might this place hold? Artifacts? Livestock? An altar to Yythridukht I? We must know. If you find it for us, we will pay you for your service. What say you? We hear it's located somewhere between 3 and 7 parasangs east of some forgotten ruins.";

        private static string PolishShupparQuest(string source, string text)
        {
            if (string.Equals(source, ShupparOffer, StringComparison.Ordinal))
                return "Странник, мы рассказывали друг другу истории и узнали о месте неподалёку, которое наш народ давно забыл. Это Костяной многоугольник Шуппара. Какие сокровища он скрывает? Артефакты? Скот? Алтарь Йитридукт I? Мы должны узнать. Если найдёте это место, мы заплатим вам за помощь. Что скажете? Говорят, оно лежит в 3–7 парасангах к востоку от забытых руин.";
            if (text.IndexOf("Вы записали местоположение какие-то забытые руины", StringComparison.Ordinal) >= 0)
                text = text.Replace("Вы записали местоположение какие-то забытые руины",
                    "Вы записали местоположение забытых руин").Replace("Место > Руинах", "Места > Руины");
            if ((source != null && source.IndexOf(ShupparSiteEn, StringComparison.Ordinal) >= 0)
                || text.IndexOf("Айвори Многоугольник Shuppar", StringComparison.Ordinal) >= 0
                || text.IndexOf(ShupparSiteRu, StringComparison.Ordinal) >= 0)
            {
                if ((source != null && source.StartsWith("Yes. I will locate " + ShupparSiteEn, StringComparison.Ordinal))
                    || text.StartsWith("Yes. I will locate " + ShupparSiteEn, StringComparison.Ordinal))
                {
                    if ((source ?? "").IndexOf("recoiler and disk", StringComparison.Ordinal) >= 0 ||
                        text.IndexOf("recoiler and disk", StringComparison.Ordinal) >= 0)
                        return "Да, я найду это место. [Принять задание. Награда: телепортатор и диск]";
                }
                text = text.Replace(ShupparSiteEn, ShupparSiteRu)
                    .Replace("Айвори Многоугольник Shuppar", ShupparSiteRu);
                text = System.Text.RegularExpressions.Regex.Replace(text, @"к\s+востоку\s+от\s+некоторых\s+забытые\s+руины", "к востоку от забытых руин");
            }
            return text;
        }

        private static string PolishObservedProse(string source, string text)
        {
            if (!IsEnabled || string.IsNullOrEmpty(text)) return text;
            // The broad "I am" pattern mistakes a stand-alone affirmative for a copula.
            if (string.Equals(source, "I am.", StringComparison.Ordinal)) return "Да.";
            if (string.Equals(source, "▶I am.", StringComparison.Ordinal)) return "▶Да.";
            if (source != null && source.Length >= 20 && source.Length <= 550
                && CuratedDialogueAndChronicles.TryGetValue(source, out string dialogue)) return dialogue;
            if (string.Equals(source, "Your vitality depends on your temperature; at higher temperatures, you are more lively. At lower temperatures, you are more torpid.\n\nYour base quickness score is reduced by 10.\nYour quickness increases as your temperature increases and decreases as your temperature decreases.\n+100 reputation with {{w|unshelled reptiles}}", StringComparison.Ordinal)) return "От температуры тела зависит, как быстро вы действуете: в тепле вы проворнее, на холоде медлительнее.\n\nБазовая быстрота снижена на 10.\nПри повышении температуры быстрота растёт, при снижении падает.\n+100 к репутации у {{w|беспанцирных рептилий}}";
            if (source != null && CuratedQuestTexts.TryGetValue(source, out string questText)) return questText;
            if (TryTranslateCuratedCreatureDescription(source, out string creature)) return creature;
            if (source != null)
            {
                if (CuratedSkillDescriptions.TryGetValue(source, out string skill)) return skill;
                // The live skill catalog preserves line breaks that XML inventory readers flatten.
                // Match only the complete curated description after normalizing its line separators.
                if (source.StartsWith("Activated; cooldown ", StringComparison.Ordinal)
                    && CuratedSkillDescriptions.TryGetValue(
                        source.Replace("\\n", " ").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' '), out skill))
                    return skill;
            }
            if (source != null && CuratedAbilityDescriptions.TryGetValue(source, out string ability)) return ability;
            if (TryTranslateBuiltAbilityTooltip(source, out string tooltip)) return tooltip;
            if (text.IndexOf("Вы бредёте через источник ", StringComparison.Ordinal) >= 0)
                text = ObservedSaltwaterWade.Replace(text, m => "Вы идёте вброд по " +
                    m.Groups["adjOpen"].Value + "солёной" + m.Groups["adjClose"].Value + " " +
                    m.Groups["waterOpen"].Value + "воде" + m.Groups["waterClose"].Value);
            text = PolishShupparQuest(source, text);
            text = PolishVillageWalkthrough(source, text);
            text = FixVinewaferQuantity(text);
            text = FixMeasuredLiquidLabel(text);
            text = PolishCookedEffects(text);
            // The generic numeral pass may read "драма" as the genre, not the unit.
            if (text.IndexOf("[начать водный ритуал; ", StringComparison.Ordinal) >= 0)
                text = RitualDramInLabel.Replace(text, m => m.Groups["amt"].Value + " " + RitualDramUnit(m.Groups["amt"].Value));
            if (text.IndexOf('-') >= 0)
                text = NonWaterRitualKinship.Replace(text, m =>
                {
                    string kin = m.Groups["kin"].Value.ToLowerInvariant();
                    string role = kin == "sister" ? "сестра" : kin == "brother" ? "брат" : "родич";
                    switch (m.Groups["liquid"].Value.ToLowerInvariant())
                    {
                        case "blood": return ", " + role + " по крови";
                        case "oil": return ", " + role + " по маслу";
                        default: return ", " + role + " по слизи";
                    }
                });

            // Trade popups can arrive with an already translated subject and an English predicate.
            // Repair only the malformed fallback; keep the name, colors and other trade messages.
            if (text.IndexOf("имеет нечем торговать", StringComparison.Ordinal) >= 0)
                text = text.Replace("имеет нечем торговать", "ничего не предлагает для обмена");

            // The converted farmer can shout through either the HUD or the message log.
            if (text.IndexOf("My stomach is in stirs", StringComparison.Ordinal) >= 0
                || text.IndexOf("У меня в желудке трясется", StringComparison.Ordinal) >= 0)
                text = text.Replace("The beauty! My stomach is in stirs.", "Какая красота! У меня всё внутри трепещет.")
                    .Replace("beauty! My stomach is in stirs.", "Какая красота! У меня всё внутри трепещет.")
                    .Replace("Красота! У меня в желудке трясется.", "Какая красота! У меня всё внутри трепещет.");

            if (TryTranslateCuratedBookExcerpt(source, out string bookExcerpt)) return bookExcerpt;
            const string excerptHeader = "You read one of the few legible excerpts from ";
            if (text.IndexOf(excerptHeader, StringComparison.Ordinal) >= 0)
                text = text.Replace(excerptHeader, "Вам удалось разобрать один из немногих уцелевших отрывков книги ");
            if (text.IndexOf("Существо из ", StringComparison.Ordinal) >= 0)
                text = text.Replace("Существо из Сырого Самородки", "Существо из необработанных самородков")
                    .Replace("Существо из Сырого Самородка", "Существо из необработанных самородков")
                    .Replace("Существо из необработанного самородка", "Существо из необработанных самородков");
            if (text.IndexOf("последнего года своей жизни", StringComparison.Ordinal) >= 0)
                text = text.Replace("Торговый олигархии", "Торговой олигархии")
                    .Replace("с существами высокие энтропии", "с существами высокой энтропии")
                    .Replace("из жизни древнего султана Суксерпатер I", "из жизни древнего султана Суксерпатера I");
            if (text.IndexOf("Я мало что осталось, еще меньше похож на деревню", StringComparison.Ordinal) >= 0)
                text = text.Replace("Я мало что осталось, еще меньше похож на деревню, но ты волен отдыхать здесь, когда захочешь.",
                    "От меня мало что осталось, и я уже почти не похож на деревню. Но можешь отдыхать здесь, когда захочешь.");

            if (source != null && source.IndexOf("Страж Унэ", StringComparison.Ordinal) >= 0)
            {
                text = text.Replace("Настоятельницу Уне", "стража Унэ").Replace("со Страж Унэ", "со стражем Унэ");
                if (source.IndexOf("the Putus Templar", StringComparison.OrdinalIgnoreCase) >= 0)
                    text = text.Replace("Путус Тамплиерами", "тамплиерами Путуса");
            }
            if (text.IndexOf("highly entropic beings", StringComparison.Ordinal) >= 0)
                text = ShrineJourney.Replace(text, m => "В дальних землях Торговой олигархии «"
                    + TransliterateLatinName(m.Groups["country"].Value) + "» "
                    + TransliterateLatinName(m.Groups["sultan"].Value) + " нашёл святыню возле поселения «"
                    + TransliterateLatinName(m.Groups["shrine"].Value)
                    + "». Там он подружился с существами высокой энтропии и описал события последнего года своей жизни.");

            // Repair a previously emitted Russian/English hybrid as well as a raw
            // fresh clause. Capture only names, not formatting markers.
            bool rawRevelation = source != null
                && (source.StartsWith("The foulness of ", StringComparison.Ordinal)
                    || source.StartsWith("foulness of ", StringComparison.Ordinal)
                    || source.StartsWith("грязь ", StringComparison.Ordinal))
                && source.IndexOf("was revealed to the people", StringComparison.Ordinal) >= 0
                && CrocRevelation.IsMatch(source);
            if (rawRevelation || text.IndexOf("was revealed to the people", StringComparison.Ordinal) >= 0)
            {
                text = CrocRevelation.Replace(rawRevelation ? source : text, m => "Легендарный крокодил "
                    + (m.Groups["croc"].Value == "Cozca-Ci" ? "Козка-Ци" : LoreName(m.Groups["croc"].Value))
                    + " открыл жителям деревни «" + LoreName(m.Groups["village"].Value)
                    + "» правду о гнусных делах султана «" + LoreName(m.Groups["sultan"].Value) + "».");
                if (text == "Суксерпатер I was revealed to the people"
                    || text == "Suxerпатер I was revealed to the people"
                    || text == "грязь Suxerпатер I was revealed to the people")
                    text = "О гнусных делах Суксерпатера I стало известно жителям";
            }

            // Names already saved by older builds can contain translated syllables.
            // Normalize only the observed names, not arbitrary Latin substrings.
            if (text.IndexOf("Suxerпатер", StringComparison.Ordinal) >= 0)
                text = text.Replace("Suxerпатер", "Суксерпатер");
            if (text.IndexOf("Экаbappur", StringComparison.Ordinal) >= 0)
                text = text.Replace("Экаbappur", "Экабаппур");
            if (text.IndexOf("Шуggavah", StringComparison.Ordinal) >= 0)
                text = text.Replace("Шуggavah", "Шуггавах");
            return text;
        }

        private static string FixDuplicatedJournalColorPrefix(string source, string result)
        {
            const string colorStart = ":: <color=";
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(result)
                || !source.StartsWith(colorStart, StringComparison.Ordinal)
                || !result.StartsWith(colorStart, StringComparison.Ordinal))
                return result;

            int end = source.IndexOf('>', colorStart.Length);
            if (end < 0 || end > 30) return result;
            string marker = source.Substring(0, end + 1);
            string doubled = marker + marker;
            if (source.StartsWith(doubled, StringComparison.Ordinal)
                || !result.StartsWith(doubled, StringComparison.Ordinal)
                || !source.EndsWith("</color>", StringComparison.Ordinal)
                || !result.EndsWith("</color>", StringComparison.Ordinal))
                return result;
            return result.Substring(marker.Length);
        }

        // Save-load warnings contain a dynamic list of mod titles inside Qud markup.
        // Translate only the fixed sentences, not the mod names or their colour tokens.
        private static bool TryTranslateFixedUiText(string text, out string translated)
        {
            translated = text;
            if (string.IsNullOrEmpty(text)) return false;
            // These fixed tutorial labels must not be re-inflected as item names.
            string marker = text[0] == '▶' ? "▶" : "";
            string label = marker.Length == 0 ? text : text.Substring(1);
            if (label == "Marsh Taur\n[{{W|A}}]")
            {
                translated = marker + "Болотный тавр\n[{{W|A}}]";
                return true;
            }
            if (label.StartsWith("{{y|You can interact with objects you're next to. Open the chest.", StringComparison.Ordinal)
                && label.EndsWith("Press {{hotkey|{{hotkey|Space}}}} or {{hotkey|{{hotkey|\uE809}}}}}}", StringComparison.Ordinal))
            {
                translated = marker + "{{y|Вы можете взаимодействовать с объектами, рядом с которыми находитесь. Откройте сундук.\n\nНажмите пробел или откройте меню правой кнопкой мыши.}}";
                return true;
            }
            const string opening = "One or more mods enabled in this save are {{red|not available}}:";
            const string closing = "Do you still wish to try to load this save?";
            const string translatedOpening = "Некоторые моды, включённые в этом сохранении, {{red|недоступны}}:";
            const string translatedClosing = "Всё равно попытаться загрузить это сохранение?";
            if (text == "Incomplete Mod Configuration")
            {
                translated = "Не все моды доступны";
                return true;
            }
            if (text == closing)
            {
                translated = translatedClosing;
                return true;
            }
            if (!text.StartsWith(opening, StringComparison.Ordinal)) return false;
            string tail = text.Substring(opening.Length);
            if (tail.EndsWith(closing, StringComparison.Ordinal))
                tail = tail.Substring(0, tail.Length - closing.Length) + translatedClosing;
            translated = translatedOpening + tail;
            return true;
        }

        private static void PatchMutationDefectBadge()
        {
            var target = AccessTools.Method(typeof(XRL.World.Parts.Mutation.BaseMutation),
                "GetDisplayName", new[] { typeof(bool) });
            if (target == null) return;
            var postfix = AccessTools.Method(typeof(TranslationEngine), nameof(PreserveMutationDefectBadge));
            new Harmony("com.russianlocalization.mutation.defectbadge").Patch(target, postfix: new HarmonyMethod(postfix));
        }

        private static void PreserveMutationDefectBadge(XRL.World.Parts.Mutation.BaseMutation __instance,
            bool __0, ref string __result)
        {
            if (!IsEnabled || !__0 || string.IsNullOrEmpty(__result)) return;
            const string vanillaBadge = " ({{r|D}})";
            const string translatedBadge = " ({{r|Д}})";
            if (__result.EndsWith(vanillaBadge, StringComparison.Ordinal)
                || __result.EndsWith(translatedBadge, StringComparison.Ordinal)) return;

            // The game caches the base name, then skips its ShowDefect suffix on later reads.
            // Avoid fabricating a catalog entry for third-party or transient unregistered mutations.
            var entries = XRL.MutationFactory.GetMutationEntries(__instance);
            if (entries != null && entries.Count > 0 && __instance.IsDefect())
                __result += vanillaBadge;
        }

        private static void PatchQuestWeddingText()
        {
            foreach (var target in typeof(HistoryKit.HistoricStringExpander).GetMethods())
            {
                if (target.Name != "ExpandString" || target.GetParameters().Length != 5) continue;
                var postfix = AccessTools.Method(typeof(QuestWeddingText), nameof(QuestWeddingText.Postfix));
                if (postfix != null)
                    new Harmony("com.russianlocalization.journal.weddingtext").Patch(target, postfix: new HarmonyMethod(postfix));
                return;
            }
        }

        private static void PatchQuestJournalPronouns()
        {
            var target = AccessTools.Method(typeof(Qud.API.JournalAPI), "AddAccomplishment");
            var prefix = AccessTools.Method(typeof(TranslationEngine), nameof(LocalizeQuestJournalPronouns));
            if (target != null && prefix != null)
                new Harmony("com.russianlocalization.journal.questpronouns").Patch(target, prefix: new HarmonyMethod(prefix));
        }

        private static void LocalizeQuestJournalDate(ref string muralText)
        {
            if (string.IsNullOrEmpty(muralText) || XRL.The.Game == null) return;
            if (!muralText.EndsWith("отражает натиск гиршлингов и спасает увядающие посевы.", StringComparison.Ordinal)
                && !muralText.EndsWith("графом Омонпорча и защитником Веретена Гьяус.", StringComparison.Ordinal)) return;

            string month = XRL.World.Calendar.GetMonth();
            string ruMonth = TranslateTextStrict(month);
            if (string.IsNullOrEmpty(month) || string.IsNullOrEmpty(ruMonth)) return;
            string year = XRL.World.Calendar.GetYear().ToString(System.Globalization.CultureInfo.InvariantCulture);
            const string template = "=month=, =year=. ";
            string expanded = month + ", " + year + " AR. ";
            string localized = ruMonth + ", " + year + " АР. ";
            if (muralText.StartsWith(template, StringComparison.Ordinal))
                muralText = localized + muralText.Substring(template.Length);
            else if (muralText.StartsWith(expanded, StringComparison.Ordinal))
                muralText = localized + muralText.Substring(expanded.Length);
            else if (muralText.StartsWith(ruMonth + ", " + year + " AR. ", StringComparison.Ordinal))
                muralText = localized + muralText.Substring(localized.Length);
        }

        private static void LocalizeQuestJournalPronouns(ref string muralText, ref string gospelText)
        {
            if (!Initialized || !IsEnabled) return;
            LocalizeQuestJournalDate(ref muralText);
            if (string.IsNullOrEmpty(gospelText)
                || (!gospelText.Contains("=player.subjective=") && !gospelText.Contains("=player.possessive="))) return;
            // Keep dynamic lore lookups and other mods out of this narrowly scoped authored-text fix.
            if (!CuratedQuestTexts.ContainsValue(gospelText)) return;
            var pronouns = XRL.The.Player?.GetPronounProvider(false);
            if (pronouns == null) return;
            string subject, possessive;
            switch (pronouns.Subjective?.ToLowerInvariant())
            {
                case "he": subject = "он"; possessive = "его"; break;
                case "she": subject = "она"; possessive = "её"; break;
                case "they": subject = "они"; possessive = "их"; break;
                default: return;
            }
            gospelText = gospelText.Replace("=player.subjective=", subject)
                .Replace("=player.possessive=", possessive);
        }

        // Preserve the reviewed date and inflected destination in captured journal rows.
        // Unknown destinations still go through the normal procedural translation path.
        private static bool TryTranslateCapturedVisitRow(string text, out string result)
        {
            result = null;
            if (string.IsNullOrEmpty(text) || text.Length > 310 ||
                text.IndexOf("Last visited on the ", StringComparison.Ordinal) < 0 ||
                text.IndexOf(" parasang", StringComparison.Ordinal) < 0)
                return false;

            int start = text[0] == '▶' ? 1 : 0;
            string row = start == 0 ? text : text.Substring(start);
            if (!(row.StartsWith("[ ] {{", StringComparison.Ordinal) ||
                  row.StartsWith("{{K|$}} ", StringComparison.Ordinal) ||
                  row.StartsWith("{{G|$}} ", StringComparison.Ordinal) ||
                  row.StartsWith("<color=#B1C9C3FF>[ ] </color>", StringComparison.Ordinal)))
                return false;

            return staticDictionary.TryGetValue(text, out result)
                && !string.IsNullOrEmpty(result) && ContainsCyrillic(result);
        }

        private static readonly Dictionary<string, string> ObservedIkishShrine = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "At a remote yurt in Ikish, Yythridukht met with a group of nomads and commissioned an artifact that evoked the presence of a white-hot telescope. She named it Telescopaca.", "В далёкой юрте в Икише Йитридукт встретилась с кочевниками и заказала артефакт, который напоминал о раскалённом добела телескопе. Она назвала его Телескопакой." },
            { "At a remote yurt in Ikish, Yythridukht met with a group of nomads and\ncommissioned an artifact that evoked the presence of a white-hot telescope. She\nnamed it Telescopaca.", "В далёкой юрте в Икише Йитридукт встретилась с кочевниками и заказала артефакт, который напоминал о раскалённом добела телескопе. Она назвала его Телескопакой." },
            { "You discover the location of Ikish.", "Вы узнали, где находится Икиш." },
            { "Вы обнаружили местоположение: Ikish.", "Вы узнали, где находится Икиш." },
            { "Visit Ikish", "Посетить Икиш" },
            { "Посетить Ikish", "Посетить Икиш" },
            { "Вы получили новый квест: Посетить Ikish!", "Вы получили новое задание: «Посетить Икиш»!" },
            { "Вы проходите мимо лужи из слабого соли.", "Вы проходите мимо лужи слабого рассола." },
            { ":: Вы проходите мимо лужи из слабого соли.", ":: Вы проходите мимо лужи слабого рассола." },
        };

        // 2026-12-11: некоторые словарные значения начинаются с "\n" (например,
        // "Cannot wear body armor." -> "\nНельзя носить нательную броню.").
        // Если оригинал не начинался с перевода строки, это сдвигает первую строку
        // лога/подсказки. Срезаем только неожиданный ведущий "\n".
        private static string StripUnexpectedLeadingNewline(string source, string result)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(result)) return result;

            int lead = 0;
            while (lead < result.Length && (result[lead] == ' ' || result[lead] == '\t')) lead++;
            if (lead >= result.Length || result[lead] != '\n') return result;

            int srcLead = 0;
            while (srcLead < source.Length && (source[srcLead] == ' ' || source[srcLead] == '\t')) srcLead++;
            if (srcLead < source.Length && (source[srcLead] == '\n' || source[srcLead] == '\r')) return result;

            int cut = lead;
            while (cut < result.Length && (result[cut] == '\n' || result[cut] == '\r')) cut++;
            return result.Substring(0, lead) + result.Substring(cut);
        }

        // 2026-12-11: spice-запросы истории НИКОГДА не переводим. Игра подставляет их
        // результат как КЛЮЧ узла (profession, government, topology...), и перевод
        // ломает генерацию мира: "spice reference ... wasn't a node".
        private static bool IsSpiceQueryString(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 4000) return false;
            if (s.IndexOf("=spice:", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (s.IndexOf("spice.", StringComparison.OrdinalIgnoreCase) >= 0 &&
                (s.IndexOf("entity@", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 s.IndexOf("entity$", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 s.IndexOf("!random", StringComparison.OrdinalIgnoreCase) >= 0))
                return true;
            return false;
        }

        public static string Translate(string text)
        {
            if (IsSpiceQueryString(text)) return text;
            text = ReplaceShortToggleTags(text);
            // 2026-12-11: вступление приходит уже с подставленной датой и цветной обёрткой.
            // Курированный перевод возвращаем сразу, минуя color-guard (у него своя разметка).
            string openingEarly;
            if (TryTranslateOpeningStory(text, out openingEarly)) return openingEarly;
            if (DiasporaSupport.TryTranslateWildsOpeningStory(text, out openingEarly)) return openingEarly;
            // Страховка от «залипшего» spice-guard (если finalizer не отработал).
            if (SpiceExpansionGuard.Depth > 64) SpiceExpansionGuard.Reset();
            string canyon = Patches.CanyonTravelText.Repair(text);
            if (!string.Equals(canyon, text, StringComparison.Ordinal)) return canyon;
            if (TranslationEngine.IsEnabled && TryTranslateFixedUiText(text, out string warning)) return warning;
            if (TranslationEngine.IsEnabled && TryTranslateCapturedVisitRow(text, out string visit)) return visit;
            if (TranslationEngine.IsEnabled && text != null && ObservedIkishShrine.TryGetValue(text, out string shrine)) return shrine;
            if (text != null && text.IndexOf("memasevich", StringComparison.OrdinalIgnoreCase) >= 0) return text;

            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            string translated = TranslateCore(text);
            if (!string.IsNullOrEmpty(translated))
            {
                // 2026-12-07: согласование числительных и мелкие правки форм, которые
                // приходят из динамических строк (число + словарная форма).
                string numeralFixed = MorphologyService.FixNumeralAgreement(translated);
                if (!string.IsNullOrEmpty(numeralFixed) &&
                    !string.Equals(numeralFixed, translated, StringComparison.Ordinal))
                {
                    translated = numeralFixed;
                    producedOutputs[translated] = 1;
                }

                // 2026-12-08: согласование прилагательных в именах предметов,
                // которые игра собирает из цветовых сегментов.
                string nameFixed = FixMarkupAgreement(translated);
                nameFixed = MorphologyService.FixDuplicatedClosingSentence(text, nameFixed);
                nameFixed = FixDuplicatedJournalColorPrefix(text, nameFixed);
                nameFixed = Patches.CanyonTravelText.Repair(nameFixed);
                if (!string.IsNullOrEmpty(nameFixed) &&
                    !string.Equals(nameFixed, translated, StringComparison.Ordinal))
                {
                    translated = nameFixed;
                    producedOutputs[translated] = 1;
                }
            }
            long stopTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            double elapsedMs = (stopTicks - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            if (elapsedMs >= SlowOperationThresholdMs)
            {
                LogSlowOperation("Translate", text, translated, elapsedMs);
            }

            translated = PolishObservedProse(text, translated);
            translated = StripUnexpectedLeadingNewline(text, translated);

            // СТРАХОВКА ЦВЕТНОСТИ: если перевод потерял/добавил теги, отдаём оригинал.
            if (!ColorsPreserved(text, translated))
            {
                LogTranslationDefect("COLOR_SHAPE_MISMATCH", text, translated,
                    "color tags / &codes / {{tags}} differ");
                return text;
            }

            LogAllGameplayText(text, translated, "Translate");

            // Диагностика роста памяти: раз в 5 минут одна строка в Player.log.
            if ((System.Threading.Interlocked.Increment(ref memoryLogCounter) & 4095) == 0)
            {
                long nowMs = Environment.TickCount;
                long lastMs = System.Threading.Interlocked.Read(ref lastMemoryLogMs);
                if (unchecked(nowMs - lastMs) >= 300000)
                {
                    System.Threading.Interlocked.Exchange(ref lastMemoryLogMs, nowMs);
                    LogInfo("[RussianLocalization] mem: cache=" + translationCache.Count +
                            ", produced=" + producedOutputs.Count +
                            ", gc=" + (System.GC.GetTotalMemory(false) / 1048576) + "MB");
                }
            }

            return translated;
        }

        // ===== Согласование имён предметов (2026-12-08) =====
        // Игра собирает имя предмета из цветовых сегментов:
        //   <color=...>стальной</color><color=...> кирка
        // Пословный перевод даёт "стальной кирка". Здесь прилагательное
        // согласуется с существительным через границы разметки.
        private static readonly System.Text.RegularExpressions.Regex MarkupAdjNounRegex =
            new System.Text.RegularExpressions.Regex(
                @"(?<adj>[А-Яа-яЁё][А-Яа-яЁё-]*(?:ый|ий|ой|ая|яя|ое|ее|ые|ие))(?<gap>(?:\s|</color>|<color=[^>]*>|&[a-zA-Z]|\{\{[^{}]*?\}\})+)(?<noun>[А-Яа-яЁё][А-Яа-яЁё-]*)",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex WovenVineTunicRegex =
            new System.Text.RegularExpressions.Regex(
                @"плетение(?<g>(?:\s|</color>|<color=[^>]*>|&[a-zA-Z]|\{\{[^{}]*?\}\})+)(?:лозы\s+)?туника",
                System.Text.RegularExpressions.RegexOptions.Compiled |
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static string FixMarkupAgreement(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            bool hasMarkup = text.IndexOf("<color=", StringComparison.Ordinal) >= 0 ||
                             text.IndexOf("{{", StringComparison.Ordinal) >= 0;
            if (!hasMarkup) return text;
            try
            {
                // "плетение лозы туника" -> "плетёная туника из лозы"
                text = WovenVineTunicRegex.Replace(text,
                    m => "плетёная" + m.Groups["g"].Value + "туника из лозы");

                // "солнечные и ... маска": прилагательное разбито цветом по буквам,
                // обычный regex его не видит. Правим видимое слово, сохраняя разметку.
                string visible = System.Text.RegularExpressions.Regex.Replace(
                    text, @"<[^>]*>|\{\{[^{}]*?\}\}|&[a-zA-Z]", "");
                if (visible.IndexOf("солнечные и", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    visible.IndexOf("маска", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    text = ReplaceVisibleWord(text, "солнечные", "солнечная");
                }

                text = MarkupAdjNounRegex.Replace(text, m =>
                {
                    string adj = m.Groups["adj"].Value;
                    string noun = m.Groups["noun"].Value;
                    if (!MorphologyService.IsKnownAdjective(adj)) return m.Value;

                    MorphGender g = MorphologyService.DetectGenderForWord(noun);
                    MorphNumber n = MorphologyService.DetectNumberForWord(noun);
                    string fixedAdj = MorphologyService.ForceDeclineAdjective(adj, g, MorphCase.Nom, n);
                    if (string.IsNullOrEmpty(fixedAdj) ||
                        string.Equals(fixedAdj, adj, StringComparison.Ordinal))
                        return m.Value;

                    return fixedAdj + m.Groups["gap"].Value + noun;
                });
                return text;
            }
            catch
            {
                return text;
            }
        }

        // Заменяет видимое слово, даже если между буквами вставлены цветовые теги.
        // Длина может отличаться: лишние буквы добавляются, недостающие — отбрасываются.
        private static string ReplaceVisibleWord(string text, string oldWord, string newWord)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(oldWord) || string.IsNullOrEmpty(newWord))
                return text;

            var pattern = new StringBuilder();
            const string gap = @"(?:<color=[^>]*>|</color>|\{\{[^{}]*?\}\}|&[a-zA-Z])*";
            for (int i = 0; i < oldWord.Length; i++)
            {
                if (i > 0) pattern.Append(gap);
                pattern.Append(System.Text.RegularExpressions.Regex.Escape(oldWord[i].ToString()));
            }

            var re = new System.Text.RegularExpressions.Regex(pattern.ToString(),
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var m = re.Match(text);
            if (!m.Success) return text;

            string matched = m.Value;
            var gaps = new List<string>();
            var cur = new StringBuilder();
            int letters = 0;
            for (int i = 0; i < matched.Length; i++)
            {
                char c = matched[i];
                if (char.IsLetter(c) && letters < oldWord.Length)
                {
                    gaps.Add(cur.ToString());
                    cur.Clear();
                    letters++;
                }
                else
                {
                    cur.Append(c);
                }
            }

            var result = new StringBuilder();
            for (int i = 0; i < newWord.Length; i++)
            {
                if (i < gaps.Count) result.Append(gaps[i]);
                result.Append(newWord[i]);
            }
            result.Append(cur);

            return text.Substring(0, m.Index) + result + text.Substring(m.Index + m.Length);
        }

        public static string TranslateCore(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;

            // spice-запросы истории не переводим — см. IsSpiceQueryString.
            if (IsSpiceQueryString(text)) return text;
            text = ReplaceShortToggleTags(text);

            // 2026-12-06: в данных игры встречаются неверные ссылки на символы:
            // G&#148;del (U+0094 вместо ö) и Micha&#143; (U+008F вместо ł).
            // Один такой символ ломает совпадение целой страницы книги с ключом словаря.
            if (text.IndexOf('\u0094') >= 0 || text.IndexOf('\u008F') >= 0)
            {
                text = text.Replace('\u0094', 'ö').Replace('\u008F', 'ł');
            }

            // Если перевод отключён хоткеем — возвращаем оригинал без кэширования,

            // чтобы при включении сразу начали переводиться новые строки.

            if (!IsEnabled) return text;
            EnsureInitialized();

            // 2026-12-11: строки с ведущим маркером "▶" (книги, записи, летописи) приходят
            // и как "▶Текст", и как "▶ Текст". Ключ с маркером есть в словаре не всегда,
            // поэтому: сначала пробуем точный ключ с маркером, затем переводим ядро
            // и возвращаем маркер на место. Иначе такие строки молча оставались английскими.
            if (text.Length > 1 && text[0] == '\u25b6')
            {
                string exactMarked;
                if (staticDictionary.TryGetValue(text, out exactMarked) && ContainsCyrillic(exactMarked))
                    return exactMarked;

                int markerLen = 1;
                while (markerLen < text.Length && (text[markerLen] == ' ' || text[markerLen] == '\t'))
                    markerLen++;
                string markerPrefix = text.Substring(0, markerLen);
                string markerCore = text.Substring(markerLen);

                string coreTranslated = TranslateCore(markerCore);
                if (!string.IsNullOrEmpty(coreTranslated)
                    && !string.Equals(coreTranslated, markerCore, StringComparison.Ordinal)
                    && ContainsCyrillic(coreTranslated)
                    && ColorsPreserved(markerCore, coreTranslated))
                {
                    string withMarker = markerPrefix + coreTranslated;
                    translationCache[text] = withMarker;
                    producedOutputs[withMarker] = 1;
                    return withMarker;
                }
                return text;
            }

            if (TryTranslateKnownRichWidget(text, out string richWidget)) return richWidget;

            // Вступление новой игры собирается из Text.txt с подстановкой даты/деревни
            // до перевода, поэтому обычные ключи с $day/$month не совпадают.
            string openingRu;
            if (TryTranslateOpeningStory(text, out openingRu)) return openingRu;

            // Diaspora «Wilds»: дата подставляется в английский шаблон до перевода,
            // поэтому ключи с =day=/=month= не совпадают — собираем вступление сами.
            string wildsOpeningRu;
            if (DiasporaSupport.TryTranslateWildsOpeningStory(text, out wildsOpeningRu)) return wildsOpeningRu;

            // Многоабзацные тексты (гравировки, описания): переводим по абзацам,
            // иначе шаблон не может совпасть с отдельной фразой внутри блока.
            string paragraphsRu;
            if (TryTranslateParagraphs(text, out paragraphsRu)) return paragraphsRu;


            string cached;

            if (translationCache.TryGetValue(text, out cached))

            {

                string cachedWithVersionBanner = EnsureVersionBannerAttribution(cached);

                if (!object.ReferenceEquals(cachedWithVersionBanner, cached))

                    translationCache[text] = cachedWithVersionBanner;

                return cachedWithVersionBanner;

            }



            // 2026-07-22 (Guard B): если это наш собственный прошлый результат, поданный обратно

            // (обратная подача уже переведённой строки), — не трогаем, иначе пословный проход

            // испортит бренды/ключи внутри неё. См. комментарий у producedOutputs.

            if (producedOutputs.ContainsKey(text)) return text;

            // 2026-12-05: обрезанные фрагменты разметки. Игра иногда отдаёт строку
            // с лишними закрывающими "}}": "Weapon Class: Cudgel (dazes on critical hit)}}".
            // Снимаем дисбаланс, переводим ядро и возвращаем хвост на место.
            int openBraces = CountOccurrences(text, "{{");
            int closeBraces = CountOccurrences(text, "}}");
            if (closeBraces > openBraces && text.EndsWith("}}", StringComparison.Ordinal))
            {
                int excess = (closeBraces - openBraces) * 2;
                if (text.Length > excess)
                {
                    string core = text.Substring(0, text.Length - excess);
                    string tail = text.Substring(text.Length - excess);
                    string coreTranslated = TranslateCore(core);
                    string combined = coreTranslated + tail;
                    translationCache[text] = combined;
                    return combined;
                }
            }



            string originalText = text;

            // Records/Game Summary приходит из игры цельным многострочным блоком и не

            // совпадает с обычным ключом словаря. Если отдать его в пословный fallback,

            // получается смешанный текст: «Эта игра закончилась Tuesday... You quit...»,

            // а имена внутри цветовых маркеров получают неверный падеж. Разбираем этот

            // формат до снятия разметки и до обычного TranslateInternal.

            string recordTranslated;

            if (TryTranslateGameRecord(originalText, out recordTranslated))
            {
                translationCache[originalText] = recordTranslated;
                return recordTranslated;
            }

            string skillReqTranslated;
            if (TryTranslateSkillRequirements(originalText, out skillReqTranslated))
            {
                translationCache[originalText] = skillReqTranslated;
                return skillReqTranslated;
            }

            // Запоминаем структурные hotkey-маркеры до временного снятия оболочки.

            // Они понадобятся только для компактных action-слов; полноценные предложения

            // должны восстанавливаться exact/pattern-переводом с исходной позицией маркера.

            var originalHotkeyMarkers = CaptureHotkeyMarkers(originalText);

            string generatedNameLine;

            string generatedItemName;

            if (TryTranslateGeneratedItemName(text, out generatedItemName))

            {

                translationCache[originalText] = generatedItemName;

                return generatedItemName;

            }

            if (TryTranslateGeneratedNameLine(text, out generatedNameLine))

            {

                translationCache[originalText] = generatedNameLine;

                return generatedNameLine;

            }

            // Сначала проверяем исходный popup целиком: для него словарь может содержать

            // полноценный перевод вместе с вложенной hotkey-разметкой. Если снять обёртку

            // раньше, точный ключ исчезает и длинная инструкция уходит в пословный fallback.

            if (text.IndexOf("{{hotkey|", System.StringComparison.Ordinal) >= 0)
            {
                string hotkeyPreservedTranslation;
                if (staticDictionary.TryGetValue(text, out hotkeyPreservedTranslation))
                {
                    if (ContainsCyrillic(hotkeyPreservedTranslation))
                    {
                        char effectiveKey = '\0';
                        var mKey = HotkeyWrapperRegex.Match(text);
                        if (mKey.Success && mKey.Groups["k"].Value.Length == 1)
                        {
                            effectiveKey = mKey.Groups["k"].Value[0];
                        }
                        else
                        {
                            var mBracket = LatinSingleBracketRegex.Match(text);
                            if (mBracket.Success && mBracket.Groups["k"].Value.Length == 1)
                                effectiveKey = mBracket.Groups["k"].Value[0];
                        }

                        hotkeyPreservedTranslation = CleanHotkeyWrappers(hotkeyPreservedTranslation);
                        if (effectiveKey != '\0' && char.IsLetter(effectiveKey))
                        {
                            hotkeyPreservedTranslation = HighlightHotkeyLetter(hotkeyPreservedTranslation, effectiveKey);
                        }
                    }
                    translationCache[originalText] = hotkeyPreservedTranslation;
                    return hotkeyPreservedTranslation;
                }
            }



            // Хоткей-обёртки нового UI убираем (буква возвращается в слово) ДО любой обработки.

            if (text.IndexOf("{{hotkey|", System.StringComparison.Ordinal) >= 0)

            {

                text = CleanHotkeyWrappers(text);

            }

            // 2026-07-22: если после снятия обёртки ВСЯ строка — имя клавиши (PgDown, Num 7, Tab,

            // arrows...), это физическая клавиша — возвращаем как есть, не переводим. Проверка

            // строго по всей строке, поэтому слова-омонимы внутри предложений не затрагиваются.

            if (IsHotkeyLiteralKey(text.Trim()))

            {

                string hotkeyLiteralResult = RestoreCompactHotkeyMarkers(originalText, text);

                translationCache[originalText] = hotkeyLiteralResult;

                return hotkeyLiteralResult;

            }

            // Commented out to allow translating resource loading logs (e.g., "Loading Bodies.xml" -> "Загрузка Bodies.xml")

            // if (text.StartsWith("Loading ") && (text.EndsWith(".xml") || text.EndsWith(".txt") || text.EndsWith(".json")))

            // {

            //     translationCache[originalText] = text;

            //     return text;

            // }

            // 2026-07-06 (v23): технические строки-идентификаторы, которые НИКОГДА не должны
            // переводиться и не должны попадать в untranslated.txt как «непереведённые»:
            //   - пути ресурсов: "Sounds/UI/ui_notification", "Creatures/sw_beetle" и т.п.
            //   - внутренние ID меню: "InventoryActionMenu:571", "InventoryActionMenu:(noid)"
            // Признак: нет пробелов и есть '/' или ':(' или ведущий сегмент вида "Xxx:number".
            // ВАЖНО: проверяем по тексту БЕЗ тегов, иначе закрывающий тег "</color>" ошибочно опознаётся как путь с '/'.
            string strippedForIdCheck = (text.IndexOf('<') >= 0 || text.IndexOf('{') >= 0) ? TagRegex.Replace(text, "") : text;
            if (strippedForIdCheck.IndexOf(' ') < 0 && (strippedForIdCheck.IndexOf('/') >= 0 || IsInternalIdString(strippedForIdCheck)))
            {
                translationCache[originalText] = text;
                return text;
            }

            // Сначала обрабатываем «радужные» слова (каждая буква в своём цвете): переводим

            // и распределяем исходные цвета по буквам перевода, сохраняя радужный эффект.

            // То, что перевести не удалось, остаётся для обычной компактизации ниже.

            text = ExpandRainbowWords(text);

            text = ExpandAmpRainbowWords(text);

            text = CompactColorFragments(text);

            if (text.IndexOf("{{[", StringComparison.Ordinal) >= 0)
            {
                text = System.Text.RegularExpressions.Regex.Replace(text, @"\{\{\[(?<col>[A-Za-z0-9]+)\|(?<inner>[^\]]+)\]\}\}", "{{${col}|[${inner}]}}");
            }



            // 2026-07-06 (v24): меню-хоткей "{{W|N}}ew game" — собираем слово и переводим целиком.

            bool menuHotkeyOk;

            string menuHotkeyTr = TryTranslateMenuHotkeyWord(text, out menuHotkeyOk);

            if (menuHotkeyOk)

            {

                translationCache[originalText] = menuHotkeyTr;

                return menuHotkeyTr;

            }



            // Если строка содержит кириллицу И не содержит английских букв,

            // значит она полностью переведена. Пропускаем.

            // Один проход по строке вместо двух — частый hot path.

            bool hasCyrillic, hasEnglish;

            ScanAlpha(text, out hasCyrillic, out hasEnglish);

            if (hasCyrillic && !hasEnglish)

            {

                translationCache[originalText] = text;

                return text;

            }



            if (InternalGameKeys.Contains(text.Trim()) || IsKeyInBrackets(text))
            {
                translationCache[originalText] = text;
                return text;
            }



            // if (translationCache.Count > 50000) translationCache.Clear();

            // Кэш больше не сбрасывается — это вызывало повторный перевод одних и тех же строк и лаги.



            // Расширенное обнаружение credits-секции.

            // Игра может разбивать credits на отдельные строки-имена,

            // поэтому кроме маркеров используем эвристику по отступам.

            bool isCredits = text.Contains("Brian Bucklew") || 

                             text.Contains("Kitfox Games") || 

                             text.Contains("OPEN SOURCE LICENSES") ||

                             text.Contains("MIT License") ||

                             text.Contains("Created by") ||

                             text.Contains("Published by") ||

                             text.Contains("Special thanks") ||

                             text.Contains("Patrons") ||

                             text.Contains("Additional Programming") ||

                             text.Contains("Additional Design") ||

                             text.Contains("Additional Writing") ||

                             text.Contains("Additional Music") ||

                             text.Contains("Additional UI Design") ||

                             text.Contains("Logo Art") ||

                             text.Contains("Tile Art") ||

                             text.Contains("Background Art") ||

                             text.Contains("Sound Design") ||

                             text.Contains("Legal Counsel") ||

                             text.Contains("Community Management") ||

                             text.Contains("Copyright (c)") ||

                             text.Contains("Permission is hereby granted");

            

            // Эвристика: строки с >= 20 ведущих пробелов, содержащие только латиницу/пробелы/пунктуацию —

            // это типичный формат имён/никнеймов в credits-секции

            if (!isCredits)

            {

                string trimmedForCredits = text.TrimStart();

                int leadingSpaces = text.Length - trimmedForCredits.Length;

                if (leadingSpaces >= 20 && trimmedForCredits.Length > 0 && trimmedForCredits.Length <= 60)

                {

                    bool allAsciiLike = true;

                    foreach (char ch in trimmedForCredits)

                    {

                        // Допускаем латинские буквы, цифры, пробелы и типичную пунктуацию имён

                        if (!((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || 

                              (ch >= '0' && ch <= '9') || ch == ' ' || ch == '.' || 

                              ch == ',' || ch == '-' || ch == '_' || ch == '\'' || 

                              ch == '"' || ch == '(' || ch == ')' || ch == '&' ||

                              ch == '!' || ch == '@' || ch == ':' || ch == ';' ||

                              ch >= 0x80)) // разрешаем extended ASCII (ÅŒ и т.д.)

                        {

                            allAsciiLike = false;

                            break;

                        }

                    }

                    if (allAsciiLike)

                    {

                        isCredits = true;

                    }

                }

            }



            



            if (isCredits)



            {



                System.Threading.Interlocked.Increment(ref disableWordReplacementCounter);



            }







            string result;
            try
            {
                if (TryTranslateBulletDelimitedText(text, out string bulletRes))
                {
                    result = bulletRes;
                }
                else
                {
                    result = TranslateInternal(text);
                }
            }



            finally



            {



                if (isCredits)



                {



                    System.Threading.Interlocked.Decrement(ref disableWordReplacementCounter);



                }



            }



            // FIX C2 (2026-07-20): буква хоткея [x] в начале строки не транслитерируется

            // (см. PreserveLeadingHotkey). result здесь уже собран любым из путей —

            // словарь, паттерн, ModernUI или пословный перевод.

            result = PreserveLeadingHotkey(text, result);

            // 2026-07-23 (Guard D): финальная сверка хоткей-токенов по ВСЕЙ строке

            // ([x] в середине, {{W|[x]}}, {{hotkey|X}}) — ловит испорченные значения

            // словаря, возвращаемые целиковым совпадением в обход гардов выше.

            result = PreserveHotkeyTokens(originalText, result);



            if (result != null && result != text && result.Length > 1)

            {

                bool needsCleanup =

                    result.Contains("}}") || result.Contains("]]") ||

                    result.Contains("[[") || result.Contains("{{") ||

                    result.Contains("=now.dayOfYear=") || result.Contains("=now.year=") ||

                    (result.Contains("&") && ContainsCyrillic(result)) ||

                    result.Contains("<color=") ||

                    (ContainsCyrillic(result) && result.Contains("%")) ||

                    System.Text.RegularExpressions.Regex.IsMatch(result, @"\[[a-zA-Z]\].*\[[a-zA-Z]\]");



                // 2026-07-06 (v19): проверяем гипотезу катастрофического regex backtracking —

                // ниже есть do/while с regex на back-reference (\k<c>) и ленивым negative lookahead

                // ((?:(?!</color>).)*?), схлопывающий одинаковые цветовые блоки. .NET regex-движок

                // рекурсивно использует нативный стек для backtracking — при большом числе цветовых

                // блоков подряд (как в списке предметов торговли) это может переполнить стек ПОСЛЕ

                // нашей проверки EnsureSufficientExecutionStack() в самом начале префикса (которая

                // проверяется один раз при входе, а не во время самого regex).

                if (Translate_DIAG_SKIP_CLEANUP_REGEX) { /* пропускаем весь блок очистки для теста */ }

                else

                if (needsCleanup)

                {

                    if (text == " serving]")

                    {

                        // Console.WriteLine($"[DEBUG Translate] input: '{text}', initial result: '{result}'");

                        // Console.WriteLine(Environment.StackTrace);

                    }

                    // Финальная очистка от "мусорных" скобок, которые могли остаться после процедурной сборки

                    if (result.Contains("}}") && !result.Contains("{{") && !text.Contains("}}"))

                    {

                        result = result.Replace("}}", "");

                    }

                    

                    // Исправление лишних фигурных скобок (результат двойного прохода или процедурной сборки)

                    if (BrokenBraceRegex.IsMatch(result))
                    {
                        int openCount = CountSubstring(result, "{{");
                        int closeCount = CountSubstring(result, "}}");
                        if (openCount != closeCount)
                        {
                            result = BrokenBraceRegex.Replace(result, m => m.Length % 2 != 0 ? (m.Value[0] == '{' ? new string('{', m.Length - 1) : new string('}', m.Length - 1)) : m.Value);
                        }
                    }



                    if (result.Contains("]]") && !text.Contains("]]"))

                    {

                        result = result.Replace("]]", "]");

                    }



                    // Устраняем дублирование хоткеев в скобках (например, [L] [L] посмотреть -> [L] посмотреть)

                    result = System.Text.RegularExpressions.Regex.Replace(result, 

                        @"((?:<color=[^>]+>)?\s*\[([a-zA-Z])\]\s*(?:</color>)?)\s*(?:<color=[^>]+>)?\s*(?:</color>)?\s*(?:<color=[^>]+>)?\s*\[\2\]\s*(?:</color>)?", 

                        "$1", 

                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);



                    // Устраняем дублирование открывающих скобок с закрывающими: [[a] -> [a]

                    result = System.Text.RegularExpressions.Regex.Replace(result, @"\[{2,}([^\[\]\n]{1,20})\]", "[$1]");



                    // Устраняем дублирование открывающих скобок без закрывающих (только для клавиш и цветовых амперсандов)

                    result = System.Text.RegularExpressions.Regex.Replace(result, @"\[{2,}([a-zA-Z])", "[$1");

                    result = System.Text.RegularExpressions.Regex.Replace(result, @"\[{2,}\s*(&\s*[a-zA-Z])", "[$1");

                    result = System.Text.RegularExpressions.Regex.Replace(result, @"\[{2,}(Esc|Tab|Enter|Space|Backspace|Num \d)", "[$1");







                    // Устраняем дублирование закрывающих скобок: [a]] -> [a]



                    result = System.Text.RegularExpressions.Regex.Replace(result, @"\[([^\[\]\n]{1,20})\]{2,}", "[$1]");

                    // Устраняем лишние пробелы внутри статусных скобок способностей: [  вкл  ] -> [вкл], [ вкл ] -> [вкл]
                    result = System.Text.RegularExpressions.Regex.Replace(result, @"\[\s+(вкл|выкл|on|off)\s+\]", "[$1]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    // Устраняем дублирование знака минуса в списках параметров и в начале строк: --600 -> -600
                    result = System.Text.RegularExpressions.Regex.Replace(result, @"(^|[\s·•∙])-+(\d+)", "$1-$2");







                    // Удаление дублирующих букв в НАЧАЛЕ слова (например, [c] сСобрать -> [c] Собрать, [f] fНаполнить -> [f] Наполнить)
                    result = System.Text.RegularExpressions.Regex.Replace(result, 
                        @"(?<=^|[\s\]\}|>])([a-zA-Zа-яё])([А-ЯЁ][а-яё]+)", 
                        "$2");

                    result = System.Text.RegularExpressions.Regex.Replace(result, 
                        @"\b([a-zA-Z])\b(\s*)(</color>)?(\s*)(<color=[^>]+>)?(\s*)([а-яА-ЯёЁ])", 
                        m => {
                            if (m.Groups[2].Value.Length > 0 || m.Groups[4].Value.Length > 0 || m.Groups[6].Value.Length > 0)
                            {
                                return m.Value;
                            }
                            return m.Groups[3].Value + m.Groups[4].Value + m.Groups[5].Value + m.Groups[6].Value + m.Groups[7].Value;
                        }, 
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);



                    // Удаление дублирующих букв в КОНЦЕ слова (например, атаковать k -> атаковать)

                    result = System.Text.RegularExpressions.Regex.Replace(result, 

                        @"([а-яА-ЯёЁ])(\s*)(</color>)?(\s*)(<color=[^>]+>)?(\s*)\b([a-zA-Z])\b(\s*)(</color>)?", 

                        m => {

                            if (m.Groups[2].Value.Length > 0 || m.Groups[4].Value.Length > 0 || m.Groups[6].Value.Length > 0 || m.Groups[8].Value.Length > 0)

                            {

                                return m.Value;

                            }

                            return m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value + m.Groups[4].Value + m.Groups[5].Value + m.Groups[6].Value + m.Groups[8].Value + m.Groups[9].Value;

                        }, 

                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);







                    // Восстановление оригинальных латинских тегов цвета Caves of Qud при случайной транслитерации символа цвета

                    // Используем regex с единым проходом вместо цепочки .Replace() (предыдущая версия не работала,

                    // т.к. каждое .Replace() модифицирует строку и последующие не находят исходный паттерн).

                    // Приоритет: транслитерация (ю→y, н→y) > клавиатура (н→h, у→e) > фонетика.

                    result = System.Text.RegularExpressions.Regex.Replace(result, @"&([а-яА-ЯёЁ])",

                        m => {

                            char c = m.Groups[1].Value[0];

                            // Самые частые случаи транслитерации (audit: Y→Ю, y→й, Y→Н)

                            if (c == 'ю') return "&y";

                            if (c == 'Ю') return "&Y";

                            if (c == 'н') return "&y";

                            if (c == 'Н') return "&Y";

                            if (c == 'й') return "&q";

                            if (c == 'Й') return "&Q";

                            // ЙЦУКЕН-клавиатура

                            if (c == 'ц' || c == 'Ц') return c == 'ц' ? "&w" : "&W";

                            if (c == 'у' || c == 'У') return c == 'у' ? "&e" : "&E";

                            if (c == 'е' || c == 'Е') return c == 'е' ? "&t" : "&T";

                            if (c == 'г' || c == 'Г') return c == 'г' ? "&u" : "&U";

                            if (c == 'ш' || c == 'Ш') return c == 'ш' ? "&i" : "&I";

                            if (c == 'щ' || c == 'Щ') return c == 'щ' ? "&o" : "&O";

                            if (c == 'з' || c == 'З') return c == 'з' ? "&p" : "&P";

                            if (c == 'к' || c == 'К') return c == 'к' ? "&r" : "&R";

                            if (c == 'х' || c == 'Х') return "[";

                            if (c == 'ъ' || c == 'Ъ') return "]";

                            if (c == 'ф' || c == 'Ф') return c == 'ф' ? "&a" : "&A";

                            if (c == 'ы' || c == 'Ы') return c == 'ы' ? "&s" : "&S";

                            if (c == 'а' || c == 'А') return c == 'а' ? "&f" : "&F";

                            if (c == 'п' || c == 'П') return c == 'п' ? "&g" : "&G";

                            if (c == 'р' || c == 'Р') return c == 'р' ? "&h" : "&H";

                            if (c == 'о' || c == 'О') return c == 'о' ? "&j" : "&J";

                            if (c == 'л' || c == 'Л') return c == 'л' ? "&k" : "&K";

                            if (c == 'д' || c == 'Д') return c == 'д' ? "&l" : "&L";

                            if (c == 'ж' || c == 'Ж') return ";";

                            if (c == 'э' || c == 'Э') return "'";

                            if (c == 'я' || c == 'Я') return c == 'я' ? "&z" : "&Z";

                            if (c == 'ч' || c == 'Ч') return c == 'ч' ? "&x" : "&X";

                            if (c == 'с' || c == 'С') return c == 'с' ? "&c" : "&C";

                            if (c == 'м' || c == 'М') return c == 'м' ? "&v" : "&V";

                            if (c == 'и' || c == 'И') return c == 'и' ? "&b" : "&B";

                            if (c == 'т' || c == 'Т') return c == 'т' ? "&n" : "&N";

                            if (c == 'ь' || c == 'Ь') return c == 'ь' ? "&m" : "&M";

                            if (c == 'б' || c == 'Б') return ",";

                            if (c == 'в' || c == 'В') return c == 'в' ? "&w" : "&W";

                            if (c == 'ё' || c == 'Ё') return c == 'ё' ? "&`" : "&~";

                            return m.Value;

                        });







                    if (result.Contains("=now.dayOfYear="))



                    {



                        result = result.Replace("=now.dayOfYear=", DateTime.Now.DayOfYear.ToString());



                    }







                    if (result.Contains("=now.year="))

                    {

                        result = result.Replace("=now.year=", DateTime.Now.Year.ToString());

                    }



                    // --- ФИНАЛЬНАЯ ОЧИСТКА МУСОРА ---



                    // 1. Устраняем "франкенштейнов" и рост процентов: %%%WoundLevel% -> WoundLevel

                    // Убираем проценты из технических плейсхолдеров

                    // result = System.Text.RegularExpressions.Regex.Replace(result, 

                    //     @"%+(BodyText|DisplayName|ConText|LongDescription|WoundLevel|Name|Title|Description)%*", 

                    //     "$1", 

                    //     System.Text.RegularExpressions.RegexOptions.IgnoreCase);



                    // 2. Убираем лидирующие и завершающие проценты (кроме числовых процентов в конце, типа "10%")

                    // Если в строке есть кириллица, считаем её переведенной и чистим технический мусор

                    if (ContainsCyrillic(result))

                    {

                        // Убираем любые проценты в начале строки (паддинг UI)

                        result = System.Text.RegularExpressions.Regex.Replace(result, @"^%+", "");

                        

                        // Убираем проценты в конце, ТОЛЬКО если перед ними нет цифры (чтобы не сломать "10%")

                        result = System.Text.RegularExpressions.Regex.Replace(result, @"(?<!\d)%+$", "");

                        

                        // Схлопываем двойные проценты внутри строки

                        result = result.Replace("%%", "%");

                    }



                    // 3. Исправляем поврежденные теги цвета (результат DistributeColors)

                    // Удаляем пустые блоки <color=...></color> (без пробелов)

                    result = System.Text.RegularExpressions.Regex.Replace(result, @"<color=[^>]+></color>", "");

                    // Схлопываем последовательные одинаковые открывающие цветовые теги

                    result = System.Text.RegularExpressions.Regex.Replace(result, @"(<color=[^>]+>)([ \t]*\1)+", "$1");

                    // Схлопываем последовательные закрывающие теги

                    result = System.Text.RegularExpressions.Regex.Replace(result, @"(</color>)([ \t]*\1)+", "$1");

                    

                    // Схлопываем идущие подряд блоки одинакового цвета: <color=X>A</color> <color=X>B</color> -> <color=X>A B</color>

                    string prevResult;

                    do

                    {

                        prevResult = result;

                        result = System.Text.RegularExpressions.Regex.Replace(result, @"(?<tag><color=(?<c>[^>]+)>)(?<content>(?:(?!</color>).)*?)</color>(?<sp>\s*)<color=\k<c>>", "${tag}${content}${sp}", System.Text.RegularExpressions.RegexOptions.Singleline);

                    } while (result != prevResult);



                    // Удаляем висящий закрывающий тег в самом начале

                    if (result.StartsWith("</color>")) result = result.Substring(8);

                }

            }



            // Финальная очистка пустых цветовых блоков ДО логирования и кэширования,

            // чтобы лог all_gameplay_texts.txt не содержал мусора.

            if (result != null) result = StripEmptyColorBlocks(result);

            // Финальная нормализация русского текста: убираем накопление пробелов, лишние точки и т.д.

            // Применяется ДО логирования, чтобы лог all_gameplay_texts.txt не накапливал артефакты.

            if (result != null) result = NormalizeRussianText(result);

            if (result != null)

            {

                try

                {

                    result = MorphologyService.ApplyMorphMarkers(result);

                }

                catch (Exception ex)

                {

                    LogError("[RussianLocalization] Morphology marker processing failed: " + ex.Message);

                }

            }



            // Английский «клей» (артикли и "of"), прилипший к русским словам. Стоит здесь по той

            // же причине, что и фунты ниже: строку собирают три независимых прохода, и латать

            // каждый из них по отдельности — гарантированный разнобой. Обязательно ПОСЛЕ

            // ApplyMorphMarkers, иначе правила лезут внутрь "{{case:...|gen|auto|sg}}".

            if (result != null) result = StripLeftoverEnglishGlue(result);

            if (result != null) result = TranslateResidualEnglishPronouns(result);



            // Снятый артикль часто был ЕДИНСТВЕННЫМ содержимым цветного блока — игра режет

            // строку ровно по его границе ("<color=#B1C9C3FF>The </color><color=...>окровавленный").

            // После StripLeftoverEnglishGlue остаётся "<color=#B1C9C3FF></color>", поэтому чистку

            // пустых блоков из строки 1811 приходится повторить: там она отработала раньше.

            if (result != null) result = StripEmptyColorBlocks(result);



            // Регистр первой буквы — ПОСЛЕ снятия артикля: до него в начале строки

            // стоит "The", и поднимать было бы нечего.

            if (result != null) result = CapitalizeMessageLine(result);



            // Фунты -> килограммы. Стоит В САМОМ КОНЦЕ конвейера намеренно: сюда приходит

            // финальная строка независимо от того, кто её собрал — словарь, паттерн или

            // пословный проход. Правь мы вместо этого ~30 паттернов с "lbs", любой

            // непокрытый случай дал бы разнобой «тут кг, там фунты», что хуже честных фунтов.

            // Final safety net for the version screen: the game may assemble its

            // version/build lines through several independent UI calls.

            if (result != null) result = EnsureVersionBannerAttribution(result);



            if (result != null) result = NormalizeRussianPounds(result);



            // HotkeyWrapperRegex снимает маркер перед словарём, чтобы переводить действие

            // целиком. Вернуть его можно безопасно только для компактного action-слова или

            // команды с маркером в начале — именно такие случаи ранее давали "gВзять",

            // "tЦель" и полностью голые "экипировать" в игровом UI.

            if (result != null && originalHotkeyMarkers.Count > 0)

                result = RestoreCompactHotkeyMarkers(originalText, result);



            if (result != null)

            {

                result = System.Text.RegularExpressions.Regex.Replace(result, @"(?<=^|[\s\]\}|>])([a-zA-Zа-яё])([А-ЯЁ][а-яё]+)", "$2");

                translationCache[originalText] = result;

                // Guard B: регистрируем только СМЕШАННЫЕ (рус+лат) результаты, отличные от входа —

                // именно они рискуют испортиться при обратной подаче. Чистый русский и чистый

                // английский сюда не попадают, поэтому множество маленькое и безопасное.

                if (result != originalText && result.Length > 1)

                {

                    bool rHasCyr, rHasEng;

                    ScanAlpha(result, out rHasCyr, out rHasEng);

                    if (rHasCyr && rHasEng && producedOutputs.Count < 20000) producedOutputs.TryAdd(result, 0);

                }

                MaybeResetTranslationCache();

            }



            if (result != null && result.Length > 2)
            {
                result = result.Replace("> Tab] Торговля", "> [Tab] Торговля")
                               .Replace("Tab] Торговля", "[Tab] Торговля")
                               .Replace("> Tab]", "> [Tab]")
                               .Replace(". [End]", ". [Конец]")
                               .Replace(" [End]", " [Конец]")
                               .Replace("[End]", "[Конец]");
            }

            // Кэшируем ПОСЛЕ финальных правок: иначе первый рендер отдаёт «[Конец]», а повторный
            // берёт из кэша до-правочную версию «[End]» — текст «прыгал» между кадрами.
            if (result != null) result = RemoveStrayHotkeyLetters(result);

            if (result != null) translationCache[originalText] = result;

            return result;

        }



        private static readonly System.Text.RegularExpressions.Regex FactionRegex = new System.Text.RegularExpressions.Regex(@"^<color=(?<c1>#[0-9A-Fa-f]+)>(?<faction>.*?)</color><color=(?<c2>#[0-9A-Fa-f]+)>(?<relation>.*?)(?<end></color>)?$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

        private static readonly System.Text.RegularExpressions.Regex PlainTextFactionRegex = new System.Text.RegularExpressions.Regex(@"^(?<faction>[A-Za-z0-9_\- ']+?)\s+(?<relation>(?:don't\s+care\s+about\s+you|doesn't\s+care\s+about\s+you|are\s+interested\s+in|is\s+interested\s+in|despise\s+you|despises\s+you|dislike\s+you|dislikes\s+you|favor\s+you|favors\s+you)\b.*?)$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);



        // Классический UI использует цветокоды вида &r...&y вместо XML-тегов. В сообщениях

        // репутации это особенно важно: динамическое имя фракции успевает перевестись отдельно,

        // а прозаическая часть "You are now ... by" не совпадает с целой записью словаря.

        private static readonly System.Text.RegularExpressions.Regex AmpFactionReputationRegex =

            new System.Text.RegularExpressions.Regex(

                @"^(?<prefixColor>&[A-Za-z])?(?<prefix>You are now\s+)(?<relationColor>&[A-Za-z])(?<relation>[A-Za-z]+)(?<relationEnd>&[A-Za-z])\s+by\s+(?<factionColor>&[A-Za-z])(?<faction>[^&]+?)(?<factionEnd>&[A-Za-z])(?<period>\s*\.)?$",

                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);



        public static string TryTranslateAmpFactionReputation(string text, out bool success)

        {

            success = false;

            if (string.IsNullOrEmpty(text)) return text;



            var match = AmpFactionReputationRegex.Match(text);

            if (!match.Success) return text;



            string relation = match.Groups["relation"].Value;

            string translatedRelation;

            switch (relation.ToLowerInvariant())

            {

                case "disliked": translatedRelation = "недолюбливают"; break;

                case "despised": translatedRelation = "презирают"; break;

                case "admired": translatedRelation = "восхищаются"; break;

                case "loved": translatedRelation = "любят"; break;

                case "liked": translatedRelation = "любят"; break;

                case "hated": translatedRelation = "ненавидят"; break;

                default: return text;

            }



            string faction = match.Groups["faction"].Value.Trim();

            string translatedFaction = TranslateFactionCase(faction, "nom");
                if (string.IsNullOrEmpty(translatedFaction) || translatedFaction == faction) translatedFaction = TranslateInternal(faction);

            if (string.IsNullOrEmpty(translatedFaction)) translatedFaction = faction;



            success = true;

            return match.Groups["prefixColor"].Value + "Теперь вас " +

                   match.Groups["relationColor"].Value + translatedRelation +

                   match.Groups["relationEnd"].Value + " " +

                   match.Groups["factionColor"].Value + translatedFaction +

                   match.Groups["factionEnd"].Value + match.Groups["period"].Value;

        }





        public static string TranslateRelationText(string relation)

        {

            string translated = TranslateRelationTextCore(relation);

            LogAllGameplayText(relation, translated, "TranslateRelationText");

            return translated;

        }



        private static string TranslateRelationTextCore(string relation)

        {

            if (string.IsNullOrEmpty(relation)) return relation;

            string clean = relation.Replace("\r", "").Replace("\n", " ").Trim();

            while (clean.Contains("  ")) clean = clean.Replace("  ", " ");

            bool hasDot = clean.EndsWith(".");

            if (hasDot) clean = clean.Substring(0, clean.Length - 1).Trim();



            // 1. Проверяем простые статические отношения

            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

            {

                { "don't care about you, but aggressive ones will attack you", "не обращают на вас внимания, но агрессивные особи будут атаковать вас" },

                { "don't care about you, but agressive ones will attack you", "не обращают на вас внимания, но агрессивные особи будут атаковать вас" },

                { "don't care about you, but aggressive members will attack you", "не обращают на вас внимания, но агрессивные представители будут атаковать вас" },

                { "don't care about you, but agressive members will attack you", "не обращают на вас внимания, но агрессивные представители будут атаковать вас" },

                { "doesn't care about you, but aggressive ones will attack you", "не обращает на вас внимания, но агрессивные особи будут атаковать вас" },

                { "doesn't care about you, but agressive ones will attack you", "не обращает на вас внимания, но агрессивные особи будут атаковать вас" },

                { "doesn't care about you, but aggressive members will attack you", "не обращает на вас внимания, но агрессивные представители будут атаковать вас" },

                { "doesn't care about you, but agressive members will attack you", "не обращает на вас внимания, но агрессивные представители будут атаковать вас" },

                { "agressive ones will attack you", "агрессивные особи будут атаковать вас" },

                { "aggressive ones will attack you", "агрессивные особи будут атаковать вас" },

                { "despise you. Even docile ones will attack you", "презирают вас. Даже миролюбивые особи будут атаковать вас" },

                { "despise you. Even docile members will attack you", "презирают вас. Даже миролюбивые представители будут атаковать вас" },

                { "despises you. Even docile ones will attack you", "презирает вас. Даже миролюбивые особи будут атаковать вас" },

                { "despises you. Even docile members will attack you", "презирает вас. Даже миролюбивые представители будут атаковать вас" },

                { "dislike you, but docile ones won't attack you", "недолюбливают вас, но миролюбивые особи не станут атаковать вас" },

                { "dislike you, but docile members won't attack you", "недолюбливают вас, но миролюбивые представители не станут атаковать вас" },

                { "dislikes you, but docile ones won't attack you", "недолюбливает вас, но миролюбивые особи не станут атаковать вас" },

                { "dislikes you, but docile members won't attack you", "недолюбливает вас, но миролюбивые представители не станут атаковать вас" },

                { "favor you. Aggressive ones won't attack you", "благоволят вам. Агрессивные особи не станут атаковать вас" },

                { "favor you. Aggressive members won't attack you", "благоволят вам. Агрессивные представители не станут атаковать вас" },

                { "favors you. Aggressive ones won't attack you", "благоволит вам. Агрессивные особи не станут атаковать вас" },

                { "favors you. Aggressive members won't attack you", "благоволит вам. Агрессивные представители не станут атаковать вас" },

                { "are interested in hearing gossip that's about them", "заинтересованы в прослушивании слухов, которые их касаются" },

                { "dislike you, but", "недолюбливают вас, но" },

                { "dislikes you, but", "недолюбливает вас, но" },

                { "are interested in trading", "заинтересованы в торговле" },

                { "is interested in trading", "интересуется торговлей" },

                { "are interested in sharing secrets", "заинтересованы в обмене секретами" },

                { "is interested in sharing secrets", "интересуется обменом секретами" },

                { "don't care about you,", "не обращают на вас внимания," },

                { "doesn't care about you,", "не обращает на вас внимания," },

                { "don't care about you", "не обращают на вас внимания" },

                { "doesn't care about you", "не обращает на вас внимания" }

            };



            string trans;

            if (dict.TryGetValue(clean, out trans))

            {

                return trans + (hasDot ? "." : "");

            }



            // 2. Динамический разбор сложных интересов с перечислением тем

            var matchPref = RelationInterestRegex.Match(clean);



            if (matchPref.Success)

            {

                string subj = matchPref.Groups["subj"].Value.ToLower();

                string verb = matchPref.Groups["verb"].Value.ToLower();

                string rest = matchPref.Groups["rest"].Value.Trim();



                string gossipSuffix = "";



                // Проверяем окончание с общим вторым предложением "They're also interested in ..."

                var alsoMatch = RelationAlsoRegex.Match(rest);



                if (alsoMatch.Success)

                {

                    string clause = alsoMatch.Groups["clause"].Value;

                    rest = RelationAlsoRegex.Replace(rest, "").Trim();

                    string translatedClause = TranslateRelationText("are interested in " + clause);

                    if (translatedClause.StartsWith("заинтересованы в ", StringComparison.OrdinalIgnoreCase))

                    {

                        gossipSuffix = ". Они также заинтересованы в " + translatedClause.Substring("заинтересованы в ".Length);

                    }

                    else if (translatedClause.StartsWith("интересуется ", StringComparison.OrdinalIgnoreCase))

                    {

                        gossipSuffix = ". Они также заинтересованы в " + translatedClause.Substring("интересуется ".Length);

                    }

                    else

                    {

                        gossipSuffix = ". Они также заинтересованы в " + translatedClause;

                    }

                }

                else

                {

                    // Проверяем окончание со слухами вариант 1: . They're also interested in hearing gossip that's about them

                    if (RelationGossip1Regex.IsMatch(rest))

                    {

                        rest = RelationGossip1Regex.Replace(rest, "").Trim();

                        gossipSuffix = ". Им также интересно слушать слухи, которые их касаются";

                    }

                    else

                    {

                        // Вариант 2: , and gossip that's about them

                        if (RelationGossip2Regex.IsMatch(rest))

                        {

                            rest = RelationGossip2Regex.Replace(rest, "").Trim();

                            gossipSuffix = " и слухах, которые их касаются";

                        }

                    }

                }



                // Префикс на русском

                string ruVerb = "";

                if (subj == "are")

                {

                    if (verb.Contains("trading") || verb.Contains("sharing"))

                    {

                        ruVerb = "заинтересованы в обмене секретами о ";

                    }

                    else if (verb.Contains("gossip"))

                    {

                        ruVerb = "заинтересованы в прослушивании слухов о ";

                    }

                    else if (verb.Contains("resources"))

                    {

                        ruVerb = "заинтересованы в ресурсах, необходимых для построения новых обществ: ";

                    }

                    else

                    {

                        ruVerb = "заинтересованы в получении сведений о ";

                    }

                }

                else // is

                {

                    if (verb.Contains("trading") || verb.Contains("sharing"))

                    {

                        ruVerb = "интересуется обменом секретами о ";

                    }

                    else if (verb.Contains("gossip"))

                    {

                        ruVerb = "интересуется прослушиванием слухов о ";

                    }

                    else if (verb.Contains("resources"))

                    {

                        ruVerb = "интересуется ресурсами, необходимыми для построения новых обществ: ";

                    }

                    else

                    {

                        ruVerb = "интересуется получением сведений о ";

                    }

                }



                // Заменяем фразу с or на плейсхолдер до разделения по or/and

                bool hasSultans = RelationSultansRegex.IsMatch(rest);

                if (hasSultans)

                {

                    rest = RelationSultansRegex.Replace(rest, "__SULTANS_ADMIRE_DESPISE__");

                }



                // Разбор списка тем с учетом союзов and / or

                bool isOr = false;

                var themes = new List<string>();



                if (rest.Contains(","))

                {

                    string[] parts;

                    if (System.Text.RegularExpressions.Regex.IsMatch(rest, @",\s*or\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase))

                    {

                        isOr = true;

                        parts = System.Text.RegularExpressions.Regex.Split(rest, @",\s*or\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    }

                    else

                    {

                        parts = System.Text.RegularExpressions.Regex.Split(rest, @",\s*and\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    }



                    if (parts.Length > 0)

                    {

                        string[] subThemes = parts[0].Split(',');

                        foreach (var st in subThemes)

                        {

                            string tTrim = st.Trim();

                            if (!string.IsNullOrEmpty(tTrim)) themes.Add(tTrim);

                        }

                    }

                    if (parts.Length > 1)

                    {

                        string tTrim = parts[1].Trim();

                        if (!string.IsNullOrEmpty(tTrim)) themes.Add(tTrim);

                    }

                }

                else

                {

                    string[] parts;

                    if (System.Text.RegularExpressions.Regex.IsMatch(rest, @"\s+or\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase))

                    {

                        isOr = true;

                        parts = System.Text.RegularExpressions.Regex.Split(rest, @"\s+or\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    }

                    else

                    {

                        parts = System.Text.RegularExpressions.Regex.Split(rest, @"\s+and\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    }



                    foreach (var pt in parts)

                    {

                        string tTrim = pt.Trim();

                        if (!string.IsNullOrEmpty(tTrim)) themes.Add(tTrim);

                    }

                }



                string conj = isOr ? " или " : " и ";

                var translatedThemes = new List<string>();

                foreach (var t in themes)
                {
                    if (t == "__SULTANS_ADMIRE_DESPISE__")
                    {
                        translatedThemes.Add("султанах, которыми они восхищаются или которых презирают");
                    }
                    else if (t.StartsWith("locations of ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("the locations of ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("the location of ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("location of ", StringComparison.OrdinalIgnoreCase))
                    {
                        string what = t.Substring(t.IndexOf("of ", StringComparison.OrdinalIgnoreCase) + 3).Trim();
                        string trWhat = TranslateInternal(what);
                        translatedThemes.Add("расположении " + trWhat);
                    }
                    else if (t.StartsWith("locations in ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("the locations in ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("location in ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("the location in ", StringComparison.OrdinalIgnoreCase))
                    {
                        string where = t.Substring(t.IndexOf("in ", StringComparison.OrdinalIgnoreCase) + 3).Trim();
                        if (where.StartsWith("the ", StringComparison.OrdinalIgnoreCase)) where = where.Substring(4);
                        string trWhere = TranslateInternal(where);
                        translatedThemes.Add("местах в " + trWhere);
                    }
                    else
                    {
                        string transTheme = TranslateFactionCase(t, "prep");
                        translatedThemes.Add(transTheme);
                    }
                }



                string ruThemes = "";

                if (translatedThemes.Count == 1)

                {

                    ruThemes = translatedThemes[0];

                }

                else if (translatedThemes.Count > 1)

                {

                    var firstParts = translatedThemes.GetRange(0, translatedThemes.Count - 1);

                    ruThemes = string.Join(", ", firstParts.ToArray()) + conj + translatedThemes[translatedThemes.Count - 1];

                }



                string finalTranslation = ruVerb + ruThemes + gossipSuffix;

                if (hasDot && !finalTranslation.EndsWith("."))

                {

                    finalTranslation += ".";

                }

                return finalTranslation;

            }



            return clean + (hasDot ? "." : "");

        }



        public static string TryTranslateFactionReputation(string text, out bool success)

        {

            success = false;

            if (string.IsNullOrEmpty(text)) return text;



            // Если в строке несколько репутаций фракций, разбиваем их и переводим по отдельности
            var splitMatches = FactionSplitRegex.Matches(text);
            if (splitMatches.Count >= 1)
            {
                string[] rawParts = FactionSplitRegex.Split(text);
                var nonEmptyParts = new List<string>();
                foreach (var p in rawParts)
                {
                    if (!string.IsNullOrEmpty(p)) nonEmptyParts.Add(p);
                }

                if (nonEmptyParts.Count > 1)
                {
                    var sb = new System.Text.StringBuilder(text.Length);
                    bool anySuccess = false;
                    foreach (var part in nonEmptyParts)
                    {
                        bool partSuccess;
                        string transPart = TryTranslateFactionReputation(part, out partSuccess);
                        if (partSuccess)
                        {
                            sb.Append(transPart);
                            anySuccess = true;
                        }
                        else
                        {
                            sb.Append(TranslateInternal(part));
                        }
                    }
                    if (anySuccess)
                    {
                        success = true;
                        return sb.ToString();
                    }
                }
            }

            var leadMatch = System.Text.RegularExpressions.Regex.Match(text, @"^(?<lead>(?:</color>|<color=#[0-9A-Fa-f]+></color>|\s+)*)(?<real>.*)$", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            string lead = leadMatch.Groups["lead"].Value;
            string realText = leadMatch.Groups["real"].Value;

            // 1. Создаем нормализованную версию только для поиска (сопоставления с регуляркой)
            string normalized = System.Text.RegularExpressions.Regex.Replace(realText, @"[\r\n]+</color>\s*<color=#[0-9A-Fa-f]+>", " ");
            normalized = normalized.Replace("\r", " ").Replace("\n", " ");
            while (normalized.Contains("  ")) normalized = normalized.Replace("  ", " ");
            normalized = normalized.Trim();

            var match = FactionRegex.Match(normalized);
            if (match.Success)
            {
                string faction = match.Groups["faction"].Value.Trim();
                string relation = match.Groups["relation"].Value.Trim();

                // Фильтр: не прогоняем через TranslateRelationText не-фракционные 2-цветные строки (оружие, статы, UI)
                bool looksLikeRelation = relation.IndexOf("care about", StringComparison.OrdinalIgnoreCase) >= 0
                    || relation.IndexOf("interested in", StringComparison.OrdinalIgnoreCase) >= 0
                    || relation.IndexOf("despise", StringComparison.OrdinalIgnoreCase) >= 0
                    || relation.IndexOf("dislike", StringComparison.OrdinalIgnoreCase) >= 0
                    || relation.IndexOf("favor", StringComparison.OrdinalIgnoreCase) >= 0
                    || relation.IndexOf("attack you", StringComparison.OrdinalIgnoreCase) >= 0;

                if (looksLikeRelation)
                {
                    string translatedFaction = TranslateFactionCase(faction, "nom");
                    if (string.IsNullOrEmpty(translatedFaction) || translatedFaction == faction) translatedFaction = TranslateInternal(faction);

                    string translatedRelation = TranslateRelationText(relation);

                    if (translatedRelation != relation)
                    {
                        success = true;
                        // ВАЖНО: Вместо жесткого string.Format используем DistributeColors
                        // Это позволит перенести все \n и сложные теги из оригинального realText в перевод
                        string combinedTranslation = translatedFaction + " " + translatedRelation;
                        return lead + DistributeColors(realText, combinedTranslation);
                    }
                }
            }
            else
            {
                var plainMatch = PlainTextFactionRegex.Match(normalized);
                if (plainMatch.Success)
                {
                    string faction = plainMatch.Groups["faction"].Value.Trim();
                    string relation = plainMatch.Groups["relation"].Value.Trim();

                    // Отсекаем обычные диалоги вроде "May the Fates favor you. Live and drink."
                    bool isKnownFaction = factionCases.ContainsKey(faction)
                        || factionCases.ContainsKey("The " + faction)
                        || (faction.StartsWith("the ", StringComparison.OrdinalIgnoreCase) && factionCases.ContainsKey(faction.Substring(4)))
                        || faction.StartsWith("villagers of ", StringComparison.OrdinalIgnoreCase)
                        || faction.StartsWith("the villagers of ", StringComparison.OrdinalIgnoreCase)
                        || faction.IndexOf("Cult of ", StringComparison.OrdinalIgnoreCase) >= 0
                        || faction.IndexOf("Kith of ", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool hasFactionAttitudeTail = relation.IndexOf("attack you", StringComparison.OrdinalIgnoreCase) >= 0
                        || relation.IndexOf("care about you", StringComparison.OrdinalIgnoreCase) >= 0
                        || relation.IndexOf("interested in", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (isKnownFaction || hasFactionAttitudeTail)
                    {
                        string translatedFaction = TranslateFactionCase(faction, "nom");
                        bool hasFactionTranslation = !string.IsNullOrEmpty(translatedFaction) && translatedFaction != faction;
                        if (!hasFactionTranslation)
                        {
                            translatedFaction = TranslateInternal(faction);
                            hasFactionTranslation = !string.IsNullOrEmpty(translatedFaction) && translatedFaction != faction;
                        }

                        if (hasFactionTranslation)
                        {
                            string translatedRelation = TranslateRelationText(relation);

                            if (translatedRelation != relation)
                            {
                                success = true;
                                bool endsWithDot = normalized.EndsWith(".");
                                return lead + translatedFaction + " " + translatedRelation + (endsWithDot ? "." : "");
                            }
                        }
                    }
                }
            }
            // Резервный пошаблонный поиск отношений (fallback для строк без тегов или со странной структурой)

            string cleanText = realText.Trim();

            bool hasDot = cleanText.EndsWith(".");

            if (hasDot)

            {

                cleanText = cleanText.Substring(0, cleanText.Length - 1).Trim();

            }



            var templates = new[]

            {

                new {

                    Eng = " don't care about you, but aggressive &lt;ones&gt; will attack you",

                    Ru = " не обращают на вас внимания, но агрессивные &lt;особи&gt; будут атаковать вас"

                },

                new {

                    Eng = " don't care about you, but aggressive &lt;members&gt; will attack you",        

                    Ru = " не обращают на вас внимания, но агрессивные &lt;представители&gt; будут атаковать вас"

                },

                new {

                    Eng = " doesn't care about you, but aggressive &lt;ones&gt; will attack you",

                    Ru = " не обращает на вас внимания, но агрессивные &lt;особи&gt; будут атаковать вас"

                },

                new {

                    Eng = " doesn't care about you, but aggressive &lt;members&gt; will attack you",      

                    Ru = " не обращает на вас внимания, но агрессивные &lt;представители&gt; будут атаковать вас"

                },

                new {

                    Eng = " despise you. Even docile &lt;ones&gt; will attack you",

                    Ru = " презирают вас. Даже миролюбивые &lt;особи&gt; будут атаковать вас"

                },

                new {

                    Eng = " despise you. Even docile &lt;members&gt; will attack you",

                    Ru = " презирают вас. Даже миролюбивые &lt;представители&gt; будут атаковать вас"

                },

                new {

                    Eng = " despises you. Even docile &lt;ones&gt; will attack you",

                    Ru = " презирает вас. Даже миролюбивые &lt;особи&gt; будут атаковать вас"

                },

                new {

                    Eng = " despises you. Even docile &lt;members&gt; will attack you",

                    Ru = " презирает вас. Даже миролюбивые &lt;представители&gt; будут атаковать вас"

                },

                new {

                    Eng = " dislike you, but docile &lt;ones&gt; won't attack you",

                    Ru = " недолюбливают вас, но миролюбивые &lt;особи&gt; не станут вас атаковать"

                },

                new {

                    Eng = " dislike you, but docile &lt;members&gt; won't attack you",

                    Ru = " недолюбливают вас, но миролюбивые &lt;представители&gt; не станут вас атаковать"

                },

                new {

                    Eng = " dislikes you, but docile &lt;ones&gt; won't attack you",

                    Ru = " недолюбливает вас, но миролюбивые &lt;особи&gt; не станут вас атаковать"

                },

                new {

                    Eng = " dislikes you, but docile &lt;members&gt; won't attack you",

                    Ru = " недолюбливает вас, но миролюбивые &lt;представители&gt; не станут вас атаковать"

                },

                new {

                    Eng = " favor you. Aggressive &lt;ones&gt; won't attack you",

                    Ru = " благоволят вам. Агрессивные &lt;особи&gt; не станут вас атаковать"

                },

                new {

                    Eng = " favor you. Aggressive &lt;members&gt; won't attack you",

                    Ru = " благоволят вам. Агрессивные &lt;представители&gt; не станут вас атаковать"

                },

                new {

                    Eng = " favors you. Aggressive &lt;ones&gt; won't attack you",

                    Ru = " благоволит вам. Агрессивные &lt;особи&gt; не станут вас атаковать"

                },

                new {

                    Eng = " favors you. Aggressive &lt;members&gt; won't attack you",

                    Ru = " благоволит вам. Агрессивные &lt;представители&gt; не станут вас атаковать"

                }

            };



            foreach (var t in templates)

            {

                if (cleanText.EndsWith(t.Eng, StringComparison.OrdinalIgnoreCase))

                {

                    string factionPart = cleanText.Substring(0, cleanText.Length - t.Eng.Length).Trim();  

                    string translatedFaction = TranslateText(factionPart);

                    success = true;

                    return lead + translatedFaction + t.Ru + (hasDot ? "." : "");

                }



                string cleanEng = t.Eng.Replace("&lt;", "<").Replace("&gt;", ">");

                string cleanRu = t.Ru.Replace("&lt;", "<").Replace("&gt;", ">");

                if (cleanText.EndsWith(cleanEng, StringComparison.OrdinalIgnoreCase))

                {

                    string factionPart = cleanText.Substring(0, cleanText.Length - cleanEng.Length).Trim();

                    string translatedFaction = TranslateText(factionPart);

                    success = true;

                    return lead + translatedFaction + cleanRu + (hasDot ? "." : "");

                }

            }



            if (RelationInterestRegex.IsMatch(cleanText) ||

                cleanText.StartsWith("don't care about ", StringComparison.OrdinalIgnoreCase) ||

                cleanText.StartsWith("doesn't care about ", StringComparison.OrdinalIgnoreCase) ||

                cleanText.StartsWith("despise ", StringComparison.OrdinalIgnoreCase) ||

                cleanText.StartsWith("despises ", StringComparison.OrdinalIgnoreCase) ||

                cleanText.StartsWith("dislike ", StringComparison.OrdinalIgnoreCase) ||

                cleanText.StartsWith("dislikes ", StringComparison.OrdinalIgnoreCase) ||

                cleanText.StartsWith("favor ", StringComparison.OrdinalIgnoreCase) ||

                cleanText.StartsWith("favors ", StringComparison.OrdinalIgnoreCase))

            {

                string transRelation = TranslateRelationText(cleanText);

                if (transRelation != cleanText)

                {

                    success = true;

                    return lead + transRelation + (hasDot ? "." : "");

                }

            }



            return text;

        }





        // 2026-07-06 (v22): страховочный лимит глубины взаимной рекурсии TryTranslatePattern ↔

        // TranslateText. Первопричину краша уже устранил фикс числовых плейсхолдеров выше, но этот

        // guard гарантирует, что ЛЮБОЙ будущий кривой паттерн не сможет переполнить нативный стек.

        private const int MaxPatternDepth = 16;

        [ThreadStatic]

        private static int _patternDepth;



        // 2026-08-03: лимит длины (введён вместе с фиксом краша v1.0.5) режет длинные

        // рантайм-строки, чтобы не гонять 6 тысяч регулярок по книжным страницам.

        // Но хроника памятника султану ("At twilight ... thenceforth called them X-in-Y")

        // собирается движком и выходит на 360-500 символов — она упиралась в лимит и

        // целиком уезжала в пословный перевод (лог 03.08, строка 3663: английский текст

        // с русскими вставками). Поднимать лимит целиком нельзя — замер на образце из

        // лога дал 211 мс на один прогон по всем паттернам. Поэтому исключение точечное:

        // длинную строку пропускаем, только если в ней есть дешёвый литеральный маркер

        // шаблона хроники. Проверка — IndexOf по подстроке, до регулярок дело не доходит.

        // Результат кладётся в translationCache, так что цена платится один раз.

        private const int PatternMaxLength = 250;

        private static readonly string[] LongTextPatternMarkers =
        {
            "saw an image on the horizon", "A dyad of ladder braids", "Orbed goggles smeared with blood",
            "A snow white slumping head", "Its thorax is warted", "Steel treads turn around",
            "A braid of roasted frogskin", "Folds of coarse-weave physician's cloth", "They are the components",
            "Begin the gathering", "The signal is a repeat", "They are antique stones", "Barathrum needs you",
            "With the chrome key card", "You can still activate our defenses", "Then you're not of the faith",
            "I admit a burning curiosity", "Beauty manifest", "Don't I know it", "Greetings once again",
            "There is. Firstly, Mamon", "I must admit", "The Tomb of the Eaters consisteth",
            "Aye. One's own credo shouldst", "Our little sanctuary here hath", "I have volunteered to monitor",
            "I am weary to my core", "I shall enjoy my free mobility", "After some discussion and deliberation",
            "I wonder how it must feel", "As seasons cycle, so Chavvah cycles", "Valiant ",
            "One auspicious day", "died of natural causes", "Spouse of ",
        };

        // 2026-08-27: быстрый pre-filter для TryTranslatePattern в TranslateTextStrictCore.
        // Полный прогон 6330 regex на каждой строке диалога давал 60-95 сек на загрузку
        // Conversations.xml. Паттерны запускаем только если строка содержит хотя бы один
        // из этих литеральных маркеров (фракционные интересы, годы, секты, боевые сообщения).
        private static readonly string[] PatternQuickMarkers =
        {
            "Year of the", "sultan they worship", "interested in trading", "interested in sharing",
            "dislikes you", "dislike you", "despise you", "despises you", "favor you", "favors you",
            "don't care about you", "doesn't care about you", "won't attack you", "will attack you",
            "Venom confuses", "You toggle", "electrical arc", "workshop to the west", "in his workshop", "whistles past", "You name your",
            "You swim through", "Press {{hotkey|Space}}", "The Cabal of", "The Kith of", "The Cult of",
            "The Coral", "Kinfolk", "Wife Kith", "Gru-Agoufouz", "becomes confused", "Damage:",
            "Melee attacks cool", "Uncertainty radius", "Stinger damage", "Swarm Alpha",
            "Harvest Plants", "Quill Fling", "You flinch away", "You have received a new quest",
            "You have finished the step", "You voice a short prayer", "You note this piece of information",
            "Before you move on", "You read one of the few legible", "You wade through",
            "You pass by", "You are stuck", "You stop resting", "You stop exploring", "You stop moving", "The way is blocked", "You receive an odd trinket",
            "There doesn't seem to be anywhere else", "You should view the tooltip", "You make camp",
            "Trade complete", "In the month of", "In 1 BR", "In 6905 BR", "In the burnt out core",
            "Bold =name= discovered", "slew fiendish", "ù&y", "ù Recover",
            "of 20th Shash", "of 5th Shash", "of 24th Hideout", "of 16th Kizor", "of 2nd Kizor",
            "of 22nd Kizor", "of 20th Kizor", "of 30th Spot", "of 3rd Shelter", "of 30th Site",
            "of 6th District", "glazed капюшон", "lucent кортик", "electric пушка", "electric ружьё",
            "radiant винтовка", "gleaming личное", "prismatic капюшон", "Contemplation's Shawarma",
            "Fevered *cult*", "kinfolk of *CultSymbol*", "sphere of *DimensionSymbol*",
            "plane of *DimensionSymbol*", "fissure of *DimensionSymbol*", "degree of *DimensionSymbol*",
            "family of *CultSymbol*", "a book table", "a sturdy bed", "rootclimber",
            "flashbang граната", "Moot.", "Steward Отон", "Eudoxia", "Gemtle", "Efumboya Ka",
            "You start calling yourself", "You regenerate quills", "Venom confuses opponents",
            "You do not have enough mutation points", "Heads are added", "Whenever you hit with a cudgel",
            "You are 5% more likely", "For the next three rounds", "You make an attack with a short blade",
            "Glub.", "OH??", "OH?", "OH", "In the month of =month=", "cemented =player.possessive=",
            "Hated by ", "Loved by ", "for slaying ", "for repeatedly beating ", "for tricking them into sharing ",
            "an outcast to ", "an outcast for ", "hits you", "critically hits you", "shot goes wild",
            "impels plants to burgeon", "chirps", "dies!", "damage from the ", "impales ",
            "reels from the force", "chops off the ", "cleaves through the ", "bonds with the ", "drain life essence",
            "Valiant ", "One auspicious day", "died of natural causes", "Spouse of ",
            "charges", "bleeding", "catalyzes", "congeal", "monosludge", "disludge", "parasang", "parasangs",
            "Your Strength", "Your Agility", "Your Toughness", "Your Intelligence", "Your Willpower", "Your Ego",
            "While traveling around", "starts reacting with", "ACTIVE EFFECTS:", "Quill Fling", "strips a ", "tumbles a rough", "burrows into the ground", "You collect ", "You pass by a set",
            "increased your", "rapidly advanced", "sweet to the taste", "spores", "You are now", "pick up", "tube", "hits the spot", "spicy and delicious", "You have rapidly", "ranks to rank"
        };



        private static bool HasPatternQuickMarker(string text)

        {

            for (int i = 0; i < PatternQuickMarkers.Length; i++)

            {

                if (text.IndexOf(PatternQuickMarkers[i], StringComparison.Ordinal) >= 0) return true;

            }

            return false;

        }



        private static bool IsLongTextWorthMatching(string text)

        {

            for (int i = 0; i < LongTextPatternMarkers.Length; i++)

            {

                if (text.IndexOf(LongTextPatternMarkers[i], StringComparison.Ordinal) >= 0) return true;

            }

            return false;
        }

        private static readonly ConcurrentDictionary<string, byte> patternMissCache = new ConcurrentDictionary<string, byte>();
        private const int PatternMissCacheMaxEntries = 8192;

        /// <summary>
        /// 2026-12-04: строит patternLiteralHints параллельно patternDictionary.
        /// Вызывается один раз после загрузки всех шаблонов (main + morphology).
        /// </summary>
        private static void BuildPatternLiteralHints()
        {
            patternLiteralHints.Clear();
            for (int i = 0; i < patternDictionary.Count; i++)
            {
                patternLiteralHints.Add(ExtractRequiredLiteralHint(patternDictionary[i].Key.ToString(), 6));
            }

            int hinted = 0;
            for (int i = 0; i < patternLiteralHints.Count; i++)
            {
                if (patternLiteralHints[i] != null) hinted++;
            }

            LogInfo("[RussianLocalization] Pattern literal hints: " + hinted + " of " + patternLiteralHints.Count);
        }

        /// <summary>
        /// Возвращает литерал, который ОБЯЗАН присутствовать в строке, либо null.
        /// Берётся самая длинная литеральная серия ВНЕ групп (depth 0), без альтернации
        /// верхнего уровня и без квантора ?/*/{...} сразу после неё. Такой литерал
        /// гарантированно есть в любой строке, которую шаблон может полностью покрыть.
        /// Если литерал извлечь нельзя — правило работает как раньше (полный Regex.Match).
        /// </summary>
        private static string ExtractRequiredLiteralHint(string pattern, int minLen)
        {
            if (string.IsNullOrEmpty(pattern)) return null;

            int depth = 0;
            bool inClass = false;

            // Альтернация верхнего уровня делает литералы необязательными.
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                if (c == '\\') { i++; continue; }
                if (inClass)
                {
                    if (c == ']') inClass = false;
                    continue;
                }
                if (c == '[') { inClass = true; continue; }
                if (c == '(') depth++;
                else if (c == ')') { if (depth > 0) depth--; }
                else if (c == '|' && depth == 0) return null;
            }

            depth = 0;
            inClass = false;
            StringBuilder sb = new StringBuilder(24);
            string best = null;
            List<string> runs = new List<string>();

            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];

                if (c == '\\')
                {
                    ConsiderLiteralHint(sb, ref best, runs, minLen, false);
                    if (i + 1 < pattern.Length)
                    {
                        char n = pattern[i + 1];
                        if (n == 'k' && i + 2 < pattern.Length && pattern[i + 2] == '<')
                        {
                            int e = pattern.IndexOf('>', i);
                            i = e < 0 ? pattern.Length : e;
                        }
                        else if ((n == 'p' || n == 'P') && i + 2 < pattern.Length && pattern[i + 2] == '{')
                        {
                            int e = pattern.IndexOf('}', i);
                            i = e < 0 ? pattern.Length : e;
                        }
                        else
                        {
                            i++;
                        }
                    }
                    continue;
                }

                if (inClass)
                {
                    if (c == ']') inClass = false;
                    continue;
                }
                if (c == '[')
                {
                    ConsiderLiteralHint(sb, ref best, runs, minLen, false);
                    inClass = true;
                    continue;
                }

                if (c == '(')
                {
                    ConsiderLiteralHint(sb, ref best, runs, minLen, false);
                    depth++;
                    continue;
                }
                if (c == ')')
                {
                    ConsiderLiteralHint(sb, ref best, runs, minLen, false);
                    if (depth > 0) depth--;
                    continue;
                }

                if (c == '.' || c == '^' || c == '$' || c == '|' || c == '+' || c == '}')
                {
                    ConsiderLiteralHint(sb, ref best, runs, minLen, false);
                    continue;
                }
                if (c == '?' || c == '*')
                {
                    // Квантор делает последний литерал необязательным — серию отбрасываем.
                    ConsiderLiteralHint(sb, ref best, runs, minLen, true);
                    continue;
                }
                if (c == '{')
                {
                    ConsiderLiteralHint(sb, ref best, runs, minLen, true);
                    int e = pattern.IndexOf('}', i);
                    i = e < 0 ? pattern.Length : e;
                    continue;
                }

                if (depth == 0) sb.Append(c);
                else ConsiderLiteralHint(sb, ref best, runs, minLen, false);
            }

            ConsiderLiteralHint(sb, ref best, runs, minLen, false);

            if (best == null)
            {
                // Запасной вариант: самое длинное слово (>=4 символов) из уже признанных
                // обязательными литеральных серий. Нужно для коротких меток вроде "Back",
                // где единственный литерал короче основного порога.
                for (int r = 0; r < runs.Count; r++)
                {
                    string run = runs[r];
                    int wordStart = -1;
                    for (int i = 0; i <= run.Length; i++)
                    {
                        bool alnum = i < run.Length && ((run[i] >= 'A' && run[i] <= 'Z') || (run[i] >= 'a' && run[i] <= 'z') || (run[i] >= '0' && run[i] <= '9'));
                        if (alnum)
                        {
                            if (wordStart < 0) wordStart = i;
                        }
                        else if (wordStart >= 0)
                        {
                            int len = i - wordStart;
                            if (len >= 4 && (best == null || len > best.Length))
                            {
                                best = run.Substring(wordStart, len);
                            }
                            wordStart = -1;
                        }
                    }
                }
            }

            if (best == null) return null;

            for (int i = 0; i < best.Length; i++)
            {
                char ch = best[i];
                if (ch < ' ' || ch > '~') return null; // только печатный ASCII
            }

            return best;
        }

        private static void ConsiderLiteralHint(StringBuilder sb, ref string best, List<string> runs, int minLen, bool discard)
        {
            if (!discard && sb.Length > 0)
            {
                string candidate = sb.ToString();
                runs.Add(candidate);
                if (candidate.Length >= minLen && (best == null || candidate.Length > best.Length))
                {
                    best = candidate;
                }
            }
            sb.Length = 0;
        }

        public static string TryTranslatePattern(string text, out bool success)



        {



            success = false;
            if (string.IsNullOrEmpty(text)) return text;
            if (patternMissCache.ContainsKey(text)) return text;
            if (text.Length > PatternMaxLength && !IsLongTextWorthMatching(text)) return text;
            if (text.Length > 180 && IsEnglishProse(text) && !IsLongTextWorthMatching(text)) return text;

            // Fast exit: if string has no letters, it's not a translatable pattern
            bool hasLetter = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsLetter(text[i])) { hasLetter = true; break; }
            }
            if (!hasLetter) return text;

            if (_patternDepth >= MaxPatternDepth) return text;
            _patternDepth++;
            try
            {
                string res = TryTranslatePatternBody(text, ref success);
                if (!success && text.Length <= 300)
                {
                    if (patternMissCache.Count < PatternMissCacheMaxEntries)
                    {
                        patternMissCache.TryAdd(text, 0);
                    }
                }
                return res;
            }
            finally { _patternDepth--; }
        }



        private static string TryTranslatePatternBody(string text, ref bool success)

        {



            // Префиксы строк лога/сводки: ":: " (журнал), "> " и "· " (экран смерти Game summary).

            // Снимаем префикс перед матчингом и возвращаем обратно — так одни и те же паттерны

            // работают и в обычном логе, и внутри блоков Game summary/Chronology/Final messages.

            string logPrefix = "";

            if (text.StartsWith(":: ")) logPrefix = ":: ";

            else if (text.StartsWith("> ")) logPrefix = "> ";

            else if (text.StartsWith("· ")) logPrefix = "· ";

            string matchText = logPrefix.Length > 0 ? text.Substring(logPrefix.Length) : text;



            // if (text.Contains("Weight: 5 lbs"))

            // {

            //     Console.WriteLine($"[DEBUG C# TryTranslatePattern] text='{text}', matchText='{matchText}'");

            // }



            // Кандидаты для матчинга: сначала исходный текст, затем — если есть переносы строк —

            // его версия с \n, схлопнутыми в пробелы. Паттерны компилируются без Singleline, поэтому

            // "." не матчит \n: фразы, перенесённые по ширине окна (например, длинный текст интересов

            // фракций), иначе не находятся и уходят в пословный перевод. Нормализованный кандидат это чинит.

            // 2026-07-31: добавлены КАНДИДАТЫ БЕЗ ЦВЕТОРАЗМЕТКИ. Внутриигровой лог сообщений

            // использует классические коды "&X" ("&yYou put the &Bwater-stained leather cap&y…"),

            // а почти все паттерны написаны либо под чистый текст, либо под XML "<color=…>".

            // Из-за этого фразовые паттерны не матчились и строка уходила в пословный перевод —

            // отсюда «Вы помещать the …», «бассейн солоноватый асфальт», «на запад» и т.п.

            // Порядок кандидатов важен: сначала ИСХОДНЫЙ текст (цветоразметка сохраняется, если

            // есть точный цветной паттерн), и только если ничего не совпало — очищенные версии.

            // Компромисс осознанный: на очищенном кандидате теряются цвета внутри фразы, но

            // взамен получаем верную грамматику вместо франкенштейна.

            string bareColorPrefix = "";

            var candidateList = new List<string>(4) { matchText };

            if (matchText.IndexOf('\n') >= 0)

            {

                string collapsed = matchText.Replace("\r", " ").Replace("\n", " ");

                while (collapsed.Contains("  ")) collapsed = collapsed.Replace("  ", " ");

                collapsed = collapsed.Trim();

                if (collapsed.Length > 0 && collapsed != matchText) candidateList.Add(collapsed);

            }

            {

                string bare = candidateList[candidateList.Count - 1];
                if (bare.IndexOf('&') >= 0) bare = StripAmpColorCodes(bare);
                if (bare.IndexOf('<') >= 0) bare = ColorTagRegex.Replace(bare, "");
                if (bare.IndexOf("{{") >= 0) bare = System.Text.RegularExpressions.Regex.Replace(bare, @"\{\{[A-Za-z0-9_&| -]+\|", "");
                if (bare.IndexOf("}}") >= 0) bare = bare.Replace("}}", "");
                if (bare.IndexOf("  ") >= 0)
                {
                    while (bare.Contains("  ")) bare = bare.Replace("  ", " ");
                }
                bare = bare.Trim();

                if (bare.Length > 0 && !candidateList.Contains(bare))

                {

                    candidateList.Add(bare);

                    // Ведущий цветокод строки задаёт её базовый цвет в логе. На «голом» кандидате

                    // разметка теряется, поэтому ведущий токен возвращаем обратно в результат.

                    if (matchText.Length > 1 && matchText[0] == '&' && char.IsLetter(matchText[1]))

                        bareColorPrefix = matchText.Substring(0, 2);

                    else

                    {

                        var lead = ColorTagRegex.Match(matchText);

                        if (lead.Success && lead.Index == 0) bareColorPrefix = lead.Value;

                    }

                }

            }

            string[] candidates = candidateList.ToArray();

            // Индекс последнего кандидата — того самого «голого»; только для него нужен bareColorPrefix.

            int bareIndex = bareColorPrefix.Length > 0 ? candidates.Length - 1 : -1;



            // 2026-11-28: Поддерживаем одинарные {case:ingredients|list} и {ingredients:acc}, не задевая {{case:...}},
            // при этом НЕ ставим (?!\}) в конце, иначе {{Y|{hp}}} и {{rules|{n}}} не заменяются перед закрывающим }}.
            var placeholderRegex = new System.Text.RegularExpressions.Regex(@"(?<!\{)\{(?:case:(?=[a-zA-Z0-9_]+(?::[a-z]+)?\|list\}))?(?<name>[a-zA-Z0-9_]+)(?::(?<case>[a-z]+))?(?:\|list)?\}");



            for (int ci = 0; ci < candidates.Length; ci++)

            {

                string candidate = candidates[ci];

                string restoreColor = (ci == bareIndex) ? bareColorPrefix : "";

                for (int i = 0; i < patternDictionary.Count; i++)

                {

                    var rule = patternDictionary[i];

                    var regex = rule.Key;

                    // 2026-12-04: дешёвый префильтр. Если у шаблона есть обязательный
                    // литерал (вне групп и без квантора), а в кандидате его нет —
                    // шаблон не может совпасть, Regex не вызываем.
                    string literalHint = i < patternLiteralHints.Count ? patternLiteralHints[i] : null;

                    if (literalHint != null && candidate.IndexOf(literalHint, StringComparison.OrdinalIgnoreCase) < 0) continue;

                    System.Text.RegularExpressions.Match match;
                    try
                    {
                        match = regex.Match(candidate);
                    }
                    catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
                    {
                        // 2026-12-04: защита от катастрофического бэктрекинга в отдельных
                        // шаблонах (например, метка "Back" на длинной строке). Пропускаем
                        // правило, чтобы не подвешивать кадр; логируем один раз за сессию.
                        if (!patternTimeoutLogged)
                        {
                            patternTimeoutLogged = true;
                            LogInfo("[RussianLocalization] Pattern regex timeout, rule skipped: " + regex.ToString());
                        }
                        continue;
                    }



                    if (match.Success && match.Index == 0 && match.Length == candidate.Length)

                    {

                        string template = rule.Value;

                        string candidateForClosure = candidate;

                        string result = placeholderRegex.Replace(template, (placeholderMatch) =>

                        {

                            string name = placeholderMatch.Groups["name"].Value;

                            string caseName = placeholderMatch.Groups["case"].Value;

                            // 2026-07-06 (v22 — ПЕРВОПРИЧИНА КРАША В ТОРГОВЛЕ): числовые плейсхолдеры

                            // {0},{1},... в шаблонах — это 0-ИНДЕКСИРОВАННЫЕ ссылки на CAPTURE-ГРУППЫ

                            // (т.е. {0} = первая группа = match.Groups[1]), как задумано авторами шаблонов

                            // (напр. "^HP: (\d+)/(\d+)$" -> "ОЗ: {0}/{1}"). РАНЬШЕ здесь бралась

                            // match.Groups["0"], а в .NET группа "0" = ВСЯ совпавшая строка. Из-за этого

                            // TranslateText получал на вход всё совпадение целиком, оно снова матчило тот

                            // же паттерн -> бесконечная рекурсия -> нативный stack overflow (0xc0000005 в

                            // ntdll, без managed-исключения). Триггер — новый Modern UI вывод боезапаса

                            // "lead slug x69 {{c|}}4 {{r|}}1d2": фрагмент "1d2" по паттерну "^(\d+)d(\d+)$"

                            // -> шаблон "{0}d{1}" -> {0}=вся строка "1d2" -> TranslateText("1d2") -> ...

                            System.Text.RegularExpressions.Group group;

                            int numIdx;

                            if (int.TryParse(name, out numIdx))

                            {

                                group = match.Groups[numIdx + 1];

                            }

                            else

                            {

                                group = match.Groups[name];

                            }

                            if (group.Success)

                            {

                                // Дополнительная защита: НИКОГДА не переводим значение, равное всей

                                // совпавшей строке (или исходному тексту) — иначе оно снова сматчит тот

                                // же паттерн и получится та же бесконечная рекурсия. Возвращаем как есть.

                                if (group.Value == candidateForClosure || group.Value == text)

                                {

                                    return group.Value;

                                }

                                // Имена поселений в шаблонах репутации приходят латиницей
                                // (Durpa, Hamrid). Транслитерируем их, чтобы не было
                                // «Жители поселения Durpa».
                                if ((name == "town" || name == "vill") && !ContainsCyrillic(group.Value))
                                {
                                    string townValue = group.Value.Trim();
                                    if (townValue.Length > 0 &&
                                        System.Text.RegularExpressions.Regex.IsMatch(townValue, @"^[A-Za-z][A-Za-z'\- ]*$"))
                                    {
                                        return TransliterateLatinName(townValue);
                                    }
                                }

                                if (name == "features" || name == "mutations")
                                {
                                    string[] parts = group.Value.Split(',');
                                    for (int pIdx = 0; pIdx < parts.Length; pIdx++)
                                    {
                                        parts[pIdx] = TranslateText(parts[pIdx].Trim(), false);
                                    }
                                    return string.Join(", ", parts);
                                }

                                if (name == "items" || name == "ingredients" || name == "list")
                                {
                                    string val = group.Value;
                                    string uniform = System.Text.RegularExpressions.Regex.Replace(
                                        val,
                                        @",?\s+\band\b\s+(?:a\s+|an\s+|the\s+|some\s+)?",
                                        ", ",
                                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                    string[] items = uniform.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries);
                                    var transItems = new List<string>();
                                    MorphCase targetCase = MorphCase.Gen;
                                    if (caseName == "acc") targetCase = MorphCase.Acc;
                                    else if (caseName == "nom" || caseName == "raw") targetCase = MorphCase.Nom;
                                    foreach (var it in items)
                                    {
                                        string itRaw = it.Trim();
                                        if (string.IsNullOrEmpty(itRaw)) continue;
                                        string itCleanLead = StripInlineFormattingForLookup(itRaw);
                                        var measMatch = System.Text.RegularExpressions.Regex.Match(itCleanLead,
                                            @"^(?:(?<meas>(?:a\s+)?pinch of|(?:a\s+)?dash of|(?:a\s+)?smidgen of|(?:a\s+)?sprinkle of|(?:a\s+)?nip of|(?:a\s+)?noseful of|(?:a\s+)?(?:[a-zA-Z]+\s+)?dram of|\d+\s+drams? of|some|a|an)\s+)?(?<core>.+)$",
                                            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                        if (measMatch.Success && measMatch.Groups["meas"].Success && !string.IsNullOrEmpty(measMatch.Groups["meas"].Value))
                                        {
                                            string meas = measMatch.Groups["meas"].Value.Trim().ToLowerInvariant();
                                            string core = measMatch.Groups["core"].Value.Trim();
                                            if (meas == "a" || meas == "an")
                                            {
                                                transItems.Add(TranslateIngredientPhrase(core, targetCase));
                                                continue;
                                            }
                                            string trCore = TranslateIngredientPhrase(core, MorphCase.Gen);
                                            string measRu = "";
                                            if (meas.Contains("pinch of") || meas.Contains("sprinkle of")) measRu = (targetCase == MorphCase.Acc) ? "щепотку " : "щепотки ";
                                            else if (meas.Contains("dash of")) measRu = (targetCase == MorphCase.Acc) ? "каплю " : "капли ";
                                            else if (meas.Contains("smidgen of")) measRu = (targetCase == MorphCase.Acc) ? "чуточку " : "чуточки ";
                                            else if (meas.Contains("nip of")) measRu = "кусочек ";
                                            else if (meas.Contains("noseful of")) measRu = "горстку ";
                                            else if (meas == "a dram of" || meas == "dram of") measRu = "драм ";
                                            else if (meas.Contains("dram of") || meas.Contains("drams of"))
                                            {
                                                var matMatch = System.Text.RegularExpressions.Regex.Match(meas, @"^(?:(?<cnt>\d+)|(?:a\s+)?(?<mat>.+?))\s+drams?\s+of$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                                if (matMatch.Success && matMatch.Groups["cnt"].Success && !string.IsNullOrEmpty(matMatch.Groups["cnt"].Value))
                                                {
                                                    measRu = matMatch.Groups["cnt"].Value + " драм ";
                                                }
                                                else if (matMatch.Success && matMatch.Groups["mat"].Success)
                                                {
                                                    string matAdj = TranslateIngredientMaterialAdjective(matMatch.Groups["mat"].Value.Trim());
                                                    measRu = matAdj + " драм ";
                                                }
                                                else
                                                {
                                                    measRu = System.Text.RegularExpressions.Regex.Replace(meas, @"(\d+)\s+drams?\s+of", "$1 драм ");
                                                }
                                            }
                                            else if (meas.StartsWith("some")) measRu = "немного ";
                                            transItems.Add(measRu + trCore);
                                            continue;
                                        }
                                        string itTrim = System.Text.RegularExpressions.Regex.Replace(itCleanLead, @"^(?:a|an|the|some)\s+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                        transItems.Add(TranslateIngredientPhrase(itTrim, targetCase));
                                    }
                                    if (transItems.Count == 0) return val;
                                    if (transItems.Count == 1) return transItems[0];
                                    var headItems = new List<string>(transItems.Count - 1);
                                    for (int itemIdx = 0; itemIdx < transItems.Count - 1; itemIdx++)
                                    {
                                        headItems.Add(transItems[itemIdx]);
                                    }
                                    return string.Join(", ", headItems.ToArray()) + " и " + transItems[transItems.Count - 1];
                                }

                                if (!string.IsNullOrEmpty(caseName))

                                {

                                    if (caseName == "raw" || caseName == "asis" || caseName == "none")
                                    {
                                        return TranslateText(group.Value, true);
                                    }
                                    if (caseName == "translit")
                                    {
                                        return Transliterate(group.Value);
                                    }
                                    if (caseName == "dict")
                                    {
                                        return Translate(group.Value);
                                    }

                                    // Явная падежная аннотация в шаблоне: {name:gen}, {object:acc} и т.п.

                                    // Известные фракции — через рукописную таблицу падежей (faction_cases.json).

                                    // Ключ может быть захвачен без ведущего "the" (или наоборот с ним,

                                    // когда в faction_cases.json ключ без артикля) — пробуем оба варианта.

                                    // Прочие существительные — через морфологическое склонение по указанному падежу.

                                    string factionKeyTrim = group.Value.Trim();

                                    string factionKeyNoThe = factionKeyTrim.StartsWith("the ", StringComparison.OrdinalIgnoreCase)

                                        ? factionKeyTrim.Substring(4) : factionKeyTrim;

                                    if (factionCases.ContainsKey(factionKeyTrim) || factionCases.ContainsKey("The " + factionKeyTrim)

                                        || factionCases.ContainsKey(factionKeyNoThe) || factionCases.ContainsKey("The " + factionKeyNoThe))

                                    {

                                        return TranslateFactionCase(group.Value, caseName);

                                    }

                                    MorphCase explicitCase = ParseCaseName(caseName);

                                    string captureValue = group.Value;

                                    if (captureValue.StartsWith("The ", StringComparison.OrdinalIgnoreCase))

                                    {

                                        captureValue = captureValue.Substring(4);

                                    }

                                    string trExplicit = TranslateText(captureValue, true);

                                    try

                                    {

                                        trExplicit = MorphologyService.Decline(trExplicit, explicitCase);

                                    }

                                    catch (Exception ex)

                                    {

                                        LogError("[RussianLocalization] Explicit-case declension failed for '" + trExplicit + "': " + ex.Message);

                                    }

                                    return trExplicit;

                                }

                                else

                                {

                                    MorphCase inferredCase = InferCaseFromTemplate(template, name);

                                    string captureValue = group.Value;

                                    if (captureValue.StartsWith("The ", StringComparison.OrdinalIgnoreCase))

                                    {

                                        captureValue = captureValue.Substring(4);

                                    }

                                    string translated = TranslateText(captureValue, true);

                                    try

                                    {

                                        translated = MorphologyService.Decline(translated, inferredCase);

                                    }

                                    catch (Exception ex)

                                    {

                                        LogError("[RussianLocalization] Auto-declension failed for '" + translated + "': " + ex.Message);

                                    }

                                    return translated;

                                }

                            }

                            if (regex.GroupNumberFromName(name) >= 0)

                            {

                                return "";

                            }

                            return placeholderMatch.Value;

                        });



                        // Эвфония предлога с/со перед "втор-" («со второй роднёй», а не «с второй»).
                        result = System.Text.RegularExpressions.Regex.Replace(result, @"\b[сС] (?=[Вв]тор)",
                            m => char.IsUpper(m.Value[0]) ? "Со " : "со ");

                        if (result.Contains("  "))
                        {
                            while (result.Contains("  ")) result = result.Replace("  ", " ");
                        }

                        if (result.Contains("{{case:"))
                        {
                            try
                            {
                                result = MorphologyService.ApplyMorphMarkers(result);
                            }
                            catch { }
                        }

                        success = true;
                        if (!string.IsNullOrEmpty(logPrefix) && result.StartsWith(logPrefix))
                            return restoreColor + result;
                        return logPrefix + restoreColor + result;

                    }

                }

            }



            return text;
        }

        private static string StripInlineFormattingForLookup(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            string r = StripAmpColorCodes(s);
            if (r.IndexOf('<') >= 0) r = ColorTagRegex.Replace(r, "");
            if (r.IndexOf("{{") >= 0) r = System.Text.RegularExpressions.Regex.Replace(r, @"\{\{[A-Za-z0-9_&| -]+\|", "");
            if (r.IndexOf("}}") >= 0) r = r.Replace("}}", "");
            while (r.Contains("  ")) r = r.Replace("  ", " ");
            return r.Trim();
        }

        private static string TranslateIngredientMaterialAdjective(string mat)
        {
            if (string.IsNullOrEmpty(mat)) return mat;
            switch (mat.Trim().ToLowerInvariant())
            {
                case "palladium": return "палладиевый";
                case "iron": return "железный";
                case "bronze": return "бронзовый";
                case "steel": return "стальной";
                case "carbide": return "карбидный";
                case "fullerite": return "фуллеритовый";
                case "crysteel": return "кристаллостальной";
                case "zetachrome": return "зетахромный";
                case "glass": return "стеклянный";
                case "gold": return "золотой";
                case "silver": return "серебряный";
                case "copper": return "медный";
                case "brass": return "латунный";
                case "clay": return "глиняный";
                case "stone": return "каменный";
                case "wooden":
                case "wood": return "деревянный";
                case "leather": return "кожаный";
                case "plastic": return "пластиковый";
                case "amber": return "янтарный";
                case "obsidian": return "обсидиановый";
                default:
                    string trMat = TranslateText(mat, true);
                    if (ContainsCyrillic(trMat))
                        return MorphologyService.ForceDeclineAdjective(trMat, MorphGender.Masc, MorphCase.Nom, MorphNumber.Singular);
                    return trMat;
            }
        }

        private static string TranslateIngredientPhrase(string rawPhrase, MorphCase targetCase)
        {
            if (string.IsNullOrWhiteSpace(rawPhrase)) return rawPhrase;
            string clean = StripInlineFormattingForLookup(rawPhrase);
            if (string.IsNullOrEmpty(clean)) return rawPhrase;

            bool hasLatin = System.Text.RegularExpressions.Regex.IsMatch(clean, @"[a-zA-Z]");
            string tr = hasLatin ? TranslateText(clean, true) : clean;

            if (System.Text.RegularExpressions.Regex.IsMatch(tr, @"[a-zA-Z]"))
            {
                string[] words = clean.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 1)
                {
                    for (int splitIdx = 1; splitIdx < words.Length; splitIdx++)
                    {
                        string tail = string.Join(" ", words, splitIdx, words.Length - splitIdx);
                        string trTail = TranslateText(tail, true);
                        if (ContainsCyrillic(trTail) && !System.Text.RegularExpressions.Regex.IsMatch(trTail, @"[a-zA-Z]"))
                        {
                            string head = string.Join(" ", words, 0, splitIdx);
                            string trHead = TranslateText(head, true);
                            if (!ContainsCyrillic(trHead)) trHead = TranslateRecordFinalName(head);
                            if (ContainsCyrillic(trHead))
                            {
                                string tailHeadWord = trTail.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)[0];
                                MorphGender tailGender = MorphologyService.DetectGenderForWord(tailHeadWord);
                                string[] adjTokens = trHead.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                                for (int ai = 0; ai < adjTokens.Length; ai++)
                                {
                                    adjTokens[ai] = MorphologyService.ForceDeclineAdjective(adjTokens[ai], tailGender, MorphCase.Nom, MorphNumber.Singular);
                                }
                                tr = string.Join(" ", adjTokens) + " " + trTail;
                            }
                            else
                            {
                                tr = trHead + " " + trTail;
                            }
                            break;
                        }
                    }
                }
            }

            if (!ContainsCyrillic(tr))
            {
                tr = TranslateRecordFinalName(clean);
            }

            if (ContainsCyrillic(tr) && !System.Text.RegularExpressions.Regex.IsMatch(tr, @"[a-zA-Z]"))
            {
                tr = MorphologyService.Decline(tr, targetCase);
            }
            return tr;
        }// Быстрая проверка имён клавиш через HashSet — избегаем повторных сравнений строк.

        private static readonly HashSet<string> KeyNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)

        {

            "space", "enter", "esc", "escape", "tab", "backspace", "insert", "delete",

            "home", "end", "pgup", "pgdn", "pageup", "pagedown"

        };



        // 2026-07-22: содержимое {{hotkey|X}} — это ФИЗИЧЕСКАЯ клавиша; переводить её нельзя

        // ("PgDown"->"СтрВниз", "Num 7"->"Номер 7", "arrows"->"стрелы"). Гард срабатывает ТОЛЬКО

        // когда ВСЯ строка целиком — имя клавиши (после снятия обёртки hotkey). Поэтому "arrows"

        // как снаряды внутри предложения не затрагиваются (там не вся строка). end/delete исключены:

        // пересекаются с действиями меню ([End] диалога, кнопка delete -> KeyNameCommandOverrides).

        private static bool IsHotkeyLiteralKey(string s)

        {

            if (string.IsNullOrEmpty(s)) return false;

            string lower = s.ToLowerInvariant();

            if (lower == "end" || lower == "delete") return false;

            if (KeyNameSet.Contains(lower)) return true;

            if (lower == "pgup" || lower == "pgdown" || lower == "pageup" || lower == "pagedown") return true;

            if (lower == "arrows" || lower == "arrow keys" || lower == "numpad") return true;

            if (lower.Length > 4 && lower.StartsWith("num ")) return true;

            if (lower.Length >= 2 && lower[0] == 'f' && char.IsDigit(lower[1]))

            {

                int fVal;

                if (int.TryParse(lower.Substring(1), out fVal) && fVal >= 1 && fVal <= 12) return true;

            }

            return false;

        }



        private static bool IsKeyName(string text)

        {

            if (string.IsNullOrEmpty(text)) return false;

            // Кэшируем lowercase-нормализованную строку, чтобы не делать ToLower несколько раз в горячих путях.

            string s = text.Length <= 3 && text[0] == 'f' ? text : text.ToLowerInvariant();

            if (KeyNameSet.Contains(s)) return true;

            if (s.Length > 4 && (s.StartsWith("num ") || s.StartsWith("numpad"))) return true;

            return false;

        }



        private static bool IsKeyNameEx(string word)

        {

            if (string.IsNullOrEmpty(word)) return false;

            string lower = word.ToLowerInvariant();

            if (lower == "end") return false; // Exclude "end" action

            if (KeyNameSet.Contains(lower)) return true;

            if (lower == "ctrl" || lower == "control" || lower == "alt" || lower == "shift" ||

                lower == "up" || lower == "down" || lower == "left" || lower == "right" ||

                lower == "page up" || lower == "page down" || lower == "pgup" || lower == "pgdn") return true;

            if (lower.Length > 4 && (lower.StartsWith("num ") || lower.StartsWith("numpad"))) return true;

            if (lower.Length == 1) return true; // Single char key indicators / hotkeys

            if (lower.Length >= 2 && lower[0] == 'f' && char.IsDigit(lower[1]))

            {

                int fVal;

                if (int.TryParse(lower.Substring(1), out fVal) && fVal >= 1 && fVal <= 12) return true;

            }

            return false;

        }



        private static bool IsKeyInBrackets(string text)

        {

            if (string.IsNullOrEmpty(text)) return false;

            // Check if it's bracketed (even with color markup like <color...>[</color>...<color...>]</color>)

            if (text.Contains("[") && text.Contains("]"))

            {

                string prefix, core, suffix;

                ExtractCoreText(text, out prefix, out core, out suffix);

                

                string cleaned = core.Trim();

                if (cleaned.StartsWith("[") && cleaned.EndsWith("]"))

                {

                    cleaned = cleaned.Substring(1, cleaned.Length - 2).Trim();

                }

                

                // Strip Qud custom markup like {{W|Delete}} -> Delete

                cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\{\{[^|]+\|", "");

                cleaned = cleaned.Replace("}}", "").Trim();

                

                return IsKeyNameEx(cleaned);

            }

            return false;

        }



        // FIX C1 (2026-07-20): кнопки-команды, совпадающие с именами клавиш.

        // В попапе управления сейвами кнопка "delete" — ОТОБРАЖАЕМЫЙ текст

        // (проверено по метаданным Assembly-CSharp.dll: Popup.PickOption/

        // ShowOptionList в билде 2.0.211.50 возвращают int-индекс, строковых

        // Commands-параметров нет вообще, Hotkeys — IReadOnlyList<char>),

        // поэтому её можно и нужно переводить, но KeyNameSet защищает "delete"

        // как имя клавиши, и перевод не срабатывал. Белый список: переводим

        // только эти слова и только при наличии точной записи в основном

        // словаре. Защита букв в скобках ([Delete] — IsKeyInBrackets/IsHotkey)

        // и hold-confirm клавиш "QUIT"/"DELETE" (регистрозависимые проверки

        // в TranslateInternalClean/TranslateText) НЕ затрагивается.

        private static readonly HashSet<string> KeyNameCommandOverrides = new HashSet<string>(StringComparer.OrdinalIgnoreCase)

        {

            "delete"

        };



        private static bool TryTranslateKeyNameCommand(string text, out string result)

        {

            result = null;

            if (string.IsNullOrEmpty(text)) return false;

            string trimmed = text.Trim();

            if (!KeyNameCommandOverrides.Contains(trimmed)) return false;

            string exact;

            if (!staticDictionary.TryGetValue(trimmed, out exact)) return false;

            if (string.IsNullOrEmpty(exact) || exact == trimmed) return false;

            // Сохраняем ведущие/ведомые пробелы (игра использует их как паддинг кнопок).

            int lead = 0;

            while (lead < text.Length && char.IsWhiteSpace(text[lead])) lead++;

            int trail = 0;

            while (trail < text.Length - lead && char.IsWhiteSpace(text[text.Length - 1 - trail])) trail++;

            result = text.Substring(0, lead) + exact + text.Substring(text.Length - trail);

            return true;

        }



        // FIX C2 (2026-07-20): защита буквы хоткея в начале строки.

        // "[f] fire" -> "[f] огонь", а НЕ "[ф] огонь": физическая клавиша не

        // меняется, транслитерация буквы в квадратных скобках путает игрока.

        // Если перевод (из словаря или собранный процедурно) начинается с

        // одиночной буквы в скобках, отличной от исходной (в т.ч. кириллической)

        // — восстанавливаем исходную букву. Двойные скобки "[[x]]" (книжная

        // разметка) не матчатся regex'ом и не затрагиваются.

        private static readonly System.Text.RegularExpressions.Regex LeadingHotkeyRegex =

            new System.Text.RegularExpressions.Regex(@"^\[(?<k>[A-Za-z])\]", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex LeadingHotkeyAnyRegex =

            new System.Text.RegularExpressions.Regex(@"^\[.\]", System.Text.RegularExpressions.RegexOptions.Compiled);



        private static string PreserveLeadingHotkey(string source, string translated)

        {

            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(translated)) return translated;

            var mSrc = LeadingHotkeyRegex.Match(source);

            if (!mSrc.Success) return translated;

            string srcKey = mSrc.Groups["k"].Value;

            var mDst = LeadingHotkeyRegex.Match(translated);

            if (mDst.Success && mDst.Groups["k"].Value == srcKey) return translated;

            var mDstAny = LeadingHotkeyAnyRegex.Match(translated);

            if (mDstAny.Success)

                return "[" + srcKey + "]" + translated.Substring(mDstAny.Length);

            return translated;

        }



        // === 2026-07-23 (Guard D — хоткеи не переводятся НИГДЕ в строке) ===

        // Кейсы из логов 20-23.07: "Ctesiphus [N]" -> "Ктесиф [Н]" (транслитерация

        // одиночной буквы в середине строки), "{{W|[space]}}" -> "{{W|[пробел]}}",

        // "{{hotkey|Space}}" -> "{{hotkey|Пробел}}" (испорченные значения лежат в

        // dictionary.json и возвращаются целиковым совпадением в обход всех гардов).

        // PreserveLeadingHotkey закрывал только [x] В НАЧАЛЕ строки; этот валидатор —

        // финальная сверка хоткей-токенов источника с результатом для всей строки.

        // Принцип: физическая клавиша при переводе не меняется. Мутировавший токен

        // восстанавливаем ТОЛЬКО когда это однозначно безопасно (см. правила ниже).

        private static readonly System.Text.RegularExpressions.Regex HotkeyTokenRegex =

            new System.Text.RegularExpressions.Regex(@"\{\{hotkey\|(?<k>[^{}]*)\}\}", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex WBracketTokenRegex =

            new System.Text.RegularExpressions.Regex(@"\{\{[Ww]\|\[(?<k>[^\]]+)\]\}\}", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex LatinSingleBracketRegex =

            new System.Text.RegularExpressions.Regex(@"\[(?<k>[A-Za-z])\]", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex CyrillicSingleBracketRegex =

            new System.Text.RegularExpressions.Regex(@"\[(?<k>[А-Яа-яЁё])\]", System.Text.RegularExpressions.RegexOptions.Compiled);



        // Содержимое скобок — физическая клавиша (одиночная буква или имя клавиши).

        // "[Unlearned]" и прочие текстовые метки сюда НЕ попадают — их перевод разрешён.

        private static bool IsProtectedBracketKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            string t = key.Trim();
            if (t.Length == 1 && char.IsLetter(t[0])) return true;
            if (KeyNameSet.Contains(t)) return true;
            if (IsHotkeyLiteralKey(t)) return true; // pgup/pgdown/arrows/f1-f12/num N
            return false;
        }



        // Обратная транслитерация одиночных букв (зеркало таблицы Transliterate(),

        // только однобуквенные соответствия). Нужна, чтобы отличить порчу хоткея

        // ([N]->[Н] транслитерацией) от осознанного перевода направления ([N]->[С]).

        private static char MapCyrillicTranslitBack(char c)

        {

            switch (c)

            {

                case 'а': return 'a'; case 'А': return 'A';

                case 'б': return 'b'; case 'Б': return 'B';

                case 'в': return 'v'; case 'В': return 'V';

                case 'г': return 'g'; case 'Г': return 'G';

                case 'д': return 'd'; case 'Д': return 'D';

                case 'е': return 'e'; case 'Е': return 'E';

                case 'з': return 'z'; case 'З': return 'Z';

                case 'и': return 'i'; case 'И': return 'I';

                case 'к': return 'k'; case 'К': return 'K';

                case 'л': return 'l'; case 'Л': return 'L';

                case 'м': return 'm'; case 'М': return 'M';

                case 'н': return 'n'; case 'Н': return 'N';

                case 'о': return 'o'; case 'О': return 'O';

                case 'п': return 'p'; case 'П': return 'P';

                case 'р': return 'r'; case 'Р': return 'R';

                case 'с': return 's'; case 'С': return 'S';

                case 'т': return 't'; case 'Т': return 'T';

                case 'у': return 'u'; case 'У': return 'U';

                case 'ф': return 'f'; case 'Ф': return 'F';

                case 'ы': return 'y'; case 'Ы': return 'Y';

                default: return '\0';

            }

        }



        // Токен считается уцелевшим, если он (или его регистровый вариант для

        // одиночной буквы: [w] -> [W] — та же клавиша) есть в результате.

        private static bool HotkeyTokenSurvives(string result, string token, string key)

        {

            if (result.Contains(token)) return true;

            if (!string.IsNullOrEmpty(key) && key.Length == 1 && char.IsLetter(key[0]))
            {
                char swapped = char.IsUpper(key[0]) ? char.ToLowerInvariant(key[0]) : char.ToUpperInvariant(key[0]);
                if (result.Contains(token.Replace("[" + key + "]", "[" + swapped + "]"))) return true;
                if (result.Contains(token.Replace("|" + key + "}}", "|" + swapped + "}}"))) return true;
            }

            if (!string.IsNullOrEmpty(key) && key.Equals("arrows", StringComparison.OrdinalIgnoreCase))
            {
                if (result.Contains("[стрелки]") || result.Contains("[Стрелки]")) return true;
            }

            return false;

        }



        // Попарное восстановление токенов одного типа ({{hotkey|X}} или {{W|[X]}}).

        // Восстанавливаем только когда число мутировавших спанов в результате РАВНО

        // числу потерянных токенов источника — иначе не угадываем и ничего не трогаем.

        private static string RestoreMissingHotkeyTokens(string source, string result,

            System.Text.RegularExpressions.Regex tokenRegex,

            System.Predicate<System.Text.RegularExpressions.Match> protect)

        {

            var srcTokens = new List<System.Tuple<string, string>>(); // (полный токен, ключ)

            foreach (System.Text.RegularExpressions.Match m in tokenRegex.Matches(source))

            {

                if (protect != null && !protect(m)) continue;

                srcTokens.Add(System.Tuple.Create(m.Value, m.Groups["k"].Value));

            }

            if (srcTokens.Count == 0) return result;

            var srcSet = new HashSet<string>(System.StringComparer.Ordinal);

            foreach (var t in srcTokens) srcSet.Add(t.Item1);

            var missing = new List<System.Tuple<string, string>>();

            foreach (var t in srcTokens)

            {

                if (HotkeyTokenSurvives(result, t.Item1, t.Item2)) continue;

                bool already = false;

                foreach (var x in missing) if (x.Item1 == t.Item1) { already = true; break; }

                if (!already) missing.Add(t);

            }

            if (missing.Count == 0) return result;

            var mutated = new List<System.Text.RegularExpressions.Match>();

            foreach (System.Text.RegularExpressions.Match m in tokenRegex.Matches(result))

            {

                if (!srcSet.Contains(m.Value)) mutated.Add(m);

            }

            if (mutated.Count != missing.Count) return result; // счётчики не сошлись — безопасный выход

            // Заменяем с КОНЦА строки, чтобы индексы ранних совпадений оставались валидны.

            for (int i = missing.Count - 1; i >= 0; i--)

            {

                var mm = mutated[i];

                result = result.Substring(0, mm.Index) + missing[i].Item1 + result.Substring(mm.Index + mm.Length);

            }

            return result;

        }



        private static string PreserveHotkeyTokens(string source, string translated)

        {

            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(translated)) return translated;

            if (source == translated) return translated;

            string result = translated;



            // A. {{hotkey|X}} — кроме «хоткей-в-слове» (одиночная буква, слитная со

            // словом: "{{hotkey|t}}arget" — движок штатно сливает букву со словом).

            result = RestoreMissingHotkeyTokens(source, result, HotkeyTokenRegex, m =>

            {

                string k = m.Groups["k"].Value;

                if (k.Length == 0) return false;

                if (k.Length == 1)

                {

                    int next = m.Index + m.Length;

                    if (next < source.Length && char.IsLetter(source[next])) return false;

                }

                return true;

            });



            // B. {{W|[X]}} / {{w|[X]}} с клавишным содержимым. Пропускаем тип целиком,

            // если в результате есть =commandKey: — это осознанная подстановка клавиши

            // команды ("{{W|[y]}} {{y|Yes}}" -> "{{W|[=commandKey:Accept=]}} {{y|Да}}").

            if (result.IndexOf("=commandKey:", System.StringComparison.Ordinal) < 0)

            {

                result = RestoreMissingHotkeyTokens(source, result, WBracketTokenRegex,

                    m => IsProtectedBracketKey(m.Groups["k"].Value));

            }



            // C. Одиночная [x] в любом месте строки: восстанавливаем точечно, только

            // если в результате нашлась кириллическая [буква], которая является

            // транслитерацией или раскладкой именно этой буквы ([N]->[Н], [f]->[ф],

            // [r]->[к]). Осознанный перевод направлений ([N]->[С], [W]->[З]) НЕ трогаем.

            var srcLatin = new List<System.Tuple<string, char>>();

            foreach (System.Text.RegularExpressions.Match m in LatinSingleBracketRegex.Matches(source))

            {

                // буквы внутри {{W|[x]}} / {{w|[x]}} — это тип B выше, здесь пропускаем

                int st = m.Index - 4;

                if (st >= 0 && (source.Substring(st, 4) == "{{W|" || source.Substring(st, 4) == "{{w|")) continue;

                srcLatin.Add(System.Tuple.Create(m.Value, m.Groups["k"].Value[0]));

            }

            foreach (var t in srcLatin)

            {

                if (HotkeyTokenSurvives(result, t.Item1, t.Item2.ToString())) continue;

                foreach (System.Text.RegularExpressions.Match mc in CyrillicSingleBracketRegex.Matches(result))

                {

                    char cyr = mc.Groups["k"].Value[0];

                    char back = MapCyrillicTranslitBack(cyr);

                    bool isMutation =

                        (back != '\0' && char.ToLowerInvariant(back) == char.ToLowerInvariant(t.Item2)) ||

                        char.ToLowerInvariant(MapCyrillicCharToEnglish(cyr)) == char.ToLowerInvariant(t.Item2);

                    if (isMutation)

                    {

                        result = result.Substring(0, mc.Index) + t.Item1 + result.Substring(mc.Index + mc.Length);

                        break;

                    }

                }

            }



            // D. 2026-08-03: форма "[{{W|X}}]" — скобка СНАРУЖИ разметки. Тип B ловит обратный

            // порядок "{{W|[X]}}", тип C такие буквы пропускает как «внутри разметки», и в щель

            // между ними уезжали клавиши меню: лог 03.08 дал "Ежедневно [Д]" вместо [D],

            // "Учебное пособие [Е]" вместо [E], "Классический [А]" вместо [A]. Игрок видит

            // букву, которой нет на клавише. Сопоставление позиционное: i-я такая скобка

            // источника соответствует i-й в результате.

            if (source.IndexOf("[{{", System.StringComparison.Ordinal) >= 0)

            {

                var srcKeys = new List<string>();

                foreach (System.Text.RegularExpressions.Match m in MarkedBracketKeyRegex.Matches(source))

                {

                    string k = m.Groups["k"].Value;

                    if (k.Length == 1 && ((k[0] >= 'a' && k[0] <= 'z') || (k[0] >= 'A' && k[0] <= 'Z'))) srcKeys.Add(k);

                    else srcKeys.Add(null);

                }

                if (srcKeys.Count > 0)

                {

                    int idx = 0;

                    result = MarkedBracketKeyRegex.Replace(result, m =>

                    {

                        string lat = idx < srcKeys.Count ? srcKeys[idx] : null;

                        idx++;

                        if (lat == null) return m.Value;

                        string cur = m.Groups["k"].Value;
                        if (cur == lat) return m.Value;
                        if (!ContainsCyrillic(cur)) return m.Value;
                        return m.Value.Replace("|" + cur + "}}", "|" + lat + "}}");

                    });

                }

            }

            return result;

        }



        // "[{{W|A}}]" — клавиша, обёрнутая разметкой цвета, скобка снаружи.

        private static readonly System.Text.RegularExpressions.Regex MarkedBracketKeyRegex =

            new System.Text.RegularExpressions.Regex(@"\[\{\{[A-Za-z&]+\|(?<k>[^}\]]{1,2})\}\}\]",

                System.Text.RegularExpressions.RegexOptions.Compiled);





        // 2026-07-06 (v20 — ВОЗМОЖНАЯ НАСТОЯЩАЯ ПРИЧИНА): TranslateInternal() вызывает сам себя

        // (через TranslateInternalClean) БЕЗ КАКОГО-ЛИБО лимита глубины сразу в 4 местах: разбор

        // одного цветового тега вокруг всей строки, перевод по абзацам, перевод по строкам при

        // переносах, и цикл по всем цветовым блокам (ColorBlockRegex). В отличие от TranslateMarkup

        // (MaxMarkupDepth=48) и Description_Patches (MaxDescriptionRecursionDepth=24), эта рекурсия

        // никогда не была защищена. Список предметов в торговле с несколькими цветовыми тегами

        // (качество, цена и т.д.) — ровно то, что могло дать существенную глубину именно тут.

        private const int MaxTranslateInternalDepth = 24;



        // Порог "огромного текста" в TranslateInternalClean (см. там же).

        private const int OversizeThreshold = 3000;

        [ThreadStatic]

        private static int _translateInternalDepth;

        public static string TranslateInternal(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;

            string cached;

            if (translationCache.TryGetValue(text, out cached))

            {

                string cachedWithVersionBanner = EnsureVersionBannerAttribution(cached);

                if (!object.ReferenceEquals(cachedWithVersionBanner, cached))

                    translationCache[text] = cachedWithVersionBanner;

                return cachedWithVersionBanner;

            }

            if (_translateInternalDepth >= MaxTranslateInternalDepth) return text;

            _translateInternalDepth++;

            try

            {

                string translated = TranslateInternalBody(text);

                translated = EnsureVersionBannerAttribution(translated);

                if (translated != null)

                {

                    translationCache[text] = translated;

                }

                return translated;

            }

            finally

            {

                _translateInternalDepth--;

            }

        }



        // Runtime guard for the game version banner. In the current UI the version and
        // build can arrive as separate strings, so a dictionary entry for the complete
        // multi-line block is not guaranteed to run. Keep the credit visible whenever
        // the translated version line is rendered, while preserving an existing credit.
        private static string VersionBannerCredit
        {
            get
            {
                try
                {
                    var v = UpdateService.GetCurrentInstalledVersion();
                    if (v != null) return "Перевод v" + v.Major + "." + v.Minor + "." + v.Build + " by memasevich";
                }
                catch { }
                return "Перевод v1.0.9 by memasevich";
            }
        }

        // A handful of known widget payloads contain mixed Qud and Unity
        // markup. Their exact entries must win before the generic markup parser.
        private static bool TryTranslateKnownRichWidget(string text, out string result)
        {
            result = null;
            if (string.IsNullOrEmpty(text)) return false;
            if (text.IndexOf("ACTIVE EFFECTS:", StringComparison.Ordinal) < 0
                && !(text.StartsWith("<color=", StringComparison.Ordinal)
                     && text.IndexOf("сохранение:", StringComparison.Ordinal) >= 0)
                && !(text.StartsWith("The luster of the azure edge ", StringComparison.Ordinal)
                     || text.StartsWith("Bell bronze is shaped to a point ", StringComparison.Ordinal))
                && !(text.StartsWith("<color=", StringComparison.Ordinal)
                     && text.IndexOf("Physical features:", StringComparison.Ordinal) >= 0
                     && text.IndexOf("Equipped:", StringComparison.Ordinal) >= 0))
                return false;
            return staticDictionary.TryGetValue(text, out result)
                && !string.IsNullOrEmpty(result)
                && ContainsCyrillic(result);
        }

        private const string VersionBannerMarker = "Версия игры";

        private static string EnsureVersionBannerAttribution(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (text.IndexOf("by memasevich", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return System.Text.RegularExpressions.Regex.Replace(
                    text,
                    @"Перевод(?:ов)?\s+v\d+\.\d+(?:\.\d+)?(?:\.\d+)?\s+by\s+memasevich",
                    VersionBannerCredit,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }

            int markerIndex = text.IndexOf(VersionBannerMarker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0) return text;

            int markerEnd = markerIndex + VersionBannerMarker.Length;
            int lineBreak = text.IndexOf('\n', markerEnd);
            if (lineBreak >= 0)
            {
                // Insert before the existing LF. This also works when Unity wraps the
                // version/build lines in color tags or sends the following line separately.
                return text.Insert(lineBreak, "\n" + VersionBannerCredit);
            }

            return text + "\n" + VersionBannerCredit;
        }



        public static string TranslateInternalBody(string text)

        {

            string originalText = text;

            // Предварительно схлопываем посимвольные цветовые блоки английских слов,

            // чтобы словарь мог перевести цельное слово вместо отдельных букв.

            text = CompactColorFragments(text);



            // Восстановление битых кавычек из-за кодировок консоли (классический экран рисует
            // кавычку по младшему байту кода: « -> ½, » -> ╗; строки из сейва/журнала могут
            // вернуться в переводчик уже искажёнными).
            // Восстанавливаем в ASCII-кавычку, а не в «ёлочки» — все словари
            // переведены на ASCII, и «ёлочки» в выводе снова сломались бы в классике.
            text = text.Replace('½', '"').Replace('╗', '"');





            // Защита горячих клавиш и системных имен

            string sn = text.Trim().ToLower();

            if (sn.Length == 1 && ((sn[0] >= 'a' && sn[0] <= 'z') || (sn[0] >= '0' && sn[0] <= '9')))

            {

                return text; // Не переводим одиночные буквы/цифры (хоткеи)

            }

            if (IsKeyName(sn) || IsKeyInBrackets(text))

            {

                // FIX C1 (2026-07-20): кнопки-команды из белого списка (delete)

                // переводим по словарю; остальные имена клавиш не трогаем.

                string keyCommandTr;

                if (TryTranslateKeyNameCommand(text, out keyCommandTr)) return keyCommandTr;

                return text; // Не переводим системные имена клавиш

            }



            // Очищаем \r для предотвращения поломки ключей при переносах строк в Windows

            text = text.Replace("\r", "");



            // Обработка цветовых префиксов Caves of Qud: &K, &C, &Y, &y, &g, &r, &W, &B, &R, &M и т.д.

            string colorPrefix = "";

            if (text.Length >= 2 && text[0] == '&' && char.IsLetter(text[1]))

            {

                colorPrefix = text.Substring(0, 2);

                text = text.Substring(2);

            }



            // Рекурсивный сбор и очистка unmatched ведущих/ведомых тегов цвета

            List<string> leadTags = new List<string>();

            List<string> trailTags = new List<string>();

            bool changed = true;



            while (changed)

            {

                changed = false;

                if (text.StartsWith("</color>"))

                {

                    leadTags.Add("</color>");

                    text = text.Substring(8);

                    changed = true;

                }

                else if (text.StartsWith("<color="))

                {

                    int gt = text.IndexOf('>');

                    if (gt > 0)

                    {

                        string tag = text.Substring(0, gt + 1);

                        if (!text.Substring(gt + 1).Contains("</color>"))

                        {

                            leadTags.Add(tag);

                            text = text.Substring(gt + 1);

                            changed = true;

                        }

                    }

                }



                if (text.EndsWith("</color>"))

                {

                    if (!text.Substring(0, text.Length - 8).Contains("<color="))

                    {

                        trailTags.Insert(0, "</color>");

                        text = text.Substring(0, text.Length - 8);

                        changed = true;

                    }

                }

                else if (text.EndsWith(">"))

                {

                    int lt = text.LastIndexOf("<color=");

                    if (lt >= 0)

                    {

                        string tag = text.Substring(lt);

                        if (tag.StartsWith("<color=") && tag.EndsWith(">"))

                        {

                            if (!text.Substring(0, lt).Contains("</color>"))

                            {

                                trailTags.Insert(0, tag);

                                text = text.Substring(0, lt);

                                changed = true;

                            }

                        }

                    }

                }

            }



            string result = TranslateInternalClean(text);



            if (leadTags.Count > 0) result = string.Join("", leadTags) + result;

            if (trailTags.Count > 0) result = result + string.Join("", trailTags);



            // Возвращаем цветовой префикс

            if (!string.IsNullOrEmpty(colorPrefix))

            {

                result = colorPrefix + result;

            }



            if (result != null)

            {

                translationCache[originalText] = result;

            }

            return result;

        }



        public static string TranslateInternalClean(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;



            bool success = false;



            // Защита горячих клавиш и системных имен

            string sn = text.Trim().ToLower();

            if (sn.Length == 1 && ((sn[0] >= 'a' && sn[0] <= 'z') || (sn[0] >= '0' && sn[0] <= '9')))

            {

                return text; // Не переводим одиночные буквы/цифры (хоткеи)

            }

            if (IsKeyName(sn) || IsKeyInBrackets(text))

            {

                // FIX C1 (2026-07-20): кнопки-команды из белого списка (delete)

                // переводим по словарю; остальные имена клавиш не трогаем.

                string keyCommandTr;

                if (TryTranslateKeyNameCommand(text, out keyCommandTr)) return keyCommandTr;

                return text; // Не переводим системные имена клавиш

            }



            // Очищаем \r для предотвращения поломки ключей при переносах строк в Windows

            text = text.Replace("\r", "");



            // Обработка цветовых префиксов Caves of Qud: &K, &C, &Y, &y, &g, &r, &W, &B, &R, &M и т.д.

            // Извлекаем префикс, переводим текст, возвращаем префикс обратно.

            string colorPrefix = "";

            if (text.Length >= 2 && text[0] == '&' && char.IsLetter(text[1]))

            {

                colorPrefix = text.Substring(0, 2);

                text = text.Substring(2);

            }



            string earlyTrimmed = text.Replace('\u00A0', ' ')

                                      .Replace('\u2007', ' ')

                                      .Replace('\u200B', ' ')

                                      .Replace('\u202F', ' ')

                                      .Trim();



            // Case-sensitive check for uppercase confirmation keys only.

            if (earlyTrimmed == "QUIT" || earlyTrimmed == "ABANDON" || earlyTrimmed == "RETIRE" || earlyTrimmed == "ABANDONED" || earlyTrimmed == "DELETE" ||

                earlyTrimmed == "Q U I T" || earlyTrimmed == "A B A N D O N" || earlyTrimmed == "R E T I R E" || earlyTrimmed == "A B A N D O N E D" || earlyTrimmed == "D E L E T E")

            {

                return text;

            }



            if (!string.IsNullOrEmpty(earlyTrimmed))

            {

                string earlyExactMatch;

                if (staticDictionary.TryGetValue(earlyTrimmed, out earlyExactMatch))
                {
                    int startSpaces = 0;
                    while (startSpaces < text.Length && char.IsWhiteSpace(text[startSpaces])) startSpaces++;

                    int endSpaces = 0;
                    while (endSpaces < text.Length && char.IsWhiteSpace(text[text.Length - 1 - endSpaces])) endSpaces++;

                    string prefix = text.Substring(0, startSpaces);
                    string suffix = text.Substring(text.Length - endSpaces);

                    string result = colorPrefix + prefix + earlyExactMatch + suffix;
                    translationCache[text] = result;
                    return result;
                }

                string snEarly = SuperNormalize(earlyTrimmed);
                string origKeyEarly;
                if (normalizedKeyDictionary.TryGetValue(snEarly, out origKeyEarly))
                {
                    if (staticDictionary.TryGetValue(origKeyEarly, out earlyExactMatch))
                    {
                        int startSpaces = 0;
                        while (startSpaces < text.Length && char.IsWhiteSpace(text[startSpaces])) startSpaces++;

                        int endSpaces = 0;
                        while (endSpaces < text.Length && char.IsWhiteSpace(text[text.Length - 1 - endSpaces])) endSpaces++;

                        string prefix = text.Substring(0, startSpaces);
                        string suffix = text.Substring(text.Length - endSpaces);

                        string restoredExact = RestoreStrippedPunctuation(earlyTrimmed, origKeyEarly, earlyExactMatch);
                        string result = colorPrefix + prefix + restoredExact + suffix;
                        translationCache[text] = result;
                        return result;
                    }
                }
            }



            // БЫСТРЫЙ ВЫХОД ДЛЯ ОГРОМНЫХ ТЕКСТОВ:

            // Если строка > 3000 символов (справка, титры) и её нет в словаре/кэше,

            // мы не пускаем её в тяжёлую пословную обработку, чтобы не вешать игру.

            if (text.Length > OversizeThreshold)

            {

                string earlyCached;

                if (translationCache.TryGetValue(text, out earlyCached)) return earlyCached;



                string earlyExact;

                string cleanL = text.Trim();

                if (staticDictionary.TryGetValue(cleanL, out earlyExact)) return earlyExact;



                string earlySn = SuperNormalize(cleanL);

                string origKey;

                if (normalizedKeyDictionary.TryGetValue(earlySn, out origKey))

                {

                    if (staticDictionary.TryGetValue(origKey, out earlyExact)) return earlyExact;

                }



                // 2026-07-28: ПОПЫТКА пускать длинные многострочные тексты на разбиение по

                // абзацам/строкам ОТКАЧЕНА — она вешала игру при открытии справки. Разбиение

                // само по себе дешёвое, но каждая из ~200 строк Credits уходила в полную

                // пословную обработку (в т.ч. прогон по всему patternDictionary), и всё это

                // синхронно на одном кадре. Длинные страницы справки переводим только

                // целостраничным точным ключом — он проверяется выше и стоит один поиск в хеше.



                // Не нашли - возвращаем оригинал, кэшируем "неудачу"

                translationCache[text] = text;

                return text;

            }



            // Если вся строка обернута в один цветовой тег, сначала снимаем его и переводим содержимое

            var wrapperMatch = ColorWrapperRegex.Match(text);

            if (wrapperMatch.Success && !wrapperMatch.Groups["content"].Value.Contains("</color>"))

            {

                return wrapperMatch.Groups["pref"].Value + TranslateInternal(wrapperMatch.Groups["content"].Value) + wrapperMatch.Groups["suff"].Value;

            }



            // То же самое для новой разметки {{y|...}}. Popup-окна приходят обёрнутыми целиком,

            // и без снятия обёртки не срабатывает ни точный ключ, ни один паттерн с "^":

            // в логе 04.08 "&yYou can't remove your quills..." переводится, а тот же текст

            // в виде "{{y|&yYou can't remove your quills...}}" возвращается как есть.

            string qudTag, qudContent;

            if (TryUnwrapQudMarkup(text, out qudTag, out qudContent))

            {

                return "{{" + qudTag + "|" + TranslateInternal(qudContent) + "}}";

            }

            if (!text.Contains('\n'))
            {
                var popupOptMatch = PopupOptionPattern.Match(text);
                if (popupOptMatch.Success && popupOptMatch.Groups["bracket"].Success && popupOptMatch.Groups["k"].Success)
                {
                    string keyStr = popupOptMatch.Groups["k"].Value;
                    char effectiveKey = keyStr.Length > 0 ? keyStr[0] : '\0';
                    string actionGroup = popupOptMatch.Groups["action"].Value;

                    // Подсвечиваем хоткей ТОЛЬКО для одиночных буквенных клавиш (a-z) и действий без сложной разметки
                    if (char.IsLetter(effectiveKey))
                    {
                        string prefix = popupOptMatch.Groups["prefix"].Value;
                        string bracket = popupOptMatch.Groups["bracket"].Value;
                        string inner = popupOptMatch.Groups["inner"].Value;

                        int wrapperCloseCount = (prefix.Contains("{{") ? 2 : 0) + (string.IsNullOrEmpty(inner) ? 0 : 2);
                        string wrapperSuffix = new string('}', wrapperCloseCount);

                        string rawAction = actionGroup;
                        if (wrapperCloseCount > 0 && actionGroup.EndsWith(wrapperSuffix))
                        {
                            rawAction = actionGroup.Substring(0, actionGroup.Length - wrapperSuffix.Length);
                        }

                        string cleanAction = HotkeyTokenRegex.Replace(rawAction, "${k}");
                        cleanAction = CleanHotkeyWrappers(cleanAction);

                        // Проверяем, что внутри действия нет незакрытых/сложных тегов
                        if (!cleanAction.Contains("}}") && !cleanAction.Contains("<color="))
                        {
                            string translatedAction = TranslateInternal(cleanAction);
                            string highlightedAction = HighlightHotkeyLetterDirect(translatedAction, effectiveKey);
                            return prefix + bracket + inner + highlightedAction + (wrapperCloseCount > 0 && actionGroup.EndsWith(wrapperSuffix) ? wrapperSuffix : "");
                        }
                    }
                }
            }

            if (text.IndexOf("water ritual", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (WaterRitualTagRegex.IsMatch(text))
                {
                    text = WaterRitualTagRegex.Replace(text, m =>
                    {
                        if (m.Groups["amt"].Success)
                        {
                            string amt = m.Groups["amt"].Value;
                            string liquid = m.Groups["liq"].Value.Trim();
                            string key = liquid.TrimEnd('}').Trim().ToLowerInvariant();
                            switch (key)
                            {
                                case "water":
                                case "fresh water": liquid = "воды"; break;
                                case "oil": liquid = "масла"; break;
                                case "blood": liquid = "крови"; break;
                                case "slime": liquid = "слизи"; break;
                                default: return m.Value;
                            }
                            return $"[начать водный ритуал; {amt} {RitualDramUnit(amt)} {liquid}]";
                        }
                        return "[начать водный ритуал]";
                    });
                }
            }

            if (text.IndexOf("begin trade", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                text = System.Text.RegularExpressions.Regex.Replace(text, @"\[begin trade\]", "[начать торговлю]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }

            // ПРИОРИТЕТ 1: Если текст многострочный и состоит из нескольких параграфов,
            // СРАЗУ переводим по параграфам! Прогон 6000+ regex по огромному многострочному блоку
            // вызывал подвисания (UI lag) и ложные срабатывания жадных паттернов на экранах мутаций.
            if (ParagraphSplitRegex.IsMatch(text))
            {
                string[] paragraphs = ParagraphSplitRegex.Split(text);
                bool canSplit = true;
                foreach (string p in paragraphs)
                {
                    int openCount = CountSubstring(p, "<color=");
                    int closeCount = CountSubstring(p, "</color>");
                    int openBraces = CountSubstring(p, "{{");
                    int closeBraces = CountSubstring(p, "}}");
                    if (openCount != closeCount || openBraces != closeBraces)
                    {
                        canSplit = false;
                        break;
                    }
                }
                if (canSplit)
                {
                    string[] translatedParagraphs = new string[paragraphs.Length];
                    for (int i = 0; i < paragraphs.Length; i++)
                    {
                        translatedParagraphs[i] = TranslateInternal(paragraphs[i]);
                    }
                    return string.Join("\n\n", translatedParagraphs);
                }
            }

            // Если блок всё ещё содержит переносы строк (одиночные \n), переводим построчно, если теги сбалансированы.
            // Предотвращает уход составных описаний мутаций/способностей в тяжёлый пословный fallback.
            if (text.Contains('\n'))
            {
                string[] lines = text.Split('\n');
                if (lines.Length > 1)
                {
                    bool canSplitLines = true;
                    foreach (string line in lines)
                    {
                        int openCount = CountSubstring(line, "<color=");
                        int closeCount = CountSubstring(line, "</color>");
                        int openBraces = CountSubstring(line, "{{");
                        int closeBraces = CountSubstring(line, "}}");
                        if (openCount != closeCount || openBraces != closeBraces)
                        {
                            canSplitLines = false;
                            break;
                        }
                    }
                    if (canSplitLines)
                    {
                        string[] translatedLines = new string[lines.Length];
                        bool anyChanged = false;
                        for (int i = 0; i < lines.Length; i++)
                        {
                            string rawLine = lines[i];
                            string line = rawLine.TrimEnd('\r');
                            if (string.IsNullOrWhiteSpace(line))
                            {
                                translatedLines[i] = rawLine;
                                continue;
                            }
                            string tr = TranslateInternal(line);
                            if (!string.IsNullOrEmpty(tr) && tr != line)
                            {
                                anyChanged = true;
                                translatedLines[i] = rawLine.EndsWith("\r") ? tr + "\r" : tr;
                            }
                            else
                            {
                                translatedLines[i] = rawLine;
                            }
                        }
                        if (anyChanged)
                        {
                            return string.Join("\n", translatedLines);
                        }
                    }
                }
            }

            string modernUITranslated = TryTranslateModernUI(text, out success);
            if (success)
            {
                return modernUITranslated;
            }

            string patternTranslated = TryTranslatePattern(text, out success);
            if (success)
            {
                return patternTranslated;
            }

            string ampFactionTranslated = TryTranslateAmpFactionReputation(text, out success);
            if (success)
            {
                return ampFactionTranslated;
            }

            string factionTranslated = TryTranslateFactionReputation(text, out success);
            if (success)
            {
                return factionTranslated;
            }



            // 1.5. Перед построчным разбиением: пробуем перевести весь блок как ОДНУ строку

            // со схлопнутыми переносами. Длинные шаблонные фразы (текст интересов фракций

            // "X are interested in sharing secrets about the locations of ...") разрываются

            // переносом по ширине окна, и по отдельным строкам паттерн их не находит —

            // строки уходят в пословный перевод ("are interested in обмен secrets ...").

            // Если паттерн/словарь матчит схлопнутый блок целиком — берём его (игра сама перевернёт).

            if (text.IndexOf('\n') >= 0 && text.IndexOf("\n\n", StringComparison.Ordinal) < 0)

            {

                string collapsed = System.Text.RegularExpressions.Regex.Replace(

                    text.Replace("\r", " ").Replace("\n", " "), @"[ \t]{2,}", " ").Trim();

                if (collapsed.Length > 0 && collapsed != text.Trim())

                {

                    bool pSucc;

                    string pTrans = TryTranslatePattern(collapsed, out pSucc);

                    if (pSucc && pTrans != collapsed) return pTrans;

                    string exactC;

                    if (staticDictionary.TryGetValue(collapsed, out exactC)) return exactC;

                }

            }



            // 2. Построчный перевод при наличии \n (для сохранения форматирования и каст)

            bool isQuestDialog = text.Contains("Come, close! I have an errand") ||

                                 text.Contains("Friend, there was a time") ||

                                 text.Contains("welcome to the village of");

            if (text.Contains("\n") && !isQuestDialog)

            {

                bool canSplitLines = true;

                string[] lines = text.Split('\n');

                foreach (string line in lines)

                {

                    int openBraces = CountSubstring(line, "{{");

                    int closeBraces = CountSubstring(line, "}}");

                    if (openBraces != closeBraces)

                    {

                        canSplitLines = false;

                        break;

                    }

                }

                if (canSplitLines)

                {

                    string[] translatedLines = new string[lines.Length];

                    bool anyChanged = false;

                    for (int i = 0; i < lines.Length; i++)

                    {

                        translatedLines[i] = TranslateInternal(lines[i]);

                        if (translatedLines[i] != lines[i]) anyChanged = true;

                    }

                    if (anyChanged)

                    {

                        return string.Join("\n", translatedLines);

                    }

                }

            }



            // Попытка перевода всей строки без тегов с последующим распределением цветов (только при наличии точного совпадения или паттерна)

            if (text.Contains("<color="))

            {

                string stripped = TagRegex.Replace(text, "");

                bool isExact = false;

                string translatedStripped = TranslateTextStrict(stripped);

                if (translatedStripped != stripped)

                {

                    isExact = true;

                }

                

                bool isPattern = false;

                if (!isExact)

                {

                    string patTrans = TryTranslatePattern(stripped, out isPattern);

                    if (isPattern)

                    {

                        translatedStripped = patTrans;

                    }

                }

                

                if (isExact || isPattern)

                {

                    if (translatedStripped != stripped && !string.IsNullOrEmpty(translatedStripped))

                    {

                        string finalTranslated = DistributeColors(text, translatedStripped);

                        if (finalTranslated != text)

                        {

                            translationCache[text] = finalTranslated;

                            return finalTranslated;

                        }

                    }

                }

            }



            // 2. Рекурсивный разбор цветовых блоков (color blocks)

            var colorMatches = ColorBlockRegex.Matches(text);

            if (colorMatches.Count > 0 && (colorMatches.Count > 1 || colorMatches[0].Length != text.Length))

            {

                var sb = new System.Text.StringBuilder(text.Length);

                int lastIdx = 0;

                for (int i = 0; i < colorMatches.Count; i++)

                {

                    var m = colorMatches[i];

                    if (m.Index > lastIdx)

                    {

                        string between = text.Substring(lastIdx, m.Index - lastIdx);

                        sb.Append(TranslateInternal(between));

                    }



                    string pref = m.Groups["pref"].Value;

                    string content = m.Groups["content"].Value;

                    string suff = m.Groups["suff"].Value;



                    sb.Append(pref);

                    sb.Append(TranslateInternal(content));

                    sb.Append(suff);



                    lastIdx = m.Index + m.Length;

                }

                if (lastIdx < text.Length)

                {

                    string rest = text.Substring(lastIdx);

                    sb.Append(TranslateInternal(rest));

                }

                return sb.ToString();

            }

            else if (colorMatches.Count == 1 && colorMatches[0].Length == text.Length)

            {

                var m = colorMatches[0];

                string pref = m.Groups["pref"].Value;

                string content = m.Groups["content"].Value;

                string suff = m.Groups["suff"].Value;

                return pref + TranslateInternal(content) + suff;

            }







            patternTranslated = TryTranslatePattern(text, out success);



            if (success)



            {



                return patternTranslated;



            }







            if (!ContainsEnglish(text)) return text;







            // Нормализуем все типы неразрывных и невидимых пробелов в стандартный ASCII пробел



            string normalized = text.Replace('\u00A0', ' ')



                                    .Replace('\u2007', ' ')



                                    .Replace('\u200B', ' ')



                                    .Replace('\u202F', ' ');







            string trimmed = normalized.Trim();



            if (trimmed.Length == 0) return text;







            // Проверяем кэш переводов по оригинальной входящей строке



            string cached;



            if (translationCache.TryGetValue(text, out cached))



            {



                return cached;



            }







            // Выделяем русский префикс (например, имя фракции), если игра подставила его до перевода



            string rusPrefix;



            string engPart;



            ExtractRussianPrefix(normalized, out rusPrefix, out engPart);



            if (!string.IsNullOrEmpty(rusPrefix) && !string.IsNullOrEmpty(engPart))



            {



                string translatedEng = TranslateInternal(engPart);



                string result = colorPrefix + rusPrefix + translatedEng;



                translationCache[text] = result;



                return result;



            }







            // Ищем точное совпадение в словаре по нормализованному ключу (ВСЯ строка целиком)



            string exactMatch;



            if (staticDictionary.TryGetValue(trimmed, out exactMatch))



            {



                int startSpaces = 0;



                while (startSpaces < text.Length && char.IsWhiteSpace(text[startSpaces])) startSpaces++;







                int endSpaces = 0;



                while (endSpaces < text.Length && char.IsWhiteSpace(text[text.Length - 1 - endSpaces])) endSpaces++;







                string prefix = text.Substring(0, startSpaces);



                string suffix = text.Substring(text.Length - endSpaces);







                string result = colorPrefix + prefix + exactMatch + suffix;



                translationCache[text] = result;



                return result;



            }



            else

            {

                // Попытка найти нормализованный ключ по всей строке

                string snFull = SuperNormalize(trimmed);



                // ЗАЩИТА: Если оригинальный trimmed текст не в скобках,

                // но его супер-нормализованная форма - это одиночная латинская буква или известное название клавиши,

                // то мы запрещаем перевод через normalizedKeyDictionary, так как это ASCII-арт, тайл или граффити.

                bool isKeyName = snFull.Length == 1 || KeyNameSet.Contains(snFull);

                bool hasBrackets = trimmed.StartsWith("[") && trimmed.EndsWith("]");



                if (!isKeyName || hasBrackets)

                {

                    string originalKey;

                    if (normalizedKeyDictionary.TryGetValue(snFull, out originalKey))

                    {

                        if (staticDictionary.TryGetValue(originalKey, out exactMatch))

                        {

                            int startSpaces = 0;

                            while (startSpaces < text.Length && char.IsWhiteSpace(text[startSpaces])) startSpaces++;



                            int endSpaces = 0;

                            while (endSpaces < text.Length && char.IsWhiteSpace(text[text.Length - 1 - endSpaces])) endSpaces++;



                            string prefix = text.Substring(0, startSpaces);

                            string suffix = text.Substring(text.Length - endSpaces);



                            string restoredExact = RestoreStrippedPunctuation(trimmed, originalKey, exactMatch);

                            string result = colorPrefix + prefix + restoredExact + suffix;

                            translationCache[text] = result;

                            return result;

                        }

                    }

                }

            }







            // Если текст многострочный и целиком не найден в словаре/паттернах, переводим построчно
            if (trimmed.Contains('\n'))
            {
                string[] rawLines = text.Split('\n');
                bool anyLineChanged = false;
                for (int i = 0; i < rawLines.Length; i++)
                {
                    string curLine = rawLines[i];
                    if (string.IsNullOrWhiteSpace(curLine)) continue;
                    string transLine = Translate(curLine);
                    if (transLine != curLine)
                    {
                        rawLines[i] = transLine;
                        anyLineChanged = true;
                    }
                }
                if (anyLineChanged)
                {
                    string multilineResult = string.Join("\n", rawLines);
                    translationCache[text] = colorPrefix + multilineResult;
                    return colorPrefix + multilineResult;
                }
            }

            // Попытка найти перевод по тексту с удалёнными тегами и нормализованными переносами строк.
            // Это покрывает диалоги NPC, где <color=...> разрезает фразу, разбивая совпадение со словарём.
            if (text.Contains("<color=") || text.Contains("\r") || text.Contains("\n"))
            {
                string strippedText = TagRegex.Replace(trimmed, "");
                strippedText = strippedText.Replace("\r", " ").Replace("\n", " ");

                // Схлопываем множественные пробелы в один
                while (strippedText.Contains("  "))
                    strippedText = strippedText.Replace("  ", " ");

                strippedText = strippedText.Trim();

                if (!string.IsNullOrEmpty(strippedText))
                {
                    string strippedExact;
                    if (staticDictionary.TryGetValue(strippedText, out strippedExact))
                    {
                        string result = text.Contains("<color=") ? DistributeColors(text, strippedExact) : strippedExact;
                        translationCache[text] = colorPrefix + result;
                        return colorPrefix + result;
                    }

                    string strippedSn = SuperNormalize(strippedText);
                    string strippedOrigKey;
                    if (normalizedKeyDictionary.TryGetValue(strippedSn, out strippedOrigKey))
                    {
                        if (staticDictionary.TryGetValue(strippedOrigKey, out strippedExact))
                        {
                            string result = text.Contains("<color=") ? DistributeColors(text, strippedExact) : strippedExact;
                            translationCache[text] = colorPrefix + result;
                            return colorPrefix + result;
                        }
                    }
                }
            }

            bool patternSuccess = false;
            string patTranslated = TryTranslatePattern(normalized, out patternSuccess);
            if (patternSuccess && patTranslated != normalized)
            {
                translationCache[text] = colorPrefix + patTranslated;
                return colorPrefix + patTranslated;
            }

            // Если точного совпадения по всей строке нет, используем разбор разметки для защиты тегов
            string processedText = TranslateMarkup(normalized);



            if (ContainsEnglish(processedText))



            {



                LogUntranslated(trimmed);



            }



            translationCache[text] = colorPrefix + processedText;



            return colorPrefix + processedText;



        }







        public static string TranslateMarkup(string text)
        {
            if (!IsEnabled) return text;
            EnsureInitialized();
            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            string translated = PolishObservedProse(text, TranslateMarkup(text, 0));
            long stopTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            double elapsedMs = (stopTicks - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            if (elapsedMs >= SlowOperationThresholdMs)
            {
                LogSlowOperation("TranslateMarkup", text, translated, elapsedMs);
            }

            LogAllGameplayText(text, translated, "TranslateMarkup");

            return translated;
        }



        // 2026-07-05: лимит глубины рекурсии для вложенных {{color|...}} блоков. Сама функция

        // рекурсивно вызывает себя на содержимом справа от "|" (см. ниже) без ограничения —

        // при аномально глубоко вложенной разметке (например, в описании предмета в магазине)

        // это стабильно давало access violation 0xc0000005 в ntdll.dll (нативный стек-оверфлоу,

        // без managed-исключения в логе) — тот же класс бага, что уже чинили для WalkVisualTree

        // (MaxWalkDepth=512) и для TranslateVisualTree. На глубине MaxMarkupDepth дальнейшую

        // вложенную разметку не переводим (возвращаем как есть), чтобы никогда не переполнить стек.

        private const int MaxMarkupDepth = 48;

        private static void AppendMarkupText(StringBuilder result, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            bool hasLetter = false;
            for (int k = 0; k < text.Length; k++)
            {
                if (char.IsLetter(text[k])) { hasLetter = true; break; }
            }
            if (!hasLetter)
                result.Append(text);
            else
                result.Append(TranslateText(text));
        }

        private static string TranslateMarkup(string text, int depth)



        {



            if (string.IsNullOrEmpty(text)) return text;



            if (depth >= MaxMarkupDepth) return text;







            StringBuilder result = new StringBuilder();



            StringBuilder currentText = new StringBuilder();



            int i = 0;



            int len = text.Length;







            while (i < len)



            {



                // Проверяем игровой Markup {{



                if (i < len - 1 && text[i] == '{' && text[i + 1] == '{' && text.IndexOf("}}", i) != -1)



                {



                    if (currentText.Length > 0)



                    {



                        AppendMarkupText(result, currentText.ToString());



                        currentText.Length = 0;



                    }







                    i += 2; // пропускаем {{



                    int braceCount = 1;



                    StringBuilder markupContent = new StringBuilder();







                    while (i < len)



                    {



                        if (i < len - 1 && text[i] == '}' && text[i + 1] == '}')



                        {



                            braceCount--;



                            if (braceCount == 0)



                            {



                                i += 2; // пропускаем }}



                                break;



                            }



                            // Вложенная закрывающая }} — потребляем ОБА символа (фикс потери скобок)



                            markupContent.Append("}}");



                            i += 2;



                            continue;



                        }



                        else if (i < len - 1 && text[i] == '{' && text[i + 1] == '{')



                        {



                            braceCount++;



                            markupContent.Append("{{");



                            i += 2;



                            continue;



                        }



                        markupContent.Append(text[i]);



                        i++;



                    }







                    string content = markupContent.ToString();



                    int pipeIdx = content.IndexOf('|');



                    if (pipeIdx != -1)



                    {



                        string left = content.Substring(0, pipeIdx);



                        string right = content.Substring(pipeIdx + 1);



                        result.Append("{{" + left + "|" + TranslateMarkup(right, depth + 1) + "}}");



                    }



                    else



                    {



                        result.Append("{{" + content + "}}");



                    }



                    continue;



                }







                // Проверяем XML RTF-тег &lt;



                if (i < len - 3 && text[i] == '&' && text[i + 1] == 'l' && text[i + 2] == 't' && text[i + 3] == ';')



                {



                    int gtIdx = text.IndexOf("&gt;", i + 4);



                    if (gtIdx != -1)



                    {



                        if (currentText.Length > 0)



                        {



                            AppendMarkupText(result, currentText.ToString());



                            currentText.Length = 0;



                        }







                        result.Append("&lt;");



                        i += 4; // пропускаем &lt;







                        while (i < gtIdx)



                        {



                            result.Append(text[i]);



                            i++;



                        }







                        result.Append("&gt;");



                        i += 4; // пропускаем &gt;



                        continue;



                    }



                }







                // Проверяем Unity RTF-тег <



                if (text[i] == '<' && text.IndexOf('>', i) != -1)



                {



                    if (currentText.Length > 0)



                    {



                        AppendMarkupText(result, currentText.ToString());



                        currentText.Length = 0;



                    }







                    StringBuilder tagContent = new StringBuilder();



                    tagContent.Append('<');



                    i++; // пропускаем <







                    while (i < len)



                    {



                        tagContent.Append(text[i]);



                        if (text[i] == '>')



                        {



                            i++;



                            break;



                        }



                        i++;



                    }







                    result.Append(tagContent.ToString());



                    continue;



                }







                // Проверяем цветной амперсанд-тег &



                if (text[i] == '&' && i < len - 1 && (char.IsLetter(text[i + 1]) || text[i + 1] == '&'))



                {



                    if (currentText.Length > 0)



                    {



                        AppendMarkupText(result, currentText.ToString());



                        currentText.Length = 0;



                    }







                    result.Append(text[i]);



                    result.Append(text[i + 1]);



                    i += 2;



                    continue;



                }







                currentText.Append(text[i]);



                i++;



            }







            if (currentText.Length > 0)



            {



                AppendMarkupText(result, currentText.ToString());



            }







            return result.ToString();



        }







        private static readonly HashSet<char> PunctuationAndSpaces = new HashSet<char>

        {

            ' ', '\t', '\r', '\n', '.', ',', '!', '?', ':', ';', '~', '-', '_', '"', '\'', '(', ')', '\u00A0', '\u2007', '\u200B', '\u202F'

        };







        public static void ExtractCoreText(string text, out string prefix, out string core, out string suffix)



        {



            prefix = "";



            core = text;



            suffix = "";







            if (string.IsNullOrEmpty(text)) return;







            int start = 0;



            int len = text.Length;







            while (start < len && PunctuationAndSpaces.Contains(text[start]))



            {



                start++;



            }







            if (start == len)



            {



                prefix = text;



                core = "";



                suffix = "";



                return;



            }







            int end = len - 1;



            while (end >= start && PunctuationAndSpaces.Contains(text[end]))



            {



                if (text[end] == '.' && end >= start + 3)



                {



                    char c1 = char.ToLowerInvariant(text[end - 1]);



                    char c2 = char.ToLowerInvariant(text[end - 2]);



                    char c3 = char.ToLowerInvariant(text[end - 3]);



                    if (c1 == 's' && c2 == 'b' && c3 == 'l')



                    {



                        break;



                    }



                }



                end--;



            }







            prefix = text.Substring(0, start);



            core = text.Substring(start, end - start + 1);



            suffix = text.Substring(end + 1);
        }

        public static string AssembleCoreWithAffixes(string prefix, string translatedCore, string suffix)
        {
            if (string.IsNullOrEmpty(translatedCore))
            {
                return (prefix ?? "") + (suffix ?? "");
            }

            prefix = prefix ?? "";
            suffix = suffix ?? "";

            // 1. Защита от задвоения минуса: "-600" с префиксом "-" даёт "-600", а не "--600"
            if (prefix.EndsWith("-") && translatedCore.StartsWith("-"))
            {
                prefix = prefix.Substring(0, prefix.Length - 1);
            }

            // 2. Защита от задвоения закрывающих скобок: ")", "]", "}"
            char lastCoreChar = translatedCore[translatedCore.Length - 1];
            if (lastCoreChar == ')' || lastCoreChar == ']' || lastCoreChar == '}')
            {
                int sIdx = 0;
                while (sIdx < suffix.Length && suffix[sIdx] == lastCoreChar)
                {
                    sIdx++;
                }
                if (sIdx > 0)
                {
                    suffix = suffix.Substring(sIdx);
                }

                // Срезаем дублирующую точку/вопрос после скобки
                if (suffix.Length > 0 && (suffix[0] == '.' || suffix[0] == '?' || suffix[0] == '!'))
                {
                    suffix = suffix.Substring(1);
                }
            }

            // 3. Защита от дублирования открывающих скобок "(", "[", "{"
            char firstCoreChar = translatedCore[0];
            if (firstCoreChar == '(' || firstCoreChar == '[' || firstCoreChar == '{')
            {
                int pLen = prefix.Length;
                while (pLen > 0 && prefix[pLen - 1] == firstCoreChar)
                {
                    pLen--;
                }
                if (pLen < prefix.Length)
                {
                    prefix = prefix.Substring(0, pLen);
                }
            }

            // 4. Защита от дублирования точек, вопросов, восклицаний
            if (lastCoreChar == '.' || lastCoreChar == '?' || lastCoreChar == '!')
            {
                int sIdx = 0;
                while (sIdx < suffix.Length && suffix[sIdx] == lastCoreChar)
                {
                    sIdx++;
                }
                if (sIdx > 0)
                {
                    suffix = suffix.Substring(sIdx);
                }
            }

            return prefix + translatedCore + suffix;
        }

        private static readonly Dictionary<string, MorphCase> PrepositionCases = 

            new Dictionary<string, MorphCase>(StringComparer.OrdinalIgnoreCase)

        {

            // 2026-07-31: "в"/"на" ОТСУТСТВОВАЛИ здесь, хотя ниже в InferCaseFromTemplate есть

            // ветка `if (w == "в" || w == "на")`, уточняющая Acc/Prep по глаголу. Без ключа

            // TryGetValue не срабатывал, ветка была недостижима, и падеж оставался Nom — отсюда

            // «на запад» вместо «на западе» и «в луже асфальт» вместо «в луже асфальта» во всех

            // паттернах сразу. Значение здесь — лишь заглушка: реальный падеж выбирает та ветка.

            { "в", MorphCase.Prep },

            { "на", MorphCase.Prep },

            { "со", MorphCase.Gen },

            { "мимо", MorphCase.Gen },

            { "около", MorphCase.Gen },

            { "у", MorphCase.Gen },

            { "возле", MorphCase.Gen },

            { "возле/у", MorphCase.Gen },

            { "после", MorphCase.Gen },

            { "для", MorphCase.Gen },

            { "без", MorphCase.Gen },

            { "из", MorphCase.Gen },

            { "от", MorphCase.Gen },

            { "до", MorphCase.Gen },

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

            { "перед/за", MorphCase.Ins },

            { "при", MorphCase.Prep },

            { "о", MorphCase.Prep },

            { "об", MorphCase.Prep },

            { "обо", MorphCase.Prep }

            // 2026-08-02, НАЙДЕННЫЙ, НО СОЗНАТЕЛЬНО НЕ ЗАКРЫТЫЙ ЗДЕСЬ БАГ.

            // "в" и "на" в этой таблице отсутствуют — из-за этого ветка их разбора в

            // InferCaseFromTemplate (см. проверку "кладёте"/"бросаете"/... → Acc, иначе Prep)

            // НЕДОСТИЖИМА: TryGetValue не находит предлог, и вывод падежа сразу падает в Nom.

            // Отсюда "Вы видите военачальника на юго-восток" вместо "на юго-востоке".

            //

            // Просто дописать сюда { "в", Prep } и { "на", Prep } НЕЛЬЗЯ: в шаблонах 248

            // вхождений "на {x}"/"в {x}" без явного падежа, и заметная их часть требует

            // винительного — "вы прибываете в {where}", "Вы отправляетесь в {place}",

            // "Вы врезаетесь в {target}", "{target} садится на {seat}", "экипировать {item}

            // на {slot}". Список-исключение в InferCaseFromTemplate покрывает лишь 6 форм

            // ("садитесь" есть, а "садится" уже нет), поэтому включение предлогов заменит

            // один класс ошибок на другой.

            // Чтобы закрыть по-настоящему, нужно сперва расширить AccusativeVerbs до полного

            // набора глаголов движения/помещения, встречающихся в шаблонах, и прогнать

            // дифференциальный тест по всем 248 вхождениям.

            // Пока направления исправлены точечно — явными аннотациями {dir:prep}/{dir:gen}

            // в pattern_dictionary.json (68 шаблонов), явный падеж имеет приоритет над выводом.

        };



        // Переходные глаголы, управляющие винительным падежом прямого объекта.

        // Безопасно: для неодушевлённых Acc = Nom (без изменений), для одушевлённых даёт верную форму.

        // Намеренно НЕ включены: "преграждает"/"убил" (за ними идёт подлежащее в Nom),

        // а также глаголы, управляющие Dat/Ins ("помогаете", "владеете").

        private static readonly HashSet<string> AccusativeVerbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)

        {

            "видите", "берёте", "берете", "берет", "взяли", "получаете", "получили",

            "снимаете", "надеваете", "экипируете", "бросаете", "бросает", "съедаете", "съели",

            "выпили", "подобрали", "подбираете", "собираете", "собрали", "обнаружили", "замечаете",

            "находите", "найдите", "осматриваете", "опознаёте", "прочитали", "использовали",

            "чувствуете", "почувствовали", "слышите", "атакуете", "атаковали", "убили",

            "бьёт", "бьет", "поражает", "притягивает", "блокирует", "отрубаете", "тушите",

            "верните", "восстанавливаете", "перезаряжаете", "назвали", "поглощает",

            "вонзаете", "толкаете", "хватаете", "поднимаете", "роняете", "раните",

            "ударяете", "открываете", "закрываете", "носите"

        };



        // Притяжательные/указательные в творительном падеже: следующий за ними объект тоже в Ins

        // (напр. "своим {weapon}" → "своим мечом"). Только однозначные формы на -им/-ыми/-ими.

        private static readonly HashSet<string> InstrumentalCarriers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)

        {

            "своим", "своими", "вашим", "вашими", "твоим", "твоими",

            "моим", "моими", "нашим", "нашими"

        };



        // Глаголы движения/помещения: после них "в"/"на" требуют винительного падежа

        // («отправляетесь в Джоппу», «кладёте меч в сундук»), а не предложного.

        // Подстроки, а не целые слова: в шаблонах встречаются и «вы прибываете», и «он прибывает».

        private static readonly string[] MotionVerbs = new[]

        {

            "входим", "входите", "войти", "кладёте", "кладете", "положить",

            "бросаете", "бросает", "наступаете", "наступает", "направляется", "направляетесь",

            "садитесь", "садится", "прибываете", "прибывает", "прибыл", "отправляетесь", "отправляется",

            "экипиров", "надева", "надеть", "вешаете", "вешает",

            "отправляйтесь", "врезаетесь", "врезается", "возвращаетесь", "возвращается",

            "переходите", "переходит", "спускаетесь", "спускается", "поднимаетесь", "поднимается",

            "уходите", "уходит", "убираете", "убирает", "помещаете", "помещает", "суёте", "суете",

            // Глаголы движения из подсказок-инструкций («Снова двигайтесь на юг, чтобы войти»).

            // Без них ветка "в"/"на" отдавала предложный падеж: «двигайтесь на юге».

            "двигайтесь", "двигайся", "двигаетесь", "двигается", "идите", "иди", "идёте", "идете",

            "шагайте", "шагаете", "бегите", "бежите", "плывите", "плывёте", "плывете",

            "переместитесь", "перемещаетесь", "перемещается", "нажмите"

        };



        private static MorphCase InferCaseFromTemplate(string template, string placeholderName)

        {

            if (string.IsNullOrEmpty(template) || string.IsNullOrEmpty(placeholderName))

                return MorphCase.Nom;



            string marker = "{" + placeholderName;

            int markerIdx = template.IndexOf(marker);

            if (markerIdx <= 0) return MorphCase.Nom;



            string leftContext = template.Substring(0, markerIdx).TrimEnd();
            if (string.IsNullOrEmpty(leftContext)) return MorphCase.Nom;

            // 2026-09-03: Если между предлогом и плейсхолдером есть знак препинания (запятая, точка, двоеточие и т.д.),
            // плейсхолдер начинает новое предложение/придаточный оборот и не управляется предлогом слева!
            int lastPunct = leftContext.LastIndexOfAny(new[] { ',', '.', '!', '?', ':', ';', '«', '»', '"', '—' });
            if (lastPunct >= 0)
            {
                leftContext = leftContext.Substring(lastPunct + 1).Trim();
                if (string.IsNullOrEmpty(leftContext)) return MorphCase.Nom;
            }

            string[] words = leftContext.Split(new[] { ' ', '\t', '<', '>', '/', '=' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return MorphCase.Nom;

            for (int i = words.Length - 1; i >= 0; i--)
            {
                // Предлог управляет существительным только на короткой дистанции (до 2 промежуточных слов)
                if (words.Length - 1 - i > 2) break;

                string w = words[i].Trim(new[] { '.', ',', '!', '?', ':', ';', '"', '\'', '[', ']', '{', '}' }).ToLowerInvariant();
                if (string.IsNullOrEmpty(w)) continue;



                if (PrepositionCases.TryGetValue(w, out MorphCase targetCase))

                {

                    if (w == "в" || w == "на")

                    {

                        // "в"/"на" двухпадежные: направление -> Acc («идёте в Джоппу»),

                        // место -> Prep («видите крокодила на западе»). Решает глагол слева.

                        // 2026-10-26: Проверяем слова по границам токенов, а не подстрокой lowerContext.Contains(mv),

                        // иначе "сидит на..." или "сидите на..." ложно матчили подстроку "иди" и требовали винительный падеж ("сидит на подушку").

                        for (int j = 0; j < words.Length; j++)

                        {

                            string cw = words[j].Trim(new[] { '.', ',', '!', '?', ':', ';', '"', '\'', '[', ']', '{', '}', '|', '<', '>', '/', '=' }).ToLowerInvariant();

                            if (string.IsNullOrEmpty(cw)) continue;

                            foreach (string mv in MotionVerbs)

                            {

                                if (cw == mv || (mv.Length >= 6 && cw.StartsWith(mv)))

                                    return MorphCase.Acc;

                            }

                        }

                        return MorphCase.Prep;

                    }

                    return targetCase;

                }



                // Не предлог — проверяем глагольное/притяжательное управление.

                // Ближайшее к плейсхолдеру совпадение выигрывает (предлоги уже обработаны выше).

                if (AccusativeVerbs.Contains(w)) return MorphCase.Acc;

                if (InstrumentalCarriers.Contains(w)) return MorphCase.Ins;

            }



            return MorphCase.Nom;

        }



        // Разбор строки падежа из явной аннотации шаблона ({name:gen}).

        // Принимает и морфологические коды (ins), и фракционные (inst) — на всякий случай.

        private static MorphCase ParseCaseName(string s)

        {

            if (string.IsNullOrEmpty(s)) return MorphCase.Nom;

            switch (s.Trim().ToLowerInvariant())

            {

                case "gen": case "genitive": return MorphCase.Gen;

                case "dat": case "dative": return MorphCase.Dat;

                case "acc": case "accusative": return MorphCase.Acc;

                case "ins": case "inst": case "instrumental": return MorphCase.Ins;

                case "prep": case "prepositional": return MorphCase.Prep;

                default: return MorphCase.Nom;

            }

        }



        public static string TranslateFactionCase(string englishFaction, string caseName)

        {

            string translated = TranslateFactionCaseCore(englishFaction, caseName);

            LogAllGameplayText(englishFaction, translated, "TranslateFactionCase");

            return translated;

        }



        private static string TranslateFactionCaseCore(string englishFaction, string caseName)

        {

            if (string.IsNullOrEmpty(englishFaction)) return englishFaction;

            string key = englishFaction.Trim();

            // Ключи faction_cases.json не uniform: часть с ведущим "The", часть без.

            // Пробуем: как есть → с "The " → без ведущего "the" → без "the" + "The ".

            if (!factionCases.ContainsKey(key))

            {

                if (factionCases.ContainsKey("The " + key)) key = "The " + key;

                else if (key.StartsWith("the ", StringComparison.OrdinalIgnoreCase))

                {

                    string noThe = key.Substring(4);

                    if (factionCases.ContainsKey(noThe)) key = noThe;

                    else if (factionCases.ContainsKey("The " + noThe)) key = "The " + noThe;

                }

            }

            if (factionCases.TryGetValue(key, out var cases))

            {

                if (cases.TryGetValue(caseName, out string trans))

                {

                    return trans;

                }

                // Падежная аннотация могла прийти в короткой форме ("ins" вместо "inst") — нормализуем.

                if (caseName == "ins" && cases.TryGetValue("inst", out trans))

                {

                    return trans;

                }

            }

            return TranslateInternal(key);

        }



        public static string TranslateText(string text, bool forceWordReplacement = false)
        {
            if (IsSpiceQueryString(text)) return text;
            string openingText;
            if (TryTranslateOpeningStory(text, out openingText)) return openingText;
            if (DiasporaSupport.TryTranslateWildsOpeningStory(text, out openingText)) return openingText;
            string canyon = Patches.CanyonTravelText.Repair(text);
            if (!string.Equals(canyon, text, StringComparison.Ordinal)) return canyon;
            if (TranslationEngine.IsEnabled && TryTranslateFixedUiText(text, out string warning)) return warning;
            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            string translated = Patches.CanyonTravelText.Repair(PolishObservedProse(text, TranslateTextCore(text, forceWordReplacement)));
            long stopTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            double elapsedMs = (stopTicks - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            if (elapsedMs >= SlowOperationThresholdMs)
            {
                LogSlowOperation("TranslateText", text, translated, elapsedMs);
            }

            if (translated != null && translated.Contains("Луна и солнце, friend!"))
            {
                translated = translated.Replace("Луна и солнце, friend!", "Луна и солнце, друг!");
            }

            LogAllGameplayText(text, translated, "TranslateText");

            return translated;
        }



        private static string TranslateTextCore(string text, bool forceWordReplacement = false)
        {
            if (string.IsNullOrEmpty(text)) return text;
            EnsureInitialized();
            if (string.IsNullOrWhiteSpace(text)) return text;

            bool hasLetter = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsLetter(text[i])) { hasLetter = true; break; }
            }
            if (!hasLetter) return text;

            if (translationCache.TryGetValue(text, out string cachedText))
                return cachedText;



            // History/Records вызывает TranslateText напрямую (минуя Translate), поэтому

            // специальный разбор итогов игры должен быть доступен и из этого входа.

            string recordTranslated;

            if (TryTranslateGameRecord(text, out recordTranslated))

                return recordTranslated;



            // Исправляем повреждённый вложенный хоткей, который иногда приходит из

            // старых/цветных UI-строк как {{[W|Tab]}} вместо корректного {{W|[Tab]}}.

            // Нормализация выполняется до разбора разметки, чтобы битый маркер не

            // ускользал в журнал как английский или не закрывал внешний цветовой тег.

            text = text.Replace("{{[W|", "{{W|").Replace("{{[w|", "{{w|");



            string trimmedText = text.Trim();

            // CRITICAL: DO NOT TOUCH, MODIFY, OR REMOVE THE PROTECTION BELOW!

            // It prevents the game from translating confirmation hold keys (QUIT, ABANDON, RETIRE) to Russian.

            // If they are translated, it breaks the game's confirmation checks (e.g. key-hold to quit/abandon),

            // and the game will NOT register the hold action, falling through to gameplay.

            if (trimmedText == "QUIT" || trimmedText == "ABANDON" || trimmedText == "RETIRE" || trimmedText == "DELETE") return text;



            if (InternalGameKeys.Contains(trimmedText) || IsKeyInBrackets(text)) return text;



            // Делегируем в TranslateMarkup ТОЛЬКО при корректно закрытой разметке.

            // TranslateMarkup обрабатывает "{{" лишь когда дальше по строке есть "}}"; иначе

            // скобки попадают в currentText и хвост функции зовёт TranslateText(тот же текст)

            // — взаимная рекурсия TranslateText <-> TranslateMarkup с неизменным аргументом,

            // depth при этом сбрасывается в 0, поэтому MaxMarkupDepth не спасает. Итог —

            // StackOverflow и молчаливое падение процесса без managed-исключения в логе.

            // Условие ниже повторяет проверку ветки разметки в TranslateMarkup: если оно

            // выполнено, ветка гарантированно сработает и TranslateText получит строго

            // более короткую подстроку.

            int markupStart = text.IndexOf("{{", StringComparison.Ordinal);

            if (markupStart >= 0 && text.IndexOf("}}", markupStart, StringComparison.Ordinal) >= 0)

            {

                // 2026-07-17: ПОРЯДОК ЗДЕСЬ КРИТИЧЕН — сначала строка ЦЕЛИКОМ, дробление последним.

                // TranslateMarkup режет текст по границам {{...}} и переводит куски порознь.

                // Если уйти в него сразу, полный перевод из словаря не найдётся НИКОГДА:

                // "{{y|Your health has dropped below &C40%&R!}}" распадался на "Your", " health

                // has dropped below " и т.д., хотя в словаре лежит готовое

                // "Your health has dropped below 40%!" -> "Ваше здоровье упало ниже 40%".

                // Обрубки не находились, строка падала в пословный перевод и получался грут.

                // Ровно так же терялись "{{K|Weight: 1 lbs.}}" и десятки описаний предметов.

                string wholeExact;

                if (staticDictionary.TryGetValue(text, out wholeExact)) return wholeExact;

                if (staticDictionary.TryGetValue(trimmedText, out wholeExact)) return wholeExact;



                bool wholePatternOk;

                string wholePattern = TryTranslatePattern(text, out wholePatternOk);

                if (wholePatternOk) return wholePattern;



                // Цветная разметка ВНУТРИ имени ("two-handed {{B|carbide}} long sword")
                // режет фразу на сегменты: ни целая строка, ни куски в словаре не находятся,
                // каждый сегмент переводится порознь — итог франкен со склейками.
                // Пробуем ГОЛУЮ версию фразы (без {{тег|, }}, &X, <color>) по точному словарю,
                // нормализованному ключу и паттернам.
                string bareName = trimmedText;
                if (bareName.IndexOf('&') >= 0) bareName = StripAmpColorCodes(bareName);
                if (bareName.IndexOf('<') >= 0) bareName = ColorTagRegex.Replace(bareName, "");
                bareName = QudTagPrefixRegex.Replace(bareName, "").Replace("}}", "");
                while (bareName.Contains("  ")) bareName = bareName.Replace("  ", " ");
                bareName = bareName.Trim();
                if (bareName.Length > 0 && bareName != trimmedText)
                {
                    string bareHit;
                    if (staticDictionary.TryGetValue(bareName, out bareHit)) return bareHit;
                    string bareOrigKey;
                    if (normalizedKeyDictionary.TryGetValue(SuperNormalize(bareName), out bareOrigKey) &&
                        staticDictionary.TryGetValue(bareOrigKey, out bareHit))
                    {
                        return RestoreStrippedPunctuation(bareName, bareOrigKey, bareHit);
                    }
                    bool barePatternOk;
                    string barePattern = TryTranslatePattern(bareName, out barePatternOk);
                    if (barePatternOk) return barePattern;
                }

                return TranslateMarkup(text);

            }







            if (text.Contains("serving"))

            {

                // Console.WriteLine($"[DEBUG TranslateText] Contains serving: text='{text}', length={text.Length}");

                // foreach (char c in text) // Console.Write($"{(int)c} ");

                // Console.WriteLine();

            }







            bool success;



            string modernUITranslated = TryTranslateModernUI(text, out success);



            if (success)



            {



                return modernUITranslated;



            }



            string factionTranslated = TryTranslateFactionReputation(text, out success);
            if (success)
            {
                return factionTranslated;
            }

            bool fullPatternOk;
            string fullPatternTr = TryTranslatePattern(text, out fullPatternOk);
            if (fullPatternOk && fullPatternTr != text)
            {
                translationCache[text] = fullPatternTr;
                return fullPatternTr;
            }







            if (!ContainsEnglish(text)) return text;







            // Защита для одиночных латинских букв (ASCII-тайлы, буквы на стенах, граффити)



            // Предотвращает их ошибочную супер-нормализацию и перевод в скобки (например, G -> [G])



            if (text.Length == 1 && ((text[0] >= 'a' && text[0] <= 'z') || (text[0] >= 'A' && text[0] <= 'Z')))



            {



                return text;



            }







            string cached;



            if (translationCache.TryGetValue(text, out cached))



            {



                return cached;



            }







            string prefix;



            string core;



            string suffix;



            ExtractCoreText(text, out prefix, out core, out suffix);



            if (text == " serving]" || text == "serving]") 

            {

                // Console.WriteLine($"[DEBUG TranslateText] text='{text}'");

                // Console.WriteLine($"  prefix='{prefix}', core='{core}', suffix='{suffix}'");

            }







            if (string.IsNullOrEmpty(core))



            {



                translationCache[text] = text;



                return text;



            }







            string normalizedCore = core.Replace("\r\n", "\n")

                                        .Replace('\u00A0', ' ')

                                        .Replace('\u2007', ' ')

                                        .Replace('\u200B', ' ')

                                        .Replace('\u202F', ' ');







            string trimmedCore = normalizedCore.Trim();

            // Case-sensitive check for uppercase confirmation keys only.

            // This prevents translating QUIT / ABANDON / RETIRE while allowing

            // title-case (Abandon / Quit) and lowercase (abandon / quit) in menus to be translated.

            if (trimmedCore == "QUIT" || trimmedCore == "ABANDON" || trimmedCore == "RETIRE" || trimmedCore == "ABANDONED" ||

                trimmedCore == "Q U I T" || trimmedCore == "A B A N D O N" || trimmedCore == "R E T I R E" || trimmedCore == "A B A N D O N E D")

            {

                translationCache[text] = text;

                return text;

            }



            string translatedCore = "";







            string exactMatch;



            if (staticDictionary.TryGetValue(trimmedCore, out exactMatch))



            {



                translatedCore = exactMatch;



            }



            else

            {

                // Попытка найти нормализованный ключ для ядра текста

                string sn = SuperNormalize(trimmedCore);

                

                bool isKeyName = sn.Length == 1 || KeyNameSet.Contains(sn);

                bool hasBrackets = trimmedCore.StartsWith("[") && trimmedCore.EndsWith("]");

                

                if (!isKeyName || hasBrackets)

                {

                    string originalKey;

                    if (normalizedKeyDictionary.TryGetValue(sn, out originalKey))

                    {

                        if (staticDictionary.TryGetValue(originalKey, out exactMatch))

                        {

                            translatedCore = RestoreStrippedPunctuation(trimmedCore, originalKey, exactMatch);

                        }

                    }

                }

            }







            

            if (string.IsNullOrEmpty(translatedCore))
            {
                bool patSuccess;
                string patternResult = TryTranslatePattern(trimmedCore, out patSuccess);
                if (patSuccess)
                {
                    translatedCore = patternResult;
                }
            }

            if (string.IsNullOrEmpty(translatedCore))
            {
                if (IsEnglishProse(normalizedCore))
                {

                    // Развёрнутая проза, которой нет в словаре целиком. Пословный перевод здесь

                    // не достигает НИ ОДНОЙ цели, поэтому оставляем английский как есть — см.

                    // комментарий к IsEnglishProse.

                    //

                    // 2026-07-22: ИСКЛЮЧЕНИЕ — многоабзацные попапы обучения. Игра шлёт их одной

                    // строкой вида "Абзац1\n\nPress X": целого композита в словаре нет, а маркер

                    // прозы (can/have/will/be) заставлял вернуть ВЕСЬ текст английским, хотя каждый

                    // абзац по отдельности в словаре ЕСТЬ ("Ascend." -> "Подняться." и т.п.).

                    // Поэтому для МНОГОСТРОЧНОЙ прозы сначала пробуем построчный перевод точным

                    // совпадением (тот же приём и с той же семантикой, что и в не-прозовой ветке

                    // ниже). Если НИ ОДНА строка не изменилась — оставляем английский ровно как

                    // раньше, поэтому для «настоящей» однострочной прозы регрессий нет.

                    if (normalizedCore.IndexOf('\n') >= 0)

                    {

                        string[] proseNlParts = normalizedCore.Split('\n');

                        List<string> translatedProseNl = new List<string>(proseNlParts.Length);

                        bool anyProseNlChanged = false;

                        foreach (var pnp in proseNlParts)

                        {

                            string tpnp = TranslateText(pnp);

                            translatedProseNl.Add(tpnp);

                            if (tpnp != pnp) anyProseNlChanged = true;

                        }

                        translatedCore = anyProseNlChanged ? string.Join("\n", translatedProseNl) : normalizedCore;

                    }

                    else

                    {

                        translatedCore = normalizedCore;

                    }

                }

                else

                {

                    // Защита от "Франкенштейнов": не пытаемся переводить пословно длинные предложения,

                    // так как это портит грамматику и делает текст нечитаемым.

                    // Пословный перевод разрешен только для коротких фраз (до 3 слов).

                    int wordCount = trimmedCore.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length;

                    bool endsWithSentencePunct = trimmedCore.EndsWith(".") || trimmedCore.EndsWith("!") || trimmedCore.EndsWith("?");

                    int maxWords = endsWithSentencePunct ? 3 : 5;

                    

                    if ((wordCount <= maxWords || forceWordReplacement) && disableWordReplacementCounter == 0)

                    {

                        translatedCore = TryWordReplacement(normalizedCore);

                        if (translatedCore != normalizedCore)

                        {

                            LogWordReplacement(normalizedCore, translatedCore);

                        }

                    }

                    else

                    {

                        // Многострочные блоки (например, содержимое {{rules|...}}): переводим построчно.

                        // Это покрывает блоки характеристик предметов вида

                        // "Strength Bonus Cap: 2\nWeapon Class: Cudgel (...)", которые целиком в словаре

                        // не найти, но каждая строка — отдельная словарная запись.

                        if (normalizedCore.Contains("\n"))

                        {

                            string[] nlParts = normalizedCore.Split('\n');

                            List<string> translatedNl = new List<string>();

                            bool anyNlChanged = false;

                            foreach (var np in nlParts)

                            {

                                string tnp = TranslateText(np);

                                translatedNl.Add(tnp);

                                if (tnp != np)

                                {

                                    anyNlChanged = true;

                                }

                            }

                            translatedCore = anyNlChanged ? string.Join("\n", translatedNl) : normalizedCore;

                        }

                        else if (trimmedCore.Contains(", "))

                        {

                            string[] parts = trimmedCore.Split(new[] { ", " }, StringSplitOptions.None);

                            List<string> translatedParts = new List<string>();

                            bool anyChanged = false;

                            foreach (var part in parts)

                            {

                                string tp = TranslateText(part);

                                translatedParts.Add(tp);

                                if (tp != part)

                                {

                                    anyChanged = true;

                                }

                            }

                            if (anyChanged)

                            {

                                translatedCore = string.Join(", ", translatedParts);

                            }

                            else

                            {

                                translatedCore = normalizedCore;

                            }

                        }

                        else

                        {

                            // Длинная однострочная фраза без точного ключа/паттерна — это

                            // обычно описание, процедурный текст или диалог. Пословная

                            // подстановка здесь создаёт «Франкенштейна»: известные слова

                            // становятся русскими, а неизвестные остаются английскими

                            // («... of ...», «is ...», «and ...»). Это особенно заметно

                            // после обновления игры, когда старые составные ключи больше

                            // не совпадают с новым исходным текстом.

                            //

                            // Важно: короткие фразы по-прежнему проходят ветку выше;

                            // структурированные многострочные/перечисляемые блоки тоже

                            // обрабатываются выше. Для длинной однострочной строки здесь

                            // безопасный результат — исходник, который диагностический

                            // лог сможет показать для последующего точного перевода.

                            translatedCore = normalizedCore;

                        }

                    }

                }

            }

            







            if (!string.IsNullOrEmpty(suffix) && !string.IsNullOrEmpty(translatedCore))



            {



                char lastCoreChar = translatedCore[translatedCore.Length - 1];



                if (lastCoreChar == '?' || lastCoreChar == '!' || lastCoreChar == '.')



                {



                    int sIdx = 0;



                    while (sIdx < suffix.Length && suffix[sIdx] == lastCoreChar)



                    {



                        sIdx++;



                    }



                    if (sIdx > 0)



                    {



                        suffix = suffix.Substring(sIdx);



                    }



                }



            }







            // Restore capital letter case if needed

            if (translatedCore.Length > 0 && char.IsUpper(trimmedCore[0]) && char.IsLower(translatedCore[0]))

            {

                translatedCore = char.ToUpper(translatedCore[0]) + translatedCore.Substring(1);

            }



            string result = AssembleCoreWithAffixes(prefix, translatedCore, suffix);
            if (result != null) result = NormalizeRussianText(result);

            translationCache[text] = result;



            return result;



        }







        // 2026-07-06 (v25): вырезает цветокоды классического UI Qud "&X" (& + буква) из строки.

        // Escaped "&&" (литеральный амперсанд) и "& " (амперсанд-пробел) НЕ трогаем.

        // XML-цветоразметка Qud: "<color=#RRGGBBAA>" / "</color>". Используется для построения

        // кандидата без разметки при матчинге паттернов (см. TryTranslatePatternBody).

        private static readonly System.Text.RegularExpressions.Regex ColorTagRegex =
            new System.Text.RegularExpressions.Regex(@"</?color(?:=[^>]*)?>",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        // Открывающий тег Qud-разметки "{{имя|" (имя — что угодно без | и скобок: "c", "rules",
        // "W-Y-Y-Y-w sequence"...). Для построения «голой» версии строки закрывающие "}}"
        // срезаются отдельно простым Replace.
        private static readonly System.Text.RegularExpressions.Regex QudTagPrefixRegex =
            new System.Text.RegularExpressions.Regex(@"\{\{[^|{}]*\|",
                System.Text.RegularExpressions.RegexOptions.Compiled);



        private static string StripAmpColorCodes(string s)

        {

            if (string.IsNullOrEmpty(s) || s.IndexOf('&') < 0) return s;

            var sb = new StringBuilder(s.Length);

            for (int i = 0; i < s.Length; i++)

            {

                if (s[i] == '&' && i + 1 < s.Length && char.IsLetter(s[i + 1])) { i++; continue; }

                sb.Append(s[i]);

            }

            return sb.ToString();

        }



        // ===== ШАБЛОНЫ ИГРЫ (prefix-путь) =====

        // Словарь ШАБЛОНОВ: ключ — оригинальный шаблон с =переменными= игры ДО подстановки.

        // Отдельный от staticDictionary, потому что подменять шаблон в Message можно только

        // после проверки безопасности (см. BuildTemplateDictionary) — это влияет на поведение

        // игры, а не только на отображение.

        public static readonly ConcurrentDictionary<string, string> templateDictionary =

            new ConcurrentDictionary<string, string>(StringComparer.Ordinal);



        private static readonly System.Text.RegularExpressions.Regex GameVarRegex =

            new System.Text.RegularExpressions.Regex(@"=([a-zA-Zа-яА-Я][^=]*)=",

                System.Text.RegularExpressions.RegexOptions.Compiled);



        // Имена переменных (до первого ':'), отсортированные. Именно ИМЯ решает, что подставит

        // игра; содержимое после ':' — литералы, которые переводить МОЖНО и НУЖНО

        // (=ifplayerplural:ye:thee= -> =ifplayerplural:вам:тебе=), поэтому сравниваем только имена.

        private static List<string> GameVarHeads(string s)

        {

            var list = new List<string>();

            foreach (System.Text.RegularExpressions.Match m in GameVarRegex.Matches(s))

            {

                string inner = m.Groups[1].Value;

                int c = inner.IndexOf(':');

                list.Add(c >= 0 ? inner.Substring(0, c) : inner);

            }

            list.Sort(StringComparer.Ordinal);

            return list;

        }



        // Собираем карту шаблонов из общего словаря ОДИН раз при инициализации.

        // Берём запись, только если набор имён переменных в переводе ТОЧНО совпадает с оригиналом.

        // Иначе игра подставит значение не туда (или не подставит вовсе) — а это уже поломка

        // логики, а не косметика. Замер по текущему словарю: годны ~10730 из ~11159 (96%).

        private static void BuildTemplateDictionary()

        {

            try

            {

                templateDictionary.Clear();

                int skipped = 0;

                foreach (var kv in staticDictionary)

                {

                    string key = kv.Key, val = kv.Value;

                    if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(val)) continue;

                    if (key.IndexOf('=') < 0) continue;

                    var kh = GameVarHeads(key);

                    if (kh.Count == 0) continue;

                    var vh = GameVarHeads(val);

                    bool ok = true;
                    for (int i = 0; i < vh.Count; i++)
                    {
                        if (string.Equals(vh[i], "ifplayerplural", StringComparison.Ordinal)) continue;
                        if (!kh.Contains(vh[i])) { ok = false; break; }
                    }
                    if (!ok && kh.Count == 1 && kh[0] == "subject.Does"
                        && vh.Count == 1 && vh[0] == "subject.T"
                        && key.IndexOf("=subject.Does:slip=", StringComparison.Ordinal) >= 0)
                    {
                        ok = true;
                    }
                    if (!ok) { skipped++; continue; }

                    templateDictionary[key] = val;
                }

                LogInfo("[RussianLocalization] Templates ready: " + templateDictionary.Count +
                        " (skipped " + skipped + " — переменные перевода отсутствуют в оригинале).");

            }

            catch (Exception ex)

            {

                LogError("[RussianLocalization] BuildTemplateDictionary failed: " + ex.Message);

            }

        }



        // Старые установленные словари могли оставить русские формы фунта:

        // "фнт.", "фунтов", "фунт", "фунта" и т. п. В проекте принята

        // единообразная отображаемая единица "кг", поэтому нормализуем все

        // такие хвосты в одном месте после словарного перевода.

        private static readonly System.Text.RegularExpressions.Regex PoundUnitsRegex =

            new System.Text.RegularExpressions.Regex(

                @"(?<![\p{L}\d])(?<number>\d+(?:[.,]\d+)?)\s*(?<unit>фнт\.?|фн\.|фунтов|фунта|фунт)(?![\p{L}])",

                System.Text.RegularExpressions.RegexOptions.Compiled);



        // Убирает остатки старой русской формы единицы после перевода.

        private static string NormalizeRussianPounds(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;

            // Быстрый выход: подавляющее большинство строк веса не содержат вовсе.

            if (text.IndexOf("фнт", StringComparison.Ordinal) < 0 &&

                text.IndexOf("фунт", StringComparison.Ordinal) < 0 &&

                text.IndexOf("фн.", StringComparison.Ordinal) < 0) return text;



            return PoundUnitsRegex.Replace(text, m =>

            {

                string number = m.Groups["number"].Value;

                return number + " кг";

            });

        }



        // Английские связки, местоимения и союзы — надёжный признак развёрнутой прозы.

        // Цветовая разметка иногда разбивает предложение на фрагменты без глагола

        // (например, "don't care about you, but"); без этих маркеров такой фрагмент

        // просачивается в уже переведённую русскую строку.

        private static readonly HashSet<string> EnglishProseMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)

        {

            "is", "are", "was", "were", "be", "been", "being", "am",

            "has", "have", "had", "will", "would", "shall", "should",

            "can", "could", "may", "might", "must", "does", "do", "did",

            "but", "and", "or", "the", "this", "that", "your", "you", "yours", "they", "their",

            "no", "yes", "what", "why", "how", "who", "where", "when",

            "don't", "doesn't", "won't", "can't", "not"

        };



        // 2026-07-17: ПРИЧИНА «Я ЕСТЬ ГРУТ». Замер по word_replacements.txt (1181 замена):

        // этот признак отделяет прозу от строк вида «метка: данные», и решает вопрос

        // «пословно или не трогать» по данным, а не на глаз:

        //   • 39 уникальных предложений с этим признаком -> пословный перевод даёт мусор

        //     («pig farmer slouches in the heat. A beaten, leather hat is pulled low...» ->

        //      «свиновод сутулится в жар. A beaten, кожаный шляпа is pulled низкий»).

        //     При этом он НЕ достигает ни одной цели: грамматику ломает целиком, а английский

        //     всё равно остаётся в 62% таких строк (убирает лишь 83% английских слов).

        //     Плюс 5 коротких строк того же класса («has restocked her inventory» ->

        //     «имеет пополнен её инвентарь») — поэтому проверка стоит ДО лимита по словам.

        //   • 218 строк без этого признака -> пословный перевод ПОЛЕЗЕН и их трогать нельзя

        //     («{{C|Last saved:}} Sunday, 12 July 2026» -> «Последнее сохранение: Воскресенье,

        //      12 июля 2026», «hulking baboon slips on the gel» -> «громадный бабуин скользит

        //      на гель»). Именно поэтому глушим не «длинные строки», а именно прозу.

        // Для прозы возвращаем английский как есть: читаемый оригинал лучше нечитаемой каши.

        // Это ВРЕМЕННАЯ сетка безопасности — настоящее лечение только одно: перевод фразы

        // целиком в dictionary.json, тогда до пословного прохода дело вообще не дойдёт.

        private static bool IsEnglishProse(string text)

        {

            if (string.IsNullOrEmpty(text)) return false;

            int i = 0, len = text.Length;

            while (i < len)

            {

                while (i < len && !char.IsLetter(text[i])) i++;

                int start = i;

                while (i < len && char.IsLetter(text[i])) i++;

                if (i > start && i - start <= 6)

                {

                    if (EnglishProseMarkers.Contains(text.Substring(start, i - start))) return true;

                }

            }

            return false;

        }



        private static bool IsHigherQualityWordTranslation(string candidate, string existing)

        {

            if (string.IsNullOrEmpty(candidate)) return false;

            if (string.IsNullOrEmpty(existing)) return true;



            int candidateCyrillic = 0;

            int existingCyrillic = 0;

            int candidateLatin = 0;

            int existingLatin = 0;



            foreach (char c in candidate)

            {

                if ((c >= '\u0400' && c <= '\u04FF') || c == '\u0451' || c == '\u0401') candidateCyrillic++;

                else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) candidateLatin++;

            }

            foreach (char c in existing)

            {

                if ((c >= '\u0400' && c <= '\u04FF') || c == '\u0451' || c == '\u0401') existingCyrillic++;

                else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) existingLatin++;

            }



            // Only resolve an unambiguous language-quality regression. Do not try

            // to choose between two legitimate Russian variants or between proper

            // names that intentionally contain Latin characters.

            return candidateCyrillic > 0 && existingCyrillic == 0 && candidateLatin <= existingLatin;

        }



        private static readonly Dictionary<string, MorphCase> WordFallbackPrepCases =
            new Dictionary<string, MorphCase>(StringComparer.OrdinalIgnoreCase)
        {
            { "к", MorphCase.Dat }, { "ко", MorphCase.Dat }, { "по", MorphCase.Dat },
            { "от", MorphCase.Gen }, { "у", MorphCase.Gen }, { "для", MorphCase.Gen },
            { "без", MorphCase.Gen }, { "из", MorphCase.Gen }, { "до", MorphCase.Gen },
            { "мимо", MorphCase.Gen }, { "около", MorphCase.Gen }, { "возле", MorphCase.Gen },
            { "после", MorphCase.Gen }, { "кроме", MorphCase.Gen }, { "против", MorphCase.Gen },
            { "из-за", MorphCase.Gen }, { "из-под", MorphCase.Gen },
            { "при", MorphCase.Prep },
            { "над", MorphCase.Ins }, { "перед", MorphCase.Ins }, { "между", MorphCase.Ins },
            { "через", MorphCase.Acc }, { "про", MorphCase.Acc }, { "сквозь", MorphCase.Acc }
        };

        private static string TryWordReplacement(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            // 2026-12-11: пословный проход не должен видеть игровые токены. Проверка
            // «слово заканчивается на '='» ниже спасает только голый =name=: токен
            // в скобках ("[=modifier=]") и токен с '|' ("=radius|color:C=") она
            // пропускает, после чего word_dictionary переводит ИМЯ токена.
            var protectedTokens = new List<string>();
            string maskedText = MaskGameTokensForWordPass(text, protectedTokens);

            string[] words = maskedText.Split(' ');
            if (words.Length == 0) return text;

            // Слова результата + пометка «слово взято из word_dictionary» (лемма в именительном).
            // Пометка нужна проходу склонения после предлогов ниже: чужой (уже русский) текст
            // источника не трогаем — там падеж может быть уже верным.
            var outWords = new List<string>(words.Length + 4);
            var freshWord = new List<bool>(words.Length + 4);
            int wordIdx = 0;

            while (wordIdx < words.Length)
            {
                // Защита игровой разметки: слово, начинающееся с "{{" (например "{{rules|"),
                // никогда не переводим — иначе служебный токен ("rules" -> "правила")
                // ломает разметку, которую парсит игра.
                if (words[wordIdx].StartsWith("{{"))
                {
                    outWords.Add(words[wordIdx]);
                    freshWord.Add(false);
                    wordIdx++;
                    continue;
                }
                // 2026-07-22: Защита плейсхолдеров подстановки движка. Символы $ * = срезаются как
                // краевая пунктуация, поэтому "$focus" даёт ядро "focus"->"фокус"->сборка "$фокус",
                // а "*CultSymbol*"->"*КультСимвол*", "=name="->"=имя=" — рантайм-подстановка ломается.
                // Такие токены (начинается с '$'; касается '*' на краю; обёрнут в '=...=') НИКОГДА
                // не переводим — оставляем как есть. Живой текст такими маркерами не начинается.
                {
                    string wtok = words[wordIdx];
                    int wlen = wtok.Length;
                    if (wlen > 0 &&
                        (wtok[0] == '$' ||
                         wtok[0] == '*' || wtok[wlen - 1] == '*' ||
                         (wlen > 1 && (wtok[0] == '=' || wtok[wlen - 1] == '='))))
                    {
                        outWords.Add(wtok);
                        freshWord.Add(false);
                        wordIdx++;
                        continue;
                    }
                }
                string bestMatch = null;
                int bestLen = 0;

                for (int seqLen = 3; seqLen >= 1; seqLen--)
                {
                    if (wordIdx + seqLen > words.Length) continue;

                    string candidate = string.Join(" ", words, wordIdx, seqLen);
                    // 2026-07-06 (v25): цветокоды классического UI "&X" (& + буква) раньше прилипали
                    // к слову — "&Ysteel&y" давало core="Ysteel&y" (буква цвета 'Y' не срезалась как
                    // пунктуация) → нет в словаре → материал/слово не переводились (это ~73% франкенов
                    // в боевом логе и названиях предметов). Теперь на краях потребляем "&X" как
                    // пунктуацию, а внутренние коды вырезаем из ключа словаря (StripAmpColorCodes).
                    int start = 0;
                    while (start < candidate.Length)
                    {
                        char sc = candidate[start];
                        if (sc == '&' && start + 1 < candidate.Length && candidate[start + 1] == '&') { start += 2; continue; } // экранированный &&
                        if (sc == '&' && start + 1 < candidate.Length && char.IsLetter(candidate[start + 1])) { start += 2; continue; } // цветокод &X
                        if (!char.IsLetterOrDigit(sc)) { start++; continue; }
                        break;
                    }
                    int end = candidate.Length;
                    while (end > start)
                    {
                        char ec = candidate[end - 1];
                        if (end - 2 >= start && candidate[end - 2] == '&' && candidate[end - 1] == '&') { end -= 2; continue; } // экранированный &&
                        if (end - 2 >= start && candidate[end - 2] == '&' && char.IsLetter(ec)) { end -= 2; continue; } // цветокод &X
                        if (!char.IsLetterOrDigit(ec)) { end--; continue; }
                        break;
                    }

                    if (start >= end) continue; // Only punctuation/symbols, skip core lookup

                    string leadingPunct = candidate.Substring(0, start);
                    string trailingPunct = candidate.Substring(end);
                    string core = candidate.Substring(start, end - start);
                    // Ключ поиска — без внутренних "&X" кодов (например "steel&y long" → "steel long").
                    string lookupCore = core.IndexOf('&') >= 0 ? StripAmpColorCodes(core) : core;

                    string translation = null;
                    if (wordDictionary.TryGetValue(lookupCore, out translation) ||
                        wordDictionary.TryGetValue(lookupCore.ToLower(), out translation))
                    {
                        if (translation != null)
                        {
                            // Match case of the core (по очищенному от цветокодов ключу)
                            bool isAllLower = true, isAllUpper = true;
                            for (int c = 0; c < lookupCore.Length; c++)
                            {
                                if (char.IsUpper(lookupCore[c])) isAllLower = false;
                                if (char.IsLower(lookupCore[c])) isAllUpper = false;
                            }

                            string finalCoreTrans = translation;
                            if (isAllLower) finalCoreTrans = finalCoreTrans.ToLower();
                            else if (isAllUpper) finalCoreTrans = finalCoreTrans.ToUpper();
                            else if (finalCoreTrans.Length > 0 && lookupCore.Length > 0 && char.IsUpper(lookupCore[0]))
                                finalCoreTrans = char.ToUpper(finalCoreTrans[0]) + finalCoreTrans.Substring(1);

                            bestMatch = leadingPunct + finalCoreTrans + trailingPunct;
                            bestLen = seqLen;
                            break;
                        }
                    }
                }

                if (bestMatch != null)
                {
                    // Пустой перевод (артикли the/a/an -> "") просто выпадает из результата —
                    // раньше на его месте оставался двойной пробел.
                    // freshWord=true (лемма, можно склонять) — ТОЛЬКО для однословных значений.
                    // Части многословного значения («handed» -> «с руками») — авторский текст
                    // уже в нужной форме: проходы склонения ниже превращали его в кашу
                    // («с руками» -> «с рука», голова пары не находится из-за предлога).
                    string[] pieces = bestMatch.Split(' ');
                    int nonEmpty = 0;
                    foreach (string pc in pieces) if (pc.Length > 0) nonEmpty++;
                    bool singleWordValue = nonEmpty == 1;
                    foreach (string piece in pieces)
                    {
                        if (piece.Length == 0) continue;
                        outWords.Add(piece);
                        freshWord.Add(singleWordValue);
                    }
                    wordIdx += bestLen;
                }
                else
                {
                    outWords.Add(words[wordIdx]);
                    freshWord.Add(false);
                    wordIdx++;
                }
            }

            // Согласование рода внутри свежих пар «прил. + сущ.»: «задний кость» -> «задняя
            // кость», «безупречный электроника» -> «безупречная электроника». Это нормализация
            // в именительном; проходы ниже (предлоги, числительные) при необходимости переведут
            // пару в свой падеж. Одиночные слова Decline в именительном не трогает — пустой ход.
            for (int i = 0; i + 1 < outWords.Count; i++)
            {
                if (!freshWord[i] || !freshWord[i + 1]) continue;
                if (TryDeclineFreshAt(outWords, freshWord, i, MorphCase.Nom, MorphNumber.Singular)) i++;
            }

            // Склонение после ОДНОЗНАЧНЫХ предлогов: «падает к земля» -> «падает к земле»,
            // «к глубокая пещера» -> «к глубокой пещере» (пары «прил. + сущ.» — тоже).
            // Только для слов, взятых из word_dictionary на этом же проходе (см. freshWord).
            for (int i = 0; i + 1 < outWords.Count; i++)
            {
                MorphCase prepCase;
                if (!WordFallbackPrepCases.TryGetValue(outWords[i], out prepCase)) continue;
                TryDeclineFreshAt(outWords, freshWord, i + 1, prepCase, MorphNumber.Singular);
            }

            // Согласование с числительными: «6000 единицы» -> «6000 единиц»,
            // «3 глубокие слои» -> «3 глубоких слоёв». Русское правило: 1 -> им.ед. (лемма
            // и так такая), 2-4 -> род.ед., 0/5-20/25-30... -> род.мн.
            // ponytail: применяем только ветку род.мн. — для 2-4 словарь часто уже хранит
            // паукальную форму («единицы»), и лишнее склонение сделало бы хуже; расширить,
            // если «3 единица» начнёт мозолить глаза. Только слова из word_dictionary (freshWord).
            for (int i = 0; i + 1 < outWords.Count; i++)
            {
                // Краевую пунктуацию срезаем с ОБЕИХ сторон: "[12000" из "Discharge [12000
                // charge]" иначе не парсится и правило молча не срабатывает.
                string numTok = outWords[i].Trim('[', ']', '(', ')', ',', ';', ':');
                long n;
                // > 9 цифр = не игровое количество (id, сиды) — и заведомо без переполнения long.
                if (numTok.Length == 0 || numTok.Length > 9 || !long.TryParse(numTok, out n) || n < 0) continue;
                int mod100 = (int)(n % 100), mod10 = (int)(n % 10);
                bool genPl = (mod100 >= 11 && mod100 <= 14) || mod10 == 0 || mod10 >= 5;
                if (!genPl) continue;
                TryDeclineFreshAt(outWords, freshWord, i + 1, MorphCase.Gen, MorphNumber.Plural);
            }

            string result = string.Join(" ", outWords);
            try
            {
                result = MorphologyService.Decline(result, MorphCase.Nom);
            }
            catch (Exception ex)
            {
                LogError("[RussianLocalization] Word replacement declension failed: " + ex.Message);
            }
            return RestoreGameTokensAfterWordPass(result, protectedTokens);
        }

        // Маркеры маскировки: \u0001T<n>\u0002. Без пробелов и '=', поэтому остаются
        // одним «словом» для Split(' ') и не находятся в word_dictionary.
        private static string MaskGameTokensForWordPass(string text, List<string> tokens)
        {
            var sb = new StringBuilder(text.Length + 16);
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];

                if (c == '=')
                {
                    int end = text.IndexOf('=', i + 1);
                    int nl = text.IndexOf('\n', i + 1);
                    if (end > i + 1 && (nl < 0 || end < nl) && end - i <= 301)
                    {
                        tokens.Add(text.Substring(i, end - i + 1));
                        sb.Append('\u0001').Append('T').Append(tokens.Count - 1).Append('\u0002');
                        i = end + 1;
                        continue;
                    }
                }

                if (c == '{' && i + 1 < text.Length && text[i + 1] == '{')
                {
                    int end = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                    if (end > i)
                    {
                        tokens.Add(text.Substring(i, end - i + 2));
                        sb.Append('\u0001').Append('T').Append(tokens.Count - 1).Append('\u0002');
                        i = end + 2;
                        continue;
                    }
                }

                if (c == '[' && i + 2 < text.Length && text[i + 2] == ']' &&
                    char.IsLetterOrDigit(text[i + 1]))
                {
                    tokens.Add(text.Substring(i, 3));
                    sb.Append('\u0001').Append('T').Append(tokens.Count - 1).Append('\u0002');
                    i += 3;
                    continue;
                }

                if (c == '\n' || c == '\r')
                {
                    tokens.Add(c.ToString());
                    sb.Append('\u0001').Append('T').Append(tokens.Count - 1).Append('\u0002');
                    i++;
                    continue;
                }

                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        private static string RestoreGameTokensAfterWordPass(string text, List<string> tokens)
        {
            if (string.IsNullOrEmpty(text) || tokens == null || tokens.Count == 0) return text;

            for (int i = tokens.Count - 1; i >= 0; i--)
                text = text.Replace("\u0001T" + i + "\u0002", tokens[i]);

            if (text.IndexOf('\u0001') >= 0)
            {
                var sb = new StringBuilder(text.Length);
                int i = 0;
                while (i < text.Length)
                {
                    if (text[i] == '\u0001')
                    {
                        int end = text.IndexOf('\u0002', i + 1);
                        if (end > i + 1 && text[i + 1] == 'T')
                        {
                            int idx;
                            if (int.TryParse(text.Substring(i + 2, end - i - 2), out idx) &&
                                idx >= 0 && idx < tokens.Count)
                            {
                                sb.Append(tokens[idx]);
                                i = end + 1;
                                continue;
                            }
                        }
                    }
                    sb.Append(text[i]);
                    i++;
                }
                text = sb.ToString();
            }
            return text;
        }

        // Границы «ядра» токена: краевую пунктуацию, экранированные "&&" и цветокоды "&X"
        // потребляем ровно как скан кандидатов TryWordReplacement (ядро — буквы и цифры),
        // иначе буква кода прилипает к слову и склонение молча не срабатывает.
        private static void StripWordEdges(string tok, out int cs, out int ce)
        {
            cs = 0; ce = tok.Length;
            while (cs < ce)
            {
                if (tok[cs] == '&' && cs + 1 < ce && tok[cs + 1] == '&') { cs += 2; continue; }
                if (tok[cs] == '&' && cs + 1 < ce && char.IsLetter(tok[cs + 1])) { cs += 2; continue; }
                if (!char.IsLetterOrDigit(tok[cs])) { cs++; continue; }
                break;
            }
            while (ce > cs)
            {
                if (ce - 2 >= cs && tok[ce - 2] == '&' && tok[ce - 1] == '&') { ce -= 2; continue; }
                if (ce - 2 >= cs && tok[ce - 2] == '&' && char.IsLetter(tok[ce - 1])) { ce -= 2; continue; }
                if (!char.IsLetterOrDigit(tok[ce - 1])) { ce--; continue; }
                break;
            }
        }

        // Склоняет слово outWords[idx] (или пару «прилагательное + существительное»
        // outWords[idx..idx+1], когда оба токена свежие и без пунктуации между ними)
        // в заданный падеж/число. Трогает ТОЛЬКО токены, взятые из word_dictionary на
        // текущем проходе (freshWord) — уже-русский текст источника не портим.
        // Decline сам отказывается от латиницы, чисел и сложных фраз, поэтому неудача
        // безопасна: токены остаются как были.
        private static bool TryDeclineFreshAt(List<string> outWords, List<bool> freshWord,
            int idx, MorphCase targetCase, MorphNumber number)
        {
            if (idx >= outWords.Count || !freshWord[idx]) return false;
            string first = outWords[idx];
            int cs, ce;
            StripWordEdges(first, out cs, out ce);
            if (cs >= ce) return false;
            string core1 = first.Substring(cs, ce - cs);

            // Пара «прил. + сущ.»: пробуем склонить фразой, если следующий токен тоже свежий,
            // а у текущего нет хвостовой пунктуации (запятая/скобка рвёт именную группу).
            // Однобуквенное ядро («о», «с» из словарных значений) прилагательным быть не может —
            // пару не образуем, чтобы Decline не выбрал ложную голову.
            if (core1.Length >= 2 && ce == first.Length && idx + 1 < outWords.Count && freshWord[idx + 1])
            {
                string second = outWords[idx + 1];
                int cs2, ce2;
                StripWordEdges(second, out cs2, out ce2);
                if (cs2 < ce2)
                {
                    string core2 = second.Substring(cs2, ce2 - cs2);
                    try
                    {
                        string pair = core1 + " " + core2;
                        string declinedPair = MorphologyService.Decline(pair, targetCase, number);
                        if (!string.IsNullOrEmpty(declinedPair) && declinedPair != pair)
                        {
                            int sp = declinedPair.IndexOf(' ');
                            if (sp > 0 && declinedPair.IndexOf(' ', sp + 1) < 0)
                            {
                                outWords[idx] = first.Substring(0, cs) + declinedPair.Substring(0, sp) + first.Substring(ce);
                                outWords[idx + 1] = second.Substring(0, cs2) + declinedPair.Substring(sp + 1) + second.Substring(ce2);
                                return true;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogError("[RussianLocalization] Pair declension failed for '" + core1 + " " + core2 + "': " + ex.Message);
                    }
                }
            }

            try
            {
                string declined = MorphologyService.Decline(core1, targetCase, number);
                if (!string.IsNullOrEmpty(declined) && declined != core1)
                {
                    outWords[idx] = first.Substring(0, cs) + declined + first.Substring(ce);
                    return true;
                }
            }
            catch (Exception ex)
            {
                LogError("[RussianLocalization] Declension failed for '" + core1 + "': " + ex.Message);
            }
            return false;
        }



        private static bool ContainsCyrillic(string text)

        {

            bool hasCyrillic, hasEnglish;

            ScanAlpha(text, out hasCyrillic, out hasEnglish);

            return hasCyrillic;

        }



        /// <summary>

        /// Internal-доступ к ContainsCyrillic для других классов внутри сборки (FontUtils).

        /// </summary>

        internal static bool ContainsCyrillicInternal(string text) => ContainsCyrillic(text);



        /// <summary>

        /// Однопроходное определение наличия кириллических и латинских букв в строке.

        /// Заменяет два вызова ContainsCyrillic + ContainsEnglish в горячих путях.

        /// Пропускает XML-теги цвета и фигурные скобки Qud разметки, чтобы не ломать

        /// определение языка для переведенного текста.

        /// </summary>

        private static void ScanAlpha(string text, out bool hasCyrillic, out bool hasEnglish)

        {

            hasCyrillic = false;

            hasEnglish = false;

            if (string.IsNullOrEmpty(text)) return;



            int i = 0;

            int len = text.Length;

            while (i < len)

            {

                // Skip XML-like tags <color=...> or </color>

                if (text[i] == '<')

                {

                    int closeIdx = text.IndexOf('>', i);

                    if (closeIdx > i)

                    {

                        i = closeIdx + 1;

                        continue;

                    }

                }

                // Skip Qud markup tag prefix {{tag|

                if (i < len - 1 && text[i] == '{' && text[i + 1] == '{')

                {

                    int pipeIdx = text.IndexOf('|', i + 2);

                    int closeBraceIdx = text.IndexOf("}}", i + 2);

                    if (pipeIdx > i && (closeBraceIdx == -1 || pipeIdx < closeBraceIdx))

                    {

                        i = pipeIdx + 1;

                        continue;

                    }

                    else if (closeBraceIdx > i)

                    {

                        i = closeBraceIdx + 2;

                        continue;

                    }

                }

                // Skip closing }}
                if (i < len - 1 && text[i] == '}' && text[i + 1] == '}')
                {
                    i += 2;
                    continue;
                }

                // Skip Qud legacy color codes &c and ^c
                if ((text[i] == '&' || text[i] == '^') && i < len - 1)
                {
                    char next = text[i + 1];
                    if ((next >= 'a' && next <= 'z') || (next >= 'A' && next <= 'Z'))
                    {
                        i += 2;
                        continue;
                    }
                }

                // Пропускаем хоткеи в скобках [c], [l], [Space], [Tab], [=commandKey:...=], чтобы они не считались непереведённым английским текстом
                if (text[i] == '[')
                {
                    int closeBracket = text.IndexOf(']', i);
                    if (closeBracket > i && closeBracket - i <= 60)
                    {
                        string inner = text.Substring(i + 1, closeBracket - i - 1).Trim();
                        string cleanInner = inner;
                        if (cleanInner.IndexOf('<') >= 0 || cleanInner.IndexOf('{') >= 0)
                        {
                            cleanInner = TagRegex.Replace(cleanInner, "");
                            int pipe = cleanInner.LastIndexOf('|');
                            if (pipe >= 0) cleanInner = cleanInner.Substring(pipe + 1);
                            cleanInner = cleanInner.Replace("{", "").Replace("}", "").Trim();
                        }
                        if (!cleanInner.Equals("end", StringComparison.OrdinalIgnoreCase) && (cleanInner.Length == 1 || IsHotkeyLiteralKey(cleanInner) || IsKeyName(cleanInner.ToLowerInvariant()) || inner.IndexOf("commandKey:", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            i = closeBracket + 1;
                            continue;
                        }
                    }
                }



                char c = text[i];

                if (!hasCyrillic && ((c >= '\u0430' && c <= '\u044f') || (c >= '\u0410' && c <= '\u042f') || c == '\u0451' || c == '\u0401'))

                {

                    hasCyrillic = true;

                }

                else if (!hasEnglish && ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')))

                {

                    hasEnglish = true;

                }

                if (hasCyrillic && hasEnglish) return;

                i++;

            }

        }



        private static bool ContainsEnglish(string text)

        {

            bool hasCyrillic, hasEnglish;

            ScanAlpha(text, out hasCyrillic, out hasEnglish);

            return hasEnglish;

        }



        private static readonly HashSet<char> StrippedPunctuationChars = new HashSet<char>
        {
            '.', ',', '!', '?', ':', ';', '~', '"', '\'', '(', ')', '[', ']', '—', '–', '…', ' ', '\t', '\r', '\n', '\u00A0', '\u2007', '\u200B', '\u202F'
        };

        public static string RestoreStrippedPunctuation(string original, string key, string translation)
        {
            if (string.IsNullOrEmpty(original) || string.IsNullOrEmpty(key) || string.IsNullOrEmpty(translation))
                return translation;

            int origStart = 0;
            int keyStart = 0;
            while (origStart < original.Length && StrippedPunctuationChars.Contains(original[origStart]))
            {
                if (keyStart < key.Length && original[origStart] == key[keyStart])
                {
                    keyStart++;
                }
                origStart++;
            }
            int leadLen = origStart - keyStart;
            string leadPunct = (leadLen > 0 && leadLen <= original.Length) ? original.Substring(0, leadLen) : "";

            int origEnd = original.Length - 1;
            int keyEnd = key.Length - 1;
            while (origEnd >= 0 && StrippedPunctuationChars.Contains(original[origEnd]))
            {
                if (keyEnd >= 0 && original[origEnd] == key[keyEnd])
                {
                    keyEnd--;
                }
                origEnd--;
            }
            int trailIndex = origEnd + 1 + (key.Length - 1 - keyEnd);
            string trailPunct = (trailIndex >= 0 && trailIndex < original.Length) ? original.Substring(trailIndex) : "";

            if (leadPunct.Length > 0 && !translation.StartsWith(leadPunct, StringComparison.Ordinal))
                translation = leadPunct + translation;
            if (trailPunct.Length > 0 && !translation.EndsWith(trailPunct, StringComparison.Ordinal))
                translation = translation + trailPunct;
            return translation;
        }



        public static string SuperNormalize(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;



            StringBuilder sb = new StringBuilder(text.Length);

            bool lastWasSpace = false;



            for (int i = 0; i < text.Length; i++)

            {

                char c = text[i];



                if (char.IsWhiteSpace(c))

                {

                    if (!lastWasSpace) { sb.Append(' '); lastWasSpace = true; }

                }

                else if (!char.IsPunctuation(c) || c == '{' || c == '}' || c == '[' || c == ']' || c == '|' || c == '<' || c == '>')

                {

                    sb.Append(char.ToLowerInvariant(c));

                    lastWasSpace = false;

                }

            }



            return sb.ToString().Trim();

        }







        // 2026-07-23 (Guard C): журнал подозрительных записей словаря. Пишем ТОЛЬКО в

        // Documents\CavesOfQud_RU_Logs — в папке мода лишних файлов быть не должно.

        private static void LogSuspiciousDictionaryEntry(string key, string value, string reason)

        {

            try

            {

                string docsPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

                if (string.IsNullOrEmpty(docsPath)) return;

                string targetFolder = Path.Combine(docsPath, "CavesOfQud_RU_Logs");

                if (!Directory.Exists(targetFolder)) Directory.CreateDirectory(targetFolder);

                string oneLineKey = (key ?? "").Replace("\r", " ").Replace("\n", "\\n");

                string oneLineVal = (value ?? "").Replace("\r", " ").Replace("\n", "\\n");

                File.AppendAllText(Path.Combine(targetFolder, "dict_suspicious.txt"),

                    "[" + reason + "] KEY(" + oneLineKey.Length + "): " + oneLineKey + Environment.NewLine +

                    "    VAL(" + oneLineVal.Length + "): " + oneLineVal + Environment.NewLine,

                    Encoding.UTF8);

            }

            catch {}

        }



        private static void AppendToLogFile(string filename, string content)



        {



            // Не пишем all_gameplay_texts.txt в папку мода — только в Documents

            bool externalLog = filename == "all_gameplay_texts.txt" || filename == "translation_defects.txt" || filename == "slow_operations.txt" || filename == "untranslated_gameplay.txt" || filename == "untranslated.txt" || filename == "word_replacements.txt" || filename == "gameplay_review.txt" || filename == "ascii_input_cyrillic.txt";

            if (!externalLog && !string.IsNullOrEmpty(CachedModPath))



            {



                try



                {



                    string logPath = Path.Combine(CachedModPath, filename);



                    File.AppendAllText(logPath, content, Encoding.UTF8);



                }



                catch (Exception ex)



                {



                    LogError("[RussianLocalization] Failed to write log " + filename + ": " + ex.Message);



                }



            }







            // Пишем в Документы пользователя ТОЛЬКО all_gameplay_texts.txt с датой в имени



            if (!externalLog) return;







            try



            {



                string docsPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);



                if (!string.IsNullOrEmpty(docsPath))



                {



                    string targetFolder = Path.Combine(docsPath, "CavesOfQud_RU_Logs");



                    if (!Directory.Exists(targetFolder))



                    {



                        Directory.CreateDirectory(targetFolder);



                    }



                    

                    // Используем имя файла с датой

                    string logFileName = filename == "all_gameplay_texts.txt" && !string.IsNullOrEmpty(GameplayLogFileName)

                        ? GameplayLogFileName

                        : filename;

                    string logPath = Path.Combine(targetFolder, logFileName);



                    File.AppendAllText(logPath, content, Encoding.UTF8);



                }



            }



            catch (Exception ex)

            {

                LogError("[RussianLocalization] Failed to write to MyDocuments log: " + ex.Message + "\n" + ex.StackTrace);

            }



        }







        private static void LogUntranslated(string text)

        {

            try

            {

                if (string.IsNullOrEmpty(text)) return;



                string trimmed = text.Trim();



                if (trimmed.Length < 3) return;



                if (IsJunkText(trimmed)) return;



                if (trimmed.StartsWith("<") && trimmed.EndsWith(">")) return;



                if (trimmed.StartsWith("{{") && trimmed.EndsWith("}}")) return;



                // ConcurrentDictionary.TryAdd атомарен и не требует lock.

                if (loggedStrings.TryAdd(trimmed, 0))

                {

                    AppendToLogFile("untranslated.txt", trimmed + Environment.NewLine);

                }

            }

            catch {}

        }







        private static void LogWordReplacement(string original, string replaced)

        {

            try

            {

                if (string.IsNullOrEmpty(original) || original == replaced) return;



                // ConcurrentDictionary.TryAdd атомарен и не требует lock.

                if (loggedReplacements.TryAdd(original, 0))

                {

                    string logEntry = "[Original]: " + original + Environment.NewLine +

                                      "[Replaced]: " + replaced + Environment.NewLine +

                                      "--------------------------------------------------" + Environment.NewLine;

                    AppendToLogFile("word_replacements.txt", logEntry);

                }

            }

            catch {}

        }



        // Структурная подпись для QA-валидатора: разметка сравнивается как структура, а не как
        // «мешок» токенов. {{tag|...}} даёт вклад только именем тега и числом закрывающих }},
        // поэтому перевод СОДЕРЖИМОГО тега ({{g|[begin trade]}} -> {{g|[начать торговлю]}})
        // больше не считается дефектом, а реальная потеря обёртки ({{K|[End]}} -> [Конец]) видна.
        private static readonly System.Text.RegularExpressions.Regex RuntimeTagOpenRegex =
            new System.Text.RegularExpressions.Regex(@"\{\{([A-Za-z0-9_#^&\-]+)\|", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex RuntimeColorTagRegex =
            new System.Text.RegularExpressions.Regex(@"</?color(?:=[^>]*)?>", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex RuntimeInlinePlaceholderRegex =
            new System.Text.RegularExpressions.Regex(@"\{\d+\}|\{[A-Za-z_][A-Za-z0-9_]*\}|%[A-Za-z_][A-Za-z0-9_]*%|%\d+|=[A-Za-z_][A-Za-z0-9_.]*=", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static string GetRuntimePlaceholderSignature(string text)

        {

            if (string.IsNullOrEmpty(text)) return "";



            var tags = new List<string>();

            foreach (System.Text.RegularExpressions.Match m in RuntimeTagOpenRegex.Matches(text)) tags.Add("{{" + m.Groups[1].Value + "|");

            tags.Sort(StringComparer.Ordinal);



            var colors = new List<string>();

            foreach (System.Text.RegularExpressions.Match m in RuntimeColorTagRegex.Matches(text)) colors.Add(m.Value.StartsWith("</") ? "/color" : "color");

            colors.Sort(StringComparer.Ordinal);



            var inline = new List<string>();

            foreach (System.Text.RegularExpressions.Match m in RuntimeInlinePlaceholderRegex.Matches(text)) inline.Add(m.Value);

            inline.Sort(StringComparer.Ordinal);



            return "tags=" + string.Join(",", tags.ToArray()) +
                   "|close=" + CountOccurrences(text, "}}") +
                   "|color=" + string.Join(",", colors.ToArray()) +
                   "|inline=" + string.Join(",", inline.ToArray());

        }

        private static int CountOccurrences(string haystack, string needle)

        {

            if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle)) return 0;

            int count = 0, idx = 0;

            while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)

            {

                count++;

                idx += needle.Length;

            }

            return count;

        }

        // 2026-12-11: СТРАХОВКА ЦВЕТНОСТИ. Если перевод потерял/добавил цветовые теги,
        // &-коды или {{...}}-обёртки, лучше вернуть оригинал, чем получить «протёкший» цвет.
        private static readonly System.Text.RegularExpressions.Regex BraceTagRegex =
            new System.Text.RegularExpressions.Regex(@"\{\{([A-Za-z0-9_]+)\|",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex EqTokenRegex =
            new System.Text.RegularExpressions.Regex(@"=[^=\r\n]{1,300}=",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        // Имена переменных, у которых содержимое — технический идентификатор (иконка, клавиша),
        // его нельзя переводить вообще: =glyph:ChargenBullet=, =commandKey:Accept=.
        private static readonly HashSet<string> OpaqueEqHeads = new HashSet<string>(StringComparer.Ordinal)
        {
            "glyph", "commandKey", "sound", "tile", "color", "image"
        };

        private static string EqHead(string token)
        {
            int colon = token.IndexOf(':');
            string inner = colon > 0 ? token.Substring(1, colon - 1) : token.Substring(1, token.Length - 2);
            int bar = inner.IndexOf('|');
            return bar >= 0 ? inner.Substring(0, bar) : inner;
        }

        private static string EqBody(string token)
        {
            int colon = token.IndexOf(':');
            if (colon <= 0) return "";
            return token.Substring(colon + 1, token.Length - colon - 2);
        }

        private static string NoWhitespace(string s)
        {
            return System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s+", "");
        }

        private static Dictionary<string, int> BraceTagCounts(string s)
        {
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (System.Text.RegularExpressions.Match m in BraceTagRegex.Matches(s ?? ""))
            {
                string k = m.Groups[1].Value;
                int n;
                map.TryGetValue(k, out n);
                map[k] = n + 1;
            }
            return map;
        }

        private static int CountAmpColorCodes(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int n = 0;
            for (int i = 0; i + 1 < s.Length; i++)
            {
                if (s[i] == '&' && ((s[i + 1] >= 'A' && s[i + 1] <= 'Z') || (s[i + 1] >= 'a' && s[i + 1] <= 'z')))
                    n++;
            }
            return n;
        }

        private static bool ColorsPreserved(string src, string dst)
        {
            if (string.IsNullOrEmpty(src)) return true;
            if (string.IsNullOrEmpty(dst)) return false;

            // Быстрый выход: в строке нет ни цветов, ни разметки — проверять нечего.
            if (src.IndexOf('<') < 0 && src.IndexOf('&') < 0 &&
                src.IndexOf("{{", StringComparison.Ordinal) < 0 && src.IndexOf('=') < 0)
                return true;

            int so = CountOccurrences(src, "<color=");
            int doo = CountOccurrences(dst, "<color=");
            if (so != doo) return false;

            int sc = CountOccurrences(src, "</color>");
            int dc = CountOccurrences(dst, "</color>");
            if (sc != dc) return false;

            // В самом переводе теги обязаны быть сбалансированы, иначе цвет «протекает».
            if (doo != dc) return false;

            if (CountAmpColorCodes(src) != CountAmpColorCodes(dst)) return false;

            var a = BraceTagCounts(src);
            var b = BraceTagCounts(dst);
            if (a.Count != b.Count) return false;
            foreach (var kv in a)
            {
                int n;
                if (!b.TryGetValue(kv.Key, out n) || n != kv.Value) return false;
            }

            // =...=-токены: число, порядок «голов» и отсутствие лишних пробелов внутри.
            var se = EqTokenRegex.Matches(src);
            var de = EqTokenRegex.Matches(dst);
            if (se.Count != de.Count) return false;
            for (int i = 0; i < se.Count; i++)
            {
                string sTok = se[i].Value;
                string dTok = de[i].Value;
                string sHead = EqHead(sTok);
                string dHead = EqHead(dTok);

                if (!string.Equals(sHead, dHead, StringComparison.Ordinal)) return false;

                // Технические токены обязаны совпасть побайтово (кроме допустимого перевода
                // текстовых литералов после ':' у =...if:...=).
                if (OpaqueEqHeads.Contains(sHead) && !string.Equals(sTok, dTok, StringComparison.Ordinal))
                    return false;

                // Пробелы внутри токена, которых не было в оригинале, ломают подстановку.
                if (!string.Equals(sTok, dTok, StringComparison.Ordinal)
                    && string.Equals(NoWhitespace(sTok), NoWhitespace(dTok), StringComparison.Ordinal))
                    return false;
            }

            return true;
        }



        private static void LogTranslationDefect(string kind, string original, string translated, string details)

        {

            try

            {

                string raw = (original ?? "").Replace("\r", " ").Replace("\n", "\\n");

                string result = (translated ?? "").Replace("\r", " ").Replace("\n", "\\n");

                string fingerprint = kind + "|" + raw + "|" + result + "|" + details;

                if (!loggedTranslationDefects.TryAdd(fingerprint, 0)) return;



                string entry = "[" + kind + "]" + Environment.NewLine +

                               "[RAW]: " + raw + Environment.NewLine +

                               "[RES]: " + result + Environment.NewLine +

                               "[DETAILS]: " + details + Environment.NewLine +

                               "--------------------------------------------------" + Environment.NewLine;

                AppendToLogFile("translation_defects.txt", entry);

            }

            catch {}

        }



        private static void ValidateRuntimeTranslation(string original, string translated)

        {

            if (string.IsNullOrEmpty(original) || string.IsNullOrEmpty(translated)) return;



            string originalPlaceholders = GetRuntimePlaceholderSignature(original);

            string translatedPlaceholders = GetRuntimePlaceholderSignature(translated);

            if (!string.Equals(originalPlaceholders, translatedPlaceholders, StringComparison.Ordinal))

            {

                LogTranslationDefect("PLACEHOLDER_MISMATCH", original, translated,

                    "raw=" + originalPlaceholders + "; result=" + translatedPlaceholders);

            }



            string originalTrimmed = original.Trim();

            string translatedTrimmed = translated.Trim();

            if (string.Equals(originalTrimmed, translatedTrimmed, StringComparison.Ordinal) && IsEnglishProse(originalTrimmed))

            {

                LogTranslationDefect("UNTRANSLATED_ENGLISH", original, translated,

                    "output equals English source");

            }



            bool hasRussian = ContainsCyrillic(translatedTrimmed);

            if (hasRussian && IsEnglishProse(translatedTrimmed))

            {

                LogTranslationDefect("HYBRID_TRANSLATION", original, translated,

                    "Russian output still contains English prose markers");

            }

        }







        private static string NormalizeLogText(string text)

        {

            return (text ?? string.Empty)

                .Replace("\r\n", "\n")

                .Replace("\r", "\n")

                .Trim();

        }



        /// <summary>

        /// Предзагрузка существующих записей из дневного лога all_gameplay_texts_DD_MM_YYYY.txt.

        /// Исключает повторную запись одних и тех же строк при перезапусках игры в течение дня.

        /// </summary>

        private static void HydrateGameplayLogCache()

        {

            try

            {

                string docsPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

                if (string.IsNullOrEmpty(docsPath)) return;

                string targetFolder = Path.Combine(docsPath, "CavesOfQud_RU_Logs");

                if (!Directory.Exists(targetFolder)) return;



                string[] candidates = new string[] {
                    !string.IsNullOrEmpty(GameplayLogFileName) ? GameplayLogFileName : "all_gameplay_texts.txt",
                    "gameplay_review.txt"
                };

                foreach (string logFileName in candidates)
                {
                    string logPath = Path.Combine(targetFolder, logFileName);
                    if (!File.Exists(logPath)) continue;

                    using (StreamReader reader = new StreamReader(logPath, Encoding.UTF8))

                {

                    string line;

                    StringBuilder rawSb = new StringBuilder();

                    StringBuilder resSb = new StringBuilder();

                    bool hasRaw = false;

                    bool hasRes = false;

                    int currentField = 0; // 0 = none, 1 = route, 2 = raw, 3 = res



                    while ((line = reader.ReadLine()) != null)

                    {

                        if (line.StartsWith("---"))

                        {

                            if (hasRaw && hasRes)

                            {

                                string fp = NormalizeLogText(rawSb.ToString()) + "\u001F" + NormalizeLogText(resSb.ToString());

                                if (!string.IsNullOrEmpty(fp))

                                {

                                    loggedAllTexts.TryAdd(fp, 0);

                                }

                            }

                            rawSb.Length = 0;

                            resSb.Length = 0;

                            hasRaw = false;

                            hasRes = false;

                            currentField = 0;

                        }

                        else if (line.StartsWith("[ROUTE]:"))

                        {

                            currentField = 1;

                        }

                        else if (line.StartsWith("[RAW]:"))

                        {

                            currentField = 2;

                            hasRaw = true;

                            string val = line.Length > 6 ? line.Substring(6).TrimStart() : string.Empty;

                            rawSb.Append(val);

                        }

                        else if (line.StartsWith("[RES]:"))

                        {

                            currentField = 3;

                            hasRes = true;

                            string val = line.Length > 6 ? line.Substring(6).TrimStart() : string.Empty;

                            resSb.Append(val);

                        }

                        else

                        {

                            if (currentField == 2)

                            {

                                rawSb.Append("\n").Append(line);

                            }

                            else if (currentField == 3)

                            {

                                resSb.Append("\n").Append(line);

                            }

                        }

                    }



                    if (hasRaw && hasRes)

                    {

                        string fp = NormalizeLogText(rawSb.ToString()) + "\u001F" + NormalizeLogText(resSb.ToString());

                        if (!string.IsNullOrEmpty(fp))

                        {

                            loggedAllTexts.TryAdd(fp, 0);

                        }

                    }

                }



                }

                LogInfo("[RussianLocalization] Hydrated " + loggedAllTexts.Count + " gameplay log entries.");

            }

            catch (Exception ex)

            {

                LogError("[RussianLocalization] Failed to hydrate gameplay log cache: " + ex.Message);

            }

        }



        /// <summary>
        /// Предзагрузка уже зафиксированных непереведённых строк из Documents\CavesOfQud_RU_Logs\untranslated_gameplay.txt.
        /// Исключает повторную запись одних и тех же строк при перезапусках игры.
        /// </summary>
        private static void HydrateUntranslatedLogCache()
        {
            try
            {
                string docsPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (string.IsNullOrEmpty(docsPath)) return;
                string targetFolder = Path.Combine(docsPath, "CavesOfQud_RU_Logs");
                if (!Directory.Exists(targetFolder)) return;

                string logPath = Path.Combine(targetFolder, "untranslated_gameplay.txt");
                if (!File.Exists(logPath)) return;

                using (StreamReader reader = new StreamReader(logPath, Encoding.UTF8))
                {
                    string line;
                    StringBuilder rawSb = new StringBuilder();
                    bool inRaw = false;

                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.StartsWith("---"))
                        {
                            if (inRaw && rawSb.Length > 0)
                            {
                                string rawNorm = NormalizeLogText(rawSb.ToString());
                                if (!string.IsNullOrEmpty(rawNorm))
                                {
                                    loggedUntranslatedTexts.TryAdd(rawNorm, 0);
                                }
                            }
                            rawSb.Length = 0;
                            inRaw = false;
                        }
                        else if (line.StartsWith("[RAW]:"))
                        {
                            inRaw = true;
                            rawSb.Append(line.Substring(6).TrimStart());
                        }
                        else if (line.StartsWith("[RES]:"))
                        {
                            inRaw = false;
                            if (rawSb.Length > 0)
                            {
                                string rawNorm = NormalizeLogText(rawSb.ToString());
                                if (!string.IsNullOrEmpty(rawNorm))
                                {
                                    loggedUntranslatedTexts.TryAdd(rawNorm, 0);
                                }
                            }
                            rawSb.Length = 0;
                        }
                        else if (inRaw)
                        {
                            rawSb.Append("\n").Append(line);
                        }
                    }

                    if (inRaw && rawSb.Length > 0)
                    {
                        string rawNorm = NormalizeLogText(rawSb.ToString());
                        if (!string.IsNullOrEmpty(rawNorm))
                        {
                            loggedUntranslatedTexts.TryAdd(rawNorm, 0);
                        }
                    }
                }

                LogInfo("[RussianLocalization] Hydrated " + loggedUntranslatedTexts.Count + " untranslated gameplay entries from untranslated_gameplay.txt");
            }
            catch (Exception ex)
            {
                LogError("[RussianLocalization] Failed to hydrate untranslated log cache: " + ex.Message);
            }
        }

        // 2026-12-04: логи пишутся ТОЛЬКО в локальной (не-Workshop) сборке.
        // Подробные журналы включаются только явным маркером независимо от способа установки.
        private static void ApplyTextLoggingPreference(string modPath)
        {
            try
            {
                bool workshop = IsWorkshopPath(modPath);
                if (!workshop)
                {
                    try { workshop = UpdateService.IsSteamWorkshopInstall(); } catch { }
                }

                bool enableMarker = !string.IsNullOrEmpty(modPath) && File.Exists(Path.Combine(modPath, "enable_text_logging.txt"));
                bool disableMarker = !string.IsNullOrEmpty(modPath) && File.Exists(Path.Combine(modPath, "disable_text_logging.txt"));

                // Отключение имеет приоритет, если остались оба маркера.
                bool enabled = enableMarker && !disableMarker;

                EnableAllGameplayTextLogging = enabled;
                EnableUntranslatedLogging = enabled;

                LogInfo("[RussianLocalization] Text logging " + (enabled ? "enabled" : "disabled") +
                        " (workshop=" + workshop + ", enableMarker=" + enableMarker + ", disableMarker=" + disableMarker + ")");
            }
            catch
            {
                // Безопасный режим: при любой ошибке определения — не логируем (важнее не тормозить игрока).
                EnableAllGameplayTextLogging = false;
                EnableUntranslatedLogging = false;
            }
        }

        private static bool IsWorkshopPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string norm = path.Replace('\\', '/').ToLowerInvariant();
            return norm.Contains("/workshop/") || norm.Contains("/333640/");
        }

        private static void LogAllGameplayText(string original, string translated, string route)
        {
            if (!EnableAllGameplayTextLogging && !EnableUntranslatedLogging && !DebugFileLogging) return;

            if (EnableUntranslatedLogging)
            {
                TryLogUntranslatedGameplay(original, translated, route);
            }

            if (!EnableAllGameplayTextLogging && !DebugFileLogging && !EnableReviewLogging) return;
            try
            {
                if (IsJunkText(original)) return;

                string logOriginal = NormalizeLogText(original);

                string logTranslated = NormalizeLogText(translated);

                string routeName = string.IsNullOrEmpty(route) ? "unknown" : route;



                // 2026-08-28: Фильтр повторного транзита уже переведённого UI.

                // Если оригинал равен переводу и содержит кириллицу (без непереведённого английского),

                // это повторный вызов UI-отрисовки с готовым русским текстом — в лог не пишем.

                if (string.Equals(logOriginal, logTranslated, StringComparison.Ordinal) && ContainsCyrillic(logOriginal))

                {

                    bool hasCyr, hasEng;

                    ScanAlpha(logOriginal, out hasCyr, out hasEng);

                    if (hasCyr && !hasEng) return;

                }



                // Дедупликация по паре [RAW]/[RES] без привязки к routeName, чтобы одна и та же строка

                // не логировалась многократно из разных методов вызова (Translate, TranslateTextStrict и т.д.)

                string fingerprint = NormalizeLogText(logOriginal) + "\u001F" + NormalizeLogText(logTranslated);

                if (loggedAllTexts.TryAdd(fingerprint, 0))

                {

                    // Валидация только для НОВЫХ пар: раньше она исполнялась на каждом вызове,
                    // включая попадания в кэш (2×Regex.Matches и до 4×NormalizeLogText в кадре).
                    ValidateRuntimeTranslation(original, translated);

                    string fullEntry = "---" + Environment.NewLine +

                                       "[ROUTE]: " + routeName + Environment.NewLine +

                                       "[RAW]: " + logOriginal + Environment.NewLine +

                                       "[RES]: " + logTranslated + Environment.NewLine;

                    if (EnableAllGameplayTextLogging || DebugFileLogging)
                    {
                        AppendToLogFile("all_gameplay_texts.txt", fullEntry);
                    }
                    if (EnableReviewLogging && !EnableAllGameplayTextLogging)
                    {
                        AppendToLogFile("gameplay_review.txt", fullEntry);
                    }

                }

            }

            catch {}
        }

        /// <summary>
        /// 2026-10-26: Умный легковесный перехват ТОЛЬКО непереведённого/частично переведённого текста.
        /// Не трогает полностью переведённые строки, числа, теги и служебный код игры.
        /// За счёт ConcurrentDictionary в памяти пишется на SSD ровно 1 раз за сессию, обеспечивая 0 влияние на FPS.
        /// </summary>
        private static void TryLogUntranslatedGameplay(string original, string translated, string route)
        {
            if (!EnableUntranslatedLogging || !IsEnabled) return;
            if (string.IsNullOrEmpty(original)) return;

            try
            {
                string trimmedOrig = original.Trim();
                if (trimmedOrig.Length < 3) return;

                if (IsJunkText(trimmedOrig)) return;

                // Пропускаем строки, состоящие только из изолированных тегов без текста
                if (trimmedOrig.StartsWith("<") && trimmedOrig.EndsWith(">") && trimmedOrig.IndexOf(' ') < 0) return;
                if (trimmedOrig.StartsWith("{{") && trimmedOrig.EndsWith("}}") && trimmedOrig.IndexOf(' ') < 0) return;

                // Проверяем наличие английских букв в оригинале вне тегов
                bool origHasCyr, origHasEng;
                ScanAlpha(trimmedOrig, out origHasCyr, out origHasEng);
                if (!origHasEng) return; // Нет английских букв — нечего переводить (числа, спецсимволы, уже русский текст)

                // Проверяем результат перевода
                string trimmedTrans = (translated ?? string.Empty).Trim();
                bool transHasCyr, transHasEng;
                ScanAlpha(trimmedTrans, out transHasCyr, out transHasEng);

                // Если результат полностью на кириллице без остатков английского — переведено успешно
                if (transHasCyr && !transHasEng) return;

                // Текст считается непереведённым, если:
                // 1) В результате перевода вообще нет кириллицы, но есть английский (полный пропуск перевода)
                // 2) ИЛИ результат в точности равен оригиналу и не содержит кириллицы
                bool isFullUntranslated = (!transHasCyr && transHasEng) ||
                                          (string.Equals(trimmedOrig, trimmedTrans, StringComparison.Ordinal) && !transHasCyr);
                // 3) Частично переведённый текст (есть кириллица, но также остался английский кусок)
                bool isPartial = transHasCyr && transHasEng;

                if (!isFullUntranslated && !isPartial) return;

                string normOrig = NormalizeLogText(trimmedOrig);
                if (string.IsNullOrEmpty(normOrig)) return;

                // Дедупликация: пишем на диск ровно один раз
                if (!loggedUntranslatedTexts.TryAdd(normOrig, 0)) return;

                string timeStamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                string routeName = string.IsNullOrEmpty(route) ? "unknown" : route;
                string kind = isPartial ? "PARTIAL" : "UNTRANSLATED";

                string entry = "---" + Environment.NewLine +
                               "[" + timeStamp + "] [" + kind + "] [ROUTE]: " + routeName + Environment.NewLine +
                               "[RAW]: " + normOrig + Environment.NewLine +
                               "[RES]: " + NormalizeLogText(trimmedTrans) + Environment.NewLine;

                AppendToLogFile("untranslated_gameplay.txt", entry);
            }
            catch {}
        }

        public static int SlowOperationThresholdMs = 50;
        public static bool EnableSlowOperationLogging = false;

        public static void LogSlowOperation(string route, string original, string translated, double elapsedMs, string extraContext = null)
        {
            if (!EnableSlowOperationLogging || !DebugFileLogging) return;
            try
            {
                string timeStamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
                var stackTrace = new System.Diagnostics.StackTrace(2, false);
                var frames = stackTrace.GetFrames();
                var sbStack = new StringBuilder();
                if (frames != null)
                {
                    int count = Math.Min(frames.Length, 6);
                    for (int i = 0; i < count; i++)
                    {
                        var m = frames[i].GetMethod();
                        if (m != null)
                        {
                            sbStack.AppendLine("    at " + (m.DeclaringType != null ? m.DeclaringType.FullName : "Unknown") + "." + m.Name);
                        }
                    }
                }

                string rawSnippet = original != null && original.Length > 300 ? original.Substring(0, 300) + "..." : original;
                string resSnippet = translated != null && translated.Length > 300 ? translated.Substring(0, 300) + "..." : translated;

                string entry = "[" + timeStamp + "] [SLOW_OP: " + elapsedMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "ms] [" + route + "]" + Environment.NewLine +
                               (string.IsNullOrEmpty(extraContext) ? "" : "[CONTEXT]: " + extraContext + Environment.NewLine) +
                               "[STACK]:" + Environment.NewLine + sbStack.ToString() +
                               "[RAW]: " + rawSnippet + Environment.NewLine +
                               "[RES]: " + resSnippet + Environment.NewLine +
                               "--------------------------------------------------" + Environment.NewLine;

                AppendToLogFile("slow_operations.txt", entry);

                #if !INSPECT_APP
                try
                {
                    UnityEngine.Debug.LogWarning("[RussianLocalization-PERF] Slow " + route + " (" + elapsedMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "ms): " + rawSnippet);
                }
                catch {}
                #endif
            }
            catch {}
        }







        // Мемоизация IsJunkText для повторяющихся коротких строк (UUID, hotkey, MB-размеры и т.п.).

        // Ограничиваем размер кэша, чтобы не рос бесконтрольно.

        private const int JunkTextCacheMaxEntries = 4096;

        private static readonly ConcurrentDictionary<string, bool> junkTextCache = new ConcurrentDictionary<string, bool>();

        private static int junkTextCacheOverflow;



        private static bool IsJunkText(string text)

        {

            if (string.IsNullOrEmpty(text)) return true;

            string trimmed = text.Trim();

            if (trimmed.Length <= 1) return true;



            // Быстрый путь: для коротких строк (<=64) ищем в кэше.

            if (trimmed.Length <= 64)

            {

                bool cached;

                if (junkTextCache.TryGetValue(trimmed, out cached)) return cached;

                bool result = IsJunkTextCore(trimmed);

                // Кэшируем, но только пока не превышен лимит.

                if (System.Threading.Interlocked.CompareExchange(ref junkTextCacheOverflow, 0, 0) == 0)

                {

                    if (junkTextCache.Count < JunkTextCacheMaxEntries)

                    {

                        junkTextCache[trimmed] = result;

                    }

                    else

                    {

                        System.Threading.Interlocked.Exchange(ref junkTextCacheOverflow, 1);

                    }

                }

                return result;

            }

            return IsJunkTextCore(trimmed);

        }



        private static readonly System.Text.RegularExpressions.Regex QudTagStripRegex =
            new System.Text.RegularExpressions.Regex(@"\{\{[A-Za-z0-9_#^]*\||\{\{|\}\}", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static string StripMarkupForJunkCheck(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string s = TagRegex.Replace(text, "");
            if (s.IndexOf('&') >= 0)
            {
                s = AnsiColorRegex.Replace(s, "");
            }
            if (s.IndexOf('{') >= 0)
            {
                s = QudTagStripRegex.Replace(s, "");
            }
            return s.Trim();
        }

        private static bool IsJunkTextCore(string trimmed)
        {
            if (trimmed == "WoundLevel" ||
                trimmed == "WoundLevel2" ||
                trimmed == "DisplayName" ||
                trimmed == "ConText" ||
                trimmed == "LongDescription" ||
                trimmed == "Esc]" ||
                trimmed == "PgDown" ||
                trimmed == "PgUp" ||
                trimmed == "Copyright" ||
                trimmed == "Freehold Games (perevod: memasevich")
                return true;

            // Копирайт, титры и транслит-заголовки
            if (trimmed.IndexOf("Copyright", StringComparison.OrdinalIgnoreCase) >= 0 ||
                trimmed.IndexOf("Freehold Games", StringComparison.OrdinalIgnoreCase) >= 0 ||
                trimmed.IndexOf("Avtorskie prava", StringComparison.OrdinalIgnoreCase) >= 0 ||
                trimmed.IndexOf("Peshchery Kuda", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            if (trimmed.StartsWith("Location: ")) return true;
            if (trimmed.StartsWith("<...>/")) return true;
            if (trimmed.StartsWith("/Mods/")) return true;
            if (trimmed.EndsWith(" MB")) return true;
            if (trimmed == "DevAssets" || trimmed == "_DevAssets") return true;

            // Технические сообщения загрузки ресурсов игры — не переводим, не логируем как непереведённые.
            if (trimmed.StartsWith("Loading ")) return true;

            // Размеры экрана вида "640x480" / "1920x1080" — числовые метки, не переводим.
            if (IsScreenResolution(trimmed)) return true;

            // Одиночные ANSI-цветовые маркеры CoQ (&y, &y^b, &W, &K, &w, &yX, &WX и т.п.) — не переводим.
            if (IsAnsiColorMarker(trimmed)) return true;

            if (IsUUID(trimmed)) return true;
            if (IsDiceNotation(trimmed)) return true;
            if (IsHotkeyOnly(trimmed)) return true;

            string stripped = StripMarkupForJunkCheck(trimmed);
            if (string.IsNullOrEmpty(stripped)) return true;

            bool hasLetters = false;
            for (int i = 0; i < stripped.Length; i++)
            {
                char c = stripped[i];
                if (char.IsLetter(c))
                {
                    hasLetters = true;
                    break;
                }
            }

            if (!hasLetters) return true;

            if (trimmed.StartsWith("<") && trimmed.EndsWith(">") && !trimmed.Contains("</color>")) return true;

            return false;
        }




        private static bool IsUUID(string text)

        {

            if (text.Length != 36) return false;

            int dashCount = 0;

            foreach (char c in text)

            {

                if (c == '-') dashCount++;

                else if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;

            }

            return dashCount == 4;

        }



        private static bool IsDiceNotation(string text)

        {

            if (text.Length > 20) return false;

            return System.Text.RegularExpressions.Regex.IsMatch(text, @"^[+-]?\d+d\d+([+-]\d+)?$");

        }



        private static bool IsHotkeyOnly(string text)

        {

            string t = text.Trim();

            if (t.Length == 1 && ((t[0] >= 'a' && t[0] <= 'z') || (t[0] >= 'A' && t[0] <= 'Z'))) return true;

            if (t.StartsWith("[") && t.EndsWith("]") && t.Length <= 8) return true;

            return false;

        }



        // Регулярка для распознавания ANSI-цветовых маркеров Caves of Qud (&y, &y^b, &W, &K, &w, &wX, &WX и т.п.).

        // Это управляющие последовательности терминала, не осмысленный текст.

        private static readonly System.Text.RegularExpressions.Regex AnsiColorRegex =

            new System.Text.RegularExpressions.Regex(@"^&[a-zA-Z\^]+[a-zA-Z]?$", System.Text.RegularExpressions.RegexOptions.Compiled);



        private static bool IsAnsiColorMarker(string text)

        {

            if (string.IsNullOrEmpty(text)) return false;

            if (!text.StartsWith("&")) return false;

            return AnsiColorRegex.IsMatch(text);

        }



        // Разрешение экрана вида "640x480", "1920x1080", "2560x1600".

        private static readonly System.Text.RegularExpressions.Regex ScreenResolutionRegex =

            new System.Text.RegularExpressions.Regex(@"^\d{3,4}x\d{3,4}$", System.Text.RegularExpressions.RegexOptions.Compiled);



        private static bool IsScreenResolution(string text)

        {

            if (string.IsNullOrEmpty(text)) return false;

            return ScreenResolutionRegex.IsMatch(text);

        }



        // Whitelist игровых сокращений Caves of Qud, которые должны переводиться

        // (атрибуты, статы, направления, форматы).

        // Защитный фильтр в staticDictionary отбрасывает 1-2 буквенные ключи,

        // но эти сокращения — исключения, они НЕ ломают другие слова.

        private static readonly HashSet<string> GameAbbreviations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)

        {

            // Атрибуты

            "HP", "MP", "SP", "AP", "AV", "DV", "XP", "MA", "LV", "QN", "UR", "UI", "MS",

            // Направления

            "NE", "NW", "SE", "SW", "NO", "SO", "EA", "WE",

            // Управление / устройства

            "PS", "OK", "CR", "ER", "HR", "Eq", "PC", "VR", "AR",

            // Игровые / мод-специфичные

            "Ud", "Ut", "Ux", "No", "on",

        };



        private static bool IsGameAbbreviation(string key)

        {

            if (string.IsNullOrEmpty(key)) return false;

            return GameAbbreviations.Contains(key);

        }



        // Регулярки для финальной очистки цветовых блоков (постпроцессинг).

        // Применяются ДО записи в translationCache и в LogAllGameplayText,

        // чтобы лог и кэш не содержали визуального мусора.

        // Не затрагивают текст внутри блоков, только удаляют пустые и висящие теги.

        private static readonly System.Text.RegularExpressions.Regex EmptyColorBlockRegex =

            new System.Text.RegularExpressions.Regex(@"<color=[^>]+>[ \t]*</color>", System.Text.RegularExpressions.RegexOptions.Compiled);



        // Битый закрывающий тег с атрибутом: </color="green"> — присылает сама игра.

        private static readonly System.Text.RegularExpressions.Regex MalformedCloseColorRegex =

            new System.Text.RegularExpressions.Regex(@"</color[ \t]*=[^>]*>",

                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Подряд идущие одинаковые открывающие теги: <color=X><color=X> -> <color=X>

        // (?![ \t]*</color>) — не схлопываем, если после тега идёт закрывающий (это валидный пустой блок).

        private static readonly System.Text.RegularExpressions.Regex DoubleOpenColorRegex =

            new System.Text.RegularExpressions.Regex(@"<color=([^>]+)>(?![ \t]*</color>)(<color=\1>(?![ \t]*</color>))+", System.Text.RegularExpressions.RegexOptions.Compiled);

        // Подряд идущие закрывающие теги: </color></color> -> </color>

        private static readonly System.Text.RegularExpressions.Regex DoubleCloseColorRegex =

            new System.Text.RegularExpressions.Regex(@"(?:</color>[ \t]*){2,}", System.Text.RegularExpressions.RegexOptions.Compiled);

        // Висящий открывающий тег в самом конце строки: <color=X> (без </color> в конце).

        // Это безопасно удалять: TMP_Text всё равно отбросит непарный тег, а лог станет чище.

        private static readonly System.Text.RegularExpressions.Regex TrailingOpenColorRegex =

            new System.Text.RegularExpressions.Regex(@"<color=[^>]+>[ \t]*$", System.Text.RegularExpressions.RegexOptions.Compiled);



        /// <summary>

        /// Удаляет пустые цветовые блоки <color=...></color> и схлопывает подряд

        /// идущие одинаковые открывающие/закрывающие теги.

        /// Безопасно для UI: не трогает блоки с непустым содержимым и не меняет цвета.

        /// </summary>

        internal static string StripEmptyColorBlocks(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;

            if (text.IndexOf("<color=", StringComparison.OrdinalIgnoreCase) < 0 &&

                text.IndexOf("</color>", StringComparison.OrdinalIgnoreCase) < 0) return text;

            // 0. Чиним битый закрывающий тег самой игры: "</color=\"green\">". Такого тега не

            //    существует — TextMeshPro печатает его БУКВАЛЬНО. Он встречается в экране

            //    создания персонажа ("Skill Points: </color=\"green\">2</color>"): строка

            //    переводилась ("Очки навыков"), а мусорный тег доезжал до игрока как есть.

            //    Приводим к нормальному "</color>", дальше лишнюю пару снимет шаг 5.

            text = MalformedCloseColorRegex.Replace(text, "</color>");

            // 1. Удаляем блоки только с пробелами <color=X>   </color>

            text = EmptyColorBlockRegex.Replace(text, "");

            // 2. Схлопываем 2+ подряд идущих одинаковых открывающих тегов.

            //    НЕ схлопываем разные цвета, чтобы не сломать валидные переходы.

            //    НЕ схлопываем если после тега идёт </color> (валидный пустой блок).

            text = DoubleOpenColorRegex.Replace(text, "<color=$1>");

            // 3. Схлопываем подряд идущие </color>

            text = DoubleCloseColorRegex.Replace(text, "</color>");

            // 4. Удаляем висящий открывающий тег в самом конце строки (без пары).

            text = TrailingOpenColorRegex.Replace(text, "");

            // 5. Удаляем ЛИШНИЕ закрывающие теги (их больше, чем открывающих).

            text = DropUnmatchedColorCloses(text);

            return text;

        }



        // Перевод длинных книг/журналов склеивает несколько цветовых отрезков оригинала в один

        // абзац, а закрывающие теги от съеденных отрезков остаются. Разметка перекашивается

        // ("[Обращение к читателю]</color>\n</color><color=...": 2 открывающих, 3 закрывающих),

        // и TextMeshPro печатает лишний "</color>" БУКВАЛЬНО — игрок видит тег в тексте книги.

        // Считаем глубину слева направо и выбрасываем закрывающие теги на нулевой глубине.

        // Недостающие закрывающие НЕ дописываем: тег до конца строки безвреден, а лишний текст

        // в переводе — нет.

        internal static string DropUnmatchedColorCloses(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;

            int closes = 0;

            for (int i = text.IndexOf("</color>", StringComparison.OrdinalIgnoreCase); i >= 0;

                 i = text.IndexOf("</color>", i + 8, StringComparison.OrdinalIgnoreCase)) closes++;

            if (closes == 0) return text;



            var sb = new System.Text.StringBuilder(text.Length);

            int depth = 0;

            int pos = 0;

            while (pos < text.Length)

            {

                if (pos + 7 <= text.Length && string.Compare(text, pos, "<color=", 0, 7, StringComparison.OrdinalIgnoreCase) == 0)

                {

                    int close = text.IndexOf('>', pos);

                    if (close < 0) { sb.Append(text, pos, text.Length - pos); break; }

                    sb.Append(text, pos, close - pos + 1);

                    depth++;

                    pos = close + 1;

                    continue;

                }

                if (pos + 8 <= text.Length && string.Compare(text, pos, "</color>", 0, 8, StringComparison.OrdinalIgnoreCase) == 0)

                {

                    if (depth > 0) { sb.Append("</color>"); depth--; }

                    // depth == 0 — пары нет, тег просто выбрасываем

                    pos += 8;

                    continue;

                }

                sb.Append(text[pos]);

                pos++;

            }

            return sb.ToString();

        }



        // Английский артикль перед русским словом: "У The слабый ...", "В the месяц ...".

        //

        // Между артиклем и русским словом может стоять разметка — игра режет строку на

        // цветные блоки ровно по границе артикля:

        //   "<color=#B1C9C3FF>The </color><color=#A64A2EFF>окровавленный ..."

        //   ":: The<color=#00C420FF> мусорный монах ..."

        // Поэтому кириллицу ищем через lookahead, пропуская теги, &-коды и пробелы,

        // а СЪЕДАЕМ только сам артикль и пробелы за ним — разметка должна уцелеть

        // (инвариант: число <color=/</color>/{{/}} до и после замены совпадает).

        private static readonly System.Text.RegularExpressions.Regex LeftoverArticleRegex =

            new System.Text.RegularExpressions.Regex(

                @"(^|[\s>|(\[""'—-])(?:the|an?)\b[ \t]*(?=(?:</?color[^>]*>|\{\{[A-Za-z]+\||\}\}|&[A-Za-z]|[ \t])*[А-Яа-яЁё])",

                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);



        // Разметка, которую не надо считать при определении «языка» строки:

        // цветные теги, {{x|...}}-обёртки и &-коды. Внутри тега "<color=#B1C9C3FF>"

        // 11 латинских букв, поэтому по сырому тексту почти любая строка выглядит

        // латинской и StripLeftoverEnglishGlue не срабатывает.

        private static readonly System.Text.RegularExpressions.Regex MarkupForLetterCountRegex =

            new System.Text.RegularExpressions.Regex(

                @"</?color[^>]*>|\{\{[A-Za-z]+\||\}\}|&[A-Za-z]",

                System.Text.RegularExpressions.RegexOptions.Compiled);



        // Английское "of" после русского слова: "сияющий стрела of Annulus Колесо Sharqushur".

        // Ведущий артикль второй части снимаем той же заменой ("of The Ellipse" -> " Ellipse").

        private static readonly System.Text.RegularExpressions.Regex LeftoverOfRegex =

            new System.Text.RegularExpressions.Regex(

                @"(?<=[А-Яа-яЁё][.,)\]""']?)[ \t]+of[ \t]+(?:the[ \t]+)?",

                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);



        /// <summary>

        /// Снимает английские артикли и "of", прилипшие к русскому тексту.

        /// В русском нет артиклей, и ни один проход перевода их не убирает: словарь их не знает,

        /// а пословный проход оставляет как есть. Отсюда "У The слабый ... нечего продать" и

        /// сгенерированные названия вида "сияющий стрела of Annulus Колесо Sharqushur".

        ///

        /// Два разных условия применения — намеренно:

        ///  * артикли режем ТОЛЬКО когда кириллицы больше латиницы. В ещё не переведённом

        ///    английском предложении ("...looked like a miniature glacier bathed in ivory")

        ///    артикль — законная часть текста, и удалять его нельзя;

        ///  * "of" режем ещё и в коротких строках-названиях без границы предложения: там

        ///    латиницы часто больше ("аналоговый сабо of The Ellipse Sharqushur"), но это

        ///    заведомо имя предмета, а не английская проза.

        /// Прогон по логу 03.08 (2512 записи): 65 изменений, все в плюс, побочек нет.

        /// </summary>

        /// <summary>

        /// Распознаёт строку, ЦЕЛИКОМ обёрнутую в одну метку новой разметки Qud —

        /// "{{y|...}}", "{{rules|...}}" и т.п. — и отдаёт метку и содержимое отдельно.

        ///

        /// Обёртка снимается только когда открывающая "{{tag|" закрывается ровно

        /// финальными "}}" (глубина вложенности впервые обнуляется на самом конце).

        /// Строки вида "{{y|A}} и {{y|B}}" не трогаем: там обёртка не одна, и снятие

        /// внешних скобок склеило бы куски с разным цветом.

        /// </summary>

        // Первая буква сообщения журнала после префикса ":: " и любой разметки.

        private static readonly System.Text.RegularExpressions.Regex MessageLeadLetterRegex =

            new System.Text.RegularExpressions.Regex(

                @"^(::[ \t]*(?:</?color[^>]*>|\{\{[A-Za-z]+\||&[A-Za-z]|[ \t])*)(\p{Ll})",

                System.Text.RegularExpressions.RegexOptions.Compiled);



        /// <summary>

        /// Поднимает регистр первой буквы в строке журнала (":: ...").

        ///

        /// Русское слово встаёт в начало предложения там, где в оригинале стоял артикль

        /// или служебное слово: "The giant dragonfly flinches..." -> "гигантская стрекоза

        /// уворачивается...". Ни словарь, ни пословный проход регистр не поднимают —

        /// они не знают, что фрагмент оказался первым.

        ///

        /// Ограничено префиксом ":: " намеренно: это разделитель журнала сообщений, то есть

        /// заведомо законченная фраза. Названия предметов и пункты списков приходят без него,

        /// и капитализировать их нельзя ("деревянная стрела x8" в инвентаре).

        /// </summary>

        internal static string CapitalizeMessageLine(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;

            if (text.Length < 3 || text[0] != ':' || text[1] != ':') return text;



            var m = MessageLeadLetterRegex.Match(text);

            if (!m.Success) return text;



            int idx = m.Groups[2].Index;

            char upper = char.ToUpperInvariant(text[idx]);

            if (upper == text[idx]) return text;



            var sb = new System.Text.StringBuilder(text);

            sb[idx] = upper;

            return sb.ToString();

        }



                internal static bool TryUnwrapDanglingQudMarkup(string text, out string lead, out string content, out string trail)
        {
            lead = "";
            content = text;
            trail = "";
            if (string.IsNullOrEmpty(text) || text.Length < 3) return false;

            if (text.StartsWith("{{") && !text.Contains("}}"))
            {
                int bar = text.IndexOf('|', 2);
                if (bar > 2 && bar < 30)
                {
                    lead = text.Substring(0, bar + 1);
                    content = text.Substring(bar + 1);
                    if (content.StartsWith("*"))
                    {
                        lead += "*";
                        content = content.Substring(1);
                    }
                    return true;
                }
            }
            if (text.EndsWith("}}") && !text.Contains("{{"))
            {
                trail = "}}";
                content = text.Substring(0, text.Length - 2);
                if (content.EndsWith("*"))
                {
                    trail = "*}}";
                    content = content.Substring(0, content.Length - 1);
                }
                return true;
            }
            return false;
        }

        internal static bool TryUnwrapQudMarkup(string text, out string tag, out string content)

        {

            tag = null;

            content = null;

            if (string.IsNullOrEmpty(text) || text.Length < 5) return false;

            if (text[0] != '{' || text[1] != '{') return false;

            if (!text.EndsWith("}}", StringComparison.Ordinal)) return false;



            int bar = -1;

            for (int i = 2; i < text.Length; i++)

            {

                char c = text[i];

                if (c == '|') { bar = i; break; }

                // Метка — это короткий идентификатор цвета/стиля. Всё прочее (в т.ч.

                // вложенная "{{" сразу за открывающей) означает, что это не обёртка.

                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-') return false;

            }

            if (bar < 0 || bar == 2) return false;



            int depth = 1;

            for (int i = bar + 1; i < text.Length - 1; i++)

            {

                if (text[i] == '{' && text[i + 1] == '{') { depth++; i++; continue; }

                if (text[i] == '}' && text[i + 1] == '}')

                {

                    depth--;

                    // Обнулились раньше конца — обёрток несколько, выходим.

                    if (depth == 0) return i == text.Length - 2 && Assign(text, bar, out tag, out content);

                    i++;

                }

            }

            return false;

        }



        private static bool Assign(string text, int bar, out string tag, out string content)

        {

            tag = text.Substring(2, bar - 2);

            content = text.Substring(bar + 1, text.Length - 2 - (bar + 1));

            return content.Length > 0;

        }



        internal static string StripLeftoverEnglishGlue(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;

            if (!ContainsCyrillic(text)) return text;



            // Соотношение кириллицы к латинице считаем по тексту БЕЗ разметки:

            // теги и &-коды состоят из латиницы и иначе перевешивают любую строку.

            string bare = MarkupForLetterCountRegex.Replace(text, " ");

            int cyr = 0, lat = 0;

            for (int i = 0; i < bare.Length; i++)

            {

                char c = bare[i];

                if ((c >= 'А' && c <= 'я') || c == 'Ё' || c == 'ё') cyr++;

                else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) lat++;

            }

            bool cyrillicDominant = cyr > lat;



            // Строка-название: короткая, без границы предложения и без переносов.

            bool nameLike = text.Length <= 100 && text.IndexOf('\n') < 0

                && !System.Text.RegularExpressions.Regex.IsMatch(text, @"[.!?][ \t]");



            string result = text;

            if (cyrillicDominant) result = LeftoverArticleRegex.Replace(result, "$1");

            if (cyrillicDominant || nameLike) result = LeftoverOfRegex.Replace(result, " ");

            return result;

        }



        internal static string TranslateResidualEnglishPronouns(string text)

        {

            if (string.IsNullOrEmpty(text) || !ContainsCyrillic(text)) return text;



            string result = text;

            result = System.Text.RegularExpressions.Regex.Replace(

                result, @"\bShe\s+is,\s*", "Она, ",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            result = System.Text.RegularExpressions.Regex.Replace(

                result, @"\bThey\s+occupy\b", "Они занимают",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            result = System.Text.RegularExpressions.Regex.Replace(

                result, @"\bthey\s+teeter\b", "они пошатываются",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            result = System.Text.RegularExpressions.Regex.Replace(

                result, @"\bThey\s+are\s+мал\b", "Они малы",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            result = System.Text.RegularExpressions.Regex.Replace(

                result, @"\btheir\s+(?=[А-Яа-яЁё])", "их ",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            result = System.Text.RegularExpressions.Regex.Replace(

                result, @"\bher(?=\s*[,.;:])", "её",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            result = System.Text.RegularExpressions.Regex.Replace(

                result, @"\bher\s+(?=[А-Яа-яЁё])", "её ",

                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            return result;

        }



        // Регулярки для нормализации текста

        private static readonly System.Text.RegularExpressions.Regex MultiSpaceRegex =

            new System.Text.RegularExpressions.Regex(@"[ \t]{2,}", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex MultiNewlineRegex =

            new System.Text.RegularExpressions.Regex(@"(\r?\n){3,}", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex DoubleDotRegex =

            new System.Text.RegularExpressions.Regex(@"(?<!http:|https:)(?<!\d)\.\.(?!\d)", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex SpaceBeforePunctRegex =

            new System.Text.RegularExpressions.Regex(@"[ \t]+([,;.!?]|:(?!:))", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex SpaceAfterPunctRegex =

            new System.Text.RegularExpressions.Regex(@"([,;:.!?])(?=[А-ЯЁA-Z][а-яёa-z])", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex NoSpaceAfterPunctRegex =

            new System.Text.RegularExpressions.Regex(@"([,;:.!?])(?=[а-яёa-z])", System.Text.RegularExpressions.RegexOptions.Compiled);



        /// <summary>

        /// Финальная нормализация русского текста: схлопывает множественные пробелы,

        /// убирает лишние переносы строк, исправляет двойные точки на троеточие,

        /// убирает пробелы перед знаками препинания.

        /// Вызывается ПОСЛЕ StripEmptyColorBlocks, но ДО записи в лог all_gameplay_texts.txt.

        /// </summary>

        private static readonly System.Text.RegularExpressions.Regex ProtectedMarkupRegex =
            new System.Text.RegularExpressions.Regex(@"<[^>]+>|\{\{[^}]+\}\}|=[^=\r\n]{1,300}=|%[A-Za-z0-9_]+%",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        internal static string NormalizeRussianText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (!ContainsCyrillic(text) && !ContainsEnglish(text)) return text;

            // Извлекаем защищаемую разметку и переменные движка (=tag=, <color>, {{...}}, %var%),
            // чтобы нормализация знаков препинания и пробелов не сломала их внутренний синтаксис.
            var tokens = new System.Collections.Generic.List<string>();
            string masked = ProtectedMarkupRegex.Replace(text, m =>
            {
                tokens.Add(m.Value);
                return $"\u0001{tokens.Count - 1}\u0002";
            });

            // 1. Заменяем все Unicode-пробелы на обычный ASCII пробел (неразрывные и т.д.)
            string result = masked.Replace('\u00A0', ' ')
                                  .Replace('\u2007', ' ')
                                  .Replace('\u200B', ' ')
                                  .Replace('\u202F', ' ');

            // 2. Схлопываем 2+ подряд идущих пробела/таба в один
            result = System.Text.RegularExpressions.Regex.Replace(result, @"[ \t]{2,}", " ");

            // 3. Схлопываем 3+ подряд идущих переноса строк в 2 (\n\n)
            result = MultiNewlineRegex.Replace(result, "\n\n");

            // 4. Двойные точки -> троеточие (только если не URL и не диапазон)
            result = System.Text.RegularExpressions.Regex.Replace(result, @"\.{4,}", "…");
            result = DoubleDotRegex.Replace(result, "…");

            // 4а. Двойной минус перед числом -> один минус
            result = System.Text.RegularExpressions.Regex.Replace(result, @"--(?=\d)", "-");

            // 4б. Исправление случайно прилипших падежных окончаний к плейсхолдерам в старых записях журнала
            if (result.Contains("{имя}е")) result = result.Replace("{имя}е", "{имя}");
            if (result.Contains("{месяц}е")) result = result.Replace("{месяц}е", "{месяц}");
            if (result.Contains("{год}е")) result = result.Replace("{год}е", "{год}");

            // 5. Убираем пробелы перед знаками препинания
            result = SpaceBeforePunctRegex.Replace(result, "$1");

            // 6. Добавляем пробел после запятой/точки/троеточия, если после идёт буква
            result = System.Text.RegularExpressions.Regex.Replace(result, @"([,;:])([а-яёa-zА-ЯЁA-Z])", "$1 $2");
            result = System.Text.RegularExpressions.Regex.Replace(result, @"(?<!\d)\.([А-ЯЁA-Z])", ". $1");
            result = System.Text.RegularExpressions.Regex.Replace(result, @"…([а-яёa-zА-ЯЁA-Z])", "… $1");

            // Восстанавливаем защищенные теги и переменные
            result = System.Text.RegularExpressions.Regex.Replace(result, @"\u0001(\d+)\u0002", m =>
            {
                int idx = int.Parse(m.Groups[1].Value);
                return tokens[idx];
            });

            // 7. Чистим пробелы вокруг тегов
            result = System.Text.RegularExpressions.Regex.Replace(result, @"[ \t]+</color>(?!<color=)", "</color>");
            result = System.Text.RegularExpressions.Regex.Replace(result, @"<color=[^>]+>[ \t]+", m => m.Value.TrimEnd() + " ");

            // 8. Пробел после метки клавиши/опции "[x]" перед цветным текстом
            result = System.Text.RegularExpressions.Regex.Replace(result, @"(\]</color>)(<color=[^>]+>)(?=[A-Za-zА-Яа-яЁё])", "$1 $2");
            result = System.Text.RegularExpressions.Regex.Replace(result, @"(\[[A-Za-z0-9]{1,6}\])(?=[A-Za-zА-Яа-яЁё])", "$1 ");

            while (result.Contains(":: ::")) result = result.Replace(":: ::", "::");
            while (result.Contains("::  ::")) result = result.Replace("::  ::", "::");
            while (result.Contains(",,")) result = result.Replace(",,", ",");
            while (result.Contains("  ")) result = result.Replace("  ", " ");

            return result;
        }



        /// <summary>

        /// Применяет regex-замену только к тексту ВНЕ цветовых блоков <color=X>...</color>,

        /// чтобы не сломать структуру (внутри тегов могут быть валидные пробелы).

        /// </summary>

        private static string NormalizeOutsideColorBlocks(string text, System.Text.RegularExpressions.Regex regex, string replacement)

        {

            var colorBlockRegex = new System.Text.RegularExpressions.Regex(@"<color=[^>]+>.*?</color>", System.Text.RegularExpressions.RegexOptions.Singleline);

            var matches = colorBlockRegex.Matches(text);

            if (matches.Count == 0) return regex.Replace(text, replacement);



            var sb = new System.Text.StringBuilder(text.Length);

            int lastIdx = 0;

            for (int i = 0; i < matches.Count; i++)

            {

                var m = matches[i];

                if (m.Index > lastIdx)

                {

                    string between = text.Substring(lastIdx, m.Index - lastIdx);

                    sb.Append(regex.Replace(between, replacement));

                }

                sb.Append(m.Value);

                lastIdx = m.Index + m.Length;

            }

            if (lastIdx < text.Length)

            {

                string rest = text.Substring(lastIdx);

                sb.Append(regex.Replace(rest, replacement));

            }

            return sb.ToString();

        }



        // --- ТРАНСЛИТЕРАЦИЯ КИРИЛЛИЦЫ В ЛАТИНИЦУ (ДЛЯ КЛАССИЧЕСКОГО ASCII-ТЕРМИНАЛА) ---



                        public static string Transliterate(string text)

        {

            if (string.IsNullOrEmpty(text)) return text;

            bool hasRus = false;

            for (int i = 0; i < text.Length; i++)

            {

                if (text[i] > 127) { hasRus = true; break; }

            }

            if (!hasRus) return text;



            StringBuilder sb = new StringBuilder(text.Length);

            foreach (char c in text)

            {

                switch (c)

                {

                    // Строчные

                    case '\u0430': sb.Append("a"); break;

                    case '\u0431': sb.Append("b"); break;

                    case '\u0432': sb.Append("v"); break;

                    case '\u0433': sb.Append("g"); break;

                    case '\u0434': sb.Append("d"); break;

                    case '\u0435': sb.Append("e"); break;

                    case '\u0451': sb.Append("yo"); break;

                    case '\u0436': sb.Append("zh"); break;

                    case '\u0437': sb.Append("z"); break;

                    case '\u0438': sb.Append("i"); break;

                    case '\u0439': sb.Append("j"); break;

                    case '\u043a': sb.Append("k"); break;

                    case '\u043b': sb.Append("l"); break;

                    case '\u043c': sb.Append("m"); break;

                    case '\u043d': sb.Append("n"); break;

                    case '\u043e': sb.Append("o"); break;

                    case '\u043f': sb.Append("p"); break;

                    case '\u0440': sb.Append("r"); break;

                    case '\u0441': sb.Append("s"); break;

                    case '\u0442': sb.Append("t"); break;

                    case '\u0443': sb.Append("u"); break;

                    case '\u0444': sb.Append("f"); break;

                    case '\u0445': sb.Append("kh"); break;

                    case '\u0446': sb.Append("ts"); break;

                    case '\u0447': sb.Append("ch"); break;

                    case '\u0448': sb.Append("sh"); break;

                    case '\u0449': sb.Append("shch"); break;

                    case '\u044b': sb.Append("y"); break;

                    case '\u044d': sb.Append("e"); break;

                    case '\u044e': sb.Append("yu"); break;

                    case '\u044f': sb.Append("ya"); break;



                    // Заглавные

                    case '\u0410': sb.Append("A"); break;

                    case '\u0411': sb.Append("B"); break;

                    case '\u0412': sb.Append("V"); break;

                    case '\u0413': sb.Append("G"); break;

                    case '\u0414': sb.Append("D"); break;

                    case '\u0415': sb.Append("E"); break;

                    case '\u0401': sb.Append("Yo"); break;

                    case '\u0416': sb.Append("Zh"); break;

                    case '\u0417': sb.Append("Z"); break;

                    case '\u0418': sb.Append("I"); break;

                    case '\u0419': sb.Append("J"); break;

                    case '\u041a': sb.Append("K"); break;

                    case '\u041b': sb.Append("L"); break;

                    case '\u041c': sb.Append("M"); break;

                    case '\u041d': sb.Append("N"); break;

                    case '\u041e': sb.Append("O"); break;

                    case '\u041f': sb.Append("P"); break;

                    case '\u0420': sb.Append("R"); break;

                    case '\u0421': sb.Append("S"); break;

                    case '\u0422': sb.Append("T"); break;

                    case '\u0423': sb.Append("U"); break;

                    case '\u0424': sb.Append("F"); break;

                    case '\u0425': sb.Append("Kh"); break;

                    case '\u0426': sb.Append("Ts"); break;

                    case '\u0427': sb.Append("Ch"); break;

                    case '\u0428': sb.Append("Sh"); break;

                    case '\u0429': sb.Append("Shch"); break;

                    case '\u042b': sb.Append("Y"); break;

                    case '\u042d': sb.Append("E"); break;

                    case '\u042e': sb.Append("Yu"); break;

                    case '\u042f': sb.Append("Ya"); break;

                    // Типографика, которой нет в тайловой карте классического экрана: рендерер
                    // берёт глиф по младшему байту кода, поэтому U+00AB (левая «ёлочка»)
                    // рисуется как 1/2 (0xAB в CP437), а тире U+2014 — как знак абзаца (0x14).
                    // Подменяем на ASCII-эквиваленты.
                    case '\u00ab': case '\u00bb': case '\u201e': case '\u201c': case '\u201d':
                    case '\u2039': case '\u203a':
                        sb.Append('"'); break;
                    case '\u2018': case '\u2019': sb.Append('\''); break;
                    case '\u201a': sb.Append(','); break;
                    case '\u2014': case '\u2013': sb.Append('-'); break;
                    case '\u2026': sb.Append("..."); break;

                    default: sb.Append(c); break;

                }

            }

            return sb.ToString();

        }







        // --- ДИНАМИЧЕСКИЙ ПАТЧ UIElements.TextElement ЧЕРЕЗ РЕФЛЕКСИЮ ---



        public static void PatchUIElements()



        {



            try



            {



                System.Type textElementType = null;



                System.Type uiDocumentType = null;



                System.Type callbackEventHandlerType = null;



                System.Type eventBaseType = null;







                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())



                {



                    try



                    {



                        if (textElementType == null) textElementType = asm.GetType("UnityEngine.UIElements.TextElement");



                        if (uiDocumentType == null) uiDocumentType = asm.GetType("UnityEngine.UIElements.UIDocument");



                        if (callbackEventHandlerType == null) callbackEventHandlerType = asm.GetType("UnityEngine.UIElements.CallbackEventHandler");



                        if (eventBaseType == null) eventBaseType = asm.GetType("UnityEngine.UIElements.EventBase");



                    }



                    catch { }



                }







                if (AnotherInstallAlreadyPatched("com.russianlocalization.uielements", "PatchUIElements")) return;

                

                var harmony = new Harmony("com.russianlocalization.uielements");







                // 1. Патч TextElement.text (Setter)



                if (textElementType != null)



                {



                    var textProperty = textElementType.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);



                    if (textProperty != null)



                    {



                        var textSetter = textProperty.GetSetMethod();



                        var prefixMethod = typeof(UIElementsDynamicPatch).GetMethod("TextElement_Prefix", BindingFlags.Public | BindingFlags.Static);



                        if (textSetter != null && prefixMethod != null)



                        {



                            harmony.Patch(textSetter, prefix: new HarmonyMethod(prefixMethod));



                            UnityEngine.Debug.Log("[RussianLocalization] UIElements.TextElement.text patched dynamically (Modern UI support enabled).");



                        }



                    }



                }







                // 2. Патч UIDocument.OnEnable (Postfix)



                if (uiDocumentType != null)



                {



                    var onEnableMethod = uiDocumentType.GetMethod("OnEnable", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);



                    var postfixMethod = typeof(UIElementsDynamicPatch).GetMethod("UIDocument_OnEnable_Postfix", BindingFlags.Public | BindingFlags.Static);



                    if (onEnableMethod != null && postfixMethod != null)



                    {



                        harmony.Patch(onEnableMethod, postfix: new HarmonyMethod(postfixMethod));



                        UnityEngine.Debug.Log("[RussianLocalization] UIElements.UIDocument.OnEnable patched dynamically.");



                    }



                }







                // 3. Патч CallbackEventHandler.ExecuteDefaultAction (Postfix)



                if (callbackEventHandlerType != null && eventBaseType != null)



                {



                    var execMethod = callbackEventHandlerType.GetMethod("ExecuteDefaultAction", BindingFlags.NonPublic | BindingFlags.Instance, null, new System.Type[] { eventBaseType }, null);



                    var postfixMethod = typeof(UIElementsDynamicPatch).GetMethod("VisualElement_ExecuteDefaultAction_Postfix", BindingFlags.Public | BindingFlags.Static);



                    if (execMethod != null && postfixMethod != null)



                    {



                        harmony.Patch(execMethod, postfix: new HarmonyMethod(postfixMethod));



                        UnityEngine.Debug.Log("[RussianLocalization] UIElements.CallbackEventHandler.ExecuteDefaultAction patched dynamically.");



                    }



                }







                // 4. Патч INotifyValueChanged<T>.SetValueWithoutNotify (Postfix) — мгновенный перевод

                // ------------------------------------------------------------------------------------

                // Modern UI обновляет текст в TextElement не через свойство text (которое мы

                // уже патчим), а напрямую через SetValueWithoutNotify<T>(T value) из

                // INotifyValueChanged<T>. Этот метод специально обходит setter-патчи,

                // потому что записывает значение в backing field без нотификации.

                //

                // Решение: Harmony Prefix на SetValueWithoutNotify — подменяем value на

                // переведённый текст ПЕРЕД записью в поле. Это срабатывает мгновенно,

                // без задержки RuntimeTranslator-полллинга.



                if (textElementType != null)



                {



                    System.Type[] interfaces;



                    try { interfaces = textElementType.GetInterfaces(); }



                    catch { interfaces = System.Array.Empty<System.Type>(); }







                    foreach (var iface in interfaces)



                    {



                        if (iface == null) continue;



                        if (!iface.IsGenericType) continue;



                        if (iface.GetGenericTypeDefinition().FullName != "UnityEngine.UIElements.INotifyValueChanged`1") continue;







                        System.Type[] typeArgs = iface.GetGenericArguments();



                        if (typeArgs == null || typeArgs.Length != 1) continue;



                        if (typeArgs[0] != typeof(string)) continue;







                        // Нашли INotifyValueChanged<string> — ищем метод SetValueWithoutNotify на ИНТЕРФЕЙСЕ.

                        // (Реализация в BindableElement — internal, мы патчим интерфейсный метод,

                        //  а Harmony навешивается на concrete-implementation через ResolveMethod.)

                        var ifaceMethod = iface.GetMethod("SetValueWithoutNotify");



                        if (ifaceMethod == null) continue;







                        // Ищем concrete-реализацию этого метода на textElementType.

                        System.Reflection.MethodInfo implMethod = null;



                        try



                        {



                            // GetInterfaceMap даёт прямое соответствие iface-метода → реализации.

                            var map = textElementType.GetInterfaceMap(iface);



                            for (int mi = 0; mi < map.InterfaceMethods.Length; mi++)



                            {



                                if (map.InterfaceMethods[mi] == ifaceMethod)



                                {



                                    implMethod = map.TargetMethods[mi];



                                    break;



                                }



                            }



                        }



                        catch { }







                        if (implMethod == null) continue;







                        // Проверяем, не запатчили ли уже.

                        var existingSvc = Harmony.GetPatchInfo(implMethod);



                        bool alreadySvc = false;



                        if (existingSvc != null && existingSvc.Prefixes != null)



                        {



                            foreach (var pf in existingSvc.Prefixes)



                            {



                                if (pf != null && pf.owner == "com.russianlocalization.uielements")



                                {



                                    alreadySvc = true; break;



                                }



                            }



                        }



                        if (alreadySvc) continue;







                        var prefixSvc = typeof(UIElementsDynamicPatch).GetMethod("INotifyValueChanged_SetValueWithoutNotify_Prefix", BindingFlags.Public | BindingFlags.Static);



                        if (prefixSvc == null) continue;







                        try



                        {



                            harmony.Patch(implMethod, prefix: new HarmonyMethod(prefixSvc));



                            UnityEngine.Debug.Log("[RussianLocalization] TextElement.SetValueWithoutNotify(string) patched dynamically — мгновенный перевод Modern UI.");



                        }



                        catch (Exception exSvc)



                        {



                            UnityEngine.Debug.LogWarning("[RussianLocalization] Failed to patch SetValueWithoutNotify: " + exSvc.Message);



                        }







                        break; // хватит одной реализации



                    }



                }



            }



            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] UIElements dynamic patch error: " + ex.ToString());

            }

            }



        // --- ДИНАМИЧЕСКИЙ ПАТЧ QudTranslator.dll (ОФИЦИАЛЬНЫЙ ПЕРЕВОД РАЗРАБОТЧИКА) ---

        //

        // В Caves of Qud ≥ 2.0.214 появилась отдельная сборка QudTranslator с методом Translate,

        // через которую Modern UI тянет переведённые строки. Чтобы наш словарь выигрывал у встроенного,

        // перехватываем любые публичные методы Translate(string, ...) этого типа.

        //

        // Подход: Reflection + Harmony.Patch на найденный MethodInfo. Это совместимо с тем,

        // что имя класса/пространства имён может меняться между патчами игры (QudTranslator.Translate,

        // XRL.Translation.Translator.Translate и т.п.).



        public static void PatchQudTranslator()

        {

            try

            {

                int patched = 0;

                var ourAssembly = System.Reflection.Assembly.GetExecutingAssembly();



                // Принудительно загружаем QudTranslator.dll, если он ещё не подгружен.

                try { System.Reflection.Assembly.Load("QudTranslator"); }

                catch { /* не страшно — проверим в цикле */ }



                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())

                {

                    System.Type[] types;

                    try { types = asm.GetTypes(); }

                    catch (System.Reflection.ReflectionTypeLoadException rtle) { types = rtle.Types; }

                    catch { continue; }



                    foreach (var t in types)

                    {

                        if (t == null) continue;

                        // Пропускаем свою же сборку — патчить самих себя бессмысленно.

                        if (t.Assembly == ourAssembly) continue;

                        // Эвристика: класс из сборки, в названии есть "Translator" / "Translation".

                        // Это покрывает и "QudTranslator", и "XRL.Translation.Translator", и будущие рефакторы.

                        string tn = t.Name ?? string.Empty;

                        string ns = t.Namespace ?? string.Empty;

                        bool looksLikeTranslator =

                            tn.IndexOf("Translator", System.StringComparison.OrdinalIgnoreCase) >= 0 ||

                            tn.IndexOf("Translation", System.StringComparison.OrdinalIgnoreCase) >= 0;

                        if (!looksLikeTranslator) continue;



                        System.Reflection.MethodInfo[] methods;

                        try { methods = t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static); }

                        catch { continue; }



                        foreach (var m in methods)

                        {

                            if (m == null) continue;

                            if (!string.Equals(m.Name, "Translate", System.StringComparison.Ordinal)) continue;



                            var parameters = m.GetParameters();

                            if (parameters == null || parameters.Length == 0) continue;



                            // Нас интересуют перегрузки, у которых хотя бы один параметр — string,

                            // и строка входит первой (основной текст для перевода).

                            bool firstIsString = parameters[0].ParameterType == typeof(string);

                            if (!firstIsString) continue;



                            // ВАЖНО: метод обязан возвращать string. Постфикс ниже объявлен как

                            // (ref string __result, string text) — если реальная сигнатура метода

                            // возвращает void/bool/другой тип, Harmony всё равно может принять патч

                            // при регистрации, но сгенерированный IL окажется рассинхронизирован

                            // с реальным возвращаемым типом и упадёт при первом реальном вызове —

                            // нативный краш (access violation) без единой строки в managed-логе.

                            // Эвристика по имени класса ("...Translator...") слишком широкая и легко

                            // цепляет чужой метод Translate(string, ...), не имеющий отношения к

                            // языковому переводу (например, служебный маппинг тегов/ключей).

                            if (m.ReturnType != typeof(string)) continue;



                            // Пропускаем generic-методы — Harmony их не умеет патчить.

                            if (m.IsGenericMethodDefinition) continue;



                            // Пропускаем, если уже есть Postfix с нашим ID (защита от двойной установки).

                            var existing = Harmony.GetPatchInfo(m);

                            if (existing != null && existing.Postfixes != null)

                            {

                                bool alreadyPatched = false;

                                foreach (var pf in existing.Postfixes)

                                {

                                    if (pf != null && pf.owner == "com.russianlocalization.qudtranslator")

                                    {

                                        alreadyPatched = true; break;

                                    }

                                }

                                if (alreadyPatched) continue;

                            }



                            try

                            {

                                var postfix = typeof(TranslationEngine).GetMethod(

                                    "QudTranslator_Translate_Postfix",

                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);



                                if (postfix == null) continue;



                                var harmony = new Harmony("com.russianlocalization.qudtranslator");

                                harmony.Patch(m, postfix: new HarmonyMethod(postfix));



                                UnityEngine.Debug.Log("[RussianLocalization] Patched QudTranslator.Translate on " + t.FullName + " :: " +

                                    m.Name + "(" + parameters.Length + " params).");

                                patched++;

                            }

                            catch (Exception exInner)

                            {

                                UnityEngine.Debug.LogWarning("[RussianLocalization] Failed to patch " + t.FullName + "." + m.Name + ": " + exInner.Message);

                            }

                        }

                    }

                }



                if (patched == 0)

                {

                    UnityEngine.Debug.Log("[RussianLocalization] QudTranslator.Translate not found (no compatible types/methods). Native translator path will be untouched.");

                }

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] PatchQudTranslator error: " + ex.ToString());

            }

        }



        // Постфикс для QudTranslator.Translate: после того, как родной транслятор вернул результат,

        // пропускаем его через наш движок. Если родной транслятор ничего не вернул/вернул исходник —

        // наш словарь всё равно отработает.

        //

        // Сигнатура намеренно максимально общая: первый параметр — входной текст (string),

        // второй — возвращаемый результат (ref string). Harmony нормально склеивает это с любой

        // перегрузкой Translate(string, ...). Дополнительные параметры передаются как обычные

        // аргументы и игнорируются телом метода.

        private static bool HasCyrillic(string s)

        {

            for (int i = 0; i < s.Length; i++)

            {

                char c = s[i];

                if ((c >= 'Ѐ' && c <= 'ӿ') || c == 'ё' || c == 'Ё')

                    return true;

            }

            return false;

        }



        public static void QudTranslator_Translate_Postfix(ref string __result, string text)

        {

            try

            {

                if (!TranslationEngine.Initialized) return;

                if (__result == null) return;



                // Если родной транслятор уже вернул что-то осмысленное на русском без английского — оставляем.

                bool hasCyr, hasEng;

                ScanAlpha(__result, out hasCyr, out hasEng);

                if (hasCyr && !hasEng) return;



                // Быстрый пропуск: слишком короткие строки (1-2 символа) не тратим время на словарь.

                if (string.IsNullOrEmpty(text) || text.Length <= 2) return;



                // Пробуем наш словарь.

                string our = TranslationEngine.Translate(text);

                if (!string.IsNullOrEmpty(our) && our != text)

                {

                    __result = our;

                }

            }

            catch { /* не ломаем чужой транслятор */ }

        }



        // --- ГЛАВНЫЙ ХУК MODERN UI: XRL.UI.UITextSkin ---

        //

        // В Caves of Qud ≥ 2.0.211 текст нового интерфейса (лист персонажа, инвентарь,

        // сайдбар, тултипы) рисуется НЕ через TMP_Text и НЕ через UIElements.TextElement,

        // а через собственный MonoBehaviour XRL.UI.UITextSkin, метод SetText(string).

        // Поэтому все прежние хуки мода его не видят. Перехватываем SetText() и SetTheText()

        // динамически (рефлексия + try/catch, чтобы не уронить PatchAll при смене сигнатуры).

        private static System.Reflection.FieldInfo _utsTextField;



        public static void PatchUITextSkin()

        {

            try

            {

                System.Type t = null;

                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())

                {

                    try { t = asm.GetType("XRL.UI.UITextSkin"); } catch { }

                    if (t != null) break;

                }

                if (t == null)

                {

                    UnityEngine.Debug.Log("[RussianLocalization] XRL.UI.UITextSkin not found — Modern UI hook skipped.");

                    return;

                }



                _utsTextField = t.GetField("text",

                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);



                if (AnotherInstallAlreadyPatched("com.russianlocalization.uitextskin", "PatchUITextSkin")) return;

                

                var harmony = new Harmony("com.russianlocalization.uitextskin");

                int patched = 0;



                var setText = t.GetMethod("SetText",

                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,

                    null, new System.Type[] { typeof(string) }, null);

                if (setText != null)

                {

                    var pre = typeof(TranslationEngine).GetMethod("UITextSkin_SetText_Prefix",

                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                    if (pre != null) { harmony.Patch(setText, prefix: new HarmonyMethod(pre)); patched++; }

                }



                // 2026-07-28: ФОЛБЭК ДЛЯ ПРЯМОЙ ЗАПИСИ В ПОЛЕ .text.

                //

                // Часть Modern UI пишет текст НЕ через SetText(string), а прямо в public-поле

                // UITextSkin.text и затем зовёт Apply(). Самый заметный пример — экран справки:

                //   Qud.UI.HelpRow.setData():

                //       categoryDescription.text = "{{C|" + row.Description.ToUpper() + "}}";

                //       categoryDescription.Apply();

                //       description.text = row.HelpText;   // + подстановка ~CmdLook → {{hotkey|…}}

                //       description.Apply();

                // Из-за этого ни SetText-патч, ни TMP_Text-патчи не видят текст (финальная запись

                // в TMP идёт через tmp.SetCharArray(char[], int, int), а не через сеттер .text).

                //

                // Раньше фолбэк вешался на SetTheText() с ПУСТЫМ списком параметров, но в текущей

                // версии игры сигнатура — private void SetTheText(ReadOnlySpan<char> Text), поэтому

                // GetMethod(..., Type.EmptyTypes, ...) молча возвращал null и патч не ставился

                // (в логе было "methods patched = 1" вместо 2).

                //

                // Правильная точка — public void Apply(): это единственная воронка (SetTheText

                // вызывается только из неё), сигнатура стабильна, и на момент вызова HelpRow уже

                // закончил подстановку ~Cmd-токенов — то есть в префикс приходит ровно такой же

                // размеченный текст, какой получает SetText-патч. Патчить сам

                // SetTheText(ReadOnlySpan<char>) не стоит: Span — ref struct, byref-параметр в

                // Harmony-префиксе на нём хрупкий.

                if (_utsTextField != null)

                {

                    var apply = t.GetMethod("Apply",

                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,

                        null, System.Type.EmptyTypes, null);

                    if (apply != null)

                    {

                        var pre2 = typeof(TranslationEngine).GetMethod("UITextSkin_SetTheText_Prefix",

                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                        if (pre2 != null) { harmony.Patch(apply, prefix: new HarmonyMethod(pre2)); patched++; }

                    }

                    else

                    {

                        UnityEngine.Debug.LogWarning("[RussianLocalization] UITextSkin.Apply() not found — прямая запись в .text останется без перевода.");

                    }

                }



                UnityEngine.Debug.Log("[RussianLocalization] Patched XRL.UI.UITextSkin (Modern UI core hook), methods patched = " + patched + ".");

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] PatchUITextSkin error: " + ex.ToString());

            }

        }



        // ============================================================

        // ПАТЧ XRL.UI.Popup — popup-сообщения, меню, запросы (≥ 2.0.211)

        // 40+ методов, ~277 вызовов в коде. ShowYesNo=108, PickOption=84 и т.д.

        // Динамически находим все методы со string-параметрами и патчим.

        // ============================================================

        // ============================================================

                // ============================================================
        // ПРИВЕТСТВЕННОЕ ОКНО ПЕРЕВОДА (Главное меню при старте игры)
        // ============================================================
        public static bool _welcomePopupShown = false;
        private static float _welcomePopupDelay = 0.6f;

        // 2026-12-11: OpeningStory.Display(string Text) — последняя воронка перед Popup.Show.
        // Игра собирает вступление из АНГЛИЙСКОГО шаблона, подставляя $day/$month/village,
        // поэтому обычные хуки его не видят. Ловим готовый текст здесь.
        // 2026-12-11: имена активируемых способностей (нижняя панель: Sprint, Charge,
        // Freezing Ray, Take Root...). AddAbility получает готовое английское имя
        // и кладёт его в ActivatedAbilityEntry.DisplayName — переводим на входе.
        // 2026-12-11: Strings._S возвращает строку БЕЗ перевода (в отличие от _T),
        // поэтому теги панели способностей «off»/«on»/«disabled» оставались английскими.
        // Патчим только эти короткие служебные строки, не трогая остальной _S.
        public static void PatchStringsShortTags()
        {
            try
            {
                System.Type t = null;
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    System.Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (System.Reflection.ReflectionTypeLoadException rtle) { types = rtle.Types; }
                    catch { continue; }
                    foreach (var cand in types)
                    {
                        if (cand == null || cand.Name != "Strings") continue;
                        bool has = false;
                        foreach (var m in cand.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                        {
                            if (m.Name != "_S" || m.ReturnType != typeof(string)) continue;
                            var ps = m.GetParameters();
                            if (ps.Length >= 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string))
                            { has = true; break; }
                        }
                        if (has) { t = cand; break; }
                    }
                    if (t != null) break;
                }
                if (t == null)
                {
                    LogInfo("[RussianLocalization] Strings type not found — short tags patch skipped.");
                    return;
                }
                var post = typeof(TranslationEngine).GetMethod("Strings_S_Postfix",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (post == null) return;

                int patched = 0;
                foreach (var m in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                {
                    if (m.Name != "_S" || m.ReturnType != typeof(string)) continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 2 || ps[0].ParameterType != typeof(string) || ps[1].ParameterType != typeof(string)) continue;
                    var harmony = new Harmony("com.russianlocalization.stringsshort." + patched);
                    harmony.Patch(m, postfix: new HarmonyMethod(post));
                    patched++;
                }
                LogInfo("[RussianLocalization] Patched Strings._S short tags: " + patched);
            }
            catch (Exception ex)
            {
                LogError("[RussianLocalization] PatchStringsShortTags error: " + ex.Message);
            }
        }

        public static void Strings_S_Postfix(ref string __result)
        {
            if (string.IsNullOrEmpty(__result)) return;
            switch (__result)
            {
                case "{{K|[{{y|off}}]}}": __result = "{{K|[{{y|выкл}}]}}"; break;
                case "{{K|[{{g|on}}]}}": __result = "{{K|[{{g|вкл}}]}}"; break;
                case "{{K|[disabled]}}": __result = "{{K|[отключено]}}"; break;
            }
        }

        // 2026-12-11: страховка на случай, если Strings._S не патчится (в 2.0.213.28
        // тип переехал). Эти теги — единственный английский текст в панели способностей.
        private static string ReplaceShortToggleTags(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (text.IndexOf("{{y|off}}", StringComparison.Ordinal) >= 0)
                text = text.Replace("{{K|[{{y|off}}]}}", "{{K|[{{y|выкл}}]}}");
            if (text.IndexOf("{{g|on}}", StringComparison.Ordinal) >= 0)
                text = text.Replace("{{K|[{{g|on}}]}}", "{{K|[{{g|вкл}}]}}");
            if (text.IndexOf("{{K|[disabled]}}", StringComparison.Ordinal) >= 0)
                text = text.Replace("{{K|[disabled]}}", "{{K|[отключено]}}");
            return text;
        }

        public static void PatchAbilityNames()
        {
            try
            {
                var t = typeof(XRL.World.Parts.ActivatedAbilities);
                var prefix = typeof(TranslationEngine).GetMethod("AddAbility_Prefix",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (prefix == null) return;

                int patched = 0;
                foreach (var m in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                {
                    if (m.Name != "AddAbility" || m.IsGenericMethodDefinition) continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 0 || ps[0].Name != "Name" || ps[0].ParameterType != typeof(string)) continue;
                    var harmony = new Harmony("com.russianlocalization.abilitynames." + patched);
                    harmony.Patch(m, prefix: new HarmonyMethod(prefix));
                    patched++;
                }
                LogInfo("[RussianLocalization] Patched ActivatedAbilities.AddAbility: " + patched);
            }
            catch (Exception ex)
            {
                LogError("[RussianLocalization] PatchAbilityNames error: " + ex.Message);
            }
        }

        public static void AddAbility_Prefix(ref string Name)
        {
            try
            {
                if (!Initialized || !IsEnabled || string.IsNullOrEmpty(Name)) return;
                string tr = Translate(Name);
                if (!string.IsNullOrEmpty(tr) && ContainsCyrillic(tr) && tr != Name)
                    Name = tr;
            }
            catch { }
        }

        // 2026-12-11: в загруженном сейве DisplayName способностей — английские строки,
        // сохранённые до установки мода. Проходим по AbilityByGuid и переводим.
        public static void RetranslateLoadedAbilities()
        {
            try
            {
                var player = XRL.The.Player;
                if (player == null) return;
                var part = player.GetPart<XRL.World.Parts.ActivatedAbilities>();
                if (part == null) return;

                var fDict = typeof(XRL.World.Parts.ActivatedAbilities).GetField("AbilityByGuid",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                var dict = fDict != null ? fDict.GetValue(part) as System.Collections.IDictionary : null;
                if (dict == null) return;

                int translated = 0;
                foreach (var val in dict.Values)
                {
                    if (val == null) continue;
                    var fName = val.GetType().GetField("DisplayName",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (fName == null || fName.FieldType != typeof(string)) continue;
                    string cur = fName.GetValue(val) as string;
                    if (string.IsNullOrEmpty(cur) || ContainsCyrillic(cur)) continue;
                    string tr = Translate(cur);
                    if (!string.IsNullOrEmpty(tr) && ContainsCyrillic(tr) && tr != cur)
                    {
                        fName.SetValue(val, tr);
                        translated++;
                    }
                }
                if (translated > 0)
                    LogInfo("[RussianLocalization] Retranslated loaded abilities: " + translated);
            }
            catch (Exception ex)
            {
                LogError("[RussianLocalization] RetranslateLoadedAbilities error: " + ex.Message);
            }
        }

        public static void PatchOpeningStory()
        {
            try
            {
                var t = typeof(XRL.World.Parts.OpeningStory);
                var m = t.GetMethod("Display",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                    null, new[] { typeof(string) }, null);
                if (m == null)
                {
                    LogError("[RussianLocalization] OpeningStory.Display not found.");
                    return;
                }
                var prefix = typeof(TranslationEngine).GetMethod("OpeningStory_Display_Prefix",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (prefix == null) return;
                var harmony = new Harmony("com.russianlocalization.openingstory");
                harmony.Patch(m, prefix: new HarmonyMethod(prefix));
                LogInfo("[RussianLocalization] Patched OpeningStory.Display.");
            }
            catch (Exception ex)
            {
                LogError("[RussianLocalization] PatchOpeningStory error: " + ex.Message);
            }
        }

        public static void OpeningStory_Display_Prefix(ref string Text)
        {
            try
            {
                if (!Initialized || !IsEnabled || string.IsNullOrEmpty(Text)) return;
                string tr = Translate(Text);
                if (!string.IsNullOrEmpty(tr) && ContainsCyrillic(tr))
                    Text = tr;
            }
            catch { /* не ломаем вступление */ }
        }

        public static void PatchWelcomeWindow()
        {
            try
            {
                if (AnotherInstallAlreadyPatched("com.russianlocalization.welcomewindow", "PatchWelcomeWindow")) return;

                var harmony = new Harmony("com.russianlocalization.welcomewindow");
                int patched = 0;

                var updatePostfix = typeof(TranslationEngine).GetMethod("MainMenu_Update_Postfix",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                // 1. Qud.UI.MainMenu.Update (Modern UI)
                System.Type tMainMenu = null;
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { tMainMenu = asm.GetType("Qud.UI.MainMenu"); } catch { }
                    if (tMainMenu != null) break;
                }
                if (tMainMenu != null)
                {
                    var mUpdate = tMainMenu.GetMethod("Update",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (mUpdate != null && updatePostfix != null)
                    {
                        harmony.Patch(mUpdate, postfix: new HarmonyMethod(updatePostfix));
                        patched++;
                    }

                    var mShow = tMainMenu.GetMethod("Show",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (mShow != null && updatePostfix != null)
                    {
                        harmony.Patch(mShow, postfix: new HarmonyMethod(updatePostfix));
                        patched++;
                    }

                    var mReshow = tMainMenu.GetMethod("Reshow",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (mReshow != null && updatePostfix != null)
                    {
                        harmony.Patch(mReshow, postfix: new HarmonyMethod(updatePostfix));
                        patched++;
                    }
                }

                // 2. OldMainMenuView.Update (Classic UI)
                System.Type tOldMainMenu = null;
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { tOldMainMenu = asm.GetType("OldMainMenuView"); } catch { }
                    if (tOldMainMenu != null) break;
                }
                if (tOldMainMenu != null)
                {
                    var mOldUpdate = tOldMainMenu.GetMethod("Update",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (mOldUpdate != null && updatePostfix != null)
                    {
                        harmony.Patch(mOldUpdate, postfix: new HarmonyMethod(updatePostfix));
                        patched++;
                    }
                }

                LogInfo("[RussianLocalization] Patched MainMenu for Welcome Window, methods patched = " + patched);
            }
            catch (System.Exception ex)
            {
                LogError("[RussianLocalization] PatchWelcomeWindow error: " + ex);
            }
        }

        // 2026-12-11: [HarmonyPatch]-классы не применяются автоматически (PatchAll в моде нет),
        // поэтому патч ExpandQuery регистрируем вручную. Он включает SpiceExpansionGuard:
        // пока HistoryKit разворачивает spice-значения, общий перевод не работает —
        // иначе "wealth"/"2D-grid" переводятся и игра не находит узлы истории.
        public static void PatchHistoryExpandQuery()
        {
            try
            {
                var t = typeof(HistoryKit.HistoricStringExpander);
                var patchType = typeof(HistoricStringExpander_ExpandQuery_Patch);
                var guardType = typeof(SpiceGuardPatch);

                var prefix = patchType.GetMethod("Prefix", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                var postfix = patchType.GetMethod("Postfix", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                var finalizer = patchType.GetMethod("Finalizer", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                var guardPrefix = guardType.GetMethod("Prefix", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                var guardFinalizer = guardType.GetMethod("Finalizer", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                int patched = 0;
                foreach (var m in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
                {
                    if (m.IsGenericMethodDefinition) continue;
                    if (m.Name != "ExpandQuery" && m.Name != "DelegateExpandQuery" && m.Name != "InternalExpandQuery") continue;

                    var harmony = new Harmony("com.russianlocalization.historyexpand." + m.Name);
                    if (m.Name == "ExpandQuery")
                    {
                        // Публичный ExpandQuery: старый морфологический постфикс + guard.
                        harmony.Patch(m,
                            prefix: prefix != null ? new HarmonyMethod(prefix) : (guardPrefix != null ? new HarmonyMethod(guardPrefix) : null),
                            postfix: postfix != null ? new HarmonyMethod(postfix) : null,
                            finalizer: finalizer != null ? new HarmonyMethod(finalizer) : (guardFinalizer != null ? new HarmonyMethod(guardFinalizer) : null));
                    }
                    else
                    {
                        // DelegateExpandQuery/InternalExpandQuery идут мимо публичного метода
                        // (через ReplaceBuilder) — им нужен только guard.
                        harmony.Patch(m,
                            prefix: guardPrefix != null ? new HarmonyMethod(guardPrefix) : null,
                            finalizer: guardFinalizer != null ? new HarmonyMethod(guardFinalizer) : null);
                    }
                    patched++;
                }

                LogInfo("[RussianLocalization] Patched HistoricStringExpander expand methods (spice guard): " + patched);
            }
            catch (Exception ex)
            {
                LogError("[RussianLocalization] PatchHistoryExpandQuery error: " + ex.Message);
            }
        }

        public static void PatchHistoryAPI()
        {
            try
            {
                if (AnotherInstallAlreadyPatched("com.russianlocalization.historyapi", "PatchHistoryAPI")) return;

                var harmony = new Harmony("com.russianlocalization.historyapi");
                int patched = 0;

                Type historyApiType = null;
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { historyApiType = asm.GetType("Qud.API.HistoryAPI"); } catch { }
                    if (historyApiType != null) break;
                }
                if (historyApiType == null) historyApiType = typeof(Qud.API.HistoryAPI);

                if (historyApiType != null)
                {
                    // 1. ExpandVillageText(string, string, HistoricEntitySnapshot)
                    try
                    {
                        var mString = AccessTools.Method(historyApiType, "ExpandVillageText",
                            new Type[] { typeof(string), typeof(string), typeof(HistoryKit.HistoricEntitySnapshot) });
                        var post1 = typeof(HistoryAPI_Patch).GetMethod("ExpandVillageText_Postfix1",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                        if (mString != null && post1 != null)
                        {
                            harmony.Patch(mString, postfix: new HarmonyMethod(post1));
                            patched++;
                        }
                    }
                    catch (Exception ex1)
                    {
                        UnityEngine.Debug.LogWarning("[RussianLocalization] HistoryAPI ExpandVillageText(string) patch skipped: " + ex1.Message);
                    }

                    // 2. ExpandVillageText(StringBuilder, string, HistoricEntitySnapshot) — перегрузка со StringBuilder (может отсутствовать в версиях 2.0.212+)
                    try
                    {
                        var mSb = AccessTools.Method(historyApiType, "ExpandVillageText",
                            new Type[] { typeof(StringBuilder), typeof(string), typeof(HistoryKit.HistoricEntitySnapshot) });
                        var post2 = typeof(HistoryAPI_Patch).GetMethod("ExpandVillageText_Postfix2",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                        if (mSb != null && post2 != null)
                        {
                            harmony.Patch(mSb, postfix: new HarmonyMethod(post2));
                            patched++;
                        }
                    }
                    catch (Exception ex2)
                    {
                        UnityEngine.Debug.LogWarning("[RussianLocalization] HistoryAPI ExpandVillageText(StringBuilder) patch skipped: " + ex2.Message);
                    }
                }

                LogInfo("[RussianLocalization] Patched HistoryAPI dynamically, methods patched = " + patched);
            }
            catch (System.Exception ex)
            {
                LogError("[RussianLocalization] PatchHistoryAPI error: " + ex);
            }
        }

        private const string TopRightBannerText =
            "{{y|[F10] — отключение русификатора (эксп., глубоко в игре не тестировалось)}}";

        private static UnityEngine.GameObject _topRightBannerObj = null;

        public static void EnsureTopRightBanner(object instance)
        {
            if (instance == null) return;
            try
            {
                if (_topRightBannerObj != null && _topRightBannerObj.activeInHierarchy)
                {
                    UpdateBannerContent(_topRightBannerObj);
                    return;
                }

                var type = instance.GetType();
                if (type.Name != "MainMenu") return;

                var fVersionText = type.GetField("versionText",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (fVersionText == null) return;

                var versionTextObj = fVersionText.GetValue(instance) as UnityEngine.Component;
                if (versionTextObj == null) return;

                var comp = instance as UnityEngine.Component;
                var parent = comp != null ? comp.transform : versionTextObj.transform.parent;
                if (parent == null) return;

                var existing = parent.Find("RU_TopRightBanner");
                UnityEngine.GameObject bannerGo = null;
                if (existing != null)
                {
                    bannerGo = existing.gameObject;
                }
                else
                {
                    bannerGo = UnityEngine.Object.Instantiate(versionTextObj.gameObject, parent, false);
                    bannerGo.name = "RU_TopRightBanner";

                    var rt = bannerGo.GetComponent<UnityEngine.RectTransform>();
                    if (rt != null)
                    {
                        rt.anchorMin = new UnityEngine.Vector2(1f, 1f); // верхний правый угол
                        rt.anchorMax = new UnityEngine.Vector2(1f, 1f);
                        rt.pivot = new UnityEngine.Vector2(1f, 1f);
                        rt.anchoredPosition = new UnityEngine.Vector2(-20f, -20f);
                        rt.sizeDelta = new UnityEngine.Vector2(950f, 60f);
                        rt.localScale = UnityEngine.Vector3.one;
                    }

                    var tmp = bannerGo.GetComponent<TMPro.TextMeshProUGUI>();
                    if (tmp != null)
                    {
                        tmp.alignment = TMPro.TextAlignmentOptions.TopRight;
                    }
                }

                if (bannerGo != null)
                {
                    _topRightBannerObj = bannerGo;
                    bannerGo.SetActive(true);
                    UpdateBannerContent(bannerGo);
                }
            }
            catch (System.Exception ex)
            {
                UnityEngine.Debug.LogWarning("[RussianLocalization] EnsureTopRightBanner error: " + ex);
            }
        }

        private static void UpdateBannerContent(UnityEngine.GameObject bannerGo)
        {
            if (bannerGo == null) return;
            try
            {
                var rt = bannerGo.GetComponent<UnityEngine.RectTransform>();
                if (rt != null && rt.sizeDelta.y < 55f)
                {
                    rt.sizeDelta = new UnityEngine.Vector2(950f, 60f);
                }

                string line1 = "{{y|[F10] — отключение русификатора (эксп., глубоко в игре не тестировалось)}}";
                string line2 = null;
                if (!UpdateService.IsSteamWorkshopInstall())
                {
                    if (UpdateService.IsUpdateAvailable && UpdateService.AvailableRelease != null)
                    {
                        line2 = "{{G|[F11 — Доступно обновление " + UpdateService.AvailableRelease.TagName + "! Нажмите для установки]}}";
                    }
                    else
                    {
                        line2 = "{{y|[F11] — проверить обновления перевода}}";
                    }
                }
                string bannerText = line2 != null ? (line1 + "\n" + line2) : line1;

                var skin = bannerGo.GetComponent<XRL.UI.UITextSkin>();
                if (skin != null)
                {
                    skin.useBlockWrap = false;
                    skin.blockWrap = 0;
                    skin.SetText(bannerText);
                }
                else
                {
                    var tmp = bannerGo.GetComponent<TMPro.TextMeshProUGUI>();
                    if (tmp != null)
                    {
                        string tmpLine1 = "<color=#E5C85C>[F10] — отключение русификатора (эксп., глубоко в игре не тестировалось)</color>";
                        string tmpLine2 = null;
                        if (!UpdateService.IsSteamWorkshopInstall())
                        {
                            tmpLine2 = UpdateService.IsUpdateAvailable && UpdateService.AvailableRelease != null
                                ? "<color=#5CE57A>[F11 — Доступно обновление " + UpdateService.AvailableRelease.TagName + "! Нажмите для установки]</color>"
                                : "<color=#E5C85C>[F11] — проверить обновления перевода</color>";
                        }
                        tmp.text = tmpLine2 != null ? (tmpLine1 + "\n" + tmpLine2) : tmpLine1;
                    }
                }
            }
            catch { }
        }

        private static string WelcomePrefKey
        {
            get
            {
                try
                {
                    var v = UpdateService.GetCurrentInstalledVersion();
                    if (v != null) return "RuLocalization_Welcome_v" + v.Major + "_" + v.Minor + "_" + v.Build;
                }
                catch { }
                return "RuLocalization_Welcome_v1_0_10";
            }
        }

        public static void MainMenu_Update_Postfix(object __instance = null)
        {
            try { EnsureTopRightBanner(__instance); } catch { }
            try { UpdateService.OnMainMenuUpdate(__instance); } catch { }

            // Ручной вызов окна приветствия по клавише F9 в главном меню
            try
            {
                if (UnityEngine.Input.GetKeyDown(UnityEngine.KeyCode.F9))
                {
                    ShowWelcomeWindow();
                }
            }
            catch { }

            if (_welcomePopupShown) return;

            // Проверяем, показывали ли уже (сохранение между запусками игры)
            try
            {
                if (UnityEngine.PlayerPrefs.GetInt(WelcomePrefKey, 0) == 1)
                {
                    _welcomePopupShown = true;
                    return;
                }
            }
            catch { }

            _welcomePopupDelay -= UnityEngine.Time.deltaTime;
            if (_welcomePopupDelay <= 0f)
            {
                _welcomePopupShown = true;
                try
                {
                    UnityEngine.PlayerPrefs.SetInt(WelcomePrefKey, 1);
                    UnityEngine.PlayerPrefs.Save();
                }
                catch { }

                ShowWelcomeWindow();
            }
        }

        public static void ShowWelcomeWindow()
        {
            try
            {
                EnsureInitialized();
                string f11Bullet = UpdateService.IsSteamWorkshopInstall()
                    ? "  {{K|• Обновления: русификатор обновляется автоматически через Steam Workshop}}\n\n"
                    : "  {{W|• [F11] — обновление перевода в 1 клик прямо из игры (сделано для вашего удобства; работает для Git / не-Steam версий, в Workshop всё обновляется автоматически)}}\n\n";

                string message = 
                    "{{R|С}}{{O|п}}{{W|а}}{{G|с}}{{C|и}}{{B|б}}{{M|о}} {{W|всем, кто играет с этим переводом!}}\n\n" +
                    "{{C|Горячие клавиши:}}\n" +
                    "  {{W|• [F10] — быстрое включение / отключение русификатора на лету прямо в игре}}\n" +
                    f11Bullet +
                    "  {{W|• [F9] — открыть это окно с информацией снова в любой момент}}\n\n" +
                    "{{C|О процедурной генерации и тонкостях перевода:}}\n" +
                    "{{Y|Я перерыл весь движок вдоль и поперёк, но закрыть процедурный текст на все 100% технически невозможно: часть слов и генераторов зашита глубоко в ядро логики игры и марковские цепи, а писать под каждый единичный обрывок отдельный regex-паттерн нерационально. При этом все сюжетные линии, 52 лорные книги разработчиков, трактаты Баратрума, стихи, дневники, свитки и фрески переведены полностью.}}\n\n" +
                    "{{C|Статус DLC Diaspora (1.0.23):}}\n" +
                    (DiasporaSupport.HasDiaspora()
                        ? "{{Y|DLC Diaspora обнаружен. Вся отображаемая статика DLC переведена: происхождения Wilds, новые мутации и их описания, предметы, способности, существа, книги, диалоги и вступления. Отдельно переведены имена способностей в нижней панели и подписи переключателей. Автоматический аудит по файлам DLC не находит ни одной непереведённой строки — остались только технические идентификаторы, которые переводить нельзя.}}\n\n"
                        : "{{Y|DLC Diaspora не обнаружен — мод работает с базовой игрой. Если вы установите Diaspora, русификатор подхватит его автоматически: перезапуск и переустановка не нужны.}}\n\n") +
                    "{{C|Как помочь проекту:}}\n" +
                    "{{Y|Если вы увидели непереведённый текст в описании или ошибку — присылайте логи (инструкция в описании мода), либо открывайте Issue и Pull Request на нашем}} {{C|GitHub}}{{Y|. Вместе мы закроем перевод по максимуму!}}\n\n" +
                    "{{Y|А если русификатор вам нравится — не поленитесь поставить лайк и добавить в избранное в}} {{C|Steam Workshop}}{{Y|! Это здорово помогает продвигать мод в топ и развивать наше русскоязычное сообщество.}}\n\n" +
                    "{{Y|Огромное спасибо всем за присланные логи, донаты и тёплые отзывы. Список всех оптимизаций и исправлений выкладываю на}} {{O|Boosty}}.\n\n" +
                    "{{C|Помощь в решении ошибок:}}\n" +
                    "  {{W|• free2fqn}}\n\n" +
                    "{{C|Адаптация для Mac:}}\n" +
                    "  {{W|• Dobryash}}\n" +
                    "  {{W|• verum.Apathetic}}\n\n" +
                    "{{K|--------------------------------------------------}}\n" +
                    "{{G|Живите и пейте, путники!}}\n" +
                    "                                           {{W|— memasevich}}";

                string title = "Русская локализация";

                System.Type tPopup = null;
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { tPopup = asm.GetType("XRL.UI.Popup"); } catch { }
                    if (tPopup != null) break;
                }

                if (tPopup != null)
                {
                    var anyShowSpace = System.Linq.Enumerable.FirstOrDefault(
                        tPopup.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static),
                        m => m.Name == "ShowSpace" && m.GetParameters().Length >= 2);

                    if (anyShowSpace != null)
                    {
                        var ps = anyShowSpace.GetParameters();
                        object[] args = new object[ps.Length];
                        args[0] = message;
                        args[1] = title;
                        for (int i = 2; i < ps.Length; i++)
                        {
                            args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
                        }
                        anyShowSpace.Invoke(null, args);
                        return;
                    }
                }
            }
            catch (System.Exception ex)
            {
                LogError("[RussianLocalization] ShowWelcomeWindow error: " + ex);
            }
        }

        public static void PatchPopup()

        {

            try

            {

                System.Type t = null;

                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())

                {

                    try { t = asm.GetType("XRL.UI.Popup"); } catch { }

                    if (t != null) break;

                }

                if (t == null)

                {

                    UnityEngine.Debug.Log("[RussianLocalization] XRL.UI.Popup not found — popup hook skipped.");

                    return;

                }



                if (AnotherInstallAlreadyPatched("com.russianlocalization.popup", "PatchPopup")) return;

                

                var harmony = new Harmony("com.russianlocalization.popup");

                int patched = 0;



                var prefixMethod = typeof(TranslationEngine).GetMethod("Popup_Generic_Prefix",

                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);



                var methods = t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                foreach (var m in methods)

                {

                    if (m == null) continue;

                    if (m.IsGenericMethodDefinition) continue;



                    // Пропускаем get/set properties (имена вида get_X / set_X)

                    if (m.Name.StartsWith("get_") || m.Name.StartsWith("set_")) continue;



                    // Пропускаем, если уже есть prefix с нашим ID

                    var existing = Harmony.GetPatchInfo(m);

                    if (existing != null && existing.Prefixes != null)

                    {

                        bool alreadyPatched = false;

                        foreach (var pf in existing.Prefixes)

                        {

                            if (pf != null && pf.owner == "com.russianlocalization.popup")

                            {

                                alreadyPatched = true; break;

                            }

                        }

                        if (alreadyPatched) continue;

                    }



                    // Патчим только методы, у которых хотя бы один параметр — string, IReadOnlyList<string>, List<string> или string[]

                    var parameters = m.GetParameters();

                    bool hasStringParam = false;

                    foreach (var p in parameters)

                    {

                        if (p.ParameterType == typeof(string) || 

                            p.ParameterType == typeof(System.Collections.Generic.IReadOnlyList<string>) ||

                            p.ParameterType == typeof(System.Collections.Generic.List<string>) ||

                            p.ParameterType == typeof(string[]))

                        {

                            hasStringParam = true; break;

                        }

                    }

                    if (!hasStringParam) continue;



                    try

                    {

                        harmony.Patch(m, prefix: new HarmonyMethod(prefixMethod));

                        patched++;

                    }

                    catch (Exception exPatch)

                    {

                        UnityEngine.Debug.LogWarning("[RussianLocalization] Failed to patch Popup." + m.Name + ": " + exPatch.Message);

                    }

                }



                // Также патчим методы, возвращающие string (AskString, AskNumber) — postfix для __result

                var postfixMethod = typeof(TranslationEngine).GetMethod("Popup_Generic_Postfix",

                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

                if (postfixMethod != null)

                {

                    foreach (var m in methods)

                    {

                        if (m == null || m.IsGenericMethodDefinition) continue;

                        if (m.ReturnType != typeof(string)) continue;

                        // FIX B1 (2026-07-20): не переводим результат методов, возвращающих

                        // ввод пользователя / служебные значения (AskString, ShowColorPicker и пр.)

                        if (PopupPostfixSkipMethods.Contains(m.Name)) continue;



                        var existing = Harmony.GetPatchInfo(m);

                        if (existing != null && existing.Postfixes != null)

                        {

                            bool alreadyPatched = false;

                            foreach (var pf in existing.Postfixes)

                            {

                                if (pf != null && pf.owner == "com.russianlocalization.popup")

                                {

                                    alreadyPatched = true; break;

                                }

                            }

                            if (alreadyPatched) continue;

                        }



                        try

                        {

                            harmony.Patch(m, postfix: new HarmonyMethod(postfixMethod));

                        }

                        catch (Exception exPatch)

                        {

                            // Игнорируем — prefix уже покрывает основные случаи

                        }

                    }

                }



                UnityEngine.Debug.Log("[RussianLocalization] Patched XRL.UI.Popup, methods patched = " + patched + ".");

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] PatchPopup error: " + ex.ToString());

            }

        }



        // ============================================================

        // ПАТЧ XRL.UI.BookUI.AutoformatPages — перенос строк в книгах

        // ============================================================

        // 2026-08-02: игроки жалуются, что в сгенерированных книгах длинный текст

        // «не переносится» — строки вылезают за поля страницы и рвутся посреди слова.

        //

        // Причина. Книги с Format="Auto" (25 штук в Books.xml) и процедурно

        // сгенерированные книги приходят в AutoformatPages одним куском НЕнарезанного

        // текста: абзацы разделены \n, внутри абзаца переносов нет. AutoformatPages

        // сама режет его на строки по ширине страницы (NextLine/NextWordLength) и

        // складывает готовые BookPage — каждая с уже жёстко проставленными переносами.

        //

        // Мод до сих пор видел книгу только ПОСЛЕ нарезки: в классическом UI через

        // ScreenBuffer.Write построчно, в Modern UI через BookPage.RenderForModernUI →

        // UITextSkin. То есть переводилась каждая готовая строка по отдельности, а

        // русская строка длиннее английской на 15-30% — при этом перенос, посчитанный

        // по английской ширине, оставался на прежнем месте. Отсюда и вылезающий текст.

        //

        // Правильная точка — ДО нарезки. Переводим Title и Text в префиксе, и игра

        // сама переносит уже русский текст по фактической ширине страницы.

        public static void PatchBookUI()

        {

            try

            {

                System.Type t = null;
                System.Type tPage = null;

                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())

                {

                    if (t == null) try { t = asm.GetType("XRL.UI.BookUI"); } catch { }
                    if (tPage == null) try { tPage = asm.GetType("XRL.UI.BookPage"); } catch { }

                    if (t != null && tPage != null) break;

                }

                if (t == null && tPage == null)

                {

                    UnityEngine.Debug.Log("[RussianLocalization] XRL.UI.BookUI and BookPage not found — book word-wrap hook skipped.");

                    return;

                }



                if (AnotherInstallAlreadyPatched("com.russianlocalization.bookui", "PatchBookUI")) return;

                

                var harmony = new Harmony("com.russianlocalization.bookui");

                int patched = 0;

                // 1. Патч BookUI.AutoformatPages для форматированных книг (Format="Auto")
                if (t != null)
                {
                    var pre = typeof(TranslationEngine).GetMethod("BookUI_AutoformatPages_Prefix",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                    if (pre != null)
                    {
                        foreach (var m in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                                                       System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance))
                        {
                            if (m == null || m.IsGenericMethodDefinition) continue;
                            if (m.Name != "AutoformatPages") continue;

                            var ps = m.GetParameters();
                            if (ps.Length < 2) continue;
                            if (ps[0].ParameterType != typeof(string) || ps[1].ParameterType != typeof(string)) continue;
                            if (ps[0].Name != "Title" || ps[1].Name != "Text") continue;

                            try
                            {
                                harmony.Patch(m, prefix: new HarmonyMethod(pre));
                                patched++;
                            }
                            catch (Exception exPatch)
                            {
                                UnityEngine.Debug.LogWarning("[RussianLocalization] Failed to patch BookUI.AutoformatPages: " + exPatch.Message);
                            }
                        }
                    }
                }

                // 2. Патч BookPage(Title, Data) для неформатированных книг (Format="")
                // В Books.xml более половины книг (28 штук) имеют Format="", поэтому AutoformatPages
                // для них не вызывается вообще. Патч конструктора BookPage переводит текст ДО нарезки
                // на строки по 77 символов, сохраняя корректный перенос русского текста.
                if (tPage != null)
                {
                    var prePage = typeof(TranslationEngine).GetMethod("BookPage_Constructor_Prefix",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                    if (prePage != null)
                    {
                        foreach (var ctor in tPage.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                                                                   System.Reflection.BindingFlags.Instance))
                        {
                            var ps = ctor.GetParameters();
                            if (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string))
                            {
                                try
                                {
                                    harmony.Patch(ctor, prefix: new HarmonyMethod(prePage));
                                    patched++;
                                }
                                catch (Exception exCtor)
                                {
                                    UnityEngine.Debug.LogWarning("[RussianLocalization] Failed to patch BookPage ctor: " + exCtor.Message);
                                }
                            }
                        }
                    }
                }

                UnityEngine.Debug.Log("[RussianLocalization] Patched XRL.UI.BookUI & BookPage (book word-wrap fix), methods patched = " + patched + ".");

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] PatchBookUI error: " + ex.ToString());

            }

        }



        // Потолок для пофразового фолбэка в книге. Статичные книги берутся одним ключом

        // (см. ниже) и сюда не попадают; фолбэк нужен только процедурно сгенерированным,

        // а они заметно короче. Ограничение страхует от полного пословного прохода по

        // очень длинному тексту прямо в кадре открытия книги.

        private const int BookParagraphFallbackLimit = 20000;



        /// <summary>
        /// Перевод названия книги. Для сгенерированных книг (рецепты, кулинария) заголовок
        /// имеет вид "Метод: Название блюда". Целиком он не совпадает с ключом словаря,
        /// поэтому переводим части отдельно: метод и название (регистронезависимо).
        /// </summary>
        private static bool TryTranslateTitlePart(string part, out string result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(part)) return false;
            string p = part.Trim();
            string hit;
            if (staticDictionary.TryGetValue(p, out hit) && !string.IsNullOrEmpty(hit) && ContainsCyrillic(hit))
            {
                result = hit;
                return true;
            }
            string lower = p.ToLowerInvariant();
            if (lower != p && staticDictionary.TryGetValue(lower, out hit) && !string.IsNullOrEmpty(hit) && ContainsCyrillic(hit))
            {
                result = hit;
                return true;
            }
            string sn = SuperNormalize(p);
            string orig;
            if (!string.IsNullOrEmpty(sn) && normalizedKeyDictionary.TryGetValue(sn, out orig) && !string.IsNullOrEmpty(orig))
            {
                if (staticDictionary.TryGetValue(orig, out hit) && !string.IsNullOrEmpty(hit) && ContainsCyrillic(hit))
                {
                    result = hit;
                    return true;
                }
            }
            return false;
        }

        private static readonly HashSet<string> ReviewedBookTitles = new HashSet<string>(StringComparer.Ordinal)
        {
            "{{W|On the Origins and Nature of the Dark Calculus}}",
            "{{W|a sheet of torn graph paper}}",
            "{{W|On Humanoid Mimicry of Animals and Plants}}",
            "{{W|Frivolous Lives, Vol. I}}",
            "{{W|Across Moghra'yi, Vol. I: The Sunderlies}}",
            "{{W|Across Moghra'yi, Vol. II: Athenreach}}",
            "{{W|Across Moghra'yi, Vol. III: Oth, the Free City}}",
            "{{W|The Canticles Chromaic, Verses XVII-XXIV}}",
            "{{W|From \"The Peerage of Qud and Genealogy of the Noble Families\"}}",
            "{{W|The Black Glass}}",
            "{{W|Eta and the Earthling, Canto I}}",
            "{{W|Va'am Remembers}}",
            "{{W|Kah Remembers}}",
            "{{W|Nacham Remembers}}",
            "{{W|Dagasha Remembers}}",
            "{{W|History of Joppa, Vol. 1}}",
            "{{W|History of Joppa, Vol. 2}}",
        };

        private static string TranslateBookTitle(string title)
        {
            if (string.IsNullOrEmpty(title)) return title;
            title = title.Replace("Обжигающий: Steely Смерть Жёлоб", "Обжигающий: стальной жёлоб смерти");
            if (ReviewedBookTitles.Contains(title) && staticDictionary.TryGetValue(title, out string reviewed))
                return reviewed;


            string whole = Translate(title);
            bool wholeHasEnglish = false;
            if (!string.IsNullOrEmpty(whole) && whole != title)
            {
                bool hc, he;
                ScanAlpha(whole, out hc, out he);
                wholeHasEnglish = he;
                if (hc && !he) return whole;
            }

            // "Метод: Имя" — только короткие однострочные заголовки.
            if (title.IndexOf('\n') >= 0 || title.Length > 200)
                return (!string.IsNullOrEmpty(whole) && whole != title) ? whole : title;
            int idx = title.IndexOf(": ", StringComparison.Ordinal);
            if (idx <= 0 || idx + 2 >= title.Length)
                return (!string.IsNullOrEmpty(whole) && whole != title) ? whole : title;

            string left = title.Substring(0, idx);
            string right = title.Substring(idx + 2);

            string ruRight;
            if (!TryTranslateTitlePart(right, out ruRight))
                return (!string.IsNullOrEmpty(whole) && whole != title) ? whole : title;

            string ruLeft;
            if (!TryTranslateTitlePart(left, out ruLeft)) ruLeft = left;
            string candidate = ruLeft + ": " + ruRight;

            // Если части дали полностью русский заголовок — он лучше частичного цельного.
            bool cCyr, cEng;
            ScanAlpha(candidate, out cCyr, out cEng);
            if (cCyr && !cEng) return candidate;
            if (wholeHasEnglish) return candidate;
            return (!string.IsNullOrEmpty(whole) && whole != title) ? whole : candidate;
        }

        /// <summary>
        /// Нормализация без разметки и цветовых кодов: {{C|текст}} и &Cтекст&y
        /// приводятся к одному виду. Нужна для страниц, которые игра отдаёт
        /// в «классическом» формате, а словарь хранит в разметке (или наоборот).
        /// </summary>
        private static string MarkuplessNormalize(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            // Те же битые ссылки на символы, что и в TranslateCore: G&#148;del / Micha&#143;.
            if (text.IndexOf('\u0094') >= 0 || text.IndexOf('\u008F') >= 0)
            {
                text = text.Replace('\u0094', 'ö').Replace('\u008F', 'ł');
            }
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '{' && i + 1 < text.Length && text[i + 1] == '{')
                {
                    int bar = text.IndexOf('|', i + 2);
                    if (bar >= 0) { i = bar; continue; }
                }
                if (c == '}' && i + 1 < text.Length && text[i + 1] == '}') { i++; continue; }
                if (c == '&' && i + 1 < text.Length && char.IsLetter(text[i + 1])) { i++; continue; }
                sb.Append(c);
            }
            return SuperNormalize(sb.ToString());
        }

        private static bool TryTranslateMarkupless(string text, out string result)
        {
            result = null;
            if (string.IsNullOrEmpty(text)) return false;
            string mp = MarkuplessNormalize(text);
            string key;
            if (!string.IsNullOrEmpty(mp) && markuplessKeyDictionary.TryGetValue(mp, out key))
            {
                if (staticDictionary.TryGetValue(key, out result) && !string.IsNullOrEmpty(result) && ContainsCyrillic(result))
                {
                    return true;
                }
            }
            result = null;
            return false;
        }

        private static bool LooksLikeEffectPage(string text)
        {
            return text.IndexOf("Can use ", StringComparison.Ordinal) >= 0
                || text.IndexOf("Whenever ", StringComparison.Ordinal) >= 0
                || text.IndexOf("You gain ", StringComparison.Ordinal) >= 0
                || text.IndexOf("You heal ", StringComparison.Ordinal) >= 0
                || text.IndexOf("reputation with", StringComparison.Ordinal) >= 0;
        }

        private static readonly System.Text.RegularExpressions.Regex EffectSentenceSplit =
            new System.Text.RegularExpressions.Regex(@"\s+(?=(?:&[A-Za-z])*(?:Can use |Whenever |You gain |You heal |You get |You become |You may |While |Each time |Gain |\+\d))");

        /// <summary>
        /// Страница рецепта приходит одной строкой с несколькими эффектами.
        /// Шаблоны матчатся только на всю строку, поэтому режем на предложения
        /// и переводим каждое отдельно, сохраняя порядок.
        /// </summary>
        private static string TranslateEffectSentences(string text)
        {
            if (string.IsNullOrEmpty(text) || !LooksLikeEffectPage(text)) return text;
            string[] parts = EffectSentenceSplit.Split(text);
            if (parts.Length < 2) return text;

            var sb = new StringBuilder(text.Length + 64);
            bool changed = false;
            for (int i = 0; i < parts.Length; i++)
            {
                string seg = parts[i];
                string tr = Translate(seg);
                if (!string.IsNullOrEmpty(tr) && tr != seg) { sb.Append(tr); changed = true; }
                else sb.Append(seg);
                if (i < parts.Length - 1) sb.Append(' ');
            }
            return changed ? sb.ToString() : text;
        }

        /// <summary>
        /// Патч генератора имён: шаблон из Naming.xml ("Banana Grove *Name*")
        /// подменяется русским до подстановки имени. Работает на stable, без XML-оверрайдов.
        /// </summary>
        private static void PatchNamingTemplates()
        {
            try
            {
                Type ext = null;
                Type templateType = null;
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { if (ext == null) ext = asm.GetType("XRL.Names.NameElementExtensions"); } catch { }
                    try { if (templateType == null) templateType = asm.GetType("XRL.Names.NameTemplate"); } catch { }
                    if (ext != null && templateType != null) break;
                }
                if (ext == null || templateType == null)
                {
                    LogError("[RussianLocalization] Naming types not found — name templates left in English.");
                    return;
                }

                System.Reflection.MethodInfo def = null;
                foreach (var m in ext.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                {
                    if (m.Name == "GetRandomNameElement" && m.IsGenericMethodDefinition) { def = m; break; }
                }
                if (def == null)
                {
                    LogError("[RussianLocalization] GetRandomNameElement not found — name templates left in English.");
                    return;
                }

                var constructed = def.MakeGenericMethod(templateType);
                var post = typeof(TranslationEngine).GetMethod("NameTemplate_Postfix",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                var harmony = new Harmony("com.russianlocalization.naming");
                harmony.Patch(constructed, postfix: new HarmonyMethod(post));

                string sampleRu;
                if (TryTranslateNameTemplate("Banana Grove *Name*", out sampleRu))
                    LogInfo("[RussianLocalization] Name template sample: Banana Grove *Name* -> " + sampleRu);
                LogInfo("[RussianLocalization] Patched name template generator");
            }
            catch (Exception ex)
            {
                LogError("[RussianLocalization] PatchNamingTemplates error: " + ex.Message);
            }
        }

        private static bool TryTranslateNameTemplate(string key, out string ru)
        {
            ru = null;
            if (string.IsNullOrEmpty(key)) return false;
            if (nameTemplateCache.TryGetValue(key, out ru) && !string.IsNullOrEmpty(ru)) return true;

            string hit;
            if (staticDictionary.TryGetValue(key, out hit) && !string.IsNullOrEmpty(hit) && ContainsCyrillic(hit))
            {
                nameTemplateCache[key] = hit;
                ru = hit;
                return true;
            }
            string lower = key.ToLowerInvariant();
            if (lower != key && staticDictionary.TryGetValue(lower, out hit) && !string.IsNullOrEmpty(hit) && ContainsCyrillic(hit))
            {
                nameTemplateCache[key] = hit;
                ru = hit;
                return true;
            }
            return false;
        }

        private static int nameTemplateHitLog;

        public static void NameTemplate_Postfix(ref string __result)
        {
            try
            {
                if (!Initialized || !IsEnabled || string.IsNullOrEmpty(__result)) return;
                if (ContainsCyrillic(__result)) return;

                // 2026-12-08: не переводим однословные элементы имени со строчной буквы.
                // Генератор имён склеивает их с латинскими слогами, и словарный перевод
                // давал "Fragileweкорень", "Suxerпатер", "Шуggavah". Строчная буква —
                // признак морфемы ("root", "pater"), а не готового имени ("Joppa").
                if (__result.IndexOf(' ') < 0 && char.IsLower(__result[0])) return;

                string ru;
                if (TryTranslateNameTemplate(__result, out ru))
                {
                    if (System.Threading.Interlocked.Increment(ref nameTemplateHitLog) <= 10)
                        LogInfo("[RussianLocalization] Name template hit: " + __result + " -> " + ru);
                    __result = ru;
                }
            }
            catch { }
        }

        /// <summary>
        /// Вступление новой игры: игра подставляет $day/$month/$village в английский
        /// шаблон Text.txt до перевода, поэтому переводим готовую строку целиком,
        /// не давая TranslateMarkup разрезать её по {{g|...}}.
        /// </summary>
        private static bool TryTranslateOpeningStory(string text, out string result)
        {
            result = null;
            if (string.IsNullOrEmpty(text)) return false;

            bool joppa = text.IndexOf("oasis-hamlet of", StringComparison.OrdinalIgnoreCase) >= 0;
            bool alt = text.IndexOf("you arrive at the village of", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!joppa && !alt) return false;

            var m = System.Text.RegularExpressions.Regex.Match(text,
                @"On the (?<day>\d+)(?:st|nd|rd|th|-[a-zA-Zа-яА-Я]{1,3})[ \t]+(?:of[ \t]+)?[""'‘’]?(?<month>[^\r\n,]+?),[ \t]+you arrive at the (?:village of|oasis-hamlet of) (?<village>[^\r\n]+?)\.",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            if (!m.Success) return false;

            string day = m.Groups["day"].Value;
            string month = m.Groups["month"].Value.Trim();
            string village = m.Groups["village"].Value;
            // The alternate opening may receive a TMP color span that starts outside
            // the village capture. Strip just the color tags before transliterating the name.
            village = System.Text.RegularExpressions.Regex.Replace(village,
                @"</color>|<color=#[0-9A-Fa-f]{6}(?:[0-9A-Fa-f]{2})?>", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            village = System.Text.RegularExpressions.Regex.Replace(village, @"\{\{[^{}|]*\|", "");
            village = village.Replace("}}", "");
            village = TransliterateLatinName(System.Text.RegularExpressions.Regex.Replace(village, @"&[A-Za-z]", "").Trim());

            string ruMonth = TranslateText(month);
            if (string.IsNullOrEmpty(ruMonth) || !ContainsCyrillic(ruMonth)) ruMonth = month;

            string intro;
            if (joppa)
            {
                intro = "В " + day + "-й день месяца " + ruMonth +
                        " вы прибываете в оазис-деревушку Джоппа на дальнем краю Могхра'йи, Великой Соляной Пустыни.\n\n" +
                        "Вокруг вас фермеры-влаговоды ухаживают за рощами изумрудной водной лозы. Тут есть хижины, сложенные из каменной соли и рассольника.";
            }
            else
            {
                intro = "В " + day + "-й день месяца " + ruMonth + " вы прибываете в деревню " + village + ".";
            }

            string horizon = "На горизонте джунгли Куда душат хромовые шпили и ржавые арки, вдавливая их в землю. " +
                             "А ещё дальше легендарное Веретено поднимается над этой сумятицей и пронзает небо, исчерченное лентами облаков.";

            result = intro + "\n\n" + horizon;
            return true;
        }

        /// <summary>
        /// Переводит многоабзацный текст по абзацам. Нужно для гравировок и
        /// описаний, где одна фраза — отдельный шаблон внутри общего блока.
        /// </summary>
        private static int paragraphTranslationDepth;

        private static bool TryTranslateParagraphs(string text, out string result)
        {
            result = null;
            if (paragraphTranslationDepth > 0) return false;
            if (string.IsNullOrEmpty(text) || text.Length > 6000) return false;
            if (text.IndexOf("\n\n", StringComparison.Ordinal) < 0) return false;

            bool relevant = text.IndexOf("shrine depicts", StringComparison.OrdinalIgnoreCase) >= 0
                         || text.IndexOf("Deep in the wilds", StringComparison.OrdinalIgnoreCase) >= 0
                         || text.IndexOf("engraved with a scene", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!relevant) return false;

            // Не трогаем страницы, у которых есть точный ключ целиком (книги Books.xml).
            if (staticDictionary.ContainsKey(text)) return false;
            string trimmed = text.Trim();
            if (trimmed != text && staticDictionary.ContainsKey(trimmed)) return false;

            string[] parts = text.Split(new[] { "\n\n" }, StringSplitOptions.None);
            if (parts.Length < 2) return false;

            paragraphTranslationDepth++;
            try
            {
                var sb = new StringBuilder(text.Length + 64);
                bool changed = false;
                for (int i = 0; i < parts.Length; i++)
                {
                    string part = parts[i];
                    string tr = Translate(part);
                    if (!string.IsNullOrEmpty(tr) && tr != part)
                    {
                        sb.Append(tr);
                        changed = true;
                    }
                    else
                    {
                        sb.Append(part);
                    }
                    if (i < parts.Length - 1) sb.Append("\n\n");
                }

                if (!changed) return false;
                result = sb.ToString();
                return true;
            }
            finally
            {
                paragraphTranslationDepth--;
            }
        }

        private static bool TryTranslateEndCreditsPage(string page, out string translated)
        {
            translated = page;
            if (page.IndexOf("{{C|Created by}}", StringComparison.Ordinal) < 0
                || page.IndexOf("Kitfox Games", StringComparison.Ordinal) < 0
                || page.IndexOf("{{C|Patrons}}", StringComparison.Ordinal) < 0)
                return false;

            // Keep credited names, handles, and display controls unchanged.
            translated = page.Replace("{{C|Created by}}", "{{C|Создатели}}")
                .Replace("{{C|Published by}}", "{{C|Издатель}}")
                .Replace("{{C|Special thanks}}", "{{C|Особая благодарность}}")
                .Replace("{{C|Patrons}}", "{{C|Поддержавшие игру}}")
                .Replace("Brian Bucklew and Jason Grinblat", "Brian Bucklew и Jason Grinblat")
                .Replace("QA && Additional Design - ", "Тестирование и доп. дизайн — ")
                .Replace("QA, Additional Design, && - ", "Тестирование, доп. дизайн и программирование — ")
                .Replace("Additional Writing && Design - ", "Доп. сценарий и дизайн — ")
                .Replace("Additional Programming - ", "Доп. программирование — ")
                .Replace("Additional Programming                          ~NBSP", "                                                 ~NBSP")
                .Replace("Additional UI Design - ", "Доп. дизайн интерфейса — ")
                .Replace("Additional Music - ", "Доп. музыка — ")
                .Replace("Music - ", "Музыка — ")
                .Replace("QA - ", "Тестирование — ")
                .Replace("Tile Art - ", "Пиксель-арт — ")
                .Replace("Sound Design - ", "Звуковой дизайн — ")
                .Replace("Legal Counsel - ", "Юридическое сопровождение — ")
                .Replace("Background Art - ", "Фоновый арт — ")
                .Replace("Logo Art - ", "Дизайн логотипа — ")
                .Replace("Community Management - ", "Работа с сообществом — ")
                .Replace("Ivy Melinda && the mayor team", "Ivy Melinda и команда модераторов");
            return true;
        }


        // This recipe is already partly localized on some code paths. Match the
        // heading and both ingredient slots before fixing inflection or spacing.
        private static readonly System.Text.RegularExpressions.Regex SkulkLavaRecipe =
            new System.Text.RegularExpressions.Regex(
                @"\A(?<head>\{\{[A-Za-z0-9_]+\|)(?:Skulk-Lava Compote|скалково-лавовый компот|компот из скулка и лавы)\}\}(?<break>(?:\r?\n){1,2})(?<qty>(?:\{\{[A-Za-z0-9_]+\|)?(?<n>\d{1,6})(?:\}\})?) *(?:portions? of congealed|порци(?:я|и|й) (?:застывшего|застывший|загустевший)) *(?<skulk>\{\{[A-Za-z0-9_]+\|)(?:skulk|скрытность|скулк(?:а)?)\}\}, *(?<qtyLava>(?:\{\{[A-Za-z0-9_]+\|)?(?<nLava>\d{1,6})(?:\}\})?) *(?:drams? of|драм(?:а|ов)?) (?<lava>\{\{[A-Za-z0-9_]+\|)(?:lava|лаву|лава|лавы)\}\}(?<end>\.?)",
                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static bool TryNormalizeSkulkLavaRecipe(string text, out string translated)
        {
            translated = null;
            if (text.IndexOf("skulk", StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("скулк", StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("скрытность", StringComparison.OrdinalIgnoreCase) < 0) return false;
            var m = SkulkLavaRecipe.Match(text);
            if (!m.Success) return false;
            int n = int.Parse(m.Groups["n"].Value);
            string portion = n % 100 >= 11 && n % 100 <= 14 ? "порций" :
                n % 10 == 1 ? "порция" : n % 10 >= 2 && n % 10 <= 4 ? "порции" : "порций";
            string tail = text.Substring(m.Length)
                .Replace("Can use Burrowing Claws at level 5-6.", "Можно использовать «Роющие когти» на 5–6-м уровне.")
                .Replace("Можно использовать Роющие когти на уровне 5–6.", "Можно использовать «Роющие когти» на 5–6-м уровне.");
            if (tail.Length > 0) tail = TranslateEffectSentences(tail);
            translated = m.Groups["head"].Value + "Компот из скулка и лавы}}" + m.Groups["break"].Value +
                m.Groups["qty"].Value + " " + portion + " застывшего " + m.Groups["skulk"].Value + "скулка}}, " +
                m.Groups["qtyLava"].Value + " " + RitualDramUnit(m.Groups["nLava"].Value) + " " +
                m.Groups["lava"].Value + "лавы}}." + tail;
            return true;
        }


        private static readonly System.Text.RegularExpressions.Regex MeasuredGraveMoss =
            new System.Text.RegularExpressions.Regex(
                @"(?<where>(?:\A|(?<=\n)|(?<=,))[ \t]*)(?<qty>(?:\{\{[A-Za-z0-9_]+\|)?(?<n>\d{1,6})(?:\}\})?) *(?:portions? of|порци(?:я|и|й)) *(?:(?<color>\{\{[A-Za-z0-9_]+\|))?(?:crushed grave moss|раст[её]рт(?:ый|ого) могильн(?:ый|ого) м(?:ох|ха)|измельч[её]нн(?:ый|ого) могильн(?:ый|ого) м(?:ох|ха))(?(color)\}\})(?=$|[,.;\r\n])",
                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static string FixMeasuredGraveMoss(string text)
        {
            if (text.IndexOf("grave moss", StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("могильн", StringComparison.OrdinalIgnoreCase) < 0) return text;
            return MeasuredGraveMoss.Replace(text, m =>
            {
                int n = int.Parse(m.Groups["n"].Value);
                string unit = n % 100 >= 11 && n % 100 <= 14 ? "порций" :
                    n % 10 == 1 ? "порция" : n % 10 >= 2 && n % 10 <= 4 ? "порции" : "порций";
                var color = m.Groups["color"];
                string ingredient = color.Success ? color.Value + "измельчённого могильного мха}}" : "измельчённого могильного мха";
                return m.Groups["where"].Value + m.Groups["qty"].Value + " " + unit + " " + ingredient;
            });
        }

        public static void BookPage_Constructor_Prefix(ref string Title, ref string Data)
        {
            try
            {
                if (!Initialized || !IsEnabled) return;

                if (!string.IsNullOrEmpty(Title))
                {
                    string translatedTitle = TranslateBookTitle(Title);
                    if (!string.IsNullOrEmpty(translatedTitle)) Title = translatedTitle;
                }

                if (string.IsNullOrEmpty(Data)) return;

                if (TryNormalizeSkulkLavaRecipe(Data, out string recipePage))
                {
                    Data = recipePage;
                    return;
                }

                if (TryTranslateEndCreditsPage(Data, out string creditsPage))
                {
                    Data = creditsPage;
                    return;
                }

                Data = FixMeasuredGraveMoss(Data);

                bool hasCyr, hasEng;
                ScanAlpha(Data, out hasCyr, out hasEng);
                if (hasCyr && !hasEng) return;

                if ((Data.IndexOf("Aristocrat", StringComparison.Ordinal) >= 0 && Data.IndexOf("Ask a question.", StringComparison.Ordinal) >= 0
                    || Data.IndexOf("QA && Additional Design - ", StringComparison.Ordinal) >= 0)
                    && staticDictionary.TryGetValue(Data, out string authoredPage) && !string.IsNullOrEmpty(authoredPage))
                {
                    Data = authoredPage;
                    return;
                }

                // 1. Точный ключ без разметки: игра может отдать страницу с &C-кодами,
                //    а словарь хранит её с {{C|...}} — точный поиск такие страницы не находит.
                string plainPage;
                if (TryTranslateMarkupless(Data, out plainPage))
                {
                    Data = plainPage;
                    return;
                }

                // 2. Попытка перевести страницу целиком
                string whole = Translate(Data);
                if (!string.IsNullOrEmpty(whole) && whole != Data)
                {
                    bool whCyr, whEng;
                    ScanAlpha(whole, out whCyr, out whEng);
                    if (whCyr && !whEng)
                    {
                        Data = whole;
                        return;
                    }
                }

                // 3. Страница рецепта: несколько эффектов в одной строке —
                //    шаблоны матчатся только на всю строку, поэтому режем на предложения.
                string effects = TranslateEffectSentences(Data);
                if (effects != Data)
                {
                    Data = effects;
                    return;
                }

                // 2. Поабзацный перевод для процедурных или длинных страниц
                if (Data.Length > BookParagraphFallbackLimit) return;

                string[] parts = Data.Split('\n');
                var sb = new StringBuilder(Data.Length + Data.Length / 3);
                bool changed = false;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (i > 0) sb.Append('\n');

                    string part = parts[i];
                    bool hadCr = part.Length > 0 && part[part.Length - 1] == '\r';
                    if (hadCr) part = part.Substring(0, part.Length - 1);

                    if (part.Trim().Length == 0)
                    {
                        sb.Append(part);
                        if (hadCr) sb.Append('\r');
                        continue;
                    }

                    string translatedPart = Translate(part);
                    if (!string.IsNullOrEmpty(translatedPart) && translatedPart != part)
                    {
                        changed = true;
                        sb.Append(translatedPart);
                    }
                    else
                    {
                        sb.Append(part);
                    }
                    if (hadCr) sb.Append('\r');
                }
                if (changed) Data = sb.ToString();
            }
            catch
            {
                // Книга должна открыться в любом случае
            }
        }



        public static void BookUI_AutoformatPages_Prefix(ref string Title, ref string Text)

        {

            try

            {

                if (!Initialized || !IsEnabled) return;



                if (!string.IsNullOrEmpty(Title))

                {

                    string translatedTitle = TranslateBookTitle(Title);

                    if (!string.IsNullOrEmpty(translatedTitle)) Title = translatedTitle;

                }



                if (string.IsNullOrEmpty(Text)) return;



                bool hasCyr, hasEng;

                ScanAlpha(Text, out hasCyr, out hasEng);

                if (hasCyr && !hasEng) return;



                // 1. Целая страница одним ключом. Статичные книги Books.xml лежат в словаре

                //    именно так — целиком, вместе с \n между абзацами. Для текста длиннее

                //    OversizeThreshold это ровно тот путь, который Translate() и так проверяет

                //    первым (точное совпадение), то есть стоит один поиск в хеше.

                // 1. Точный ключ без разметки: книга может прийти с &C-кодами,
                //    а словарь хранит её с {{C|...}} — точный поиск не совпадёт.
                string plainText;
                if (TryTranslateMarkupless(Text, out plainText))
                {
                    Text = plainText;
                    return;
                }

                // 2. Целая страница одним ключом.
                string whole = Translate(Text);

                if (!string.IsNullOrEmpty(whole) && whole != Text)

                {

                    bool whCyr, whEng;

                    ScanAlpha(whole, out whCyr, out whEng);

                    if (whCyr && !whEng)

                    {

                        Text = whole;

                        return;

                    }

                }

                // 3. Страница рецепта: несколько эффектов в одной строке.
                string effects = TranslateEffectSentences(Text);
                if (effects != Text)
                {
                    Text = effects;
                    return;
                }



                // 2. Процедурно сгенерированная книга: целого ключа нет и быть не может —

                //    текст собирается на лету (включая кулинарные рецепты Cookbook). Переводим по абзацам.

                if (Text.Length > BookParagraphFallbackLimit) return;



                string[] parts = Text.Split('\n');

                var sb = new StringBuilder(Text.Length + Text.Length / 3);

                bool changed = false;

                for (int i = 0; i < parts.Length; i++)

                {

                    if (i > 0) sb.Append('\n');



                    string part = parts[i];

                    // На CRLF-тексте split('\n') оставляет '\r' в хвосте: он не должен

                    // попасть в ключ словаря, но обязан вернуться в результат.

                    bool hadCr = part.Length > 0 && part[part.Length - 1] == '\r';

                    if (hadCr) part = part.Substring(0, part.Length - 1);



                    if (part.Trim().Length == 0)

                    {

                        sb.Append(part);

                        if (hadCr) sb.Append('\r');

                        continue;

                    }



                    string translatedPart = Translate(part);
                    if (string.IsNullOrEmpty(translatedPart)) translatedPart = part;

                    if (translatedPart != part)
                    {
                        changed = true;
                        sb.Append(translatedPart);
                    }
                    else
                    {
                        sb.Append(part);
                    }
                    if (hadCr) sb.Append('\r');
                }
                if (changed) Text = sb.ToString();
                translationCache[Text] = Text;

            }

            catch

            {

                // Книга должна открыться в любом случае — даже непереведённой.

            }

        }



        private static MethodInfo _clipTextMethod = null;
        private static bool _clipTextMethodSearched = false;

        public static string SafeClipText(string text, int width, bool keepNewlines = true)
        {
            if (string.IsNullOrEmpty(text)) return text;
            try
            {
                if (!_clipTextMethodSearched)
                {
                    _clipTextMethodSearched = true;
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try
                        {
                            var t = asm.GetType("XRL.UI.StringFormat");
                            if (t != null)
                            {
                                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                                {
                                    if (m.Name == "ClipText")
                                    {
                                        var ps = m.GetParameters();
                                        if (ps.Length >= 3 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(int) && ps[2].ParameterType == typeof(bool))
                                        {
                                            _clipTextMethod = m;
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                        catch { }
                        if (_clipTextMethod != null) break;
                    }
                }

                if (_clipTextMethod != null)
                {
                    var ps = _clipTextMethod.GetParameters();
                    if (ps.Length == 3)
                    {
                        return (string)_clipTextMethod.Invoke(null, new object[] { text, width, keepNewlines });
                    }
                    if (ps.Length == 5)
                    {
                        return (string)_clipTextMethod.Invoke(null, new object[] { text, width, keepNewlines, true, false });
                    }
                }
            }
            catch { }
            return text;
        }

        private static PropertyInfo _gameManagerInstanceProp = null;
        private static PropertyInfo _gameManagerCurrentViewProp = null;
        private static bool _gameManagerSearched = false;

        private static bool IsBookViewActive()
        {
            try
            {
                if (!_gameManagerSearched)
                {
                    _gameManagerSearched = true;
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try
                        {
                            var gmType = asm.GetType("GameManager") ?? asm.GetType("XRL.Core.GameManager");
                            if (gmType != null)
                            {
                                var instProp = gmType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                                var curViewProp = gmType.GetProperty("CurrentView", BindingFlags.Public | BindingFlags.Instance);
                                if (instProp != null && curViewProp != null)
                                {
                                    _gameManagerInstanceProp = instProp;
                                    _gameManagerCurrentViewProp = curViewProp;
                                    break;
                                }
                            }
                        }
                        catch { }
                    }
                }

                if (_gameManagerInstanceProp != null && _gameManagerCurrentViewProp != null)
                {
                    var instance = _gameManagerInstanceProp.GetValue(null, null);
                    if (instance != null)
                    {
                        var view = _gameManagerCurrentViewProp.GetValue(instance, null) as string;
                        if (view == "Book") return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool NeedsBookLineWrap(string s, int maxLen = 74)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return false;
            int currentLineLen = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\n')
                {
                    currentLineLen = 0;
                }
                else if (c == '&' || c == '^')
                {
                    if (i + 1 < s.Length && s[i + 1] != c) i++;
                }
                else if (c == '{' && i + 1 < s.Length && s[i + 1] == '{')
                {
                    int close = s.IndexOf("}}", i, StringComparison.Ordinal);
                    if (close > i)
                    {
                        int pipe = s.IndexOf('|', i);
                        if (pipe > i && pipe < close)
                        {
                            i = pipe;
                        }
                    }
                }
                else
                {
                    currentLineLen++;
                    if (currentLineLen > maxLen) return true;
                }
            }
            return false;
        }



        public static void PatchScreenBufferDynamic()

        {

            try

            {

                System.Type t = typeof(ConsoleLib.Console.ScreenBuffer);

                if (AnotherInstallAlreadyPatched("com.russianlocalization.screenbuffer.dynamic", "PatchScreenBufferDynamic")) return;

                

                var harmony = new Harmony("com.russianlocalization.screenbuffer.dynamic");

                int patched = 0;



                var prefixMethod = typeof(TranslationEngine).GetMethod("ScreenBuffer_Generic_Prefix",

                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);



                var methods = t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance);

                

                // Сбор отладочной информации о всех методах ScreenBuffer

                // FIX B3 (2026-07-20): диагностический дамп — только при флаге DebugFileLogging

                if (DebugFileLogging)

                {

                    try

                    {

                        string logPath = Path.Combine(GetModPath(), "screenbuffer_methods.txt");

                        List<string> methodLogs = new List<string>();

                        foreach (var m in methods)

                        {

                            if (m == null) continue;

                            var pars = m.GetParameters();

                            List<string> parNames = new List<string>();

                            foreach (var p in pars) parNames.Add(p.ParameterType.ToString() + " " + p.Name);

                            methodLogs.Add(m.ReturnType.ToString() + " " + m.Name + "(" + string.Join(", ", parNames) + ")");

                        }

                        File.WriteAllLines(logPath, methodLogs.ToArray(), Encoding.UTF8);

                    }

                    catch { }

                }



                // Диагностика классов UI для поиска экрана осмотра

                // FIX B3 (2026-07-20): диагностический дамп — только при флаге DebugFileLogging

                if (DebugFileLogging)

                {

                    try

                    {

                        string logPath = Path.Combine(GetModPath(), "show_method_check.txt");

                        List<string> lines = new List<string>();

                        foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())

                        {

                            string asmName = asm.FullName;

                            if (!asmName.Contains("Assembly-CSharp") && !asmName.Contains("XRL") && !asmName.Contains("Qud") && !asmName.Contains("ConsoleLib")) continue;

                            foreach (var type in asm.GetTypes())

                            {

                                try

                                {

                                    foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))

                                    {

                                        if (method.Name == "Show")

                                        {

                                            var pars = method.GetParameters();

                                            if (pars.Length >= 4 && pars[0].ParameterType == typeof(string))

                                            {

                                                List<string> pTypes = new List<string>();

                                                foreach (var p in pars) pTypes.Add(p.ParameterType.FullName);

                                                lines.Add("Type: " + type.FullName + " -> Show(" + string.Join(", ", pTypes.ToArray()) + ")");

                                            }

                                        }

                                    }

                                }

                                catch {}

                            }

                        }

                        File.WriteAllLines(logPath, lines.ToArray(), Encoding.UTF8);

                    }

                    catch (Exception ex)

                    {

                        File.WriteAllText(Path.Combine(GetModPath(), "show_method_check.txt"), "Error: " + ex.ToString(), Encoding.UTF8);

                    }

                }



                foreach (var m in methods)

                {

                    if (m == null) continue;

                    if (m.IsGenericMethodDefinition) continue;

                    if (!m.Name.StartsWith("Write")) continue;



                    var parameters = m.GetParameters();

                    bool hasStringParam = false;

                    foreach (var p in parameters)

                    {

                        if (p.ParameterType == typeof(string) || 

                            p.ParameterType == typeof(string).MakeByRefType() ||

                            p.ParameterType == typeof(string[]) ||

                            p.ParameterType == typeof(System.Text.StringBuilder))

                        {

                            hasStringParam = true; break;

                        }

                    }

                    if (!hasStringParam) continue;



                    var existing = Harmony.GetPatchInfo(m);

                    if (existing != null && existing.Prefixes != null && existing.Prefixes.Count > 0) continue;



                    try

                    {

                        harmony.Patch(m, prefix: new HarmonyMethod(prefixMethod));

                        patched++;

                    }

                    catch (Exception exPatch)

                    {

                        UnityEngine.Debug.LogWarning("[RussianLocalization] Failed to patch ScreenBuffer." + m.Name + ": " + exPatch.Message);

                    }

                }

                UnityEngine.Debug.Log("[RussianLocalization] Patched ScreenBuffer dynamically, methods patched = " + patched + ".");



                // Диагностика классов UI для поиска экрана осмотра

                // FIX B3 (2026-07-20): диагностический дамп — только при флаге DebugFileLogging

                if (DebugFileLogging)

                {

                    try

                    {

                        string logPath = Path.Combine(GetModPath(), "lambda_calls.txt");

                        var tPopup = System.Type.GetType("XRL.UI.Popup, Assembly-CSharp") ??

                                     System.Type.GetType("XRL.UI.Popup");

                        if (tPopup != null)

                        {

                            var tDisplay = tPopup.GetNestedType("<>c__DisplayClass36_0", BindingFlags.Public | BindingFlags.NonPublic);

                            if (tDisplay != null)

                            {

                                var method = tDisplay.GetMethod("<NewPopupMessageAsync>b__0", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                                if (method != null)

                                {

                                    List<string> lines = new List<string>();

                                    lines.Add("Instructions for <>c__DisplayClass36_0.<NewPopupMessageAsync>b__0:");

                                    var instructions = HarmonyLib.PatchProcessor.GetOriginalInstructions(method);

                                    foreach (var inst in instructions)

                                    {

                                        if (inst.opcode == System.Reflection.Emit.OpCodes.Call || inst.opcode == System.Reflection.Emit.OpCodes.Callvirt)

                                        {

                                            lines.Add("  Call: " + inst.operand?.ToString());

                                        }

                                    }

                                    File.WriteAllLines(logPath, lines.ToArray(), Encoding.UTF8);

                                }

                                else

                                {

                                    File.WriteAllText(logPath, "Method <NewPopupMessageAsync>b__0 NOT FOUND", Encoding.UTF8);

                                }

                            }

                            else

                            {

                                File.WriteAllText(logPath, "Nested display class NOT FOUND", Encoding.UTF8);

                            }

                        }

                    }

                    catch (Exception ex)

                    {

                        File.WriteAllText(Path.Combine(GetModPath(), "lambda_calls.txt"), "Error: " + ex.ToString(), Encoding.UTF8);

                    }

                }

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] PatchScreenBufferDynamic error: " + ex.ToString());

            }

        }



        public static void ScreenBuffer_Generic_Prefix(System.Reflection.MethodBase __originalMethod, object[] __args)

        {

            try

            {

                if (!Initialized || !IsEnabled) return;

                if (__args == null || __args.Length == 0) return;

                if (__originalMethod == null) return;



                var parameters = __originalMethod.GetParameters();

                for (int i = 0; i < parameters.Length && i < __args.Length; i++)

                {

                    if (parameters[i].ParameterType == typeof(string) || parameters[i].ParameterType == typeof(string).MakeByRefType())

                    {

                        string s = __args[i] as string;

                        if (string.IsNullOrEmpty(s)) continue;



                        // FIX B3 (2026-07-20): дебаг-запись в screenbuffer_text_debug.txt — только при флаге

                        if (DebugFileLogging && (s.Contains("Perfect") || s.Contains("flaming") || s.Contains("features") || s.Contains("bite")))

                        {

                            try

                            {

                                File.AppendAllText(Path.Combine(CachedModPath, "screenbuffer_text_debug.txt"),

                                    "Method: " + __originalMethod.Name + " (string) | Arg: '" + s + "'\n", Encoding.UTF8);

                            }

                            catch {}

                        }



                        if (ContainsCyrillic(s))

                        {

                            __args[i] = Transliterate(s);

                            continue;

                        }



                        string trans = Translate(s);

                        if (!string.IsNullOrEmpty(trans) && trans != s)

                        {

                            string transliterated = Transliterate(trans);

                            __args[i] = transliterated;

                        }

                    }

                    else if (parameters[i].ParameterType == typeof(string[]))

                    {

                        string[] arr = __args[i] as string[];

                        if (arr == null || arr.Length == 0) continue;



                        for (int j = 0; j < arr.Length; j++)

                        {

                            string s = arr[j];

                            if (string.IsNullOrEmpty(s)) continue;



                            // FIX B3 (2026-07-20): дебаг-запись в screenbuffer_text_debug.txt — только при флаге

                            if (DebugFileLogging && (s.Contains("Perfect") || s.Contains("flaming") || s.Contains("features") || s.Contains("bite")))

                            {

                                try

                                {

                                    File.AppendAllText(Path.Combine(CachedModPath, "screenbuffer_text_debug.txt"),

                                        "Method: " + __originalMethod.Name + " (string[]) | Arg[" + j + "]: '" + s + "'\n", Encoding.UTF8);

                                }

                                catch {}

                            }



                            if (ContainsCyrillic(s))

                            {

                                arr[j] = Transliterate(s);

                                continue;

                            }



                            string tr = Translate(s);

                            if (!string.IsNullOrEmpty(tr) && tr != s)

                            {

                                arr[j] = Transliterate(tr);

                            }

                        }

                    }

                    else if (parameters[i].ParameterType == typeof(System.Text.StringBuilder))

                    {

                        System.Text.StringBuilder sbArg = __args[i] as System.Text.StringBuilder;

                        if (sbArg == null || sbArg.Length == 0) continue;



                        string s = sbArg.ToString();

                        if (string.IsNullOrEmpty(s)) continue;



                        // FIX B3 (2026-07-20): дебаг-запись в screenbuffer_text_debug.txt — только при флаге

                        if (DebugFileLogging && (s.Contains("Perfect") || s.Contains("flaming") || s.Contains("features") || s.Contains("bite")))

                        {

                            try

                            {

                                File.AppendAllText(Path.Combine(CachedModPath, "screenbuffer_text_debug.txt"),

                                    "Method: " + __originalMethod.Name + " (StringBuilder) | Arg: '" + s + "'\n", Encoding.UTF8);

                            }

                            catch {}

                        }



                        if (ContainsCyrillic(s))

                        {

                            string transliterated = Transliterate(s);

                            sbArg.Clear();

                            sbArg.Append(transliterated);

                            continue;

                        }



                        string tr = Translate(s);

                        if (!string.IsNullOrEmpty(tr) && tr != s)

                        {

                            string transliterated = Transliterate(tr);

                            sbArg.Clear();

                            sbArg.Append(transliterated);

                        }

                    }

                }

            }

            catch { }

        }



        // Универсальный prefix: переводит все string-параметры Popup-методов.

        // __originalMethod — MethodInfo текущего метода (магическое имя Harmony 2.x).

        // __args — массив всех аргументов; модификация __args[i] меняет то, что получит оригинал.

        
        public static void PatchHotkeys()
        {
            try
            {
                if (AnotherInstallAlreadyPatched("com.russianlocalization.hotkeys", "PatchHotkeys")) return;

                var harmony = new HarmonyLib.Harmony("com.russianlocalization.hotkeys");
                int patched = 0;

                // 1. ControlManager.getCommandInputDescription & getCommandInputFormatted
                System.Type tControlManager = null;
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { tControlManager = asm.GetType("ControlManager"); } catch { }
                    if (tControlManager != null) break;
                }

                if (tControlManager != null)
                {
                    var postDesc = new HarmonyLib.HarmonyMethod(typeof(KeyboardLayoutNormalizer), nameof(KeyboardLayoutNormalizer.Postfix_NormalizeResult));

                    var methodsDesc = tControlManager.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    foreach (var m in methodsDesc)
                    {
                        if (m.Name == "getCommandInputDescription" || m.Name == "getCommandInputFormatted")
                        {
                            try
                            {
                                harmony.Patch(m, postfix: postDesc);
                                patched++;
                            }
                            catch (System.Exception exM)
                            {
                                LogError("[RussianLocalization] Failed to patch ControlManager." + m.Name + ": " + exM);
                            }
                        }
                    }
                }
                else
                {
                    LogError("[RussianLocalization] ControlManager type not found.");
                }

                // 2. Qud.UI.HelpRow.setData
                System.Type tHelpRow = null;
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { tHelpRow = asm.GetType("Qud.UI.HelpRow"); } catch { }
                    if (tHelpRow != null) break;
                }

                if (tHelpRow != null)
                {
                    var mSetData = tHelpRow.GetMethod("setData", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (mSetData != null)
                    {
                        var postHelpRow = new HarmonyLib.HarmonyMethod(typeof(KeyboardLayoutNormalizer), nameof(KeyboardLayoutNormalizer.Postfix_HelpRow_setData));
                        try
                        {
                            harmony.Patch(mSetData, postfix: postHelpRow);
                            patched++;
                        }
                        catch (System.Exception exH)
                        {
                            LogError("[RussianLocalization] Failed to patch HelpRow.setData: " + exH);
                        }
                    }
                }

                LogInfo("[RussianLocalization] PatchHotkeys initialized (" + patched + " methods hooked).");
            }
            catch (System.Exception ex)
            {
                LogError("[RussianLocalization] PatchHotkeys fatal error: " + ex);
            }
        }

        public static class KeyboardLayoutNormalizer
        {
            private static readonly Dictionary<char, char> RuToEnKeyMap = new Dictionary<char, char>
            {
                {'й', 'q'}, {'Й', 'Q'},
                {'ц', 'w'}, {'Ц', 'W'},
                {'у', 'e'}, {'У', 'E'},
                {'к', 'r'}, {'К', 'R'},
                {'е', 't'}, {'Е', 'T'},
                {'н', 'y'}, {'Н', 'Y'},
                {'г', 'u'}, {'Г', 'U'},
                {'ш', 'i'}, {'Ш', 'I'},
                {'щ', 'o'}, {'Щ', 'O'},
                {'з', 'p'}, {'З', 'P'},
                {'х', '['}, {'Х', '['},
                {'ъ', ']'}, {'Ъ', ']'},
                {'ф', 'a'}, {'Ф', 'A'},
                {'ы', 's'}, {'Ы', 'S'},
                {'в', 'd'}, {'В', 'D'},
                {'а', 'f'}, {'А', 'F'},
                {'п', 'g'}, {'П', 'G'},
                {'р', 'h'}, {'Р', 'H'},
                {'о', 'j'}, {'О', 'J'},
                {'л', 'k'}, {'Л', 'K'},
                {'д', 'l'}, {'Д', 'L'},
                {'ж', ';'}, {'Ж', ';'},
                {'э', '\''}, {'Э', '\''},
                {'я', 'z'}, {'Я', 'Z'},
                {'ч', 'x'}, {'Ч', 'X'},
                {'с', 'c'}, {'С', 'C'},
                {'м', 'v'}, {'М', 'V'},
                {'и', 'b'}, {'И', 'B'},
                {'т', 'n'}, {'Т', 'N'},
                {'ь', 'm'}, {'Ь', 'M'},
                {'б', ','}, {'Б', '<'},
                {'ю', '.'}, {'Ю', '>'},
                {'ё', '`'}, {'Ё', '~'}
            };

            public static string NormalizeKeyCombo(string keyStr)
            {
                if (string.IsNullOrEmpty(keyStr)) return keyStr;

                bool hasCyrillic = false;
                for (int i = 0; i < keyStr.Length; i++)
                {
                    char c = keyStr[i];
                    if ((c >= 'а' && c <= 'я') || (c >= 'А' && c <= 'Я') || c == 'ё' || c == 'Ё')
                    {
                        hasCyrillic = true;
                        break;
                    }
                }
                if (!hasCyrillic) return keyStr;

                if (keyStr.Length == 1 && RuToEnKeyMap.TryGetValue(keyStr[0], out char enKey))
                {
                    return enKey.ToString();
                }

                if (keyStr.Contains("+"))
                {
                    string[] parts = keyStr.Split('+');
                    bool modified = false;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string p = parts[i];
                        if (p.Length == 1 && RuToEnKeyMap.TryGetValue(p[0], out char mapped))
                        {
                            parts[i] = mapped.ToString();
                            modified = true;
                        }
                    }
                    if (modified)
                    {
                        return string.Join("+", parts);
                    }
                }

                return keyStr;
            }

            private static readonly System.Text.RegularExpressions.Regex HotkeyTagRegex = new System.Text.RegularExpressions.Regex(@"\{\{hotkey\|(?<key>[^}]+)\}\}", System.Text.RegularExpressions.RegexOptions.Compiled);
            private static readonly System.Text.RegularExpressions.Regex PressKeyRegex = new System.Text.RegularExpressions.Regex(@"(?<=(?:Нажмите|Press)\s+)([А-Яа-яЁё])(?=[,\s\.\?!])", System.Text.RegularExpressions.RegexOptions.Compiled);
            private static readonly System.Text.RegularExpressions.Regex PressKeyComboRegex = new System.Text.RegularExpressions.Regex(@"(?<=(?:Нажмите|Press)\s+)((?:(?:Ctrl|Alt|Shift|\ue816)\+)+[А-Яа-яЁё])(?=[,\s\.\?!])", System.Text.RegularExpressions.RegexOptions.Compiled);

            public static string NormalizeHotkeys(string text)
            {
                if (string.IsNullOrEmpty(text)) return text;

                bool hasCyrillic = false;
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if ((c >= 'а' && c <= 'я') || (c >= 'А' && c <= 'Я') || c == 'ё' || c == 'Ё')
                    {
                        hasCyrillic = true;
                        break;
                    }
                }
                if (!hasCyrillic) return text;

                if (text.Contains("{{hotkey|"))
                {
                    text = HotkeyTagRegex.Replace(text, m =>
                    {
                        string inner = m.Groups["key"].Value;
                        return "{{hotkey|" + NormalizeHotkeys(inner) + "}}";
                    });
                }

                if (text.Contains("Нажмите ") || text.Contains("Press "))
                {
                    text = PressKeyComboRegex.Replace(text, m => NormalizeKeyCombo(m.Value));
                    text = PressKeyRegex.Replace(text, m =>
                    {
                        char c = m.Value[0];
                        if (RuToEnKeyMap.TryGetValue(c, out char en))
                            return en.ToString();
                        return m.Value;
                    });
                }

                if (text.Contains(" or ") || text.Contains("{{y|or}}"))
                {
                    string delimiter = text.Contains("{{y|or}}") ? "{{y|or}}" : " or ";
                    string[] parts = text.Split(new[] { delimiter }, StringSplitOptions.None);
                    bool modified = false;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string orig = parts[i];
                        string trimmed = orig.Trim();
                        string norm = NormalizeKeyCombo(trimmed);
                        if (norm != trimmed)
                        {
                            parts[i] = orig.Replace(trimmed, norm);
                            modified = true;
                        }
                    }
                    if (modified)
                    {
                        return string.Join(delimiter, parts);
                    }
                }

                if (text.Contains(","))
                {
                    string[] parts = text.Split(',');
                    bool modified = false;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string orig = parts[i];
                        string trimmed = orig.Trim();
                        string norm = NormalizeKeyCombo(trimmed);
                        if (norm != trimmed)
                        {
                            parts[i] = orig.Replace(trimmed, norm);
                            modified = true;
                        }
                    }
                    if (modified)
                    {
                        return string.Join(",", parts);
                    }
                }

                return NormalizeKeyCombo(text);
            }

            public static void Postfix_NormalizeResult(ref string __result)
            {
                if (string.IsNullOrEmpty(__result)) return;
                try
                {
                    __result = NormalizeHotkeys(__result);
                }
                catch { }
            }

            public static void Postfix_HelpRow_setData(object __instance)
            {
                if (__instance == null) return;
                try
                {
                    var helpRow = __instance as Qud.UI.HelpRow;
                    if (helpRow != null && helpRow.description != null && !string.IsNullOrEmpty(helpRow.description.text))
                    {
                        string orig = helpRow.description.text;
                        string norm = NormalizeHotkeys(orig);
                        if (norm != orig)
                        {
                            helpRow.description.text = norm;
                            helpRow.description.Apply();
                        }
                    }
                }
                catch { }
            }
        }


        // Ownership confirmations arrive after the game has resolved both objects.
        // A book title can already be Russian while the warning itself is English.
        private static bool TryTranslateOwnershipWarning(string source, out string translated)
        {
            translated = source;
            const string opening = "You don't own ";
            const string divider = ". Are you sure you want to take ";
            if (string.IsNullOrEmpty(source) || source.Length > 1000
                || !source.StartsWith(opening, StringComparison.OrdinalIgnoreCase)
                || !source.EndsWith("?", StringComparison.Ordinal)) return false;
            int split = source.IndexOf(divider, opening.Length, StringComparison.OrdinalIgnoreCase);
            if (split <= opening.Length) return false;
            string container = source.Substring(opening.Length, split - opening.Length).Trim();
            string item = source.Substring(split + divider.Length, source.Length - split - divider.Length - 1).Trim();
            if (container.Length == 0 || item.Length == 0 || container.Contains("\n") || item.Contains("\n")) return false;
            foreach (string article in new[] { "this ", "that ", "the " })
                if (container.StartsWith(article, StringComparison.OrdinalIgnoreCase))
                {
                    container = container.Substring(article.Length);
                    break;
                }
            // Keep procedural titles and any valid placeholders, but translate the containing object's name.
            if (!container.StartsWith("=", StringComparison.Ordinal)) container = Translate(container);
            if (!item.StartsWith("=", StringComparison.Ordinal) && !ContainsCyrillic(item)) item = Translate(item);
            translated = "Это не ваше: " + container + ". Всё равно взять " + item + "?";
            return true;
        }

        public static void Popup_Generic_Prefix(System.Reflection.MethodBase __originalMethod, object[] __args)

        {

            try

            {

                if (!Initialized || !IsEnabled) return;

                if (__args == null || __args.Length == 0) return;

                if (__originalMethod == null) return;



                var parameters = __originalMethod.GetParameters();

                System.Collections.Generic.IReadOnlyList<char> hotkeysList = null;
                for (int k = 0; k < parameters.Length && k < __args.Length; k++)
                {
                    if (parameters[k].Name == "Hotkeys" && __args[k] != null)
                    {
                        hotkeysList = __args[k] as System.Collections.Generic.IReadOnlyList<char>;
                        if (hotkeysList == null && __args[k] is char[] charArr)
                            hotkeysList = charArr;
                        break;
                    }
                }

                for (int i = 0; i < parameters.Length && i < __args.Length; i++)
                {
                    // FIX B2 (2026-07-20): служебные параметры — ключи логики игры
                    // (Commands/Hotkeys/CommandLine) не переводим: игра сравнивает их
                    // как внутренние ID. Переводятся только отображаемые тексты.
                    string pName = parameters[i].Name;
                    if (!string.IsNullOrEmpty(pName) && PopupServiceParamNames.Contains(pName)) continue;

                    if (parameters[i].ParameterType == typeof(string))
                    {
                        string s = __args[i] as string;
                        if (string.IsNullOrEmpty(s)) continue;

                        // FIX B3 (2026-07-20): дебаг-запись в popup_args_debug.txt — только при флаге
                        if (DebugFileLogging)
                        {
                            try
                            {
                                File.AppendAllText(Path.Combine(CachedModPath, "popup_args_debug.txt"),
                                    "Method: " + __originalMethod.Name + " | Arg: '" + s + "'\n", Encoding.UTF8);
                            }
                            catch {}
                        }

                        if (TryTranslateOwnershipWarning(s, out string ownership)) { __args[i] = ownership; continue; }
                        if (ContainsCyrillic(s)) continue;
                        string tr = Translate(s);
                        if (!string.IsNullOrEmpty(tr) && tr != s)
                            __args[i] = tr;
                    }
                    else if (parameters[i].ParameterType == typeof(System.Collections.Generic.IReadOnlyList<string>))
                    {
                        var list = __args[i] as System.Collections.Generic.IReadOnlyList<string>;
                        if (list == null || list.Count == 0) continue;
                        var newList = new System.Collections.Generic.List<string>(list.Count);
                        bool changed = false;

                        for (int j = 0; j < list.Count; j++)
                        {
                            string s = list[j];
                            char hotkey = (hotkeysList != null && j < hotkeysList.Count) ? hotkeysList[j] : '\0';

                            if (string.IsNullOrEmpty(s))
                            {
                                newList.Add(s);
                                continue;
                            }

                            if (ContainsCyrillic(s))
                            {
                                if (s.Contains("{{hotkey|")) s = CleanHotkeyWrappers(s);
                                string highlighted = (hotkey != '\0' && hotkey != ' ') ? HighlightHotkeyLetter(s, hotkey) : s;
                                if (highlighted != s) changed = true;
                                newList.Add(highlighted);
                                continue;
                            }

                            string cleanS = s.Contains("{{hotkey|") ? CleanHotkeyWrappers(s) : s;
                            string tr = Translate(cleanS);
                            if (string.IsNullOrEmpty(tr) || tr == cleanS)
                            {
                                tr = Translate(s);
                                if (tr.Contains("{{hotkey|")) tr = CleanHotkeyWrappers(tr);
                            }

                            if (!string.IsNullOrEmpty(tr) && tr != cleanS)
                            {
                                if (hotkey != '\0' && hotkey != ' ')
                                    tr = HighlightHotkeyLetter(tr, hotkey);
                                newList.Add(tr);
                                changed = true;
                            }
                            else
                            {
                                string opt = (hotkey != '\0' && hotkey != ' ') ? HighlightHotkeyLetter(cleanS, hotkey) : cleanS;
                                if (opt != s) changed = true;
                                newList.Add(opt);
                            }
                        }

                        if (changed)
                            __args[i] = newList.AsReadOnly();
                    }
                    else if (parameters[i].ParameterType == typeof(System.Collections.Generic.List<string>))
                    {
                        var list = __args[i] as System.Collections.Generic.List<string>;
                        if (list == null || list.Count == 0) continue;

                        for (int j = 0; j < list.Count; j++)
                        {
                            string s = list[j];
                            char hotkey = (hotkeysList != null && j < hotkeysList.Count) ? hotkeysList[j] : '\0';
                            if (string.IsNullOrEmpty(s)) continue;

                            if (ContainsCyrillic(s))
                            {
                                if (s.Contains("{{hotkey|")) s = CleanHotkeyWrappers(s);
                                if (hotkey != '\0' && hotkey != ' ')
                                    list[j] = HighlightHotkeyLetter(s, hotkey);
                                else
                                    list[j] = s;
                                continue;
                            }

                            string cleanS = s.Contains("{{hotkey|") ? CleanHotkeyWrappers(s) : s;
                            string tr = Translate(cleanS);
                            if (string.IsNullOrEmpty(tr) || tr == cleanS)
                            {
                                tr = Translate(s);
                                if (tr.Contains("{{hotkey|")) tr = CleanHotkeyWrappers(tr);
                            }

                            if (!string.IsNullOrEmpty(tr) && tr != cleanS)
                            {
                                if (hotkey != '\0' && hotkey != ' ')
                                    tr = HighlightHotkeyLetter(tr, hotkey);
                                list[j] = tr;
                            }
                            else
                            {
                                if (hotkey != '\0' && hotkey != ' ')
                                    list[j] = HighlightHotkeyLetter(cleanS, hotkey);
                                else
                                    list[j] = cleanS;
                            }
                        }
                    }
                    else if (parameters[i].ParameterType == typeof(string[]))
                    {
                        var arr = __args[i] as string[];
                        if (arr == null || arr.Length == 0) continue;

                        for (int j = 0; j < arr.Length; j++)
                        {
                            string s = arr[j];
                            char hotkey = (hotkeysList != null && j < hotkeysList.Count) ? hotkeysList[j] : '\0';
                            if (string.IsNullOrEmpty(s)) continue;

                            if (ContainsCyrillic(s))
                            {
                                if (s.Contains("{{hotkey|")) s = CleanHotkeyWrappers(s);
                                if (hotkey != '\0' && hotkey != ' ')
                                    arr[j] = HighlightHotkeyLetter(s, hotkey);
                                else
                                    arr[j] = s;
                                continue;
                            }

                            string cleanS = s.Contains("{{hotkey|") ? CleanHotkeyWrappers(s) : s;
                            string tr = Translate(cleanS);
                            if (string.IsNullOrEmpty(tr) || tr == cleanS)
                            {
                                tr = Translate(s);
                                if (tr.Contains("{{hotkey|")) tr = CleanHotkeyWrappers(tr);
                            }

                            if (!string.IsNullOrEmpty(tr) && tr != cleanS)
                            {
                                if (hotkey != '\0' && hotkey != ' ')
                                    tr = HighlightHotkeyLetter(tr, hotkey);
                                arr[j] = tr;
                            }
                            else
                            {
                                if (hotkey != '\0' && hotkey != ' ')
                                    arr[j] = HighlightHotkeyLetter(cleanS, hotkey);
                                else
                                    arr[j] = cleanS;
                            }
                        }
                    }
                }

            }

            catch { /* не ломаем popup */ }

        }



        // Postfix: переводит возвращаемую строку (AskString, AskNumber возвращают string).

        // FIX B1 (2026-07-20): __originalMethod добавлен для страховочного фильтра — результат

        // методов из PopupPostfixSkipMethods (ввод пользователя) не переводим ни при каких условиях.

        public static void Popup_Generic_Postfix(ref string __result, System.Reflection.MethodBase __originalMethod)

        {

            try

            {

                if (!Initialized || !IsEnabled) return;

                if (__originalMethod != null && PopupPostfixSkipMethods.Contains(__originalMethod.Name)) return;

                if (string.IsNullOrEmpty(__result)) return;

                if (ContainsCyrillic(__result)) return;

                string tr = Translate(__result);

                if (!string.IsNullOrEmpty(tr) && tr != __result)

                    __result = tr;

            }

            catch { /* не ломаем popup */ }

        }



        // ============================================================

        // ПАТЧ XRL.GameText.VariableReplace — подстановка плейсхолдеров (≥ 2.0.211)

        // 11 перегрузок, 78 вызовов в коде. Все возвращают string.

        // Postfix переводит __result, если в нём остался английский.

        // ============================================================

        public static void PatchGameText()

        {

            try

            {

                System.Type t = null;

                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())

                {

                    try { t = asm.GetType("XRL.GameText"); } catch { }

                    if (t != null) break;

                }

                if (t == null)

                {

                    UnityEngine.Debug.Log("[RussianLocalization] XRL.GameText not found — GameText hook skipped.");

                    return;

                }



                if (AnotherInstallAlreadyPatched("com.russianlocalization.gametext", "PatchGameText")) return;

                

                var harmony = new Harmony("com.russianlocalization.gametext");

                int patched = 0;



                var postfixMethod = typeof(TranslationEngine).GetMethod("GameText_VariableReplace_Postfix",

                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

                var prefixMethod = typeof(TranslationEngine).GetMethod("GameText_VariableReplace_Prefix",

                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

                int prefixed = 0;



                var methods = t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                foreach (var m in methods)

                {

                    if (m == null) continue;

                    if (m.IsGenericMethodDefinition) continue;

                    if (m.Name != "VariableReplace") continue;

                    if (m.ReturnType != typeof(string)) continue;



                    // Пропускаем, если уже есть postfix с нашим ID

                    var existing = Harmony.GetPatchInfo(m);

                    if (existing != null && existing.Postfixes != null)

                    {

                        bool alreadyPatched = false;

                        foreach (var pf in existing.Postfixes)

                        {

                            if (pf != null && pf.owner == "com.russianlocalization.gametext")

                            {

                                alreadyPatched = true; break;

                            }

                        }

                        if (alreadyPatched) continue;

                    }



                    try

                    {

                        // Prefix вешаем только на перегрузки, где первый параметр — именно

                        // `string Message`: Harmony связывает параметры префикса ПО ИМЕНИ, а для

                        // перегрузок с `StringBuilder Message` сигнатура `ref string` не подойдёт

                        // (их оставляем постфиксу — они всё равно проходят через ту же логику).

                        var ps = m.GetParameters();

                        bool stringMessageFirst = ps.Length > 0

                            && ps[0].ParameterType == typeof(string)

                            && ps[0].Name == "Message";



                        harmony.Patch(m,

                            prefix: (stringMessageFirst && prefixMethod != null) ? new HarmonyMethod(prefixMethod) : null,

                            postfix: new HarmonyMethod(postfixMethod));

                        patched++;

                        if (stringMessageFirst && prefixMethod != null) prefixed++;

                    }

                    catch (Exception exPatch)

                    {

                        UnityEngine.Debug.LogWarning("[RussianLocalization] Failed to patch GameText." + m.Name + ": " + exPatch.Message);

                    }

                }



                // Также патчим ReplaceBuilder.Execute() и ReplaceBuilder.ToString()

                // — если код использует ReplaceBuilder напрямую (минуя VariableReplace).

                System.Type rbType = null;

                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())

                {

                    try { rbType = asm.GetType("XRL.World.Text.ReplaceBuilder"); } catch { }

                    if (rbType != null) break;

                }

                if (rbType != null)

                {

                    // Execute() возвращает ReplaceBuilder (this), не string — пропускаем.

                    // ToString() возвращает string — патчим postfix.

                    // ВАЖНО: DeclaredOnly обязателен. Без него, если ReplaceBuilder не

                    // переопределяет ToString(), GetMethod вернёт унаследованный

                    // System.Object.ToString(), и Harmony пропатчит его ГЛОБАЛЬНО —

                    // postfix будет вызываться на каждый ToString() во всём процессе,

                    // включая вызовы внутри самого Translate(), что даёт бесконечную

                    // рекурсию → StackOverflowException (нативный краш без записи в лог).

                    var toString = rbType.GetMethod("ToString",

                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly,

                        null, System.Type.EmptyTypes, null);

                    if (toString != null && toString.DeclaringType == rbType && toString.ReturnType == typeof(string) && postfixMethod != null)

                    {

                        var existing = Harmony.GetPatchInfo(toString);

                        if (existing == null || existing.Postfixes == null || existing.Postfixes.Count == 0)

                        {

                            try

                            {

                                harmony.Patch(toString, postfix: new HarmonyMethod(postfixMethod));

                                patched++;

                            }

                            catch { }

                        }

                    }

                }



                UnityEngine.Debug.Log("[RussianLocalization] Patched XRL.GameText.VariableReplace, methods patched = " + patched +

                    " (из них с prefix-перехватом шаблона = " + prefixed + ").");

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] PatchGameText error: " + ex.ToString());

            }

        }



        // 2026-07-17: PREFIX для GameText.VariableReplace — ЛОВИМ ШАБЛОН ДО ПОДСТАНОВКИ.

        //

        // Зачем. VariableReplace — шаблонизатор игры: берёт "The villagers of =village= demanded…"

        // и подставляет =village=. Раньше мод висел на нём ТОЛЬКО постфиксом, т.е. видел строку

        // уже ПОСЛЕ подстановки — шаблон к этому моменту уничтожен. Из-за этого 10 459 ключей-

        // шаблонов в dictionary.json (с =name=, =pronouns.possessive= и т.д.) не могли совпасть

        // НИКОГДА: замер по логам — из 24 115 строк на входе мода переменные есть лишь в 5 (0%).

        // Мод был вынужден восстанавливать шаблоны регэкспами (pattern_dictionary) — бесконечная

        // погоня за результатами вместо конечного набора шаблонов.

        //

        // Как работает. Prefix подменяет Message на русский шаблон, а подставляет переменные уже

        // сама игра — в русский текст. Postfix при этом ОСТАЁТСЯ и становится этапом падежей:

        //   шаблон "…{{case:=name=|gen|auto|sg}}" -> игра -> "…{{case:Наппир|gen|auto|sg}}"

        //   -> postfix -> Translate -> ApplyMorphMarkers -> "…Наппира"

        //

        // Безопасность. Подменяем ТОЛЬКО из templateDictionary, куда попадают записи с точно

        // совпавшим набором имён переменных (см. BuildTemplateDictionary). Это правка ПОВЕДЕНИЯ

        // игры, а не отображения: битый синтаксис переменных сломал бы подстановку, а не текст.

        public static void GameText_VariableReplace_Prefix(ref string Message)

        {

            try

            {

                if (!Initialized || !IsEnabled) return;

                if (string.IsNullOrEmpty(Message)) return;

                // Быстрый выход: без '=' это не шаблон, а обычная строка — её сделает postfix.

                if (Message.IndexOf('=') < 0) return;

                // This allowlist is separate from the token-preserving general dictionary.
                if (TryTranslateCuratedCreatureDescription(Message, out string creature))
                {
                    Message = creature;
                    return;
                }

                string ru;

                if (templateDictionary.TryGetValue(Message, out ru) && !string.IsNullOrEmpty(ru))

                {

                    Message = ru;

                }

            }

            catch { /* не ломаем GameText */ }

        }



        // Postfix для всех перегрузок GameText.VariableReplace и ReplaceBuilder.ToString().

        // Переводит __result, если в нём остался непереведённый английский.

        /// <summary>
        /// Слово из одних строчных латинских букв (возможно с дефисом/апострофом), без разметки,
        /// цифр и пробелов — типичное значение spice-дерева истории, а не текст для показа.
        /// </summary>
        private static bool IsBareLowerWord(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 2 || s.Length > 40) return false;
            bool hasLetter = false;
            foreach (char c in s)
            {
                if (c >= 'a' && c <= 'z') { hasLetter = true; continue; }
                if (c == '-' || c == '\'') continue;
                return false;
            }
            return hasLetter;
        }

        private static bool LooksLikeBareIdValue(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 60) return false;
            int words = 1;
            foreach (char c in s)
            {
                if (c == '.' || c == ',' || c == '!' || c == '?' || c == ':' || c == ';' ||
                    c == '<' || c == '>' || c == '{' || c == '}' || c == '=' || c == '&' ||
                    c == '\n' || c == '\r' || c == '"' || c == '\'')
                    return false;
                if (c == ' ') words++;
            }
            return words <= 4;
        }

        public static void GameText_VariableReplace_Postfix(ref string __result)

        {

            try

            {

                if (!Initialized || !IsEnabled) return;

                if (string.IsNullOrEmpty(__result)) return;

                // 2026-12-11: значения spice-дерева (id-ключи: wealth, 2D-grid,
                // collapsed government) переводить нельзя — игра использует их как
                // КЛЮЧИ узлов. Отличаем по форме: короткая строка без пунктуации,
                // разметки и переводов строк, до 4 слов.
                if (LooksLikeBareIdValue(__result)) return;
                if (IsBareLowerWord(__result)) return;

                // Быстрый пропуск: если уже есть кириллица и нет английского — переведено.

                if (ContainsCyrillic(__result))

                {

                    bool hasCyr, hasEng;

                    ScanAlpha(__result, out hasCyr, out hasEng);

                    if (hasCyr && !hasEng) return;

                }

                string tr = Translate(__result);

                if (!string.IsNullOrEmpty(tr) && tr != __result)

                    __result = tr;

            }

            catch { /* не ломаем GameText */ }

        }



        // 2026-07-06 (v13 — НАЙДЕН РЕАЛЬНЫЙ ВИНОВНИК): бисекция по одному хуку (PatchPopup,

        // PatchQudTranslator, PatchUITextSkin, PatchGameText) показала, что краш в торговле

        // воспроизводится ТОЛЬКО когда включён PatchUITextSkin — единственный из четырёх хуков,

        // чьи префиксы вызывали тяжёлый TranslationEngine.Translate() БЕЗ какой-либо защиты от

        // глубины стека (в отличие от Description_Patches/ScreenBuffer_Patch/TMP-группы, где такая

        // защита уже была добавлена ранее). UITextSkin.SetText — самый "горячий" путь перевода

        // Modern UI (вызывается на КАЖДЫЙ текстовый элемент), и при построении большого списка

        // предметов в торговле UI Toolkit строит глубокое дерево элементов рекурсивно — каждый

        // вызов Translate() добавляет стек поверх и без того глубокого стека движка. Дело не в

        // рекурсии САМОГО патча (guard с [ThreadStatic] тут не поможет и не нужен), а в суммарной

        // глубине стека к моменту вызова — поэтому используем RuntimeHelpers.EnsureSufficientExecutionStack(),

        // которая кидает ПЕРЕХВАТЫВАЕМОЕ исключение заранее, пока стек ещё не переполнен целиком

        // (в отличие от жёсткого access violation, который ловить/логировать невозможно).

        // 2026-07-06 (v14 — ДИАГНОСТИКА): фикс EnsureSufficientExecutionStack НЕ помог, краш

        // идентичен побайтово (те же смещения в gameoverlayrenderer64.dll/mono/UnityPlayer каждый

        // раз) — это не похоже на переполнение стека (которое давало бы разброс по глубине).

        // Тестируем радикальную гипотезу: сам факт патчинга Harmony-трамплином UITextSkin.SetText

        // (независимо от того, что делает наш код внутри) меняет тайминг вызова и задевает гонку

        // в потоке рендера Unity (kGfxThreadingModeThreaded) или в хуке Steam-оверлея. Временно

        // делаем тело патча ПОЛНОСТЬЮ пустым (return сразу, без Translate/рефлексии) — если краш

        // всё равно происходит, виноват сам факт патчинга метода, а не наша логика внутри.

        // 2026-07-06 (v15): пустое тело ОБОИХ методов — краша НЕТ. Значит дело в логике, не в

        // самом факте патчинга. Разделяем на два отдельных флага: включаем логику только в

        // SetText_Prefix (самый частый путь — вызывается на каждый текстовый элемент), оставляя

        // SetTheText_Prefix (редкий фолбэк через рефлексию) пустым, чтобы понять, кто из двух виноват.

        public const bool DIAG_NOOP_SETTEXT_BODY = false;

        public const bool DIAG_NOOP_SETTHETEXT_BODY = false;

        // 2026-07-06 (v16): SetText_Prefix с полной логикой (EnsureSufficientExecutionStack +

        // Translate) — краш ВОСПРОИЗВЁЛСЯ (тот же offset). SetTheText_Prefix пустой, значит виноват

        // либо EnsureSufficientExecutionStack, либо сам Translate(). Другие хуки (GameText,

        // QudTranslator) тоже зовут Translate() и не крашились — значит либо дело именно в

        // Translate()'s поведении с ТЕКСТОМ ИЗ ТОРГОВЛИ конкретно (не общее свойство функции), либо

        // в том, что тяжёлая обработка внутри PREFIX (до вызова оригинального SetText) удерживает

        // что-то (лок/синхронизацию с потоком рендера) дольше обычного. Тестируем самый дешёвый

        // возможный путь — только проверка стека + быстрая ContainsCyrillicInternal, БЕЗ Translate().

        public const bool DIAG_SKIP_TRANSLATE_CALL = false;

        // 2026-07-06 (v17): DIAG_SKIP_TRANSLATE_CALL=true — краша НЕТ. Подтверждено: виноват именно

        // вызов Translate(), не сам факт патчинга SetText. Пользователь указал, что краша не было

        // до апдейта 1.0.5 (build 211.45), где патчноут явно упоминает переделку Modern UI

        // ("Fixed a bug that caused the Modern UI option not to be shown"). Гипотеза: в новой версии

        // UITextSkin.SetText может вызываться НЕ ТОЛЬКО из главного потока Unity (например, из

        // воркера построения дерева UI Toolkit), и наш тяжёлый Translate() внутри Harmony-префикса

        // становится небезопасным именно в этом контексте (не в главном потоке). Логируем один раз

        // при первом вызове не из главного потока, и пропускаем Translate() в этом случае —

        // единственный "правильный" перевод в фоновом потоке всё равно рискован.

        private static volatile bool _loggedOffMainThread = false;

        // 2026-07-06 (v21): диагностическое логирование входных строк SetText для поимки

        // конкретной строки, вызывающей краш в торговле. Файл переоткрывается на каждую запись

        // (AppendAllText) — гарантированный flush на диск, последняя строка = виновник краша.

        public const bool DIAG_LOG_SETTEXT_INPUT = false;

        public static readonly string DIAG_SETTEXT_LOG_PATH =

            System.IO.Path.Combine(

                System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments),

                "CavesOfQud_RU_Logs", "settext_input_trace.txt");

        // Перехват входящего текста до отрисовки в новом UI.

        public static void UITextSkin_SetText_Prefix(ref string text)

        {

            if (DIAG_NOOP_SETTEXT_BODY) return;

            try

            {

                System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();

                if (!TranslationEngine.Initialized || string.IsNullOrEmpty(text)) return;

                if (text.IndexOf("memasevich", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("[F10]", StringComparison.OrdinalIgnoreCase) >= 0) return;

                

                bool hasCyr, hasEng;

                ScanAlpha(text, out hasCyr, out hasEng);

                if (hasCyr && !hasEng) return;



                if (DIAG_SKIP_TRANSLATE_CALL) return;

                if (TranslationEngine.MainThreadId != -1 &&

                    System.Threading.Thread.CurrentThread.ManagedThreadId != TranslationEngine.MainThreadId)

                {

                    if (!_loggedOffMainThread)

                    {

                        _loggedOffMainThread = true;

                        UnityEngine.Debug.LogWarning("[RussianLocalization] UITextSkin.SetText вызван НЕ из главного потока (thread " +

                            System.Threading.Thread.CurrentThread.ManagedThreadId + ", главный = " + TranslationEngine.MainThreadId +

                            ") — пропускаем Translate() в этом вызове.");

                    }

                    return;

                }

                // 2026-07-06 (v18): проверяем гипотезу "дело в ДЛИТЕЛЬНОСТИ вызова, а не в его

                // логике" — вместо настоящего Translate() делаем паузу той же длительности и

                // возвращаемся без перевода. Если краш всё равно случится — виноват тайминг (гонка

                // с чем-то ещё), а не код Translate() как таковой.

                if (DIAG_FAKE_DELAY_MS > 0)

                {

                    System.Threading.Thread.Sleep(DIAG_FAKE_DELAY_MS);

                    return;

                }

                // 2026-07-06 (v21): ХВАТИТ ГАДАТЬ. Логируем КАЖДУЮ входную строку в файл с

                // немедленным flush ПЕРЕД вызовом Translate(). Краш синхронный внутри Translate(),

                // поэтому последняя строка в diag-файле = ровно тот текст, что убил игру.

                // IN: до вызова, OUT: после. Виновник краша = строка с IN без соответствующего OUT.

                string escForLog = null;

                if (DIAG_LOG_SETTEXT_INPUT)

                {

                    try

                    {

                        escForLog = text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

                        System.IO.File.AppendAllText(DIAG_SETTEXT_LOG_PATH,

                            System.DateTime.Now.ToString("HH:mm:ss.fff") + "\tIN \t[len=" + text.Length + "]\t" + escForLog + System.Environment.NewLine);

                    }

                    catch { }

                }

                // Полный пайплайн (faction + паттерны по целой строке + радужные слова + кэш),

                // как у остальных хуков. TranslateMarkup дробил по цвету и терял паттерны → франкенштейны.

                string tr = TranslationEngine.Translate(text);
                if (!string.IsNullOrEmpty(tr) && tr != text)
                {
                    text = tr;
                }

                if (IsBookViewActive() && NeedsBookLineWrap(text, 74))
                {
                    text = SafeClipText(text, 72, true);
                }

                if (DIAG_LOG_SETTEXT_INPUT)

                {

                    try

                    {

                        System.IO.File.AppendAllText(DIAG_SETTEXT_LOG_PATH,

                            System.DateTime.Now.ToString("HH:mm:ss.fff") + "\tOUT\t[len=" + text.Length + "]\t" + escForLog + System.Environment.NewLine);

                    }

                    catch { }

                }

            }

            catch { /* никогда не ломаем UI, включая InsufficientExecutionStackException */ }

        }



        public const int DIAG_FAKE_DELAY_MS = 0;



        // Мемо «мы сами это уже перевели»: instance -> последняя строка, которую мы записали в .text.

        // Apply() зовётся не только из setData, но и из Start() и из Updated() (GetPreferredValues),

        // а переведённая справка всё равно содержит латиницу (имена команд, "Alt"), то есть дешёвый

        // guard hasCyr && !hasEng её не отсечёт. Сравнение по ССЫЛКЕ (ReferenceEquals) стоит копейки

        // и снимает повторный Translate() многокилобайтной страницы на каждом Apply.

        // ConditionalWeakTable не держит UITextSkin от сборки мусора.

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, string> _utsLastApplied =

            new System.Runtime.CompilerServices.ConditionalWeakTable<object, string>();



        // Длина, начиная с которой блок из UITextSkin.Apply() переводится ТОЛЬКО точным

        // совпадением по словарю, без пословной обработки (см. UITextSkin_SetTheText_Prefix).

        // 300 — ниже самой короткой страницы справки (Action Costs, 352 символа) и заметно выше

        // обычных подписей UI.

        private const int UITextSkinExactOnlyThreshold = 300;



        /// <summary>

        /// Только точное совпадение по словарю, без пословного прохода: один поиск в хеше.

        /// Ведущие/замыкающие пробелы оригинала сохраняются (ключи в словаре — .Trim()'нутые).

        /// Используется для больших статичных блоков (страницы справки), где полный Translate()

        /// неприемлемо дорог — см. UITextSkin_SetTheText_Prefix и XRLManualPage_GetData_Patch.

        /// </summary>

        public static bool TryTranslateExactPreservingPadding(string text, out string result)

        {

            result = null;

            if (string.IsNullOrEmpty(text)) return false;



            string trimmed = text.Trim();

            string exact;

            if (trimmed.Length == 0 || !staticDictionary.TryGetValue(trimmed, out exact)) return false;



            int lead = 0;

            while (lead < text.Length && char.IsWhiteSpace(text[lead])) lead++;

            int trail = 0;

            while (trail < text.Length - lead && char.IsWhiteSpace(text[text.Length - 1 - trail])) trail++;



            result = text.Substring(0, lead) + exact + text.Substring(text.Length - trail);

            return true;

        }



        // Фолбэк: если текст записали прямо в поле .text, минуя SetText — переводим перед применением.

        // Висит на UITextSkin.Apply() (см. PatchUITextSkin): именно так рисуется экран справки

        // (Qud.UI.HelpRow) и другие места, пишущие в поле напрямую.

        public static void UITextSkin_SetTheText_Prefix(object __instance)

        {

            if (DIAG_NOOP_SETTHETEXT_BODY) return;

            try

            {

                System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();

                if (!TranslationEngine.Initialized || _utsTextField == null || __instance == null) return;

                string cur = _utsTextField.GetValue(__instance) as string;

                if (string.IsNullOrEmpty(cur)) return;



                string lastApplied;

                if (_utsLastApplied.TryGetValue(__instance, out lastApplied) && ReferenceEquals(lastApplied, cur)) return;



                bool hasCyr, hasEng;

                ScanAlpha(cur, out hasCyr, out hasEng);

                if (hasCyr && !hasEng) return;



                // 2026-07-28: ПРЕДОХРАНИТЕЛЬ ПРОТИВ ЗАВИСАНИЯ НА БОЛЬШИХ БЛОКАХ.

                //

                // Этот хук — не редкий фолбэк, а массовый путь: при открытии справки

                // Qud.UI.HelpScreen создаёт строки сразу для ВСЕХ топиков Manual.xml (~24 КБ),

                // и все они прилетают сюда синхронно на одном кадре. Полный Translate() режет

                // такой текст на строки и гоняет каждую по patternDictionary (~6100 регулярок) —

                // это сотни тысяч сопоставлений за кадр, игра просто виснет.

                //

                // Поэтому большие блоки переводим ТОЛЬКО точным совпадением по словарю: один

                // поиск в хеше, никакого пословного прохода. Для справки это и есть рабочая

                // схема — целостраничные ключи из Manual.xml. Короткие подписи (кнопки,

                // заголовки, ярлыки) идут полным путём как раньше.

                if (cur.Length >= UITextSkinExactOnlyThreshold)

                {

                    string bigResult;

                    if (!TryTranslateExactPreservingPadding(cur, out bigResult)) return;



                    _utsTextField.SetValue(__instance, bigResult);

                    _utsLastApplied.Remove(__instance);

                    _utsLastApplied.Add(__instance, bigResult);

                    return;

                }



                string tr = TranslationEngine.Translate(cur);
                if (!string.IsNullOrEmpty(tr))
                {
                    if (tr.IndexOf("{{W|[", StringComparison.Ordinal) >= 0 || tr.IndexOf("[", StringComparison.Ordinal) >= 0)
                    {
                        tr = HighlightHotkeyLetter(tr, '\0');
                    }
                    if (tr != cur)
                    {
                        _utsTextField.SetValue(__instance, tr);
                        _utsLastApplied.Remove(__instance);
                        _utsLastApplied.Add(__instance, tr);
                    }
                }

            }

            catch { /* никогда не ломаем UI, включая InsufficientExecutionStackException */ }

        }



        // --- ОПТИМИЗИРОВАННЫЙ RuntimeTranslator ДЛЯ MODERN UI ---

        //

        // Modern UI в Caves of Qud 2.0.211.46 записывает текст в TextElement через путь,

        // который Harmony-патчи не перехватывают (прямой binding через Unity Localization

        // или аналогичный internal API). Только активный обход VisualElement-дерева даёт

        // перевод. Делаем его лёгким:

        //

        //   - Интервал 1.5с — Modern UI меняет текст редко.

        //   - Кеш по identity элемента (System.Object) — повторно не переводим.

        //   - Только активный UIDocument (он один на сцену во время Modern UI).

        //   - Жёсткий try/catch — один битый элемент не ломает весь обход.



        private static RuntimeTranslator _runtimeTranslator;

        private static GameObject _runtimeTranslatorGO;



        public static void EnsureRuntimeTranslator()

        {

            try

            {

                if (_runtimeTranslator != null && _runtimeTranslatorGO != null) return;



                _runtimeTranslatorGO = new GameObject("RussianLocalization_RuntimeTranslator");

                UnityEngine.Object.DontDestroyOnLoad(_runtimeTranslatorGO);

                _runtimeTranslator = _runtimeTranslatorGO.AddComponent<RuntimeTranslator>();

                UnityEngine.Debug.Log("[RussianLocalization] RuntimeTranslator spawned (catch-async-UIToolkit fallback).");

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] EnsureRuntimeTranslator error: " + ex.ToString());

            }

        }



        public class RuntimeTranslator : MonoBehaviour

        {

            private static readonly HashSet<int> _translatedRefs = new HashSet<int>(1024);

            private static readonly System.Collections.Generic.Dictionary<int, string> _tmpLastText = new System.Collections.Generic.Dictionary<int, string>();

            private static readonly System.Collections.Generic.Dictionary<int, string> _uiLastText = new System.Collections.Generic.Dictionary<int, string>();

            private static RuntimeTranslator _instance;

            private static System.Type _cachedTextElementType;

            private static System.Type _cachedUIDocumentType;

            private static System.Reflection.PropertyInfo _rootProp;

            private static System.Reflection.MethodInfo _findDocumentMethod;

            private static bool _typesResolved;

            private bool _fullScanDone;



            // --- Оптимизация: троттлинг + кэш рефлексии (фикс просадки FPS) ---

            private float _scanAccum;

            private const float ScanIntervalSeconds = 0.25f;

            private static System.Reflection.PropertyInfo _textPropInfo;

            private static System.Reflection.PropertyInfo _childrenPropInfo;

            private static readonly object[] EmptyArgs = new object[0];

            private static bool _scanDiagLogged;

            private static int _diagTranslatedCount;



            public static void TriggerRescan()
            {
                _uiLastText.Clear();
                if (_instance != null)
                {
                    _instance._fullScanDone = false;
                }
            }



            private void Start()

            {

                _instance = this;

                ResolveUITypes();

            }



            private static void ResolveUITypes()

            {

                if (_typesResolved) return;

                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())

                {

                    try

                    {

                        if (_cachedUIDocumentType == null) _cachedUIDocumentType = asm.GetType("UnityEngine.UIElements.UIDocument");

                        if (_cachedTextElementType == null) _cachedTextElementType = asm.GetType("UnityEngine.UIElements.TextElement");

                        if (_cachedUIDocumentType != null && _cachedTextElementType != null)

                        {

                            _rootProp = _cachedUIDocumentType.GetProperty("rootVisualElement",

                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

                            ResolveFindMethod();

                            _typesResolved = true;

                            break;

                        }

                    }

                    catch { }

                }

            }



            private static void ResolveFindMethod()

            {

                var findMethods = typeof(UnityEngine.Object).GetMethods(

                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                for (int i = 0; i < findMethods.Length; i++)

                {

                    var m = findMethods[i];

                    if (m.Name != "FindObjectsOfType" || !m.IsGenericMethodDefinition) continue;

                    if (m.GetParameters().Length == 0)

                    {

                        _findDocumentMethod = m.MakeGenericMethod(_cachedUIDocumentType);

                        break;

                    }

                }
            }

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern short GetAsyncKeyState(int vKey);
            private const int VK_F10 = 0x79;
            private static bool _f10WasPressed;

            private void Update()
            {
                try
                {
                    bool f10 = (GetAsyncKeyState(VK_F10) & 0x8000) != 0;
                    if (f10 && !_f10WasPressed)
                    {
                        TranslationEngine.ToggleLocalization();
                    }
                    _f10WasPressed = f10;

                    // F1 намеренно НЕ переключает перевод: клавиша занята игрой, а случайное
                    // нажатие молча выключало русификатор без индикации состояния.
                    // Переключение — только F10 (см. баннер мода).
                }
                catch { }
            }

            private void LateUpdate()
            {
                if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || !_typesResolved) return;



                // 2026-07-19: Безопасно запускаем сканирование только во время активной игры (сцена "Game"),

                // чтобы избежать крашей Unity/Mono при сканировании объектов во время загрузки blueprints.

                try

                {

                    if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "Game") return;

                }

                catch { return; }



                // Полный разовый проход по TMP_Text при старте; UIElements ловим ниже по таймеру.

                if (!_fullScanDone)

                {

                    try { ScanAllTMPText(); } catch { }

                    _fullScanDone = true;

                }



                // Троттлинг: обходим дерево UI не каждый кадр, а раз в ScanIntervalSeconds.

                // Это убирает просадку FPS — задержка 0.25с глазу незаметна.

                _scanAccum += Time.unscaledDeltaTime;

                if (_scanAccum < ScanIntervalSeconds) return;

                _scanAccum = 0f;



                try { ScanAllActiveUIDocuments(); } catch { }

            }



            private static void ScanAllTMPText()

            {

                var all = Resources.FindObjectsOfTypeAll<TMPro.TMP_Text>();

                if (all == null || all.Length == 0) return;



                foreach (var t in all)

                {

                    if (t == null) continue;

                    int id;

                    try { id = t.GetInstanceID(); }

                    catch { continue; }



                    string cur;

                    try { cur = t.text; }

                    catch { continue; }

                    if (string.IsNullOrEmpty(cur)) continue;



                    if (_tmpLastText.TryGetValue(id, out string lastText) && lastText == cur) continue;

                    if (_tmpLastText.Count > 16384) _tmpLastText.Clear();

                    _tmpLastText[id] = cur;



                    if (!HasEnglish(cur)) continue;



                    string translated;

                    try { translated = TranslationEngine.Translate(cur); }

                    catch { continue; }

                    if (!string.IsNullOrEmpty(translated) && translated != cur)

                    {

                        try 

                        {

                            t.text = translated;

                            _tmpLastText[id] = translated;

                        }

                        catch { }

                    }

                }

            }



            



            // Обходит ВСЕ активные UIDocument'ы (док, лист персонажа, оверлеи) раз в тик.

            // Вечный кэш _translatedRefs здесь НЕ используется: вместо него — дешёвая проверка

            // HasEnglish (уже переведённый кириллический текст пропускается без перевода),

            // чтобы динамически обновляемый текст (лог, HP, описания) тоже подхватывался.

            private static void ScanAllActiveUIDocuments()
            {
                if (!TranslationEngine.IsEnabled) return;

                // 1. Прямое сканирование всех активных UI Toolkit панелей через UIElementsUtility
                int panelCount = 0;
                try
                {
                    System.Type utilityType = null;
                    foreach (var ass in System.AppDomain.CurrentDomain.GetAssemblies())
                    {
                        utilityType = ass.GetType("UnityEngine.UIElements.UIElementsUtility");
                        if (utilityType != null) break;
                    }
                    if (utilityType != null)
                    {
                        // Сканируем кэш-словарь
                        var cacheField = utilityType.GetField("s_UIElementsCache", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                        if (cacheField != null)
                        {
                            var dict = cacheField.GetValue(null) as System.Collections.IDictionary;
                            if (dict != null)
                            {
                                var values = dict.Values;
                                foreach (var panel in values)
                                {
                                    if (panel == null) continue;
                                    var visualTreeProp = panel.GetType().GetProperty("visualTree", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                                    if (visualTreeProp == null) continue;
                                    var root = visualTreeProp.GetValue(panel);
                                    if (root == null) continue;
                                    WalkVisualTree(root, 0);
                                    panelCount++;
                                }
                            }
                        }

                        // Сканируем список для итерации ТОЛЬКО если в кэше ничего не найдено
                        if (panelCount == 0)
                        {
                            var listField = utilityType.GetField("s_PanelsIterationList", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                            if (listField != null)
                            {
                                var list = listField.GetValue(null) as System.Collections.IList;
                                if (list != null)
                                {
                                    foreach (var panel in list)
                                    {
                                        if (panel == null) continue;
                                        var visualTreeProp = panel.GetType().GetProperty("visualTree", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                                        if (visualTreeProp == null) continue;
                                        var root = visualTreeProp.GetValue(panel);
                                        if (root == null) continue;
                                        WalkVisualTree(root, 0);
                                        panelCount++;
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    try { System.IO.File.WriteAllText("C:\\Users\\Lecoo\\AppData\\LocalLow\\Freehold Games\\CavesOfQud\\uielements_debug_err.txt", ex.ToString()); } catch {}
                }

                // Если панели уже обработаны через UIElementsUtility, тяжелый поиск по всей сцене пропускаем
                if (panelCount > 0) return;
                if (_rootProp == null || _cachedUIDocumentType == null) return;



                UnityEngine.Object[] docs = null;



                // 2. Предпочтительно: генерик FindObjectsOfType<UIDocument>() — все активные документы.

                if (_findDocumentMethod != null)

                {

                    try { docs = _findDocumentMethod.Invoke(null, EmptyArgs) as UnityEngine.Object[]; }

                    catch { docs = null; }

                }



                // 3. Фолбэк: не-генерик плюрал.

                if (docs == null || docs.Length == 0)

                {

                    try { docs = UnityEngine.Object.FindObjectsOfType(_cachedUIDocumentType); }

                    catch { docs = null; }

                }



                // 4. Последний фолбэк: один активный документ.

                if (docs == null || docs.Length == 0)

                {

                    try

                    {

                        var one = UnityEngine.Object.FindObjectOfType(_cachedUIDocumentType);

                        if (one != null) docs = new UnityEngine.Object[] { one };

                    }

                    catch { docs = null; }

                }



                int docCount = (docs == null) ? 0 : docs.Length;

                if (docs != null)

                {

                    foreach (var doc in docs)

                    {

                        if (doc == null) continue;

                        object root;

                        try { root = _rootProp.GetValue(doc); }

                        catch { continue; }

                        if (root == null) continue;

                        WalkVisualTree(root, 0);

                    }

                }



                // Однократная диагностика после первого прохода: сколько документов и переводов.

                if (!_scanDiagLogged)

                {

                    _scanDiagLogged = true;

                    UnityEngine.Debug.Log("[RussianLocalization] RuntimeTranslator scan: panels=" + panelCount + ", docs=" + docCount +

                        ", generic=" + (_findDocumentMethod != null) +

                        ", textElementType=" + (_cachedTextElementType != null) +

                        ", translatedThisPass=" + _diagTranslatedCount);

                }

            }



            



            // Жёсткий предел глубины рекурсии. Реальные UI-деревья Modern UI редко глубже

            // 40-50 уровней; 512 — заведомо безопасный потолок. Без него транзиентный цикл

            // в дереве (узел, чьи children содержат предка — возможно во время загрузки,

            // когда дерево в промежуточном состоянии) уводил рекурсию в бесконечность и ронял

            // нативный стек → access violation 0xc0000005 в ntdll.dll без managed-исключения.

            private const int MaxWalkDepth = 512;



            private static void WalkVisualTree(object element, int depth)

            {

                if (element == null || _cachedTextElementType == null) return;

                if (depth >= MaxWalkDepth) return;



                if (_cachedTextElementType.IsInstanceOfType(element))

                {

                    if (_textPropInfo == null)

                    {

                        _textPropInfo = _cachedTextElementType.GetProperty("text",

                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

                    }

                    if (_textPropInfo != null && _textPropInfo.CanRead && _textPropInfo.CanWrite)

                    {

                        try
                        {
                            string cur = _textPropInfo.GetValue(element) as string;
                            if (!string.IsNullOrEmpty(cur))
                            {
                                int id = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(element);
                                string last;
                                if (_uiLastText.TryGetValue(id, out last) && last == cur)
                                {
                                    // Текст элемента не изменился — мгновенный пропуск без повторного анализа
                                }
                                else
                                {
                                    if (HasEnglish(cur))
                                    {
                                        string translated = TranslationEngine.TranslateMarkup(cur);
                                        if (!string.IsNullOrEmpty(translated) && translated != cur)
                                        {
                                            _textPropInfo.SetValue(element, translated);
                                            _uiLastText[id] = translated;
                                            _diagTranslatedCount++;
                                        }
                                        else
                                        {
                                            _uiLastText[id] = cur;
                                        }
                                    }
                                    else
                                    {
                                        _uiLastText[id] = cur;
                                    }

                                    if (_uiLastText.Count > 16384)
                                    {
                                        _uiLastText.Clear();
                                    }
                                }
                            }
                        }
                        catch { }

                    }

                }



                // children объявлено на VisualElement — PropertyInfo один и тот же для всех узлов,

                // поэтому резолвим один раз и переиспользуем (без рефлексии на каждом узле — это и был

                // главный источник просадки FPS).

                if (_childrenPropInfo == null)

                {

                    _childrenPropInfo = element.GetType().GetProperty("children",

                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

                }

                if (_childrenPropInfo == null) return;



                System.Collections.IEnumerable children;

                try { children = _childrenPropInfo.GetValue(element) as System.Collections.IEnumerable; }

                catch { return; }

                if (children == null) return;



                foreach (var child in children)

                {

                    WalkVisualTree(child, depth + 1);

                }

            }



            private static bool HasEnglish(string s)
            {
                if (string.IsNullOrEmpty(s)) return false;
                bool hasCyr, hasEng;
                ScanAlpha(s, out hasCyr, out hasEng);
                return hasEng;
            }

        }



        // --- ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ ДЛЯ РАБОТЫ С ЦВЕТОВЫМИ ФРАГМЕНТАМИ ---

        private static readonly System.Text.RegularExpressions.Regex BrokenBraceRegex =

            new System.Text.RegularExpressions.Regex(@"\{{3,}|\}{3,}", System.Text.RegularExpressions.RegexOptions.Compiled);



        private static readonly System.Text.RegularExpressions.Regex ColorLetterFragmentRegex =

            new System.Text.RegularExpressions.Regex(@"(<color=([^>]+)>)([a-zA-Z])</color>", System.Text.RegularExpressions.RegexOptions.Compiled);



        // Радужный прогон: 3+ подряд идущих однобуквенных латинских цветовых блока.

        private static readonly System.Text.RegularExpressions.Regex RainbowRunRegex =

            new System.Text.RegularExpressions.Regex(@"(?:<color=#[0-9A-Fa-f]+>[A-Za-z]</color>){3,}", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex RainbowLetterRegex =

            new System.Text.RegularExpressions.Regex(@"<color=(#[0-9A-Fa-f]+)>([A-Za-z])</color>", System.Text.RegularExpressions.RegexOptions.Compiled);



        /// <summary>

        /// Обрабатывает «радужные» слова (каждая буква в своём цвете, напр. lacquered/engraved/painted):

        /// собирает слово, переводит его, и РАСПРЕДЕЛЯЕТ исходные цвета по буквам перевода,

        /// сохраняя радужный эффект даже при другой длине русского слова.

        /// Непереводимое (процедурные имена) оставляет нетронутым — его подхватит CompactColorFragments.

        /// </summary>

        private static string ExpandRainbowWords(string text)

        {

            if (string.IsNullOrEmpty(text) || !text.Contains("<color=")) return text;

            if (text.Length > 1000) return text;



            return RainbowRunRegex.Replace(text, m =>

            {

                var letters = RainbowLetterRegex.Matches(m.Value);

                if (letters.Count < 3) return m.Value;



                var colors = new List<string>(letters.Count);

                var wordSb = new StringBuilder(letters.Count);

                foreach (System.Text.RegularExpressions.Match lm in letters)

                {

                    colors.Add(lm.Groups[1].Value);

                    wordSb.Append(lm.Groups[2].Value);

                }

                string word = wordSb.ToString();



                string translated = TranslateText(word, true);

                // Если не перевели (процедурное имя и т.п.) — оставляем как было.

                if (string.IsNullOrEmpty(translated) || translated == word || !ContainsCyrillic(translated))

                    return m.Value;



                // Распределяем N исходных цветов по M буквам перевода (пропорционально).

                int n = colors.Count;

                int mlen = translated.Length;

                var outSb = new StringBuilder(mlen * 24);

                for (int i = 0; i < mlen; i++)

                {

                    int ci = (int)((long)i * n / mlen);

                    if (ci >= n) ci = n - 1;

                    outSb.Append("<color=").Append(colors[ci]).Append('>').Append(translated[i]).Append("</color>");

                }

                return outSb.ToString();

            });

        }



        // 2026-07-06 (v26): аналог ExpandRainbowWords для СТАРОГО формата цветокодов "&X" классического

        // UI. Радужное слово там — это 3+ подряд идущих "&<цвет><буква>" (напр. "&Yl&ya&Kc&yq&Yu&ye&Kr&ye&Yd"

        // = "lacquered", "&Ye&yn&cg&Cr&Ya&yv&ce&Cd" = "engraved"). Такие слова НЕ переводились: v25-фикс

        // в TryWordReplacement трогает только цветокоды на КРАЯХ слова, а тут код перед КАЖДОЙ буквой.

        // Собираем слово, переводим, распределяем исходные цвета по буквам перевода.

        // Требует ровно "&<буква><буква>" на звено, поэтому обычные одноцветные слова ("&Ysteel&y" —

        // 1 звено) не трогает: их обрабатывает TryWordReplacement.

        private static readonly System.Text.RegularExpressions.Regex AmpRainbowRunRegex =

            new System.Text.RegularExpressions.Regex(@"(?:&[A-Za-z][A-Za-z]){3,}", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex AmpRainbowLetterRegex =

            new System.Text.RegularExpressions.Regex(@"&([A-Za-z])([A-Za-z])", System.Text.RegularExpressions.RegexOptions.Compiled);



        private static string ExpandAmpRainbowWords(string text)

        {

            if (string.IsNullOrEmpty(text) || text.IndexOf('&') < 0) return text;

            if (text.Length > 1000) return text;



            return AmpRainbowRunRegex.Replace(text, m =>

            {

                var letters = AmpRainbowLetterRegex.Matches(m.Value);

                if (letters.Count < 3) return m.Value;



                var colors = new List<string>(letters.Count);

                var wordSb = new StringBuilder(letters.Count);

                foreach (System.Text.RegularExpressions.Match lm in letters)

                {

                    colors.Add(lm.Groups[1].Value);   // буква цвета, напр. "Y"

                    wordSb.Append(lm.Groups[2].Value); // сама буква слова

                }

                string word = wordSb.ToString();



                string translated = TranslateText(word, true);

                if (string.IsNullOrEmpty(translated) || translated == word || !ContainsCyrillic(translated))

                    return m.Value;



                int n = colors.Count;

                int mlen = translated.Length;

                var outSb = new StringBuilder(mlen * 3);

                for (int i = 0; i < mlen; i++)

                {

                    int ci = (int)((long)i * n / mlen);

                    if (ci >= n) ci = n - 1;

                    outSb.Append('&').Append(colors[ci]).Append(translated[i]);

                }

                return outSb.ToString();

            });

        }



        /// <summary>

        /// Схлопывает последовательности вида <color=C1>L</color><color=C2>e</color>... в единый цветовой блок.

        /// Игнорирует меняющиеся цвета: используется цвет первой буквы, так как перевод

        /// цельного слова важнее сохранения посимвольной раскраски.

        /// </summary>

        private static string CompactColorFragments(string text)

        {

            if (string.IsNullOrEmpty(text) || !text.Contains("<color=")) return text;



            // Оптимизация: для длинных текстов компактизация цветовых фрагментов слишком дорогая

            // и не даёт заметного визуального эффекта. Ограничиваем только короткими UI-строками.

            if (text.Length > 1000) return text;



            bool changed;

            int iterations = 0;

            do

            {

                changed = false;

                var matches = ColorLetterFragmentRegex.Matches(text);

                if (matches.Count < 2) break;



                var sb = new System.Text.StringBuilder();

                int lastIdx = 0;

                for (int i = 0; i < matches.Count; i++)

                {

                    var m = matches[i];

                    if (m.Index < lastIdx) continue;



                    string firstColor = m.Groups[2].Value;

                    int chainEnd = m.Index + m.Length;

                    var wordChars = new System.Text.StringBuilder();

                    wordChars.Append(m.Groups[3].Value);



                    // Схлопываем любые подряд идущие однобуквенные цветовые латинские фрагменты

                    while (i + 1 < matches.Count)

                    {

                        var next = matches[i + 1];

                        if (next.Index != chainEnd) break;

                        wordChars.Append(next.Groups[3].Value);

                        chainEnd = next.Index + next.Length;

                        i++;

                    }



                    if (wordChars.Length > 1)

                    {

                        sb.Append(text.Substring(lastIdx, m.Index - lastIdx));

                        sb.Append("<color=" + firstColor + ">" + wordChars.ToString() + "</color>");

                        lastIdx = chainEnd;

                        changed = true;

                    }

                    else

                    {

                        sb.Append(text.Substring(lastIdx, m.Index - lastIdx));

                        sb.Append(m.Value);

                        lastIdx = m.Index + m.Length;

                    }

                }

                sb.Append(text.Substring(lastIdx));

                text = sb.ToString();

                iterations++;

            } while (changed && iterations < 10);



            return text;

        }



            public static string DistributeColors(string originalTextWithTags, string translatedText)

            {

            if (string.IsNullOrEmpty(translatedText)) return translatedText;

            if (string.IsNullOrEmpty(originalTextWithTags) || !originalTextWithTags.Contains("<color=")) return translatedText;



            // БЫСТРЫЙ ВЫХОД: Если текст не изменился после перевода, возвращаем оригинал как есть.

            // Это экономит кучу времени на больших текстах справки (Help), которые не переведены.

            string origStrip = TagRegex.Replace(originalTextWithTags, "");

            if (translatedText == origStrip) return originalTextWithTags;



            if (originalTextWithTags.Contains("\n") && translatedText.Contains("[") && !translatedText.Contains("\n"))

            {

                int bracketIdx = translatedText.IndexOf('[');

                translatedText = translatedText.Insert(bracketIdx, "\n");

            }



            var colors = ExtractColors(originalTextWithTags);

            if (colors.Count == 0) return translatedText;



            return DistributeColorsInternal(colors, translatedText, origStrip);

            }



            private static List<string> ExtractColors(string originalTextWithTags)

            {

            var colors = new List<string>();

            int i = 0;

            int len = originalTextWithTags.Length;

            var colorStack = new Stack<string>();

            string currentParentColor = null;



            while (i < len)

            {

                if (i < len - 7 && originalTextWithTags.Substring(i).StartsWith("<color=", StringComparison.OrdinalIgnoreCase))

                {

                    int closeBracket = originalTextWithTags.IndexOf('>', i);

                    if (closeBracket != -1)

                    {

                        string colorValue = originalTextWithTags.Substring(i + 7, closeBracket - (i + 7));

                        if (currentParentColor != null) colorStack.Push(currentParentColor);

                        currentParentColor = colorValue;

                        i = closeBracket + 1;

                        continue;

                    }

                }

                else if (i < len - 8 && originalTextWithTags.Substring(i).StartsWith("</color>", StringComparison.OrdinalIgnoreCase))

                {

                    if (colorStack.Count > 0) currentParentColor = colorStack.Pop();

                    else currentParentColor = null;

                    i += 8;

                    continue;

                }



                if (originalTextWithTags[i] == '<' && originalTextWithTags.IndexOf('>', i) != -1)

                {

                    int closeBracket = originalTextWithTags.IndexOf('>', i);

                    string potentialTag = originalTextWithTags.Substring(i, closeBracket - i + 1);

                    if (TagRegex.IsMatch(potentialTag))

                    {

                        i = closeBracket + 1;

                        continue;

                    }

                }



                colors.Add(currentParentColor);

                i++;

            }

            return colors;

            }



            private static string DistributeColorsInternal(List<string> colors, string translatedText, string origStrip)

            {

            if (colors.Count == 0) return translatedText;



            // --- Инъекция переносов строк из оригинала для сохранения верстки ---

            if (origStrip.Contains("\n") && !translatedText.Contains("\n") && translatedText.Length > 20)

            {

                var nlRatios = new List<double>();

                for (int i = 0; i < origStrip.Length; i++)

                {

                    if (origStrip[i] == '\n') nlRatios.Add((double)i / origStrip.Length);

                }



                if (nlRatios.Count > 0)

                {

                    char[] transChars = translatedText.ToCharArray();

                    foreach (var ratio in nlRatios)

                    {

                        int targetIdx = (int)(ratio * translatedText.Length);

                        int bestIdx = -1;

                        int minDist = 15;

                        for (int k = Math.Max(0, targetIdx - 7); k < Math.Min(translatedText.Length, targetIdx + 7); k++)

                        {

                            if (transChars[k] == ' ')

                            {

                                if (Math.Abs(k - targetIdx) < minDist)

                                {

                                    minDist = Math.Abs(k - targetIdx);

                                    bestIdx = k;

                                }

                            }

                        }

                        if (bestIdx != -1 && transChars[bestIdx] != '\n') transChars[bestIdx] = '\n';

                    }

                    translatedText = new string(transChars);

                }

            }

            // -------------------------------------------------------------------



            // Считаем доминантный цвет

            var colorCounts = new Dictionary<string, int>();

            foreach (var c in colors)

            {

                if (c == null) continue;

                if (colorCounts.ContainsKey(c)) colorCounts[c]++;

                else colorCounts[c] = 1;

            }



            string dominantColor = null;

            int maxCount = 0;

            foreach (var kvp in colorCounts)

            {

                if (kvp.Value > maxCount) { maxCount = kvp.Value; dominantColor = kvp.Key; }

            }



            // Оптимизация: для длинных текстов пословное распределение цветов слишком дорого.

            // Если доминирующий цвет покрывает большинство символов, оборачиваем весь текст в него.

            if (dominantColor != null && translatedText.Length > 1500 && maxCount >= colors.Count * 0.80)

            {

                return "<color=" + dominantColor + ">" + translatedText + "</color>";

            }



            // Если один цвет >= 95% — красим весь текст одним цветом.

            // 95% достаточно: для "You hit (x3) for 7 damage" — серый ~65%, и слово "hit"

            // не разорвётся. Для 80% слишком много паттернов с 2 цветами ломаются.

            if (dominantColor != null && maxCount >= colors.Count * 0.95)

            {

                return "<color=" + dominantColor + ">" + translatedText + "</color>";

            }



            // Сегментное распределение: разбиваем переведённый текст на слова

            // и маппим каждый сегмент на соответствующий цветовой сегмент оригинала

            string[] words = System.Text.RegularExpressions.Regex.Split(translatedText, @"(\s+)");

            if (words.Length == 0) return translatedText;



            // Собираем уникальные цветовые сегменты из оригинала (цвет + текст)

            // Каждый сегмент — это непрерывный блок одного цвета в оригинале

            var segments = new List<KeyValuePair<string, int>>(); // цвет, длина в символах

            {

                string segColor = null;

                int segLen = 0;

                for (int i = 0; i < colors.Count; i++)

                {

                    if (colors[i] != segColor)

                    {

                        if (segLen > 0) segments.Add(new KeyValuePair<string, int>(segColor, segLen));

                        segColor = colors[i];

                        segLen = 1;

                    }

                    else

                    {

                        segLen++;

                    }

                }

                if (segLen > 0) segments.Add(new KeyValuePair<string, int>(segColor, segLen));

            }



            // Если сегментов 1 — просто маппим

            if (segments.Count == 1)

            {

                StringBuilder sb2 = new StringBuilder(translatedText.Length * 2);

                string lastColor = null;

                foreach (var seg in segments)

                {

                    if (seg.Key != lastColor)

                    {

                        if (lastColor != null) sb2.Append("</color>");

                        if (seg.Key != null) sb2.Append("<color=" + seg.Key + ">");

                        lastColor = seg.Key;

                    }

                }

                sb2.Append(translatedText);

                if (lastColor != null) sb2.Append("</color>");

                return sb2.ToString();

            }



            // Пропорциональное сегментное распределение

            // Каждому слову (или пробелу) назначаем цвет сегмента оригинала,

            // соответствующий его пропорциональной позиции

            int totalOrigChars = 0;

            foreach (var seg in segments) totalOrigChars += seg.Value;



            StringBuilder sb = new StringBuilder(translatedText.Length * 2);

            string activeColor = null;

            int charOffset = 0;



            foreach (string word in words)

            {

                if (string.IsNullOrEmpty(word)) continue;



                bool isWhitespace = word.Trim().Length == 0;

                int wordStart = charOffset;

                int wordEnd = charOffset + word.Length - 1;



                // Определяем доминантный цвет для этого слова

                // Берём середину слова и смотрим какой сегмент туда попадает

                int midPos = wordStart + word.Length / 2;

                float ratio = (float)midPos / translatedText.Length;

                int origPos = (int)(ratio * totalOrigChars);



                // Находим сегмент для этой позиции

                string wordColor = segments[segments.Count - 1].Key; // default = последний сегмент

                int accum = 0;

                foreach (var seg in segments)

                {

                    accum += seg.Value;

                    if (origPos < accum)

                    {

                        wordColor = seg.Key;

                        break;

                    }

                }



                // Пробелам даём цвет предыдущего слова или доминантный

                if (isWhitespace && activeColor != null)

                {

                    wordColor = activeColor;

                }



                // Если слово — это скобочный хоткей [X], красим хоткей цветом из сегмента

                // Предотвращает "[Esc]" → "Esc" (теряет скобки)

                if (wordColor != activeColor)

                {

                    if (activeColor != null) sb.Append("</color>");

                    if (wordColor != null) sb.Append("<color=" + wordColor + ">");

                    activeColor = wordColor;

                }

                sb.Append(word);

                charOffset += word.Length;

            }



            if (activeColor != null) sb.Append("</color>");

            return sb.ToString();

            }

            public static string TranslateTextStrict(string text)
            {
                if (IsSpiceQueryString(text)) return text;

                // 2026-12-11: вступление приходит сюда уже с подставленной датой
                // ("On the 16-го of Uulu Ut...") и в цветной обёртке. Обычные ключи
                // словаря тут не совпадают — собираем вступление вручную.
                string openingStrict;
                if (TryTranslateOpeningStory(text, out openingStrict)) return openingStrict;
                if (DiasporaSupport.TryTranslateWildsOpeningStory(text, out openingStrict)) return openingStrict;

                string canyon = Patches.CanyonTravelText.Repair(text);
                if (!string.Equals(canyon, text, StringComparison.Ordinal)) return canyon;
            if (TranslationEngine.IsEnabled && TryTranslateFixedUiText(text, out string warning)) return warning;
                if (!TranslationEngine.IsEnabled) return text;
                long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                string translated = Patches.CanyonTravelText.Repair(PolishObservedProse(text, TranslateTextStrictCore(text)));
                long stopTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                double elapsedMs = (stopTicks - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

                if (elapsedMs >= TranslationEngine.SlowOperationThresholdMs)
                {
                    TranslationEngine.LogSlowOperation("TranslateTextStrict", text, translated, elapsedMs);
                }

                TranslationEngine.LogAllGameplayText(text, translated, "TranslateTextStrict");

                return translated;
            }



            private static string TranslateTextStrictCore(string text)

            {

            if (string.IsNullOrEmpty(text)) return text;
            EnsureInitialized();



            if (InternalGameKeys.Contains(text.Trim()) || IsKeyInBrackets(text)) return text;
            if (TryTranslateKnownRichWidget(text, out string richWidget)) return richWidget;



            string generatedNameLine;

            if (TryTranslateGeneratedNameLine(text, out generatedNameLine))

            {

                translationCache[text] = generatedNameLine;

                return generatedNameLine;

            }



            bool success;

            string modernUITranslated = TryTranslateModernUI(text, out success);

            if (success) return modernUITranslated;

            bool factionSuccess;
            string factionTrans = TryTranslateFactionReputation(text, out factionSuccess);
            if (factionSuccess)
            {
                translationCache[text] = factionTrans;
                return factionTrans;
            }



            // 2026-08-27: паттерны (фракционные интересы, "Year of the X", "sultan they worship"

            // и т.п.) раньше вызывались только в TranslateText, а диалоги/описания идут через

            // TranslateTextStrict — отсюда гибриды «Год Punctured Суглинок», «о sultan they worship».

            // ВАЖНО: полный прогон 6330 regex на КАЖДОЙ строке диалога давал 60-95 сек на загрузку

            // Conversations.xml (ThreadAbortException от игры). Поэтому здесь — быстрый pre-filter:

            // паттерны запускаем только для строк с характерными литеральными маркерами.

            if (text.Length <= PatternMaxLength && (text.StartsWith(":: ") || text.StartsWith("> ") || text.StartsWith("· ") || HasPatternQuickMarker(text)))

            {

                string patternTranslated = TryTranslatePattern(text, out bool patternOk);

                // 2026-09-01: шаблон может содержать {{case:...}}-маркеры; строгий путь не
                // проходит через TranslateCore, поэтому снимаем их на месте выхода.
                if (patternOk) return MorphologyService.ApplyMorphMarkers(patternTranslated);

            }



            if (!ContainsEnglish(text)) return text;



            if (text.Length == 1 && ((text[0] >= 'a' && text[0] <= 'z') || (text[0] >= 'A' && text[0] <= 'Z')))

            {

                return text;

            }



            string cached;

            if (translationCache.TryGetValue(text, out cached))

            {

                return cached;

            }



            string prefix;

            string core;

            string suffix;

            ExtractCoreText(text, out prefix, out core, out suffix);



            if (string.IsNullOrEmpty(core)) return text;



            string normalizedCore = core.Replace("\r\n", "\n")

                                        .Replace('\u00A0', ' ')

                                        .Replace('\u2007', ' ')

                                        .Replace('\u200B', ' ')

                                        .Replace('\u202F', ' ');

            string trimmedCore = normalizedCore.Trim();

            // Case-sensitive check for uppercase confirmation keys only.

            if (trimmedCore == "QUIT" || trimmedCore == "ABANDON" || trimmedCore == "RETIRE" || trimmedCore == "ABANDONED" || trimmedCore == "DELETE" ||

                trimmedCore == "Q U I T" || trimmedCore == "A B A N D O N" || trimmedCore == "R E T I R E" || trimmedCore == "A B A N D O N E D" || trimmedCore == "D E L E T E")

            {

                translationCache[text] = text;

                return text;

            }

            string translatedCore = "";



            string exactMatch;

            if (staticDictionary.TryGetValue(trimmedCore, out exactMatch))

            {

                translatedCore = exactMatch;

            }

            else

            {

                string sn = SuperNormalize(trimmedCore);

                bool isKeyName = sn.Length == 1 || KeyNameSet.Contains(sn);

                bool hasBrackets = trimmedCore.StartsWith("[") && trimmedCore.EndsWith("]");



                if (!isKeyName || hasBrackets)

                {

                    string originalKey;

                    if (normalizedKeyDictionary.TryGetValue(sn, out originalKey))

                    {

                        if (staticDictionary.TryGetValue(originalKey, out exactMatch))

                        {

                            translatedCore = RestoreStrippedPunctuation(trimmedCore, originalKey, exactMatch);

                        }

                    }

                }

            }



            if (string.IsNullOrEmpty(translatedCore))

            {

                // Строгий путь обслуживает диалоги и описания. Если полной записи нет,

                // не собираем развёрнутую английскую прозу из отдельных слов: это даёт

                // результат вида «вы заметка этот piece of информация». Оригинал лучше

                // нечитаемой русско-английской смеси; целиком переведённые ключи выше

                // по-прежнему имеют приоритет.

                if (IsEnglishProse(normalizedCore))

                {

                    translationCache[text] = text;

                    return text;

                }



                // 2026-07-19: Добавляем фоллбек на пословный перевод для коротких фраз (до 3 слов),

                // чтобы поддержать перевод специфичных кнопок Modern UI (например, "[f] fire", "[r] reload" и т.д.)

                int wordCount = trimmedCore.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length;

                if (wordCount <= 3 && disableWordReplacementCounter == 0)

                {

                    translatedCore = TryWordReplacement(normalizedCore);

                    if (translatedCore != normalizedCore)

                    {

                        // Restore capital letter case if needed

                        if (translatedCore.Length > 0 && char.IsUpper(trimmedCore[0]) && char.IsLower(translatedCore[0]))

                        {

                            translatedCore = char.ToUpper(translatedCore[0]) + translatedCore.Substring(1);

                        }

                        // 2026-09-01: здесь тоже снимаем {{case:}}-маркеры — TryWordReplacement
                        // может собрать фразу из шаблонного словаря с морфо-метками.
                        translatedCore = MorphologyService.ApplyMorphMarkers(translatedCore);

                        string res = AssembleCoreWithAffixes(prefix, translatedCore, suffix);

                        translationCache[text] = res;

                        return res;

                    }

                }

                if (trimmedCore.Contains(", "))
                {
                    string[] parts = trimmedCore.Split(new[] { ", " }, StringSplitOptions.None);
                    if (parts.Length > 1)
                    {
                        bool anyChanged = false;
                        for (int p = 0; p < parts.Length; p++)
                        {
                            string part = parts[p].Trim();
                            if (staticDictionary.TryGetValue(part, out string trPart))
                            {
                                parts[p] = trPart;
                                anyChanged = true;
                            }
                            else
                            {
                                string wr = TryWordReplacement(part);
                                if (wr != part)
                                {
                                    parts[p] = wr;
                                    anyChanged = true;
                                }
                            }
                        }
                        if (anyChanged)
                        {
                            translatedCore = string.Join(", ", parts);
                            translatedCore = MorphologyService.ApplyMorphMarkers(translatedCore);
                            string res = AssembleCoreWithAffixes(prefix, translatedCore, suffix);
                            translationCache[text] = res;
                            return res;
                        }
                    }
                }

                if (ContainsCyrillic(trimmedCore) && ContainsEnglish(trimmedCore) && disableWordReplacementCounter == 0)
                {
                    translatedCore = TryWordReplacement(normalizedCore);
                    if (translatedCore != normalizedCore)
                    {
                        if (translatedCore.Length > 0 && char.IsUpper(trimmedCore[0]) && char.IsLower(translatedCore[0]))
                        {
                            translatedCore = char.ToUpper(translatedCore[0]) + translatedCore.Substring(1);
                        }
                        translatedCore = MorphologyService.ApplyMorphMarkers(translatedCore);
                        string res = AssembleCoreWithAffixes(prefix, translatedCore, suffix);
                        translationCache[text] = res;
                        return res;
                    }
                }

                return text; // Strict mode: no fallback!

            }



            // Restore capital letter case if needed

            if (translatedCore.Length > 0 && char.IsUpper(trimmedCore[0]) && char.IsLower(translatedCore[0]))

            {

                translatedCore = char.ToUpper(translatedCore[0]) + translatedCore.Substring(1);

            }



            // 2026-08-27: защита от дублирования знаков препинания (аналог TranslateText L5377-5405).

            // Перевод из словаря уже заканчивается на ".", "?", "!" или ")", а suffix содержит

            // ту же пунктуацию из оригинала — результат "..", "??", "!!", ".). Срезаем дубликаты.

            if (!string.IsNullOrEmpty(suffix) && !string.IsNullOrEmpty(translatedCore))

            {

                char lastCoreChar = translatedCore[translatedCore.Length - 1];

                if (lastCoreChar == '?' || lastCoreChar == '!' || lastCoreChar == '.')

                {

                    int sIdx = 0;

                    while (sIdx < suffix.Length && suffix[sIdx] == lastCoreChar)

                    {

                        sIdx++;

                    }

                    if (sIdx > 0)

                    {

                        suffix = suffix.Substring(sIdx);

                    }

                }

                // 2026-08-27: перевод заканчивается на закрывающую скобку, а suffix начинается

                // с точки/вопроса/восклицания (оригинал вида "...(decline.)"): срезаем знак.

                // Пример: "Glub. (I must decline.)" -> "Глуб. (Я должен отказаться.).)" -> "Глуб. (Я должен отказаться.)"

                if (suffix.Length > 0 && (lastCoreChar == ')' || lastCoreChar == ']' || lastCoreChar == '}'))

                {

                    if (suffix[0] == '.' || suffix[0] == '?' || suffix[0] == '!')

                    {

                        suffix = suffix.Substring(1);

                    }

                }

            }



            // 2026-09-01: строгий путь тоже обязан снимать морфологические маркеры. Раньше
            // ApplyMorphMarkers вызывался только в TranslateCore, и шаблонные переводы,
            // приехавшие из TryTranslatePattern по строгому маршруту (диалоги, журнал,
            // квесты), уезжали игроку целиком: «…{{case:Visit the Nash Meteoritesquare|acc|auto|sg}}!».
            // Склонение здесь идёт до кэширования, поэтому маркер гарантированно не доживает до экрана.
            translatedCore = MorphologyService.ApplyMorphMarkers(translatedCore);

            string result = AssembleCoreWithAffixes(prefix, translatedCore, suffix);

            translationCache[text] = result;

            return result;

            }



            public static string TranslateDialogueLine(string text)
            {
                long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                string translated = TranslateDialogueLineCore(text);
                long stopTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                double elapsedMs = (stopTicks - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

                if (elapsedMs >= TranslationEngine.SlowOperationThresholdMs)
                {
                    TranslationEngine.LogSlowOperation("TranslateDialogueLine", text, translated, elapsedMs);
                }

                TranslationEngine.LogAllGameplayText(text, translated, "TranslateDialogueLine");

                return translated;
            }



            private static string TranslateDialogueLineCore(string text)

            {

            if (string.IsNullOrEmpty(text)) return text;



            string numPrefix = "";

            string rest = text;

            var numMatch = System.Text.RegularExpressions.Regex.Match(text, @"^\[(?<num>\d+)\]\s*(?<rest>.*)$");

            if (numMatch.Success)

            {

                numPrefix = "[" + numMatch.Groups["num"].Value + "] ";

                rest = numMatch.Groups["rest"].Value.Trim();

            }



            var actionMatch = System.Text.RegularExpressions.Regex.Match(rest, @"^(?<dialog>.*?)\s*\[(?<action>[^\]]+)\]$");

            if (actionMatch.Success)

            {

                string dialog = actionMatch.Groups["dialog"].Value.Trim();

                string action = actionMatch.Groups["action"].Value.Trim();



                string translatedDialog = TranslateTextStrict(dialog);



                string translatedAction = TranslateTextStrict("[" + action + "]");

                if (translatedAction != "[" + action + "]")

                {

                    if (translatedAction.StartsWith("[") && translatedAction.EndsWith("]"))

                    {

                        translatedAction = translatedAction.Substring(1, translatedAction.Length - 2);

                    }

                }

                else

                {

                    translatedAction = TranslateTextStrict(action);

                }



                return numPrefix + translatedDialog + " [" + translatedAction + "]";

            }



            return numPrefix + TranslateTextStrict(rest);

            }

            }







    // --- УТИЛИТЫ ДЛЯ ШРИФТОВ (DYNAMIC CYRILLIC INJECTION) ---



    public static class FontUtils



    {



        private static TMP_FontAsset cyrillicFallback = null;



        private static HashSet<int> processedFonts = new HashSet<int>();



        private static bool loggedFallbackMissing = false;







        public static bool ContainsRussian(string text) => TranslationEngine.ContainsCyrillicInternal(text);







        public static void ForceCyrillicFont(TMP_Text textComponent)



        {



            if (textComponent == null) return;







            try



            {



                if (cyrillicFallback == null)



                {



                    cyrillicFallback = FindCyrillicFontAsset();



                    if (cyrillicFallback == null && !loggedFallbackMissing)



                    {



                        UnityEngine.Debug.LogWarning("[RussianLocalization] Cyrillic font is not loaded in memory yet.");



                        loggedFallbackMissing = true;



                    }



                }







                if (cyrillicFallback != null && textComponent.font != cyrillicFallback)



                {



                    if (ContainsRussian(textComponent.text))



                    {



                        string oldFontName = textComponent.font != null ? textComponent.font.name : "null";



                        textComponent.font = cyrillicFallback;



                        if (TranslationEngine.DebugFileLogging)



                        {



                            UnityEngine.Debug.Log("[RussianLocalization] Forced cyrillic font for text '" + textComponent.text + "' (switched from '" + oldFontName + "' to '" + cyrillicFallback.name + "')");



                        }



                    }



                }



            }



            catch (Exception ex)



            {



                UnityEngine.Debug.LogError("[RussianLocalization] Force Font Error: " + ex.ToString());



            }



        }







        public static void EnsureCyrillicFallback(TMP_Text textComponent)



        {



            if (textComponent == null) return;



            TMP_FontAsset currentFont = textComponent.font;



            if (currentFont == null) return;







            int fontId = currentFont.GetInstanceID();



            if (processedFonts.Contains(fontId)) return;







            try



            {



                if (cyrillicFallback == null)



                {



                    cyrillicFallback = FindCyrillicFontAsset();



                }







                if (cyrillicFallback != null)



                {



                    if (currentFont != cyrillicFallback)



                    {



                        if (currentFont.fallbackFontAssetTable == null)



                        {



                            currentFont.fallbackFontAssetTable = new List<TMP_FontAsset>();



                        }







                        if (!currentFont.fallbackFontAssetTable.Contains(cyrillicFallback))



                        {



                            currentFont.fallbackFontAssetTable.Add(cyrillicFallback);



                            UnityEngine.Debug.Log("[RussianLocalization] Injected fallback '" + cyrillicFallback.name + "' into '" + currentFont.name + "'");



                        }



                    }



                    processedFonts.Add(fontId);



                }



            }



            catch (Exception ex)



            {



                UnityEngine.Debug.LogError("[RussianLocalization] Font Injection Error: " + ex.ToString());



            }



        }







        private static TMP_FontAsset FindCyrillicFontAsset()



        {



            TMP_FontAsset[] allFonts = null;



            try



            {



                allFonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();



            }



            catch (Exception ex)



            {



                UnityEngine.Debug.LogError("[RussianLocalization] Error finding fonts: " + ex.Message);



                return null;



            }







            if (allFonts == null) return null;







            TMP_FontAsset liberation = null;



            TMP_FontAsset arial = null;



            TMP_FontAsset anyCyrillic = null;







            foreach (var font in allFonts)



            {



                if (font == null) continue;



                



                string nameLower = font.name.ToLower();



                bool hasCyrillic = false;







                try



                {



                    hasCyrillic = font.HasCharacter('\u0430') || font.HasCharacter((char)1072);



                }



                catch



                {



                    hasCyrillic = nameLower.Contains("cyrillic") || nameLower.Contains("russian") || nameLower.Contains("liberation") || nameLower.Contains("arial");



                }







                if (hasCyrillic)



                {



                    if (nameLower.Contains("liberationsans") || nameLower.Contains("liberation sans"))



                    {



                        liberation = font;



                    }



                    else if (nameLower.Contains("arial"))



                    {



                        arial = font;



                    }



                    else



                    {



                        anyCyrillic = font;



                    }



                }



            }







            if (liberation != null) return liberation;



            if (arial != null) return arial;



            return anyCyrillic;



        }



    }







    // --- HARMONY PATCHES ---



    // 2026-07-05 (v3): в двух подряд крашах (см. ru-qud-crash-fix-20260705-trade) Player.log

    // обрывался БЕЗ единого исключения ровно на строке "Forced cyrillic font for text '<буква>'" —

    // а этот лог пишет ТОЛЬКО FontUtils.ForceCyrillicFont, вызываемая из Postfix-ов патчей на

    // TMP_Text.text/SetText/font ниже. FontUtils.ForceCyrillicFont сама присваивает

    // textComponent.font, а сеттер font тоже пропатчен (TMPText_Font_Patch) и снова вызывает

    // ForceCyrillicFont — цикл самозавершается проверкой "font != cyrillicFallback", но TMPro

    // внутри себя может дополнительно дёргать SetText/text при смене шрифта (перегенерация меша),

    // а те патчи снова вызывают Translate()+ForceCyrillicFont. При интенсивном построении

    // Modern UI (много хоткей-плашек/строк сразу, например экран торговли) это даёт заметную

    // вложенность НАШИХ вызовов поверх и без того глубокого стека Unity Awake/OnEnable —

    // access violation 0xc0000005 в ntdll.dll. Общий guard на все патчи этой группы: если

    // впервые упираемся в предел глубины — один раз пишем в reentrancy_diag.txt реальный стек

    // вызовов (чтобы при повторном краше видеть, что именно рекурсит), и просто пропускаем

    // дальнейшую обработку (текст останется как есть на этом уровне), не добавляя стека.

    internal static class UITextReentrancyGuard

    {

        // 2026-07-05 (v4 — БИСЕКЦИЯ): depth-guard (v3) не помог и ни разу не сработал

        // (reentrancy_diag.txt не появился), значит эти 11 патчей НЕ рекурсят друг в друга —

        // depth-guard тут ни при чём. Прежде чем гадать про четвёртый механизм, проверяем

        // гипотезу целиком: полностью выключаем ВСЮ эту группу патчей (TMP_Text.text/SetText/

        // font, TextMeshPro/UGUI.Awake) одним флагом — если краш на экране торговли ПРОПАДЁТ

        // (ценой английского текста в этих элементах, включая хоткей-плашки), то причина

        // ТОЧНО в этой группе, и дальше сужаем виновника внутри неё по одному патчу.

        // Если краш ОСТАНЕТСЯ даже с ПОЛНОСТЬЮ выключенной группой — дело не в ней вообще,

        // и следующий подозреваемый — XRL.UI.Popup (42 патченных метода) или что-то в самой

        // игре, что переводчик лишь провоцирует. Именно так был найден RuntimeTranslator

        // 2026-07-02 (см. ru-qud-crash-fix-20260702) — бисекцией, а не гаданием.

        // 2026-07-05 (v6): бисекция подтвердила, что эта группа НЕ виновата — краш пережил

        // полное отключение (см. ru-qud-crash-fix-20260705-trade v5). Возвращено обратно.

        // 2026-07-05 (v10): ВАЖНО — v5/v6 тестировали эту группу только против краша В ТОРГОВЛЕ.

        // Против НОВОГО стартового краша (хоткей-плашки сразу после загрузки, лог обрывается

        // ровно на "Forced cyrillic font for text '<буква>'") эта группа никогда не проверялась

        // отдельно. PatchUIElements уже отключён (DIAG_DISABLE_UIELEMENTS_HOOK=true), Description

        // тоже (DIAG_DISABLE_DESCRIPTION_HOOKS=true), но краш на хоткей-плашках остался — точное

        // совпадение с сигнатурой этой группы. Проверяем её отдельно для СТАРТОВОГО краша.

        // 2026-07-05 (v11 — НАСТОЯЩАЯ ПРИЧИНА НАЙДЕНА, это НЕ мы): анализ дампа краша через WinDbg

        // (!analyze -v на C:\Users\Lecoo\Documents\CavesOfQud_RU_Logs\CrashDumps\analyze.log) дал

        // FAILURE_BUCKET_ID: INVALID_POINTER_READ_c0000005_gameoverlayrenderer64.dll!Unknown —

        // падение происходит внутри gameoverlayrenderer64.dll (оверлей Steam), а НЕ в моде. Тот же

        // offset 0x539c2 в ntdll.dll на КАЖДОМ краше сегодня (независимо от того, что отключено в

        // моде) — это гонка в хуке Steam-оверлея на DirectX (OverlayHookD3D3 → GetModuleHandleW),

        // а не рекурсия/переполнение стека в наших Harmony-патчах. Отключение хуков мода иногда

        // "помогало" лишь потому, что снижало нагрузку/рендер-churn и меняло тайминг гонки, а не

        // потому что чинило причину. Все диагностические флаги возвращены в штатное положение —

        // реальный фикс: отключить Steam Overlay для игры (Steam → Свойства игры → Общие → снять

        // "Enable Steam Overlay"), см. память ru-qud-crash-fix-20260705-trade (v11).

        // 2026-07-05/06 (v12): пользователь подтвердил — краш пережил и полный рестарт Steam с

        // оверлеем выключенным (дамп это подтвердил), но настаивает что дело в моде. Возможный

        // механизм: наш код портит память, а падает потом посторонний код (тот же offset каждый

        // раз это скорее подтверждает, чем опровергает — детерминированная порча). Возвращаем в

        // выключенное состояние для чистой точечной проверки PatchPopup (см. флаги выше по файлу).

        public const bool DIAG_DISABLE_TMP_HOOKS = false;



        private const int MaxDepth = 12;



        [ThreadStatic]

        private static int _depth;



        private static volatile bool _loggedOverflow = false;



        public static bool TryEnter()

        {

            if (DIAG_DISABLE_TMP_HOOKS) return false;

            return TryEnterReal();

        }



        private static bool TryEnterReal()

        {

            if (_depth >= MaxDepth)

            {

                if (!_loggedOverflow)

                {

                    _loggedOverflow = true;

                    try

                    {

                        string trace = new System.Diagnostics.StackTrace(1, false).ToString();

                        string msg = "[RussianLocalization] UI text reentrancy depth cap (" + MaxDepth + ") reached — skipping further nested Translate/ForceCyrillicFont calls to avoid native stack overflow. Call chain:\n" + trace;

                        UnityEngine.Debug.LogWarning(msg);

                        if (!string.IsNullOrEmpty(TranslationEngine.CachedModPath))

                        {

                            string p = System.IO.Path.Combine(TranslationEngine.CachedModPath, "reentrancy_diag.txt");

                            System.IO.File.AppendAllText(p, DateTime.Now + "\r\n" + msg + "\r\n\r\n", System.Text.Encoding.UTF8);

                        }

                    }

                    catch { /* диагностика не должна ронять игру */ }

                }

                return false;

            }

            _depth++;

            return true;

        }



        public static void Exit()

        {

            _depth--;

        }

    }



    [HarmonyPatch(typeof(UnityEngine.UI.Text), "text", MethodType.Setter)]
    public static class UnityUIText_Patch
    {
        public static void Prefix(ref string value)
        {
            if (TranslationEngine.Initialized && TranslationEngine.IsEnabled)
            {
                if (!UITextReentrancyGuard.TryEnter()) return;
                try
                {
                    value = TranslationEngine.Translate(value);
                }
                finally
                {
                    UITextReentrancyGuard.Exit();
                }
            }
        }
    }







    [HarmonyPatch(typeof(TMPro.TMP_Text), "text", MethodType.Setter)]
    [HarmonyPriority(100)]
    public static class TMPText_Patch
    {
        public static void Prefix(ref string value)
        {
            if (TranslationEngine.Initialized && TranslationEngine.IsEnabled)
            {
                if (!UITextReentrancyGuard.TryEnter()) return;
                try
                {
                    value = TranslationEngine.Translate(value);
                }
                finally
                {
                    UITextReentrancyGuard.Exit();
                }
            }
        }



        public static void Postfix(TMPro.TMP_Text __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    [HarmonyPatch(typeof(TMPro.TMP_Text), "SetText", new Type[] { typeof(string) })]

    [HarmonyPriority(100)]



    public static class TMPText_SetText_Patch



    {



        public static void Prefix(ref string sourceText)



        {



            if (TranslationEngine.Initialized)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    sourceText = TranslationEngine.Translate(sourceText);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



        public static void Postfix(TMPro.TMP_Text __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    [HarmonyPatch(typeof(TMPro.TMP_Text), "SetText", new Type[] { typeof(string), typeof(bool) })]

    [HarmonyPriority(100)]



    public static class TMPText_SetText_Bool_Patch



    {



        public static void Prefix(ref string sourceText)



        {



            if (TranslationEngine.Initialized)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    sourceText = TranslationEngine.Translate(sourceText);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



        public static void Postfix(TMPro.TMP_Text __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    [HarmonyPatch(typeof(TMPro.TMP_Text), "SetText", new Type[] { typeof(string), typeof(float) })]

    [HarmonyPriority(100)]



    public static class TMPText_SetText_Float1_Patch



    {



        public static void Prefix(ref string sourceText)



        {



            if (TranslationEngine.Initialized)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    sourceText = TranslationEngine.Translate(sourceText);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



        public static void Postfix(TMPro.TMP_Text __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    [HarmonyPatch(typeof(TMPro.TMP_Text), "SetText", new Type[] { typeof(string), typeof(float), typeof(float) })]

    [HarmonyPriority(100)]



    public static class TMPText_SetText_Float2_Patch



    {



        public static void Prefix(ref string sourceText)



        {



            if (TranslationEngine.Initialized)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    sourceText = TranslationEngine.Translate(sourceText);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



        public static void Postfix(TMPro.TMP_Text __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    [HarmonyPatch(typeof(TMPro.TMP_Text), "SetText", new Type[] { typeof(string), typeof(float), typeof(float), typeof(float) })]

    [HarmonyPriority(100)]



    public static class TMPText_SetText_Float3_Patch



    {



        public static void Prefix(ref string sourceText)



        {



            if (TranslationEngine.Initialized)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    sourceText = TranslationEngine.Translate(sourceText);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



        public static void Postfix(TMPro.TMP_Text __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    [HarmonyPatch(typeof(TMPro.TMP_Text), "SetText", new Type[] { typeof(StringBuilder) })]

    [HarmonyPriority(100)]



    public static class TMPText_SetTextStringBuilder_Patch



    {



        public static void Prefix(StringBuilder sourceText)



        {



            if (TranslationEngine.Initialized && sourceText != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    string text = sourceText.ToString();

                    string translated = TranslationEngine.Translate(text);

                    sourceText.Clear();

                    sourceText.Append(translated);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



        public static void Postfix(TMPro.TMP_Text __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    [HarmonyPatch(typeof(TMPro.TextMeshPro), "Awake")]



    public static class TextMeshPro_Awake_Patch



    {



        public static void Postfix(TMPro.TextMeshPro __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    [HarmonyPatch(typeof(TMPro.TextMeshProUGUI), "Awake")]



    public static class TextMeshProUGUI_Awake_Patch



    {



        public static void Postfix(TMPro.TextMeshProUGUI __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    [HarmonyPatch(typeof(TMPro.TMP_Text), "font", MethodType.Setter)]



    public static class TMPText_Font_Patch



    {



        public static void Postfix(TMPro.TMP_Text __instance)



        {



            if (TranslationEngine.Initialized && __instance != null)



            {



                if (!UITextReentrancyGuard.TryEnter()) return;

                try

                {

                    FontUtils.ForceCyrillicFont(__instance);

                }

                finally

                {

                    UITextReentrancyGuard.Exit();

                }



            }



        }



    }







    // --- ДИНАМИЧЕСКИЙ ПАТЧ ДЛЯ MODERN UI (UI TOOLKIT / UIELEMENTS) ---



    public static class UIElementsDynamicPatch



    {



        // Prefix для SetValueWithoutNotify(string) — переводим ДО записи в backing field.

// Это срабатывает мгновенно (без 0.5с задержки), потому что Harmony перехватывает

// вызов метода до того, как значение уйдёт в поле.

//

// Сигнатура в Unity 6: SetValueWithoutNotify(System.String newValue). Harmony требует

// ТОЧНОГО совпадения имени параметра с целевым методом — поэтому пишем "newValue",

// а не "value". (Если переименовать в "value", Harmony не найдёт параметр в целевом

// методе и выбросит "Parameter 'value' not found in method" — именно это было в логе.)

        public static void INotifyValueChanged_SetValueWithoutNotify_Prefix(ref string newValue)



        {



            if (!TranslationEngine.Initialized) return;



            if (string.IsNullOrEmpty(newValue)) return;



            // Пропускаем уже переведённые строки (содержат кириллицу) — экономим CPU.

            bool alreadyCyr = false;



            for (int i = 0; i < newValue.Length; i++)



            {



                char c = newValue[i];



                if ((c >= 'Ѐ' && c <= 'ӿ') || c == 'ё' || c == 'Ё') { alreadyCyr = true; break; }



            }



            if (alreadyCyr) return;







            // Переводим через markup-aware путь (Modern UI часто оборачивает текст в <color=…>).

            string translated = TranslationEngine.TranslateMarkup(newValue);



            if (!string.IsNullOrEmpty(translated) && translated != newValue)



            {



                newValue = translated;



            }



        }







        public static void TextElement_Prefix(ref string value)



        {



            if (TranslationEngine.Initialized)



            {



                value = TranslationEngine.Translate(value);



            }



        }







        // 2026-07-05: TranslateVisualTree(root) отключён насовсем. Это рекурсивный обход

        // ВСЕГО дерева VisualElement через рефлексию (GetProperty("children")) БЕЗ лимита

        // глубины, запускаемый синхронно в момент UIDocument.OnEnable — то есть в тот же

        // кадр, когда Unity ещё достраивает/пересобирает виртуализированные строки списка.

        // При открытии торговли с большим инвентарём это стабильно давало access violation

        // 0xc0000005 в ntdll.dll (WER-логи: идентичный краш 02.07/04.07/05.07, всегда на

        // одном и том же смещении) — тот же класс бага, что уже диагностирован и вылечен

        // выше для RuntimeTranslator.WalkVisualTree (см. комментарии у DIAG_DISABLE_RUNTIME_

        // TRANSLATOR): обход дерева мидконструкции нативных UI-объектов через рефлексию.

        // try/catch тут не спасает — access violation нативный, managed-исключение не летит.

        // Функция избыточна: UIElements.TextElement.text уже патчен (TextElement_Prefix) и

        // переводит любой текст в момент его установки, включая новые строки списка лавки.

        public static void UIDocument_OnEnable_Postfix(object __instance)



        {



            return;



        }







        public static void VisualElement_ExecuteDefaultAction_Postfix(object __instance, object evt)



        {



            if (__instance == null || evt == null || !TranslationEngine.Initialized) return;



            try



            {



                System.Type type = __instance.GetType();



                var textProp = type.GetProperty("text", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);



                if (textProp != null && textProp.CanWrite && textProp.PropertyType == typeof(string))



                {



                    string currentText = (string)textProp.GetValue(__instance, null);



                    if (!string.IsNullOrEmpty(currentText))



                    {



                        string translated = TranslationEngine.Translate(currentText);



                        if (translated != currentText)



                        {



                            textProp.SetValue(__instance, translated, null);



                        }



                    }



                }







                var tooltipProp = type.GetProperty("tooltip", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);



                if (tooltipProp != null && tooltipProp.CanWrite && tooltipProp.PropertyType == typeof(string))



                {



                    string currentTooltip = (string)tooltipProp.GetValue(__instance, null);



                    if (!string.IsNullOrEmpty(currentTooltip))



                    {



                        string translated = TranslationEngine.Translate(currentTooltip);



                        if (translated != currentTooltip)



                        {



                            tooltipProp.SetValue(__instance, translated, null);



                        }



                    }



                }



            }



            catch (Exception ex)



            {



                UnityEngine.Debug.LogError("[RussianLocalization] VisualElement_ExecuteDefaultAction_Postfix error: " + ex.ToString());



            }



        }







        public static void TranslateVisualTree(object element)



        {



            if (element == null) return;



            try



            {



                System.Type type = element.GetType();







                var textProp = type.GetProperty("text", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);



                if (textProp != null && textProp.CanWrite && textProp.PropertyType == typeof(string))



                {



                    string currentText = (string)textProp.GetValue(element, null);



                    if (!string.IsNullOrEmpty(currentText))



                    {



                        string translated = TranslationEngine.Translate(currentText);



                        if (translated != currentText)



                        {



                            textProp.SetValue(element, translated, null);



                        }



                    }



                }







                var tooltipProp = type.GetProperty("tooltip", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);



                if (tooltipProp != null && tooltipProp.CanWrite && tooltipProp.PropertyType == typeof(string))



                {



                    string currentTooltip = (string)tooltipProp.GetValue(element, null);



                    if (!string.IsNullOrEmpty(currentTooltip))



                    {



                        string translated = TranslationEngine.Translate(currentTooltip);



                        if (translated != currentTooltip)



                        {



                            tooltipProp.SetValue(element, translated, null);



                        }



                    }



                }







                var childrenProp = type.GetProperty("children", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);



                if (childrenProp != null)



                {



                    var children = childrenProp.GetValue(element, null) as System.Collections.IEnumerable;



                    if (children != null)



                    {



                        foreach (var child in children)



                        {



                            TranslateVisualTree(child);



                        }



                    }



                }



            }



            catch (Exception ex)



            {



                UnityEngine.Debug.LogError("[RussianLocalization] TranslateVisualTree error: " + ex.ToString());



            }



        }



    }







    // --- ПАТЧИ ДЛЯ КЛАССИЧЕСКОГО ASCII-БУФЕРА (SCREENBUFFER) ---



    [HarmonyPatch(typeof(ConsoleLib.Console.ScreenBuffer))]



    public static class ScreenBuffer_Patch



    {



        // Диагностический кэш для лога "уже-кириллица-в-ScreenBuffer". Ограничен по размеру,

        // чтобы не разрастаться бесконтрольно при длинных сессиях.

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _asciiInCyrSeen

            = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();

        private const int AsciiInCyrSeenCap = 2048;



        // Записывает в <ModPath>/ascii_input_cyrillic.txt строки, пришедшие в ScreenBuffer.Write

        // уже содержащими кириллицу. Это диагностика: если лог пуст — движок сначала зовёт наш Translate,

        // если непуст — игра где-то по дороге уже сама частично перевела / подмешала кириллицу.

        private static void LogAsciiInputAlreadyCyrillic(string marker, string value)

        {

            try

            {

                if (string.IsNullOrEmpty(value)) return;

                bool hasCyr = false;

                for (int i = 0; i < value.Length; i++)

                {

                    char c = value[i];

                    if ((c >= 'Ѐ' && c <= 'ӿ') || c == 'ё' || c == 'Ё')

                    {

                        hasCyr = true; break;

                    }

                }

                if (!hasCyr) return;



                string trimmed = value.Trim();

                if (trimmed.Length < 2) return;



                if (_asciiInCyrSeen.Count > AsciiInCyrSeenCap) return;

                if (!_asciiInCyrSeen.TryAdd(trimmed, 0)) return;



                string entry = "[" + marker + "] " + trimmed + Environment.NewLine;

                // Пишем в Documents\CavesOfQud_RU_Logs, а не в папку мода: рантайм-логи не должны
                // попадать в публикацию Workshop (та же логика, что в ветке externalLog).

                try

                {

                    string docsDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

                    if (!string.IsNullOrEmpty(docsDir))

                    {

                        if (!Directory.Exists(docsDir)) Directory.CreateDirectory(docsDir);

                        string p = Path.Combine(docsDir, "CavesOfQud_RU_Logs", "ascii_input_cyrillic.txt");

                        System.IO.File.AppendAllText(p, entry, System.Text.Encoding.UTF8);

                    }

                }

                catch { /* некритично — диагностика */ }

            }

            catch { /* никогда не ломаем игровой цикл из-за лога */ }

        }



        // 2026-07-05 (v2): те же Write/WriteAt-префиксы падали с идентичным access violation

        // 0xc0000005 в ntdll.dll, что и Description.get_Short/get_Long (см. Description_Patches

        // выше) — ScreenBuffer.Write у классического ASCII-интерфейса (используется, в частности,

        // экраном торговли) может вызывать сам себя реентрантно при отрисовке составных тайлов

        // (фон + иконка + рамка), и КАЖДЫЙ такой вложенный вызов заново прогонял тяжёлый

        // TranslationEngine.Translate() (десятки regex) поверх уже глубокого игрового стека

        // рендеринга. В большом магазине это стабильно роняло игру прямо на экране торговли.

        // Тот же приём, что и в Description_Patches: ThreadStatic-счётчик глубины, глубже которого

        // просто возвращаем оригинальный (непереведённый) текст, не добавляя стека.

        private const int MaxWriteRecursionDepth = 8;



        [ThreadStatic]

        private static int _writeDepth;



        [HarmonyPrefix]

        [HarmonyPriority(100)]



        [HarmonyPatch("Write", new Type[] { typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(bool) })]



        public static void Write_TilePrefix(ref string RenderString)



        {



            if (TranslationEngine.Initialized && TranslationEngine.IsEnabled)



            {



                LogAsciiInputAlreadyCyrillic("Write(tile)", RenderString);



                if (_writeDepth >= MaxWriteRecursionDepth) return;

                _writeDepth++;

                try

                {

                    string trans = TranslationEngine.Translate(RenderString);

                    RenderString = TranslationEngine.Transliterate(trans);

                }

                finally

                {

                    _writeDepth--;

                }



            }



        }







        [HarmonyPrefix]

        [HarmonyPriority(100)]



        [HarmonyPatch("Write", new Type[] { typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(System.Collections.Generic.List<string>), typeof(int) })]



        public static void Write_Prefix(ref string s)



        {



            if (TranslationEngine.Initialized && TranslationEngine.IsEnabled)



            {



                LogAsciiInputAlreadyCyrillic("Write", s);



                if (_writeDepth >= MaxWriteRecursionDepth) return;

                _writeDepth++;

                try

                {

                    string trans = TranslationEngine.Translate(s);

                    s = TranslationEngine.Transliterate(trans);

                }

                finally

                {

                    _writeDepth--;

                }



            }



        }







        [HarmonyPrefix]

        [HarmonyPriority(100)]



        [HarmonyPatch("WriteAt", new Type[] { typeof(int), typeof(int), typeof(string), typeof(bool) })]



        public static void WriteAt_Prefix1(ref string s)



        {



            if (TranslationEngine.Initialized && TranslationEngine.IsEnabled)



            {



                LogAsciiInputAlreadyCyrillic("WriteAt", s);



                if (_writeDepth >= MaxWriteRecursionDepth) return;

                _writeDepth++;

                try

                {

                    string trans = TranslationEngine.Translate(s);

                    s = TranslationEngine.Transliterate(trans);

                }

                finally

                {

                    _writeDepth--;

                }



            }



        }







        [HarmonyPrefix]

        [HarmonyPriority(100)]



        [HarmonyPatch("WriteAt", new Type[] { typeof(XRL.World.Cell), typeof(string), typeof(bool) })]



        public static void WriteAt_Prefix2(ref string s)



        {



            if (TranslationEngine.Initialized && TranslationEngine.IsEnabled)



            {



                LogAsciiInputAlreadyCyrillic("WriteAt(Cell)", s);



                if (_writeDepth >= MaxWriteRecursionDepth) return;

                _writeDepth++;

                try

                {

                    string trans = TranslationEngine.Translate(s);

                    s = TranslationEngine.Transliterate(trans);

                }

                finally

                {

                    _writeDepth--;

                }



            }



        }







        [HarmonyPrefix]

        [HarmonyPriority(100)]



        [HarmonyPatch("WriteAt", new Type[] { typeof(XRL.World.GameObject), typeof(string), typeof(bool) })]



        public static void WriteAt_Prefix3(ref string s)



        {



            if (TranslationEngine.Initialized && TranslationEngine.IsEnabled)



            {



                LogAsciiInputAlreadyCyrillic("WriteAt(GO)", s);



                if (_writeDepth >= MaxWriteRecursionDepth) return;

                _writeDepth++;

                try

                {

                    string trans = TranslationEngine.Translate(s);

                    s = TranslationEngine.Transliterate(trans);

                }

                finally

                {

                    _writeDepth--;

                }



            }



        }



    }







    // --- ПАТЧИ ДЛЯ КЛАССА ОПИСАНИЙ (DESCRIPTION PART PATCHES) ---



    [HarmonyPatch(typeof(XRL.World.Parts.Description))]



    public static class Description_Patches



    {



        // 2026-07-05: get_Short/get_Long патчатся Harmony-постфиксом БЕЗУСЛОВНО (это

        // атрибутный [HarmonyPatch]-класс — активен всегда, независимо от диагностических

        // флагов RussianLocalization.Initialize). Игра может строить описание предмета

        // РЕКУРСИВНО (например, контейнер описывает вложенные предметы через тот же

        // get_Long/get_Short) — Harmony перехватывает КАЖДЫЙ такой вложенный вызов, и наш

        // Translate() (regex, словарные подстановки, StringBuilder) добавляет заметный расход

        // стека на КАЖДЫЙ уровень этой рекурсии. В большом магазине со сложными/вложенными

        // предметами это стабильно давало access violation 0xc0000005 в ntdll.dll при открытии

        // описания (краш воспроизводился даже с ПОЛНОСТЬЮ отключёнными 5 динамическими хуками

        // мода — то есть дело было именно здесь). Защита по глубине реентрантности: глубже

        // MaxDescriptionRecursionDepth уровней вложенности перевод пропускаем (возвращаем

        // оригинал как есть), чтобы не добавлять стек поверх и без того глубокой игровой рекурсии.

        //

        // 2026-07-05 (v7 — БИСЕКЦИЯ): cap=24 НЕ спас — краш воспроизвёлся сегодня ночью ЕЩЁ РАЗ

        // именно на открытии описания предмета в торговле, уже ПОСЛЕ полного отключения всех

        // 5 динамических хуков (DIAG_DISABLE_20260701_HOOKS=true) — то есть это единственный

        // оставшийся активный переводчик текста описания (игровой загрузчик модов сам патчит все

        // [HarmonyPatch]-классы через PatchAll при компиляции, независимо от кода Initialize —

        // отсюда и работал этот патч, хотя явного PatchAll() в файле нет). Чтобы окончательно

        // подтвердить виновника одним чистым тестом — полный выключатель: при true оба постфикса

        // становятся no-op (описание остаётся английским, но переполнить стек не может).

        // 2026-07-05 (v11): краш в торговле пережил ПОЛНОЕ отключение этого патча + PatchUIElements

        // + всей TMP-группы одновременно — этот патч тоже не виноват. Реальная причина: WinDbg-анализ

        // дампа (см. ru-qud-crash-fix-20260705-trade v11) дал FAILURE_BUCKET_ID указывающий на

        // gameoverlayrenderer64.dll (оверлей Steam), не на код мода. Флаг возвращён в false.

        // 2026-07-05/06 (v12): краш пережил и полный рестарт Steam с оверлеем выключенным —

        // выключаем этот патч снова для чистой точечной проверки ТОЛЬКО PatchPopup.

        public const bool DIAG_DISABLE_DESCRIPTION_HOOKS = false;



        private const int MaxDescriptionRecursionDepth = 24;



        [ThreadStatic]

        private static int _descriptionDepth;



        [HarmonyPostfix]



        [HarmonyPatch("get_Short")]



        public static void get_Short_Postfix(ref string __result)
        {
            if (DIAG_DISABLE_DESCRIPTION_HOOKS) return;
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || string.IsNullOrEmpty(__result)) return;
            if (_descriptionDepth >= MaxDescriptionRecursionDepth) return;

            _descriptionDepth++;
            try
            {
                __result = TranslationEngine.Translate(__result);
            }
            finally
            {
                _descriptionDepth--;
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch("get_Long")]
        public static void get_Long_Postfix(ref string __result)
        {
            if (DIAG_DISABLE_DESCRIPTION_HOOKS) return;
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || string.IsNullOrEmpty(__result)) return;

            if (_descriptionDepth >= MaxDescriptionRecursionDepth) return;



            _descriptionDepth++;

            try

            {

                __result = TranslationEngine.Translate(__result);

            }

            finally

            {

                _descriptionDepth--;

            }

        }

    }



    // --- ПАТЧИ ДЛЯ TRANSLATION OF MEMORY DATABASES ---



    // ============================================================

    // СПРАВКА (Base/Manual.xml) — перевод страницы ДО подстановки клавиш.

    //

    // Цепочка отрисовки: XRLManualPage.GetData() -> HelpScreen.HelpMenu() кладёт результат в

    // HelpDataRow.HelpText -> HelpRow.setData() заменяет ~CmdLook и т.п. на {{hotkey|...}} по

    // текущей раскладке игрока -> UITextSkin.text + Apply().

    //

    // Перехватывать в конце (на Apply) для страниц с ~Cmd-токенами бесполезно: к тому моменту

    // текст уже зависит от раскладки, и точное совпадение по словарю не сойдётся. Поэтому

    // переводим на входе — здесь страница ещё ровно такая, как в Manual.xml, и ключ стабилен.

    // Перевод обязан сохранять ~Cmd-токены: подстановку клавиш игра сделает сама, уже по русскому

    // тексту.

    //

    // Только точное совпадение: страницы большие (до ~8.5 КБ), полный Translate() с прогоном по

    // patternDictionary вешает игру при открытии справки.

    [HarmonyPatch(typeof(XRL.Help.XRLManualPage))]

    public static class XRLManualPage_GetData_Patch

    {

        [HarmonyPostfix]

        [HarmonyPatch("GetData", new Type[] { typeof(bool) })]

        public static void GetData_Postfix(ref string __result)

        {

            try

            {

                if (!TranslationEngine.Initialized || string.IsNullOrEmpty(__result)) return;



                string translated;

                if (TranslationEngine.TryTranslateExactPreservingPadding(__result, out translated))

                {

                    __result = translated;

                }

            }

            catch { /* справка не должна ронять UI */ }

        }

    }



    [HarmonyPatch(typeof(XRL.World.QuestLoader))]

    public static class QuestLoader_Patch

    {
        private static readonly System.Reflection.FieldInfo QuestGospelField = typeof(XRL.World.Quest).GetField("Gospel");
        private static readonly System.Reflection.FieldInfo QuestHagiographField = typeof(XRL.World.Quest).GetField("Hagiograph");

        [HarmonyPostfix]

        [HarmonyPatch("LoadQuests")]

        public static void LoadQuests_Postfix(XRL.World.QuestLoader __instance)

        {

            if (!TranslationEngine.Initialized || __instance == null) return;

            try

            {

                var quests = __instance.QuestsByID;

                if (quests != null)

                {

                    foreach (var kvp in quests)

                    {

                        var quest = kvp.Value;

                        if (quest == null) continue;

                        

                        if (!string.IsNullOrEmpty(quest.Name))

                            quest.Name = TranslationEngine.TranslateTextStrict(quest.Name);

                        if (!string.IsNullOrEmpty(quest.Accomplishment))

                            quest.Accomplishment = TranslationEngine.TranslateTextStrict(quest.Accomplishment);

                        if (!string.IsNullOrEmpty(quest.Achievement))

                            quest.Achievement = TranslationEngine.TranslateTextStrict(quest.Achievement);

                        if (QuestGospelField != null)
                        {
                            string gospelVal = QuestGospelField.GetValue(quest) as string;
                            if (!string.IsNullOrEmpty(gospelVal))
                                QuestGospelField.SetValue(quest, TranslationEngine.TranslateTextStrict(gospelVal));
                        }
                        if (QuestHagiographField != null)
                        {
                            string hagioVal = QuestHagiographField.GetValue(quest) as string;
                            if (!string.IsNullOrEmpty(hagioVal))
                                QuestHagiographField.SetValue(quest, TranslationEngine.TranslateTextStrict(hagioVal));
                        }

                            

                        if (quest.StepsByID != null)

                        {

                            foreach (var stepKvp in quest.StepsByID)

                            {

                                var step = stepKvp.Value;

                                if (step == null) continue;

                                if (!string.IsNullOrEmpty(step.Name))

                                    step.Name = TranslationEngine.TranslateTextStrict(step.Name);

                                if (!string.IsNullOrEmpty(step.Text))

                                    step.Text = TranslationEngine.TranslateTextStrict(step.Text);

                            }

                        }

                    }

                    UnityEngine.Debug.Log("[RussianLocalization] Translated loaded Quests in memory.");

                }

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] Quest translation error: " + ex.ToString());

            }

        }

    }



    [HarmonyPatch(typeof(XRL.World.Conversations.ConversationLoader))]

    public static class ConversationLoader_Patch

    {

        [HarmonyPostfix]

        [HarmonyPatch("LoadConversations")]

        public static void LoadConversations_Postfix()

        {

            if (!TranslationEngine.Initialized) return;

            try

            {

                var blueprints = XRL.World.Conversations.Conversation.Blueprints;

                if (blueprints != null)

                {

                    foreach (var kvp in blueprints)

                    {

                        TranslateBlueprint(kvp.Value);

                    }

                    UnityEngine.Debug.Log("[RussianLocalization] Translated loaded Conversations in memory.");

                }

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] Conversation translation error: " + ex.ToString());

            }

        }



        private static void TranslateBlueprint(XRL.World.Conversations.ConversationXMLBlueprint blueprint)

        {

            if (blueprint == null) return;

            try

            {

                if (blueprint.Attributes != null && blueprint.Attributes.TryGetValue("Target", out string targetVal) && targetVal == "AboutTheDromad2")

                {

                    if (blueprint.Text == "I do." || blueprint.Text == "I do")

                    {

                        blueprint.Text = "Да, знаю.";

                    }

                    else if (blueprint.Text == "I do not." || blueprint.Text == "I do not")

                    {

                        blueprint.Text = "Нет, не знаю.";

                    }

                    else if (!string.IsNullOrEmpty(blueprint.Text))

                    {

                        blueprint.Text = TranslationEngine.TranslateTextStrict(blueprint.Text);

                    }

                }

                else if (!string.IsNullOrEmpty(blueprint.Text))

                {

                    blueprint.Text = TranslationEngine.TranslateTextStrict(blueprint.Text);

                }

                if (blueprint.Attributes != null && blueprint.Attributes.TryGetValue("text", out string attrText))

                {

                    if (!string.IsNullOrEmpty(attrText))

                    {

                        blueprint.Attributes["text"] = TranslationEngine.TranslateTextStrict(attrText);

                    }

                }

                if (blueprint.Children != null)

                {

                    foreach (var child in blueprint.Children)

                    {

                        TranslateBlueprint(child);

                    }

                }

            }

            catch {}

        }

    }



    [HarmonyPatch(typeof(XRL.World.Skills.SkillFactory))]

    public static class SkillFactory_Patch

    {

        private static bool hasTranslated = false;

        private static readonly object translateLock = new object();



        [HarmonyPostfix]

        [HarmonyPatch("Factory", MethodType.Getter)]

        public static void Factory_Getter_Postfix(XRL.World.Skills.SkillFactory __result)

        {

            if (!TranslationEngine.Initialized || __result == null) return;

            lock (translateLock)

            {

                if (hasTranslated) return;

                hasTranslated = true;

            }

            try

            {

                var skills = __result.SkillList;

                if (skills != null)

                {

                    foreach (var kvp in skills)

                    {

                        var entry = kvp.Value;

                        if (entry == null) continue;

                        if (!string.IsNullOrEmpty(entry.Name))

                            entry.Name = TranslationEngine.TranslateTextStrict(entry.Name);

                        if (!string.IsNullOrEmpty(entry.Description))

                            entry.Description = TranslationEngine.TranslateTextStrict(entry.Description);

                            

                        if (entry.PowerList != null)

                        {

                            foreach (var power in entry.PowerList)

                            {

                                if (power == null) continue;

                                if (!string.IsNullOrEmpty(power.Name))

                                    power.Name = TranslationEngine.TranslateTextStrict(power.Name);

                                if (!string.IsNullOrEmpty(power.Description))

                                    power.Description = TranslationEngine.TranslateTextStrict(power.Description);

                            }

                        }

                    }

                    UnityEngine.Debug.Log("[RussianLocalization] Translated loaded Skills in memory.");

                }

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] Skill translation error: " + ex.ToString());

            }

        }

    }



    // 2026-12-11: в 2.0.213 (Diaspora) у GenotypeFactory больше нет Init —
    // Harmony-патч отключён, чтобы не сыпать MODERROR при загрузке.
    public static class GenotypeFactory_Patch

    {

        public static void Init_Postfix()

        {

            if (!TranslationEngine.Initialized) return;

            try

            {

                var genotypes = XRL.GenotypeFactory.GenotypesByName;

                if (genotypes != null)

                {

                    foreach (var kvp in genotypes)

                    {

                        var entry = kvp.Value;

                        if (entry == null) continue;

                        // 2026-12-11: API 2.0.213 (Diaspora): у GenotypeEntry больше нет
                        // DisplayName/ExtraInfo — читаем через рефлексию, чтобы мод
                        // работал и на старых, и на новых сборках.
                        var genotypeType = entry.GetType();
                        var titleField = genotypeType.GetField("Title");
                        if (titleField != null)
                        {
                            string title = titleField.GetValue(entry) as string;
                            if (!string.IsNullOrEmpty(title))
                                titleField.SetValue(entry, TranslationEngine.TranslateTextStrict(title));
                        }
                        var displayField = genotypeType.GetField("DisplayName");
                        if (displayField != null)
                        {
                            string display = displayField.GetValue(entry) as string;
                            if (!string.IsNullOrEmpty(display))
                                displayField.SetValue(entry, TranslationEngine.TranslateTextStrict(display));
                        }
                        var extraField = genotypeType.GetField("ExtraInfo");
                        if (extraField != null)
                        {
                            var extra = extraField.GetValue(entry) as System.Collections.IList;
                            if (extra != null)
                            {
                                for (int i = 0; i < extra.Count; i++)
                                {
                                    string line = extra[i] as string;
                                    if (!string.IsNullOrEmpty(line))
                                        extra[i] = TranslationEngine.TranslateTextStrict(line);
                                }
                            }
                        }

                    }

                    UnityEngine.Debug.Log("[RussianLocalization] Translated loaded Genotypes in memory.");

                }

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] Genotype translation error: " + ex.ToString());

            }

        }

    }



    // 2026-12-11: в 2.0.213 Classes/Subtypes — статические поля, а не getter'ы.
    // Патчи на getter'ы отключены, иначе MODERROR и срыв PatchAll.
    public static class SubtypeFactory_Patch

    {

        // __result типизирован как object, а не List<SubtypeEntry>: в разных версиях игры

        // геттер Classes возвращает разный тип (SubtypeEntry vs SubtypeClass). Жёсткий тип

        // ломает привязку Harmony ("Cannot assign method return type"), а это прерывает весь

        // PatchAll и отключает все патчи, объявленные ниже (история, деревни, хоткей F1).

        // Поэтому работаем через рефлексию — это совместимо с любой версией.

        // 2026-12-11: getter'ы Classes/Subtypes больше не существуют — методы оставлены
        // без Harmony-атрибутов, чтобы PatchAll не падал. Перевод подтипов — на словаре.
        public static void Classes_Getter_Postfix(object __result)

        {

            TranslateSubtypes(__result);

        }



        public static void Subtypes_Getter_Postfix(object __result)

        {

            TranslateSubtypes(__result);

        }



        private static string GetStr(object obj, string member)

        {

            var t = obj.GetType();

            var f = t.GetField(member);

            if (f != null && f.FieldType == typeof(string)) return f.GetValue(obj) as string;

            var p = t.GetProperty(member);

            if (p != null && p.PropertyType == typeof(string) && p.CanRead) return p.GetValue(obj) as string;

            return null;

        }



        private static void SetStr(object obj, string member, string value)

        {

            var t = obj.GetType();

            var f = t.GetField(member);

            if (f != null && f.FieldType == typeof(string)) { f.SetValue(obj, value); return; }

            var p = t.GetProperty(member);

            if (p != null && p.PropertyType == typeof(string) && p.CanWrite) p.SetValue(obj, value);

        }



        private static void TranslateSubtypes(object resultObj)

        {

            if (!TranslationEngine.Initialized) return;

            var subtypes = resultObj as System.Collections.IEnumerable;

            if (subtypes == null) return;

            try

            {

                foreach (var entry in subtypes)

                {

                    if (entry == null) continue;

                    string dn = GetStr(entry, "DisplayName");

                    if (!string.IsNullOrEmpty(dn))

                        SetStr(entry, "DisplayName", TranslationEngine.TranslateTextStrict(dn));



                    var ei = entry.GetType().GetField("ExtraInfo");

                    if (ei != null)

                    {

                        var lst = ei.GetValue(entry) as System.Collections.Generic.List<string>;

                        if (lst != null)

                        {

                            for (int i = 0; i < lst.Count; i++)

                            {

                                if (!string.IsNullOrEmpty(lst[i]))

                                    lst[i] = TranslationEngine.TranslateTextStrict(lst[i]);

                            }

                        }

                    }

                }

            }

            catch (Exception ex)

            {

                UnityEngine.Debug.LogError("[RussianLocalization] Subtype translation error: " + ex.ToString());

            }

        }

    }



    // 2026-12-11: в 2.0.213 у MutationFactory нет Init; патч отключён.
    // TranslateMutations() вызывается из общего хука инициализации.

    // 2.0.213: ModManager.ResetModSensitiveStaticCaches() вызывает [ModSensitiveCacheInit]
    // TemplateFactory.Init(), который делает Repository.Clear() и перечитывает ТОЛЬКО
    // XML с корнем "templates". Шаблоны описаний мутаций ("Mutation.<Name>.Description")
    // и способностей ("ActivatedAbility.<Command>") регистрируются из других корней
    // (Mutations.xml / ActivatedAbilities.xml) при загрузке данных и после этого сброса
    // теряются — в итоге в экране создания персонажа вместо описания показывается
    // литерал "<description>" (fallback BaseMutation.GetDescription()).
    // Восстанавливаем их сразу после каждого сброса кэшей.
    [XRL.HasModSensitiveStaticCache]
    // 2.0.213.28: API снова изменился (ModManager.AfterModSensitiveReset, XmlDataHelper.Strict,
    // HandleNodes(...) и namespace TemplateFactory стали недоступны на этапе компиляции).
    // Поэтому весь доступ — только через рефлексию: мод компилируется на любой 2.0.213.x,
    // а если API нет — восстановление шаблонов просто тихо пропускается.
    // 2.0.213.28: определяем наличие DLC Diaspora только через рефлексию —
    // мод должен одинаково работать и с DLC, и без него.


    public static class ExternalTemplateRestore
    {
        private static bool _busy;
        private static bool _subscribed;
        private static int _count;
        private static System.Reflection.MethodInfo _loadTemplate;

        public static void Subscribe()
        {
            if (_subscribed) return;
            _subscribed = true;
            try
            {
                var ev = typeof(XRL.ModManager).GetEvent("AfterModSensitiveReset",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (ev == null) return;
                var handler = typeof(ExternalTemplateRestore).GetMethod("Restore",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (handler == null) return;
                var del = System.Delegate.CreateDelegate(ev.EventHandlerType, handler);
                ev.AddEventHandler(null, del);
            }
            catch { /* старые/новые версии без события */ }
        }

        public static void Restore()
        {
            if (_busy) return;
            _busy = true;
            _count = 0;
            try
            {
                RestoreRoot("mutations", "mutation");
                RestoreRoot("activatedabilities", "ability");
                if (_count > 0)
                    UnityEngine.Debug.Log("[RussianLocalization] External templates restored: " + _count);
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[RussianLocalization] External template restore: " + ex.Message);
            }
            finally { _busy = false; }
        }

        private static System.Reflection.MethodInfo LoadTemplateMethod()
        {
            if (_loadTemplate != null) return _loadTemplate;
            try
            {
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    System.Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types; }
                    catch { continue; }
                    foreach (var t in types)
                    {
                        if (t == null || t.Name != "TemplateFactory") continue;
                        var mi = t.GetMethod("LoadTemplateFromExternal",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                        if (mi == null) continue;
                        var ps = mi.GetParameters();
                        if (ps.Length != 2 || ps[0].ParameterType != typeof(string)) continue;
                        _loadTemplate = mi;
                        return mi;
                    }
                }
            }
            catch { }
            return null;
        }

        private static void RestoreRoot(string root, string element)
        {
            var mi = LoadTemplateMethod();
            if (mi == null) return;
            try
            {
                var dm = typeof(XRL.DataManager);
                var yield = dm.GetMethod("YieldXMLStreamsWithRoot",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (yield == null) return;
                var seq = yield.Invoke(null, new object[] { root }) as System.Collections.IEnumerable;
                if (seq == null) return;
                foreach (var stream in seq)
                {
                    var xml = stream as XRL.XmlDataHelper;
                    if (xml == null) continue;
                    RestoreStream(xml, element, mi);
                }
            }
            catch { }
        }

        private static void RestoreStream(XRL.XmlDataHelper xml, string element, System.Reflection.MethodInfo mi)
        {
            try
            {
                string current = null;
                while (xml.Read())
                {
                    if (xml.NodeType == System.Xml.XmlNodeType.Element)
                    {
                        if (xml.Name == element)
                        {
                            current = element == "ability" ? xml.GetAttribute("Command") : xml.GetAttribute("Name");
                        }
                        else if (!string.IsNullOrEmpty(current) &&
                                 (xml.Name == "description" || xml.Name == "leveltext"))
                        {
                            string id;
                            if (element == "ability")
                                id = "ActivatedAbility." + current;
                            else
                                id = "Mutation." + current + (xml.Name == "leveltext" ? ".LevelText" : ".Description");
                            try
                            {
                                mi.Invoke(null, new object[] { id, xml });
                                _count++;
                            }
                            catch { }
                        }
                    }
                    else if (xml.NodeType == System.Xml.XmlNodeType.EndElement && xml.Name == element)
                    {
                        current = null;
                    }
                }
            }
            catch { }
        }
    }

    public static class TranslationSelfTest
    {
        private static readonly System.Text.RegularExpressions.Regex TokenRx =
            new System.Text.RegularExpressions.Regex(@"\{\{[^{}]*\}\}|\[\[|\]\]|<[^>]+>|=[^=\s][^=]*=|\n|\u25b6",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex CyrRx =
            new System.Text.RegularExpressions.Regex(@"[\u0400-\u04FF]",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex LatinWordRx =
            new System.Text.RegularExpressions.Regex(@"[A-Za-z]{3,}",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static List<string> Tokens(string s)
        {
            var list = new List<string>();
            foreach (System.Text.RegularExpressions.Match m in TokenRx.Matches(s ?? ""))
            {
                string v = m.Value;
                if (v.StartsWith("{{", StringComparison.Ordinal))
                {
                    // Сравниваем только имя тега: {{fiery|flaming}} и {{fiery|пламенный}} — одна форма.
                    int bar = v.IndexOf('|');
                    v = bar >= 0 ? v.Substring(0, bar + 1) : v;
                }
                list.Add(v);
            }
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        public static void RunIfRequested()
        {
            try
            {
                string dir = TranslationEngine.CachedModPath;
                if (string.IsNullOrEmpty(dir)) return;
                string inPath = System.IO.Path.Combine(dir, "selftest_input.json");
                if (!System.IO.File.Exists(inPath)) return;

                string raw = System.IO.File.ReadAllText(inPath, System.Text.Encoding.UTF8);
                object parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<object>(raw);

                var input = new List<string>();
                if (parsed is Newtonsoft.Json.Linq.JArray jarr)
                {
                    foreach (var t in jarr) if (t != null) input.Add(t.ToString());
                }
                else if (parsed is Newtonsoft.Json.Linq.JObject jobj && jobj["strings"] is Newtonsoft.Json.Linq.JArray jarr2)
                {
                    foreach (var t in jarr2) if (t != null) input.Add(t.ToString());
                }
                if (input.Count == 0)
                {
                    UnityEngine.Debug.LogWarning("[RussianLocalization] selftest: no strings in selftest_input.json");
                    return;
                }

                var results = new List<Dictionary<string, object>>(input.Count);
                int changed = 0, cyr = 0, tokenBad = 0, latinLeft = 0;

                foreach (string s in input)
                {
                    string tr = TranslationEngine.Translate(s);
                    if (string.IsNullOrEmpty(tr)) tr = s;

                    bool isChanged = !string.Equals(tr, s, StringComparison.Ordinal);
                    bool hasCyr = CyrRx.IsMatch(tr);
                    var tin = Tokens(s);
                    var tout = Tokens(tr);
                    bool tokensOk = tin.Count == tout.Count;
                    if (tokensOk)
                    {
                        for (int i = 0; i < tin.Count; i++)
                        {
                            if (!string.Equals(tin[i], tout[i], StringComparison.Ordinal)) { tokensOk = false; break; }
                        }
                    }

                    var latin = new List<string>();
                    foreach (System.Text.RegularExpressions.Match m in LatinWordRx.Matches(TokenRx.Replace(tr, " ")))
                        latin.Add(m.Value);

                    if (isChanged) changed++;
                    if (hasCyr) cyr++;
                    if (!tokensOk) tokenBad++;
                    if (latin.Count > 0) latinLeft++;

                    results.Add(new Dictionary<string, object>
                    {
                        { "in", s },
                        { "out", tr },
                        { "changed", isChanged },
                        { "cyr", hasCyr },
                        { "tokensOk", tokensOk },
                        { "latin", latin },
                    });
                }

                string outPath = System.IO.Path.Combine(dir, "selftest_output.json");
                System.IO.File.WriteAllText(outPath,
                    Newtonsoft.Json.JsonConvert.SerializeObject(results, Newtonsoft.Json.Formatting.Indented),
                    new System.Text.UTF8Encoding(false));

                UnityEngine.Debug.Log("[RussianLocalization] SELFTEST: " + input.Count + " strings, changed=" + changed
                    + ", cyr=" + cyr + ", tokenMismatch=" + tokenBad + ", withLatin=" + latinLeft
                    + " -> " + outPath);
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogError("[RussianLocalization] SELFTEST failed: " + ex);
            }
        }
    }

    public static class MutationFactory_Patch
    {
        private static bool _done;
        private static bool _inProgress;

        // The category ID is used by the game. Only localize the five stock headings.
        private static string TranslateCategoryHeading(string heading)
        {
            switch (heading)
            {
                case "{{W|Morphotypes}}": return "{{W|Морфотипы}}";
                case "{{G|Physical Mutations}}": return "{{G|Физические мутации}}";
                case "{{R|Physical Defects}}": return "{{R|Физические дефекты}}";
                case "{{G|Mental Mutations}}": return "{{G|Ментальные мутации}}";
                case "{{R|Mental Defects}}": return "{{R|Психические дефекты}}";
                default: return heading;
            }
        }

        // Переводит строковый член (поле ИЛИ записываемое свойство) на месте.
        // Безопасно: если члена нет или он не записываемая строка — ничего не делает.
        private static void TrMember(object obj, string member)
        {
            if (obj == null) return;
            var t = obj.GetType();
            var f = t.GetField(member);
            if (f != null && f.FieldType == typeof(string))
            {
                var v = f.GetValue(obj) as string;
                if (!string.IsNullOrEmpty(v))
                    f.SetValue(obj, TranslationEngine.TranslateTextStrict(v));
                return;
            }
            var p = t.GetProperty(member);
            if (p != null && p.PropertyType == typeof(string) && p.CanRead && p.CanWrite)
            {
                var v = p.GetValue(obj) as string;
                if (!string.IsNullOrEmpty(v))
                    p.SetValue(obj, TranslationEngine.TranslateTextStrict(v));
            }
        }

        public static void Init_Postfix()
        {
            TranslateMutations();
        }

        public static void TranslateMutations()
        {
            if (_done || _inProgress || !TranslationEngine.Initialized) return;
            _inProgress = true;
            try
            {
                // 2026-12-11: MutationFactory.CheckInit удалён в 2.0.213 — инициализация
                // больше не нужна, фабрика готова к этому моменту.

                // Translate stock headings without changing category IDs.
                foreach (var category in XRL.MutationFactory.Categories)
                    category.DisplayName = TranslateCategoryHeading(category.DisplayName);

                // Записи мутаций: имя (XMLDisplayName) + описания. Name/Class/Type НЕ трогаем (это id).
                System.Collections.IEnumerable mutations = null;
                // 2.0.213: Mutations — публичное поле Rack<MutationEntry>; старый путь
                // через GetMutationEntries давал AmbiguousMatchException (две перегрузки).
                var fMutations = typeof(XRL.MutationFactory).GetField("Mutations", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (fMutations != null)
                {
                    try { mutations = fMutations.GetValue(null) as System.Collections.IEnumerable; } catch { }
                }
                if (mutations == null)
                {
                    var fByName = typeof(XRL.MutationFactory).GetField("MutationsByName", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    if (fByName != null)
                    {
                        try { mutations = fByName.GetValue(null) as System.Collections.IEnumerable; } catch { }
                    }
                }
                if (mutations == null)
                {
                    var pByName = typeof(XRL.MutationFactory).GetProperty("MutationsByName", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    if (pByName != null)
                    {
                        try { mutations = pByName.GetValue(null) as System.Collections.IEnumerable; } catch { }
                    }
                }
                if (mutations == null)
                {
                    foreach (var m in typeof(XRL.MutationFactory).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                    {
                        if (m.Name == "GetMutationEntries" && m.GetParameters().Length == 0)
                        {
                            try { mutations = m.Invoke(null, null) as System.Collections.IEnumerable; } catch { }
                            break;
                        }
                    }
                }

                if (mutations != null)
                {
                    int count = 0;
                    foreach (var item in mutations)
                    {
                        object e = item;
                        if (item is System.Collections.DictionaryEntry de) e = de.Value;
                        if (e == null) continue;

                        TrMember(e, "XMLDisplayName");
                        // DisplayName is a writable alias for the internal Name; never set it.
                        TrMember(e, "Help");
                        TrMember(e, "Snippet");
                        TrMember(e, "BearerDescription");
                        count++;
                    }

                    if (count > 0)
                    {
                        _done = true;
                        UnityEngine.Debug.Log("[RussianLocalization] Translated loaded Mutations in memory (" + count + " entries).");
                    }
                }
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogError("[RussianLocalization] Mutation translation error: " + ex.ToString());
            }
            finally
            {
                _inProgress = false;
            }
        }

    }



    // HistoricStringExpander_Patch удалён: слепой перевод ExpandString
    // ломал генерацию мира и султанов (переводил внутренние spice-ключи вроде 'wealth' -> 'богатство').
    // Корректный перевод истории выполняется через HistoricStringExpander_ExpandQuery_Patch в HistoryPatches.cs.



    public static class HistoryAPI_Patch

    {

        public static void ExpandVillageText_Postfix1(ref string __result)

        {

            if (TranslationEngine.Initialized && !string.IsNullOrEmpty(__result))

            {

                __result = TranslationEngine.Translate(__result);

            }

        }



        public static void ExpandVillageText_Postfix2(StringBuilder Text)

        {

            if (TranslationEngine.Initialized && Text != null && Text.Length > 0)

            {

                string original = Text.ToString();

                string translated = TranslationEngine.Translate(original);

                if (translated != original)

                {

                    Text.Clear();

                    Text.Append(translated);

                }

            }

        }

    }







    [HarmonyPatch(typeof(XRL.UI.Look))]

    public static class Look_Patch

    {

        [HarmonyPostfix]

        [HarmonyPatch("GenerateTooltipContent", new Type[] { typeof(XRL.World.GameObject) })]

        public static void GenerateTooltipContent_Postfix(ref string __result)

        {

            if (TranslationEngine.Initialized && TranslationEngine.IsEnabled && !string.IsNullOrEmpty(__result))

            {

                // FIX B3 (2026-07-20): дебаг-запись в generate_tooltip_output.txt — только при флаге

                if (TranslationEngine.DebugFileLogging)

                {

                    try

                    {

                        string path = Path.Combine(TranslationEngine.CachedModPath, "generate_tooltip_output.txt");

                        File.AppendAllText(path, "--- TOOLTIP START ---\n" + __result + "\n--- TOOLTIP END ---\n", Encoding.UTF8);

                    }

                    catch {}

                }



                __result = TranslationEngine.Translate(__result);

            }

        }

    }



    // Показ окна о двойной установке. Окно показывает копия-ПОБЕДИТЕЛЬ: у проигравшей

    // нет ни одного хука (она вышла из Initialize до патчинга), а победитель полностью

    // инициализирован и уже знает о дубликатах — он их перечислял.

    //

    // Момент показа: [CallAfterGameLoaded], то есть при входе в игру, а не в главном

    // меню. Готового хука «UI ожил на главном меню» у Qud нет, а самодельный на

    // MonoBehaviour.Update со счётчиком кадров — ровно тот класс кода, который в этом

    // моде уже дважды приводил к крашам на загрузке (см. историю RuntimeTranslator).

    // После фикса игра запускается нормально, так что до загрузки персонажа игрок дойдёт.

    [HasCallAfterGameLoaded]

    public static class DuplicateInstallNotice

    {

        [CallAfterGameLoaded]

        public static void OnGameLoaded()

        {

            try { TranslationEngine.ShowDuplicateInstallNoticeOnce(); }

            catch { /* уведомление не должно ломать загрузку игры */ }

            // 2026-12-11: имена способностей в старых сейвах сохранены по-английски
            // (AddAbility отрабатывает только при создании). Переводим загруженные.
            try { TranslationEngine.RetranslateLoadedAbilities(); }

            catch { }

        }

    }



}



