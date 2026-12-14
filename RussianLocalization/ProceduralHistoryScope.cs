using System;
using HarmonyLib;
using HistoryKit;
namespace RussianLocalization {
 // History generators consume strings as node keys, names and numeric metadata.
 // Translate their eventual UI readout, never their intermediate representation.
 [HarmonyPatch(typeof(HistoricEntity), "ApplyEvent", new Type[] {typeof(HistoricEvent), typeof(long)})]
 internal static class ProceduralHistoryScope {
  [HarmonyPrepare] private static bool Prepare() {return typeof(XRL.ModManager).Assembly.GetName().Version >= new System.Version(2,0,213,20);}
  [ThreadStatic] private static int depth;
  internal static bool Active { get { return depth > 0; } }
  internal static int Enter() {int old=depth;depth++;return old;}
  internal static void Restore(int previous) {depth=previous;}
  [HarmonyPrefix] private static void Prefix(out int __state) { __state=Enter(); }
  [HarmonyFinalizer] private static Exception Finalizer(Exception __exception,int __state) { Restore(__state);return __exception; }
 }
 [HarmonyPatch(typeof(XRL.CharacterBuilds.Qud.QudGameBootModule), "bootGame", new Type[] {typeof(XRL.XRLGame), typeof(XRL.CharacterBuilds.EmbarkInfo)})]
 internal static class NewGameProceduralScope {
  [HarmonyPrepare] private static bool Prepare() {return typeof(XRL.ModManager).Assembly.GetName().Version >= new System.Version(2,0,213,20);}
  [HarmonyPrefix] private static void Prefix(out int __state) {__state=ProceduralHistoryScope.Enter();}
  [HarmonyFinalizer] private static Exception Finalizer(Exception __exception,int __state) {ProceduralHistoryScope.Restore(__state);return __exception;}
 }
}
