using System;
using System.Reflection;
using HarmonyLib;
using XRL;
namespace RussianLocalization {
 // The official creator calls TryGetString directly for authored visible ExtraInfo;
 // it only uses the out string if found=true. Never translate factory identifiers.
 internal static class CreatorExtrainfoDisplay {
  internal static bool IsVisibleExtrainfo(string context) {
   return context!=null && ((context.EndsWith(".extrainfo",StringComparison.Ordinal) &&
    (context.StartsWith("genotype.",StringComparison.Ordinal)||context.StartsWith("subtype.",StringComparison.Ordinal))) ||
    (context.StartsWith("genotypeCategory.",StringComparison.Ordinal)&&context.EndsWith(".description",StringComparison.Ordinal)));
  }
  internal static void Apply(bool active,string context,string id,string translated,ref string rendered,ref bool found) {
   if(!active||!IsVisibleExtrainfo(context)||String.IsNullOrEmpty(id)||rendered!=id||
      id.StartsWith("Command",StringComparison.Ordinal)||id.IndexOf("=glyph:",StringComparison.Ordinal)>=0||
      String.IsNullOrEmpty(translated)||translated==rendered)return;
   rendered=translated;
   // Exact custom visible-string table entry is a successful lookup, as required by
   // GenotypeEntry/SubtypeEntry.GetChargenInfo. Preserve bool/result for every other case.
   found=true;
  }
 }
 [HarmonyPatch]
 internal static class CreatorExtrainfoTryGetPatch {
  private static MethodInfo NativeMethod(){var m=typeof(ModManager).Assembly.GetType("XRL.Language.Strings")?.GetMethod("TryGetString",BindingFlags.Public|BindingFlags.Static,null,new Type[]{typeof(string),typeof(string),typeof(string).MakeByRefType()},null);return m!=null && m.ReturnType==typeof(bool) && m.GetParameters()[2].IsOut ? m : null;}
  static bool Prepare(){return DiasporaOptionalText.SchemaSupported(typeof(ModManager).Assembly.GetName().Version)&&NativeMethod()!=null;}
  static MethodBase TargetMethod(){return NativeMethod();}
  static void Postfix(string __0,string __1,ref string __2,ref bool __result){
   if(!CreatorExtrainfoDisplay.IsVisibleExtrainfo(__0)||!DiasporaOptionalText.IsActive)return;
   string translated=DiasporaContextDisplay.Translate(__0,__1,__2);
   CreatorExtrainfoDisplay.Apply(true,__0,__1,translated,ref __2,ref __result);
  }
 }
}
