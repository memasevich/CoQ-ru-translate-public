using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Only immutable Faction.GetFeelingText result, never faction IDs/names/reputation/events.
 internal static class FactionFeelingDisplay {
  internal sealed class Row {public string Id,Plural,Singular,Russian;}
  static readonly object Sync=new object();static bool loaded;static List<Row> data;
  internal static List<Row> Load(bool enabled,Func<string> read){if(!enabled||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>16384)return null;var rows=JsonConvert.DeserializeObject<List<Row>>(json);if(rows==null||rows.Count!=5)return null;var ids=new HashSet<string>();foreach(var r in rows){if(r==null||!ids.Add(r.Id??"")||String.IsNullOrEmpty(r.Plural)||String.IsNullOrEmpty(r.Singular)||r.Plural.Length>256||r.Singular.Length>256||!StructuredTooltipDisplay.Frame(r.Russian,"name"))return null;}return rows;}
  static List<Row> Payload(){if(!loaded)lock(Sync)if(!loaded){try{var self=ModManager.GetMod(typeof(FactionFeelingDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(FactionFeelingDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;var f=new FileInfo(Path.Combine(self.Path,"Optional","Base213","faction-feelings.ru.json"));data=Load(true,delegate{return f.Exists&&f.Length<=16384?File.ReadAllText(f.FullName):null;});}catch{data=null;}finally{loaded=true;}}return data;}
  internal static string Project(bool enabled,List<Row> rows,string raw){if(!enabled||rows==null||raw==null||raw.Length>4096||!raw.StartsWith("{{C|",StringComparison.Ordinal))return raw;int end=raw.IndexOf("}} ",StringComparison.Ordinal);if(end<5)return raw;string name=raw.Substring(0,end+2),inside=name.Substring(4,name.Length-6);if(inside.IndexOfAny(new[]{'{','}','\r','\n','='})>=0)return raw;string suffix=raw.Substring(end+2);foreach(var r in rows)if(suffix==r.Plural||suffix==r.Singular)return r.Russian.Replace("{name}",name);return raw;}
  internal static MethodInfo Target(){return typeof(ModManager).Assembly.GetType("XRL.World.Faction")?.GetMethod("GetFeelingText",Type.EmptyTypes);}
  internal static bool Known(){var v=typeof(ModManager).Assembly.GetName().Version;return (v==new System.Version(2,0,213,22)||v==new System.Version(2,0,213,23))&&FlatMutationLevelDisplay.MatchIL(Target(),"5F073FBE624FD5814EE44D85894692948EBD390663BF4B21AAA33A67665C3765");}
  internal static string Runtime(string raw){if(ProceduralHistoryScope.Active||!TranslationEngine.Initialized||!TranslationEngine.IsEnabled)return raw;try{return Project(true,Payload(),raw);}catch{return raw;}}
 }
 [HarmonyPatch] internal static class FactionFeelingImmutableResultPatch {
  static bool Prepare(){return FactionFeelingDisplay.Known();}
  static MethodBase TargetMethod(){return FactionFeelingDisplay.Target();}
  [HarmonyPriority(Priority.Last)] static void Postfix(ref string __result){__result=FactionFeelingDisplay.Runtime(__result);}
 }
}
