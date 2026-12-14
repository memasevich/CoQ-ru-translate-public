using System;
using HarmonyLib;
using XRL;
using XRL.World.Parts.Mutation;
namespace RussianLocalization {
 // Presentation boundary only. Do not initialize factories or change template entries/IDs.
 internal static class MutationDescriptionDisplay {
  internal static bool Supported() { return typeof(ModManager).Assembly.GetName().Version >= new System.Version(2,0,213,20); }
  internal static void Translate(ref string text) {
   if(ProceduralHistoryScope.Active || !TranslationEngine.Initialized || !TranslationEngine.IsEnabled || String.IsNullOrEmpty(text))return;
   // Missing-template sentinels must remain visible as bugs, never be covered with a translation.
   if(text=="<description>" || text.StartsWith("<Does level ",StringComparison.Ordinal))return;
   try {text=TranslationEngine.TranslateTextStrict(text) ?? text;}catch { /* preserve original description */ }
  }
 }
 [HarmonyPatch(typeof(BaseMutation),nameof(BaseMutation.GetDescription))]
 internal static class MutationDescriptionDisplayPatch {
  static bool Prepare(){return MutationDescriptionDisplay.Supported();}
  static void Postfix(ref string __result){MutationDescriptionDisplay.Translate(ref __result);}
 }
 [HarmonyPatch(typeof(BaseMutation),nameof(BaseMutation.GetLevelText),new Type[]{typeof(int)})]
 internal static class MutationLevelDisplayPatch {
  static bool Prepare(){return MutationDescriptionDisplay.Supported();}
  static void Postfix(ref string __result){MutationDescriptionDisplay.Translate(ref __result);}
 }
}
