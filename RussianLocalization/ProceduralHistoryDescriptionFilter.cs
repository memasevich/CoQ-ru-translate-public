using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;

namespace RussianLocalization
{
    // Procedural histories are generated in English by HistoryKit. The look
    // window appends that block before the translated stats. Drop a long
    // English-only first block; keep everything that has Russian text.
    [HarmonyPatch]
    public static class ProceduralHistoryDescriptionFilter
    {
        static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("XRL.World.Parts.Description");
            return type == null ? null : AccessTools.Method(type, "GetLongDescription", Type.EmptyTypes);
        }

        static bool Prepare() { return TargetMethod() != null; }

        static void Postfix(ref string __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || string.IsNullOrEmpty(__result)) return;
            try
            {
                string[] blocks = __result.Split(new[] { "\n\n" }, StringSplitOptions.None);
                var kept = new List<string>();
                bool removed = false;
                foreach (string block in blocks)
                {
                    string text = block.Trim();
                    if (text.Length >= 180 &&
                        !Regex.IsMatch(text, "[А-Яа-яЁё]") &&
                        Regex.IsMatch(text, "[A-Za-z]"))
                    {
                        removed = true;
                        continue;
                    }
                    kept.Add(block);
                }
                if (removed) __result = string.Join("\n\n", kept).Trim();
            }
            catch { }
        }
    }
}
