using System;
using System.Reflection;
using HarmonyLib;

namespace RussianLocalization
{
    // Random player names at character creation. Only replaces names produced by
    // QudGameBootModule.GenerateName, never a name the player typed manually.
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
            __result = RussianNameGenerator.Generate();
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
            __result = RussianNameGenerator.Generate();
        }
    }

    internal static class RussianNameGenerator
    {
        private static readonly string[] MaleFirst =
        {
            "Азарий", "Богдан", "Велимир", "Влас", "Гордей", "Добрыня", "Ерофей", "Ждан",
            "Злат", "Игнат", "Казимир", "Любомир", "Мирослав", "Нестор", "Остап", "Пересвет",
            "Радомир", "Ратибор", "Светозар", "Тихон", "Устин", "Харитон", "Ярополк", "Ярослав",
            "Вельмир", "Даромир", "Зоран", "Кузьма", "Ладомир", "Мстислав", "Олег", "Пров",
            "Руслан", "Святогор", "Твердислав", "Храбр", "Чеслав", "Ян", "Яромир", "Борислав"
        };

        private static readonly string[] FemaleFirst =
        {
            "Агафья", "Белоглаза", "Весна", "Голуба", "Дарёна", "Есения", "Ждана", "Заря",
            "Искра", "Лада", "Любава", "Мирослава", "Надежа", "Отрада", "Рада", "Светлана",
            "Тихомира", "Услада", "Ярина", "Велина", "Доброгнева", "Злата", "Красава", "Любомира",
            "Млада", "Пересвета", "Радмила", "Светозара", "Славица", "Тверда", "Хвала", "Чернава",
            "Ясна", "Беляна", "Влада", "Гордана", "Душана", "Живана", "Зорица", "Мила"
        };

        private static readonly string[] MaleEpithet =
        {
            "Тихий", "Зоркий", "Косой", "Мудрый", "Хромой", "Быстрый", "Седой", "Грозный",
            "Ловкий", "Упрямый", "Вещий", "Странник", "Пустынник", "Солевар", "Кузнец", "Ловчий",
            "Звездочёт", "Книжник", "Мечник", "Водонос"
        };

        private static readonly string[] FemaleEpithet =
        {
            "Тихая", "Зоркая", "Косая", "Мудрая", "Хромая", "Быстрая", "Седая", "Грозная",
            "Ловкая", "Упрямая", "Вещая", "Странница", "Пустынница", "Солеварка", "Кузнечиха", "Ловчая",
            "Звездочётка", "Книжница", "Мечница", "Водоноска"
        };

        private static readonly Random Rng = new Random();
        private static readonly object Sync = new object();

        internal static string Generate()
        {
            lock (Sync)
            {
                bool male = Rng.Next(100) < 50;
                string first = male
                    ? MaleFirst[Rng.Next(MaleFirst.Length)]
                    : FemaleFirst[Rng.Next(FemaleFirst.Length)];
                if (Rng.Next(100) >= 35) return first;
                string epithet = male
                    ? MaleEpithet[Rng.Next(MaleEpithet.Length)]
                    : FemaleEpithet[Rng.Next(FemaleEpithet.Length)];
                return first + " " + epithet;
            }
        }
    }
}
