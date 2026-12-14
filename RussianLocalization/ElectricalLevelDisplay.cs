using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Final immutable ElectricalGeneration.GetLevelText only, AFTER native template/assertion.
 // No template/provider/event/charge/mutation state is changed. Unknown layouts stay native.
 internal static class ElectricalLevelDisplay {
  internal sealed class Row {public string English,Russian;}
  internal static readonly string[] Source={
   "Maximum charge: {MaxCharge}",
   "Accrue base {BaseChargePerTurn} charge per turn",
   "Can discharge all held charge for 1d4 damage per {DischargeChunk} charge",
   "Discharge can arc to adjacent targets dealing reduced damage, up to 1 target per {DischargeChunk} charge",
   "EMP causes involuntary discharge (difficulty 18 Willpower save)",
   "You can drink change from electrical power sources.",
   "You can drink charge from energy cells and capacitors.",
   "You gain {DamageAbsorbFactor} charge per point of electrical damage taken.",
   "You can provide charge to equipped devices that have integrated power."};
  static readonly string[] Slots={"MaxCharge","BaseChargePerTurn","DischargeChunk","DamageAbsorbFactor"};
  static readonly Regex Markers=new Regex(@"\{[A-Za-z]+\}",RegexOptions.CultureInvariant);
  static readonly Regex Numbers=new Regex(@"[0-9]+",RegexOptions.CultureInvariant);
  static readonly object Sync=new object();static bool loaded;static Dictionary<string,string> data;
  internal static Dictionary<string,string> Load(bool active,Func<string> read){
   if(!active||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>16384)return null;
   var rows=JsonConvert.DeserializeObject<List<Row>>(json);if(rows==null||rows.Count!=Source.Length)return null;var result=new Dictionary<string,string>(StringComparer.Ordinal);
   foreach(var row in rows){if(row==null||!Source.Contains(row.English)||String.IsNullOrEmpty(row.Russian)||row.Russian.Length>2048||row.Russian.Contains("\n")||row.Russian.Contains("=")||result.ContainsKey(row.English))return null;
    string[] a=Markers.Matches(row.English).Cast<Match>().Select(m=>m.Value).OrderBy(s=>s,StringComparer.Ordinal).ToArray(),b=Markers.Matches(row.Russian).Cast<Match>().Select(m=>m.Value).OrderBy(s=>s,StringComparer.Ordinal).ToArray();if(!a.SequenceEqual(b))return null;
    string stripped=Markers.Replace(row.Russian,"");if(stripped.IndexOfAny(new[]{'{','}'})>=0)return null;
    if(!Numbers.Matches(row.English).Cast<Match>().Select(m=>m.Value).SequenceEqual(Numbers.Matches(row.Russian).Cast<Match>().Select(m=>m.Value)))return null;
    if(row.English.Contains("1d4")&&!row.Russian.Contains("1d4"))return null;result.Add(row.English,row.Russian);
   }return result;
  }
  static Dictionary<string,string> Payload(){
   if(!loaded)lock(Sync)if(!loaded){try{var self=ModManager.GetMod(typeof(ElectricalLevelDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(ElectricalLevelDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","electrical-level.ru.json"));data=Load(true,delegate{return f.Exists&&f.Length<=16384?File.ReadAllText(f.FullName):null;});}catch{data=null;}finally{loaded=true;}}return data;
  }
  // StatNode native output: keep every original decimal/range and its exact native color wrapper.
  // Bounded grammar deliberately excludes arbitrary text, nested markup, equations and RNG syntax.
  const string Value=@"(?:[0-9]{1,10}(?:-[0-9]{1,10})?|\{\{(?:[A-Za-z]|rules)\|[0-9]{1,10}(?:-[0-9]{1,10})?\}\})";
  static string[] Lines(bool transient){return new[]{Source[0],Source[1],Source[2],Source[3],Source[4],Source[transient?5:6],Source[7],Source[8]};}
  static Regex Pattern(bool transient){
   string pattern=String.Join("\n",Lines(transient).Select(Regex.Escape).ToArray());
   foreach(var slot in Slots){string escaped=Regex.Escape("{"+slot+"}");int at=pattern.IndexOf(escaped,StringComparison.Ordinal);if(at<0)throw new InvalidOperationException("Missing fixed template capture");pattern=pattern.Substring(0,at)+"(?<"+slot+">"+Value+")"+pattern.Substring(at+escaped.Length);pattern=pattern.Replace(escaped,@"\k<"+slot+">");}
   return new Regex(@"\A"+pattern+@"(?<end>\n?)\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  }
  static readonly Regex[] Patterns={Pattern(true),Pattern(false)};
  internal static string Project(bool active,Dictionary<string,string> rows,string type,string raw){
   if(!active||rows==null||type!="XRL.World.Parts.Mutation.ElectricalGeneration"||raw==null||raw.Length>8192)return raw;
   foreach(bool transient in new[]{true,false}){
    var lines=Lines(transient);var match=Patterns[transient?0:1].Match(raw);if(!match.Success)continue;
    var output=new string[lines.Length];for(int i=0;i<lines.Length;i++){string translated;if(!rows.TryGetValue(lines[i],out translated))return raw;foreach(var slot in Slots)translated=translated.Replace("{"+slot+"}",match.Groups[slot].Value);output[i]=translated;}return String.Join("\n",output)+match.Groups["end"].Value;
   }return raw;
  }
  internal static MethodInfo Target(){return typeof(ModManager).Assembly.GetType("XRL.World.Parts.Mutation.ElectricalGeneration")?.GetMethod("GetLevelText",BindingFlags.Public|BindingFlags.Instance|BindingFlags.DeclaredOnly,null,new[]{typeof(int)},null);}
  internal static bool Known(){var m=Target();var v=typeof(ModManager).Assembly.GetName().Version;if((v!=new System.Version(2,0,213,22)&&v!=new System.Version(2,0,213,23))||m==null||m.ReturnType!=typeof(string))return false;bool is23=v==new System.Version(2,0,213,23);byte[] il=m.GetMethodBody()?.GetILAsByteArray();if(il==null)return false;using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(il)).Replace("-","")==(is23?"C59D7A0E305F6743664990F72C16C4AF13035A76192576FBB132CBABF14AF4F8":"EF53E26D624C889C35FFAF57BEE696F15C098E87BE3030051FDAA1C609949A74");}
  internal static string Runtime(object instance,string raw){if(ProceduralHistoryScope.Active||!TranslationEngine.Initialized||!TranslationEngine.IsEnabled||!DiasporaOptionalText.IsActive)return raw;try{return Project(true,Payload(),instance?.GetType().FullName,raw);}catch{return raw;}}
 }
 [HarmonyPatch] internal static class ElectricalLevelFinalDisplayPatch {
  static bool Prepare(){return ElectricalLevelDisplay.Known();}
  static MethodBase TargetMethod(){return ElectricalLevelDisplay.Target();}
  static void Postfix(object __instance,ref string __result){__result=ElectricalLevelDisplay.Runtime(__instance,__result);}
 }
}
