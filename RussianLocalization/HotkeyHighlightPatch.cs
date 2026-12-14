using System;
using System.Reflection;
using HarmonyLib;

namespace RussianLocalization
{
    // In the English UI Qud highlights the hotkey letter inside the action
    // label ("atta*ck*", "sho*w* effects"). After translation that logic
    // highlights an arbitrary Russian letter, producing a stray colored
    // character. Keep the [key] hotkey, but do not color a letter inside the
    // Russian label.
    [HarmonyPatch]
    public static class HotkeyHighlightPatch
    {
        static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("Qud.API.EquipmentAPI");
            var builder = AccessTools.TypeByName("XRL.World.Text.TextBuilder");
            if (type == null || builder == null) return null;
            return AccessTools.Method(type, "ApplyHotkey",
                new[] { typeof(string), typeof(char), typeof(string), builder });
        }

        static bool Prepare() { return TargetMethod() != null; }

        static bool Prefix(string __0, ref string __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return true;
            __result = __0;
            return false;
        }
    }
}
