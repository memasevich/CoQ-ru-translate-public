using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Four authored variant IDs, two proven plural display nouns; never localize the Variant field.
 internal static class ClawsVariantDescriptionDisplay {
  internal sealed class Row {public string Variant,English,Russian;}
  internal sealed class Definition {public string Frame;public List<Row> Rows;}
  static readonly object Sync=new object();static bool loaded;static Definition data;
  static readonly Regex Source=new Regex(@"\AYour (?:(?<plain>claws|talons)|(?<open>\{\{(?:[A-Za-z]|rules)\|)(?<word>claws|talons)(?<close>\}\})) are sharp and effective dicers\.\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  internal static bool Allowed(Row row){return row!=null&&(((row.Variant=="SharpClaws Claw"||row.Variant=="SharpClaws Reptile")&&row.English=="claws")||((row.Variant=="SharpClaws Talon"||row.Variant=="SharpClaws Talon Alt")&&row.English=="talons"));}
  internal static Definition Load(bool active,Func<string> read){
   if(!active||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>16384)return null;var d=JsonConvert.DeserializeObject<Definition>(json);if(d==null||String.IsNullOrEmpty(d.Frame)||d.Frame.Length>1024||d.Rows==null||d.Rows.Count!=4)return null;
   int at=d.Frame.IndexOf("{value}",StringComparison.Ordinal);if(at<0||at!=d.Frame.LastIndexOf("{value}",StringComparison.Ordinal)||Regex.IsMatch(d.Frame.Replace("{value}",""),@"[A-Za-z0-9{}=|\r\n]"))return null;
   var ids=new HashSet<string>(StringComparer.Ordinal);foreach(var row in d.Rows)if(!Allowed(row)||!ids.Add(row.Variant)||String.IsNullOrEmpty(row.Russian)||row.Russian.Length>128||Regex.IsMatch(row.Russian,@"[A-Za-z0-9{}=|\r\n]"))return null;return d;
  }
  internal static Definition Payload(){if(!loaded)lock(Sync)if(!loaded){try{var self=ModManager.GetMod(typeof(ClawsVariantDescriptionDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(ClawsVariantDescriptionDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","claws-description.ru.json"));data=Load(true,delegate{return f.Exists&&f.Length<=16384?File.ReadAllText(f.FullName):null;});}catch{data=null;}finally{loaded=true;}}return data;}
  internal static string Project(bool active,Definition d,string type,string variant,string raw){
   if(!active||d==null||type!="XRL.World.Parts.Mutation.SharpClaws"||variant==null||raw==null||raw.Length>2048)return raw;Row wanted=null;foreach(var row in d.Rows)if(row.Variant==variant){wanted=row;break;}if(wanted==null)return raw;var m=Source.Match(raw);if(!m.Success)return raw;
   string word=m.Groups["plain"].Success?m.Groups["plain"].Value:m.Groups["word"].Value;if(word!=wanted.English)return raw;
   string ru=m.Groups["plain"].Success?wanted.Russian:m.Groups["open"].Value+wanted.Russian+m.Groups["close"].Value;return d.Frame.Replace("{value}",ru);
  }
  internal static string Apply(bool active,Definition d,object instance,string raw){if(!active||instance?.GetType().FullName!="XRL.World.Parts.Mutation.SharpClaws")return raw;var variant=instance.GetType().GetField("Variant",BindingFlags.Public|BindingFlags.Instance);if(variant==null||variant.FieldType!=typeof(string))return raw;return Project(true,d,instance.GetType().FullName,variant.GetValue(instance)as string,raw);}
  internal static MethodInfo Target(){return BerryLevelTextDisplay.Native("XRL.World.Parts.Mutation.BaseMutation","GetDescription");}
  internal static bool Known(){try{var a=typeof(ModManager).Assembly;var v=a.GetName().Version;if(v!=new System.Version(2,0,213,22)&&v!=new System.Version(2,0,213,23))return false;return FlatMutationLevelDisplay.MatchIL(Target(),"C73743815F3FA27F555FC21435195A05EFD54C9582290DCF99F84DA559AD1505")&&FlatMutationLevelDisplay.MatchIL(a.GetType("XRL.World.Parts.Mutation.SharpClaws")?.GetMethod("CollectStats",new[]{a.GetType("XRL.Templates.StatCollector"),typeof(int)}),"B7DBCF530F9575CDFA591E2B3728F2EAAD17A1A536030634EB1F8017983B38E1")&&FlatMutationLevelDisplay.MatchIL(a.GetType("XRL.World.Parts.Mutation.BaseMutation")?.GetMethod("GetVariantName",new[]{a.GetType("XRL.World.GameObjectBlueprint")}),"948339021ED0282F57C5DED2BEB461B0A503748B32E19D8468C62A3434F28609");}catch{return false;}}
  internal static string Runtime(object instance,string raw){if(instance?.GetType().FullName!="XRL.World.Parts.Mutation.SharpClaws"||ProceduralHistoryScope.Active||!TranslationEngine.Initialized||!TranslationEngine.IsEnabled||!DiasporaOptionalText.IsActive)return raw;try{return Apply(true,Payload(),instance,raw);}catch{return raw;}}
 }
 [HarmonyPatch] internal static class ClawsDescriptionImmutableResultPatch {
  static bool Prepare(){return ClawsVariantDescriptionDisplay.Known();}
  static MethodBase TargetMethod(){return ClawsVariantDescriptionDisplay.Target();}
  [HarmonyPriority(Priority.Last)] static void Postfix(object __instance,ref string __result){__result=ClawsVariantDescriptionDisplay.Runtime(__instance,__result);}
 }
}
