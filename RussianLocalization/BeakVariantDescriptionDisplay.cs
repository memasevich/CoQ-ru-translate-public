using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Revised shared-Base beak description, exact authored variants; no Variant/provider writes.
 internal static class BeakVariantDescriptionDisplay {
  internal sealed class Row {public string Variant,English,Russian;}
  internal sealed class Definition {public string Frame;public List<Row> Rows;}
  static readonly object Sync=new object();static bool loaded;static Definition data;
  static readonly Regex First=new Regex(@"\AYour face bears a sightly (?:(?<plain>beak|bill|rostrum|frill|proboscis)|(?<open>\{\{(?:[A-Za-z]|rules)\|)(?<word>beak|bill|rostrum|frill|proboscis)(?<close>\}\}))\.(?=\r?\n|\z)",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  internal static Definition Load(bool enabled,Func<string> read){if(!enabled||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>16384)return null;var d=JsonConvert.DeserializeObject<Definition>(json);if(d?.Rows==null||d.Rows.Count!=5||!StructuredTooltipDisplay.Frame(d.Frame,"value"))return null;var names=new Dictionary<string,string>{{"Beak","beak"},{"Beak Bill","bill"},{"Beak Rostrum","rostrum"},{"Beak Frill","frill"},{"Beak Proboscis","proboscis"}};var ids=new HashSet<string>();foreach(var r in d.Rows)if(r==null||!ids.Add(r.Variant??"")||!names.TryGetValue(r.Variant??"",out var word)||r.English!=word||!StructuredTooltipDisplay.Frame(r.Russian))return null;return d;}
  internal static Definition Payload(){if(!loaded)lock(Sync)if(!loaded){try{var self=ModManager.GetMod(typeof(BeakVariantDescriptionDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(BeakVariantDescriptionDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;var f=new FileInfo(Path.Combine(self.Path,"Optional","Base213","beak-description.ru.json"));data=Load(true,delegate{return f.Exists&&f.Length<=16384?File.ReadAllText(f.FullName):null;});}catch{data=null;}finally{loaded=true;}}return data;}
  static Row Wanted(Definition d,string variant){if(d==null)return null;foreach(var r in d.Rows)if(r.Variant==(String.IsNullOrEmpty(variant)?"Beak":variant))return r;return null;}
  internal static string Project(bool enabled,Definition d,string type,string variant,string raw){if(!enabled||d==null||type!="XRL.World.Parts.Mutation.Beak"||raw==null||raw.Length>16384)return raw;var row=Wanted(d,variant);if(row==null)return raw;var m=First.Match(raw);if(!m.Success||(m.Groups["plain"].Success?m.Groups["plain"].Value:m.Groups["word"].Value)!=row.English)return raw;string word=m.Groups["plain"].Success?row.Russian:m.Groups["open"].Value+row.Russian+m.Groups["close"].Value;return d.Frame.Replace("{value}",word)+raw.Substring(m.Length);}
  internal static string Select(bool enabled,Definition d,string type,string variant,string raw){if(!enabled||type!="XRL.World.Parts.Mutation.Beak"||raw==null)return raw;var row=Wanted(d,variant);if(row==null)return raw;string source=Char.ToUpperInvariant(row.English[0])+row.English.Substring(1);return raw==source?Char.ToUpperInvariant(row.Russian[0])+row.Russian.Substring(1):raw;}
  internal static MethodInfo Target(){return BerryLevelTextDisplay.Native("XRL.World.Parts.Mutation.BaseMutation","GetDescription");}
  internal static bool Known(){var a=typeof(ModManager).Assembly;var v=a.GetName().Version;if(v!=new System.Version(2,0,213,22)&&v!=new System.Version(2,0,213,23))return false;bool is23=v==new System.Version(2,0,213,23);return FlatMutationLevelDisplay.MatchIL(Target(),"C73743815F3FA27F555FC21435195A05EFD54C9582290DCF99F84DA559AD1505")&&FlatMutationLevelDisplay.MatchIL(a.GetType("XRL.World.Parts.Mutation.Beak")?.GetMethod("CollectStats",new[]{a.GetType("XRL.Templates.StatCollector"),typeof(int)}),is23?"34D4A757F78B27F31B52171D7ADB635B91B460A6466EDA63B700A08274B36D27":"A0BA79808B28AB8C84208AC0193077AD1933B6A0AD7C5243861F0B0171366CE1")&&FlatMutationLevelDisplay.MatchIL(a.GetType("XRL.World.Parts.Mutation.BaseMutation")?.GetMethod("GetVariantName",new[]{a.GetType("XRL.World.GameObjectBlueprint")}),"948339021ED0282F57C5DED2BEB461B0A503748B32E19D8468C62A3434F28609");}
  internal static string Runtime(object instance,string raw){if(instance?.GetType().FullName!="XRL.World.Parts.Mutation.Beak"||ProceduralHistoryScope.Active||!TranslationEngine.Initialized||!TranslationEngine.IsEnabled)return raw;try{return Project(true,Payload(),instance.GetType().FullName,instance.GetType().GetField("Variant").GetValue(instance)as string,raw);}catch{return raw;}}
 }
 [HarmonyPatch] internal static class BeakDescriptionImmutableResultPatch {
  static bool Prepare(){return BeakVariantDescriptionDisplay.Known();}
  static MethodBase TargetMethod(){return BeakVariantDescriptionDisplay.Target();}
  [HarmonyPriority(Priority.Last)] static void Postfix(object __instance,ref string __result){__result=BeakVariantDescriptionDisplay.Runtime(__instance,__result);}
 }
}
