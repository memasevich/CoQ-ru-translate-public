using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Immutable final Tail LevelText only; original switches, signed nodes and SaveLine run first.
 internal static class TailLevelFinalDisplay {
  static readonly string[] Keys={"Agility","DV","to saves vs. forced movement","Immune to forced movement"};
  static readonly object Sync=new object();static bool loaded;static Dictionary<string,string> data;
  const string Number=@"[+\-]?[0-9]{1,10}";
  const string Value=@"(?:"+Number+@"|\{\{(?:[A-Za-z]|rules)\|"+Number+@"\}\}|[+\-]\{\{(?:[A-Za-z]|rules)\|[0-9]{1,10}\}\})";
  static readonly Regex Agility=new Regex(@"\A(?<v>"+Value+@") Agility\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  static readonly Regex DV=new Regex(@"\A(?<v>"+Value+@") DV\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  static readonly Regex Save=new Regex(@"\A(?<v>"+Value+@") to saves vs\. forced movement\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  internal static Dictionary<string,string> Load(bool active,Func<string> read){
   if(!active||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>16384)return null;var d=JsonConvert.DeserializeObject<Dictionary<string,string>>(json);if(d==null||d.Count!=Keys.Length)return null;
   foreach(string key in Keys){string ru;if(!d.TryGetValue(key,out ru)||String.IsNullOrEmpty(ru)||ru.Length>512||ru.IndexOfAny(new[]{'{','}','=','\r','\n'})>=0||Regex.IsMatch(ru,"[0-9]"))return null;}return d;
  }
  static Dictionary<string,string> Payload(){
   if(!loaded)lock(Sync)if(!loaded){try{var self=ModManager.GetMod(typeof(TailLevelFinalDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(TailLevelFinalDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","tail-level.ru.json"));data=Load(true,delegate{return f.Exists&&f.Length<=16384?File.ReadAllText(f.FullName):null;});}catch{data=null;}finally{loaded=true;}}return data;
  }
  internal static string Project(bool active,Dictionary<string,string> rows,string type,string raw){
   if(!active||rows==null||type!="XRL.World.Parts.Mutation.Tail"||String.IsNullOrEmpty(raw)||raw.Length>2048)return raw;var lines=raw.Split('\n');if(lines.Length>3)return raw;var result=new string[lines.Length];int phase=0;
   for(int i=0;i<lines.Length;i++){
    Match m;if(phase<1&&(m=Agility.Match(lines[i])).Success){result[i]=m.Groups["v"].Value+" "+rows[Keys[0]];phase=1;}
    else if(phase<2&&(m=DV.Match(lines[i])).Success){result[i]=m.Groups["v"].Value+" "+rows[Keys[1]];phase=2;}
    else if(phase<3&&(m=Save.Match(lines[i])).Success){result[i]=m.Groups["v"].Value+" "+rows[Keys[2]];phase=3;}
    else if(phase<3&&lines[i]==Keys[3]){result[i]=rows[Keys[3]];phase=3;}else return raw;
   }return String.Join("\n",result);
  }
  internal static MethodInfo Target(){return BerryLevelTextDisplay.Native("XRL.World.Parts.Mutation.BaseMutation","GetLevelText",typeof(int));}
  internal static bool Known(){try{var a=typeof(ModManager).Assembly;var v=a.GetName().Version;if(v!=new System.Version(2,0,213,22)&&v!=new System.Version(2,0,213,23))return false;bool is23=v==new System.Version(2,0,213,23);
   return FlatMutationLevelDisplay.MatchIL(Target(),is23?"1AE4AF2D4336E4CF0705AA4820ADA09957B0A5776BA9FB3B55C0D24C4BEF26B3":"05F3917945E8A998923C8ED2F37EB5E1C32872DB290C9C7A95347AC1ADEE1A6F")&&FlatMutationLevelDisplay.MatchIL(BerryLevelTextDisplay.NodeTarget("SaveLineNode"),"161C0C2A254FE3A8DB60EE18AC7BC032D0B7CD147C30A73C35813A31A5C87DB8")&&FlatMutationLevelDisplay.MatchIL(a.GetType("XRL.World.Capabilities.SavingThrows")?.GetMethod("AppendSaveBonusDescription"),is23?"5AE60D6800A61C86E81179C1C2419347E1EADCD8E86BFC24E1544A88B0A56DCF":"0D490B20B49C2953E4047BB0C03CAEA15705938E45F57AF7F53CBCEAC2D03A09")&&FlatMutationLevelDisplay.MatchIL(a.GetType("XRL.World.Parts.Mutation.Tail")?.GetMethod("CollectStats",new[]{a.GetType("XRL.Templates.StatCollector"),typeof(int)}),"207CF19D519740FC0EF7FB4AAC3C4025AE5E20A79C5BCDD8535E79FD95AD5C15");
  }catch{return false;}}
  internal static string Runtime(object instance,string raw){if(instance?.GetType().FullName!="XRL.World.Parts.Mutation.Tail"||ProceduralHistoryScope.Active||!TranslationEngine.Initialized||!TranslationEngine.IsEnabled||!DiasporaOptionalText.IsActive)return raw;try{return Project(true,Payload(),instance.GetType().FullName,raw);}catch{return raw;}}
 }
 [HarmonyPatch] internal static class TailLevelImmutableResultPatch {
  static bool Prepare(){return TailLevelFinalDisplay.Known();}
  static MethodBase TargetMethod(){return TailLevelFinalDisplay.Target();}
  [HarmonyPriority(Priority.Last)] static void Postfix(object __instance,ref string __result){__result=TailLevelFinalDisplay.Runtime(__instance,__result);}
 }
}
