using System;
using System.Collections.Generic;

namespace RussianLocalization
{
    /// <summary>
    /// Всё, что относится к DLC Diaspora. Файл подключается автоматически;
    /// при отсутствии DLC его методы просто не находят данных и ничего не делают.
    /// </summary>
    public static class DiasporaSupport
    {
        private static bool? _diaspora;

        public static bool HasDiaspora()
        {
            if (_diaspora.HasValue) return _diaspora.Value;
            bool found = false;
            try
            {
                var f = typeof(XRL.ModManager).GetField("ActiveMods",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                var seq = f != null ? f.GetValue(null) as System.Collections.IEnumerable : null;
                if (seq != null)
                {
                    foreach (var mod in seq)
                    {
                        if (mod == null) continue;
                        var t = mod.GetType();
                        foreach (var member in new[] { "ID", "Name", "FolderName", "Title" })
                        {
                            string v = null;
                            try
                            {
                                var p = t.GetProperty(member, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                if (p != null) v = p.GetValue(mod) as string;
                                else
                                {
                                    var fl = t.GetField(member, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                    if (fl != null) v = fl.GetValue(mod) as string;
                                }
                            }
                            catch { }
                            if (!string.IsNullOrEmpty(v) && v.IndexOf("Diaspora", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                found = true;
                                break;
                            }
                        }
                        if (found) break;
                    }
                }
            }
            catch { }
            _diaspora = found;
            return found;
        }
    

        // --- Diaspora: вступления «Wilds» (desert canyon / hill / salt marsh / salt dunes / jungle)
        // Игра подставляет дату в английский шаблон Origins\Wilds.xml ДО перевода,
        // поэтому ключи "On the =day= of =month=..." не совпадают. Собираем сами.
        private static readonly System.Text.RegularExpressions.Regex WildsOpeningStory =
            new System.Text.RegularExpressions.Regex(
                @"On the (?<day>\d{1,2})(?:st|nd|rd|th|-[a-zA-Zа-яА-Я]{1,3})?[ \t]+(?:of[ \t]+)?[""'‘’]?(?<month>[^\r\n,]{2,40}?),[ \t]+(?<body>[^\r\n]*)",
                System.Text.RegularExpressions.RegexOptions.Compiled |
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static readonly Dictionary<string, string> RussianMonthNames =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Nivvun Ut", "Ниввун Ут" }, { "Iyur Ut", "Июр Ут" },
                { "Simmun Ut", "Симмун Ут" }, { "Tuum Ut", "Туум Ут" },
                { "Ubu Ut", "Убу Ут" }, { "Uulu Ut", "Уулу Ут" },
                { "Ut yara Ux", "Ут яра Укс" }, { "Tishru i Ux", "Тишру I Укс" },
                { "Tishru ii Ux", "Тишру II Укс" }, { "Kisu Ux", "Кису Укс" },
                { "Tebet Ux", "Тебет Укс" }, { "Shwut Ux", "Швут Укс" },
                { "Uru Ux", "Уру Укс" }
            };

        private static string RussianMonthName(string month)
        {
            month = (month ?? string.Empty).Trim().Trim('"', '\'', '\u2018', '\u2019');
            if (month.Length == 0) return month;
            if (TranslationEngine.ContainsCyrillicInternal(month)) return month;
            string ru;
            if (RussianMonthNames.TryGetValue(month, out ru)) return ru;
            ru = TranslationEngine.TranslateText(month);
            return !string.IsNullOrEmpty(ru) && TranslationEngine.ContainsCyrillicInternal(ru) ? ru : month;
        }

        private const string WildsHorizonRu =
            "На горизонте {{r|джунгли Куда}} душат хромовые шпили и ржавые арки, вдавливая их в землю. " +
            "А ещё дальше легендарное {{C|Веретено}} поднимается над этой сумятицей и пронзает небо, исчерченное лентами облаков.";

        private const string WildsAllAroundRu =
            "Со всех сторон {{r|джунгли Куда}} душат хромовые шпили и ржавые арки, вдавливая их в землю. " +
            "А ещё дальше, на горизонте, легендарное {{C|Веретено}} поднимается над этой сумятицей и пронзает небо, исчерченное лентами облаков.";

        public static bool TryTranslateWildsOpeningStory(string text, out string result)
        {
            result = null;
            if (string.IsNullOrEmpty(text)) return false;
            if (text.IndexOf("far rim of", StringComparison.OrdinalIgnoreCase) < 0) return false;
            if (text.IndexOf("Moghra'yi", StringComparison.OrdinalIgnoreCase) < 0
                && text.IndexOf("Мограйи", StringComparison.OrdinalIgnoreCase) < 0) return false;

            var m = WildsOpeningStory.Match(text);
            if (!m.Success) return false;

            string body = m.Groups["body"].Value;
            string scene;
            if (body.IndexOf("stratified shale", StringComparison.OrdinalIgnoreCase) >= 0)
                scene = "вы пробираетесь через слоистый сланец";
            else if (body.IndexOf("gentle hill", StringComparison.OrdinalIgnoreCase) >= 0)
                scene = "вы поднимаетесь на пологий холм";
            else if (body.IndexOf("brine marshes", StringComparison.OrdinalIgnoreCase) >= 0)
                scene = "вы нежитесь в рассольных болотах";
            else if (body.IndexOf("white dunes", StringComparison.OrdinalIgnoreCase) >= 0)
                scene = "вы нежитесь среди белых дюн";
            else if (body.IndexOf("verdant patch", StringComparison.OrdinalIgnoreCase) >= 0
                  || body.IndexOf("loam", StringComparison.OrdinalIgnoreCase) >= 0)
                scene = "вы пересекаете зеленеющий участок суглинка";
            else
                return false;

            string first = "В " + m.Groups["day"].Value + "-й день месяца " +
                           RussianMonthName(m.Groups["month"].Value) + " " + scene +
                           " на дальнем краю {{Y|Мограйи, Великой Соляной Пустыни}}.";

            int nl = text.IndexOf('\n');
            string rest = nl >= 0 ? text.Substring(nl + 1).Trim('\r', '\n', ' ', '\t') : string.Empty;

            string second;
            if (rest.Length == 0)
                second = string.Empty;
            else if (rest.IndexOf("All around you", StringComparison.OrdinalIgnoreCase) >= 0)
                second = WildsAllAroundRu;
            else if (rest.IndexOf("strangle chrome steeples", StringComparison.OrdinalIgnoreCase) >= 0)
                second = WildsHorizonRu;
            else
            {
                string tr = TranslationEngine.Translate(rest);
                second = !string.IsNullOrEmpty(tr) && TranslationEngine.ContainsCyrillicInternal(tr) ? tr : WildsHorizonRu;
            }

            result = second.Length > 0 ? first + "\n\n" + second : first;
            return true;
        }
    }
}



