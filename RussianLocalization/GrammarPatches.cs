using HarmonyLib;
using System.Text.RegularExpressions;

namespace RussianLocalization.Patches
{
    [HarmonyPatch(typeof(XRL.Language.Grammar))]
    [HarmonyPatch("ThirdPerson", new System.Type[] { typeof(string), typeof(bool) })]
    public class Grammar_MakeThirdPerson_Patch
    {
        public static bool Prefix(string word, bool PrependSpace, ref string __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || string.IsNullOrEmpty(word)) return true;

            if (Regex.IsMatch(word, @"[а-яА-ЯёЁ]"))
            {
                // The game attempts to append 's' or 'es' to verbs for third-person conjugation.
                // For Russian strings, this results in "мяукатьs".
                // We just return the string as-is to avoid English suffixes on Cyrillic words.
                __result = PrependSpace ? " " + word : word;
                return false;
            }

            return true;
        }
    }

    internal static class FlightAbilityLabels
    {
        private static bool applied;
        private static readonly string[,] Targets =
        {
            { "Qud.UI.AbilityManagerLine", "setData" },
            { "Qud.UI.AbilityManagerScreen", "HandleHighlightLeft" },
            { "Qud.UI.AbilityBar", "Update" },
            { "XRL.UI.Sidebar", "Render" },
            { "XRL.UI.AbilityManager", "Show" },
        };

        internal static void Apply()
        {
            if (applied) return;
            applied = true;
            var harmony = new Harmony("com.russianlocalization.flightlabel");
            var transpiler = AccessTools.DeclaredMethod(typeof(FlightAbilityLabels), nameof(ReplaceDisplayNameRead));
            for (int i = 0; i < Targets.GetLength(0); i++)
            {
                string typeName = Targets[i, 0];
                string methodName = Targets[i, 1];
                var type = AccessTools.TypeByName(typeName);
                if (type == null) continue;
                try
                {
                    var target = AccessTools.DeclaredMethod(type, methodName);
                    if (target != null) harmony.Patch(target, transpiler: new HarmonyMethod(transpiler));
                }
                catch (System.Exception ex)
                {
                    TranslationEngine.LogInfo("[RussianLocalization] Flight label UI skipped: " + typeName + "." + methodName + ": " + ex.Message);
                }
            }
        }

        // Replace only UI reads of an ability name. Do not write to the ability,
        // its command, the global dictionary, or a saved character.
        private static System.Collections.Generic.IEnumerable<CodeInstruction> ReplaceDisplayNameRead(
            System.Collections.Generic.IEnumerable<CodeInstruction> instructions)
        {
            var field = AccessTools.Field(typeof(XRL.World.Parts.ActivatedAbilityEntry), "DisplayName");
            var getLabel = AccessTools.DeclaredMethod(typeof(FlightAbilityLabels), nameof(GetLabel));
            foreach (var instruction in instructions)
            {
                if (field != null && instruction.opcode == System.Reflection.Emit.OpCodes.Ldfld && Equals(instruction.operand, field))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = getLabel;
                }
                yield return instruction;
            }
        }

        private static string GetLabel(XRL.World.Parts.ActivatedAbilityEntry ability)
        {
            return MorphologyService.TranslateFlightCaption(ability.Command, ability.DisplayName, TranslationEngine.IsEnabled);
        }
    }

    // Effect labels are rendered from their type, never from globally replacing "lost" or "swim".
    [HarmonyPatch(typeof(XRL.World.Effect), nameof(XRL.World.Effect.GetDescription))]
    internal static class LostStatusCaption
    {
        private static void Postfix(XRL.World.Effect __instance, ref string __result)
        {
            if (TranslationEngine.IsEnabled && __instance.GetType() == typeof(XRL.World.Effects.Lost) &&
                __result == "lost") __result = "Потеряна ориентация";
        }
    }

    [HarmonyPatch(typeof(XRL.World.Effects.Swimming), nameof(XRL.World.Effects.Swimming.GetDescription))]
    internal static class SwimmingStatusCaption
    {
        private static void Postfix(ref string __result)
        {
            if (TranslationEngine.IsEnabled && __result == "{{B|swimming}}") __result = "{{B|Плавание}}";
        }
    }

    [HarmonyPatch(typeof(XRL.World.GameObject), nameof(XRL.World.GameObject.ParticleText),
        new[] { typeof(string), typeof(char), typeof(bool), typeof(float), typeof(float) })]
    internal static class CanyonParticleText
    {
        private static void Prefix(ref string __0)
        {
            __0 = CanyonTravelText.Particle(__0);
        }
    }

    [HarmonyPatch(typeof(XRL.World.Parts.LiquidVolume), "ProcessContact")]
    internal static class CanyonLiquidContact
    {
        [System.ThreadStatic] internal static XRL.World.Parts.LiquidVolume Current;

        private static void Prefix(XRL.World.Parts.LiquidVolume __instance, out XRL.World.Parts.LiquidVolume __state)
        {
            __state = Current;
            Current = __instance;
        }

        private static void Finalizer(XRL.World.Parts.LiquidVolume __state)
        {
            Current = __state;
        }
    }

    public static class CanyonTravelText
    {
        private static readonly Regex Zone = new Regex(
            @"^(?<prefix>:: )?rusty desert canyon and tar pools(?<tail>(?:,\s*(?:surface|поверхность)(?:,.*)?)?)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private const string ZoneRu = "ржавый пустынный каньон со смоляными заводями";
        private static readonly Regex White = new Regex(@"\s+", RegexOptions.CultureInvariant);
        private static readonly Regex KnownWaterPool = new Regex(
            @"(?:глубокий источник (?:солёные воды|из солоноватая вода|из солоноватый смолистый вода)|deep (?:pool|source) of (?:salt water|salty water|brackish water|brackish tarry water|brackish asphalt water))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex BadStuck = new Regex(
            @"^(?<subject>.+?)\s+(?<verb>застряли|застревает|застрял[аи]?) в глубокий источник из солоноватый смолистый вода!$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string Particle(string text)
        {
            return TranslationEngine.IsEnabled && text == "*stuck*" ? "*застрял*" : text;
        }

        public static string Swim(string message, string primary, string secondary)
        {
            if (!TranslationEngine.IsEnabled || string.IsNullOrEmpty(message) || !IsSwimLine(message)) return null;
            if (primary == "asphalt" && (secondary == "water" || secondary == "salt") ||
                secondary == "asphalt" && (primary == "water" || primary == "salt"))
                return "Вы плывёте по глубокой воде со смолой.";
            if (primary == "water" && secondary == "salt" || primary == "salt" && secondary == "water")
                return "Вы плывёте по глубокой солёной воде.";
            return null;
        }

        internal static bool IsSwimLine(string message)
        {
            string plain = ConsoleLib.Console.ColorUtility.StripFormatting(message)?.Trim();
            return plain != null && (plain.StartsWith("You swim through ", System.StringComparison.OrdinalIgnoreCase) ||
                plain.StartsWith("Вы плывете через ", System.StringComparison.OrdinalIgnoreCase) ||
                plain.StartsWith("Вы плывёте через ", System.StringComparison.OrdinalIgnoreCase));
        }

        public static string Repair(string text)
        {
            if (!TranslationEngine.IsEnabled || string.IsNullOrEmpty(text) || text.Length > 700) return text;
            switch (text)
            {
                case "Ikish": return "Икиш";
                case "Dumrimish": return "Думримиш";
                case "Moramir": return "Морамир";
                case "Yythridukht I": return "Йитридукт I";
                case "История Yythridukht I":
                case "ИСТОРИЯ YYTHRIDUKHT I": return "История Йитридукт I";
                case "Visit Ikish":
                case "Посетить Ikish": return "Посетить Икиш";
            }
            if (text.IndexOf("Yythridukht I", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return Regex.Replace(text, @"\b(history of|история)\s+Yythridukht I\b", m => m.Groups[1].Value + " Йитридукт I", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            // Keep the hot UI path cheap. The exact captures are also repaired when
            // loading historical messages or when a game version bypasses the contact hook.
            if (text.IndexOf("canyon", System.StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("источник", System.StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("You swim", System.StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("слабого соли", System.StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("пресные", System.StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("гаражей", System.StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("Переводов", System.StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("*stuck*", System.StringComparison.Ordinal) < 0) return text;

            string plain = ConsoleLib.Console.ColorUtility.StripFormatting(text)?.Trim();
            if (string.IsNullOrEmpty(plain)) return text;
            var zone = Zone.Match(plain);
            if (zone.Success)
            {
                string name = char.IsUpper(plain[zone.Groups["prefix"].Length]) ? "Р" + ZoneRu.Substring(1) : ZoneRu;
                string tail = System.Text.RegularExpressions.Regex.Replace(zone.Groups["tail"].Value, @"^,\s*(?:surface|поверхность)", ", поверхность", RegexOptions.IgnoreCase);
                return zone.Groups["prefix"].Value + name + tail;
            }

            string prefix = plain.StartsWith(":: ", System.StringComparison.Ordinal) ? ":: " : "";
            string line = White.Replace(plain.Substring(prefix.Length), " ");
            if (line == "*stuck*") return prefix + Particle(line);
            if (line == "Загрузка продавцов гаражей") return prefix + "Загрузка торговцев";
            if (line.StartsWith("Переводов v1.", System.StringComparison.Ordinal))
                return prefix + "Русификатор" + line.Substring("Переводов".Length);
            if (line == "Вы делаете глоток пресные воды из бурдюка." || line == "Вы делаете глоток пресные воды из бурдюка")
                return prefix + "Вы делаете глоток пресной воды из бурдюка" + (line.EndsWith(".") ? "." : "");
            if (line == "Вы проходите мимо лужи из слабого соли.")
                return prefix + "Вы проходите мимо лужи слабого рассола.";
            if (IsSwimLine(line) && KnownWaterPool.IsMatch(line))
                return prefix + (line.IndexOf("смолист", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("tarry", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("asphalt", System.StringComparison.OrdinalIgnoreCase) >= 0
                    ? "Вы плывёте по глубокой воде со смолой." :
                    line.IndexOf("солоноват", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("brackish", System.StringComparison.OrdinalIgnoreCase) >= 0
                    ? "Вы плывёте по глубокой солоноватой воде." : "Вы плывёте по глубокой солёной воде.");
            var stuck = BadStuck.Match(line);
            if (stuck.Success) return prefix + stuck.Groups["subject"].Value + " " + stuck.Groups["verb"].Value + " в глубокой воде со смолой!";
            return text;
        }
    }

    [HarmonyPatch(typeof(XRL.World.ZoneManager), nameof(XRL.World.ZoneManager.GetZoneDisplayName),
        new[] { typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(bool) })]
    internal static class CanyonZoneDisplay
    {
        private static void Postfix(ref string __result)
        {
            __result = CanyonTravelText.Repair(__result);
        }
    }
}
