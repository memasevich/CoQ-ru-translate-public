using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 internal static class CreatorSubtypeTitleDisplay {
  internal sealed class Row {public string Genotype,Subtype,Field,English,Russian;}
  static readonly List<Row> Empty=new List<Row>();static List<Row> rows;static readonly object Sync=new object();
  internal static List<Row> Load(bool active,Func<string> read){
   if(!active||read==null)return Empty;string json=read();if(String.IsNullOrEmpty(json)||json.Length>65536)return Empty;
   var raw=JsonConvert.DeserializeObject<List<Row>>(json);if(raw==null||raw.Count>256)return Empty;
   var accepted=new List<Row>();var keys=new HashSet<string>(StringComparer.Ordinal);
   foreach(var row in raw){
    if(row==null||String.IsNullOrEmpty(row.Genotype)||String.IsNullOrEmpty(row.Subtype)||row.Field!="DisplayName"||String.IsNullOrEmpty(row.English)||String.IsNullOrEmpty(row.Russian)||row.Genotype.Length>256||row.Subtype.Length>256||row.English.Length>512||row.Russian.Length>1024)continue;
    if(!keys.Add(row.Genotype+"\0"+row.Subtype+"\0"+row.Field+"\0"+row.English))throw new InvalidDataException("Duplicate subtype display role");accepted.Add(row);
   }return accepted;
  }
  static List<Row> Payload(){
   if(rows==null)lock(Sync)if(rows==null)try{
    var self=ModManager.GetMod(typeof(CreatorSubtypeTitleDisplay).Assembly);
    if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(CreatorSubtypeTitleDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return Empty;
    var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","subtype-titles.ru.json"));
    rows=Load(true,delegate{return f.Exists&&f.Length<=65536?File.ReadAllText(f.FullName):null;});
   }catch{rows=Empty;}return rows??Empty;
  }
  internal static string Select(bool active,IEnumerable<Row> candidates,string genotype,string subtype,string authored,string rendered){
   if(!active||candidates==null||rendered!=authored)return null;
   foreach(var row in candidates)if(row.Field=="DisplayName"&&row.Genotype==genotype&&row.Subtype==subtype&&row.English==authored)return row.Russian;
   return null;
  }
  internal static void Apply(bool active,IEnumerable<Row> candidates,string genotype,string subtype,string authored,object choice){
   if(!active||choice==null)return;var f=choice.GetType().GetField("Title",BindingFlags.Public|BindingFlags.Instance);if(f==null||f.FieldType!=typeof(string))return;
   string text=Select(true,candidates,genotype,subtype,authored,f.GetValue(choice)as string);if(text!=null)f.SetValue(choice,text);
  }
  internal static MethodInfo Target(){return typeof(ModManager).Assembly.GetType("XRL.CharacterBuilds.Qud.QudSubtypeModule")?.GetMethod("choiceFromSubtype",BindingFlags.Public|BindingFlags.Instance|BindingFlags.DeclaredOnly,null,new Type[]{typeof(SubtypeEntry)},null);}
  internal static void OnChoiceWithRows(bool active,IEnumerable<Row> candidates,object module,object subtype,object choice){
   if(!active||module==null||subtype==null||choice==null)return;try{
    var builder=CreatorHeadingDisplay.Get(module,"builder");var genotypeType=typeof(ModManager).Assembly.GetType("XRL.CharacterBuilds.Qud.QudGenotypeModule");
    var getModule=builder?.GetType().GetMethods(BindingFlags.Public|BindingFlags.Instance).FirstOrDefault(m=>m.Name=="GetModule"&&m.IsGenericMethodDefinition&&m.GetGenericArguments().Length==1&&m.GetParameters().Length==0);
    if(genotypeType==null||getModule==null)return;
    var genotypeModule=getModule.MakeGenericMethod(genotypeType).Invoke(builder,null);
    var genotype=CreatorHeadingDisplay.Get(CreatorHeadingDisplay.Get(genotypeModule,"data"),"Entry");
    string genotypeName=CreatorHeadingDisplay.Get(genotype,"Name")as string,subtypeName=CreatorHeadingDisplay.Get(subtype,"Name")as string;
    var overrides=CreatorHeadingDisplay.Get(module,"Overrides")as IDictionary;if(overrides==null||!overrides.Contains(subtype))return;
    var source=overrides[subtype];if(source==null||(CreatorHeadingDisplay.Get(source,"Name")as string)!=subtypeName)return;
    Apply(true,candidates,genotypeName,subtypeName,CreatorHeadingDisplay.Get(source,"BaseDisplayName")as string,choice);
   }catch{}
  }
  internal static void OnChoice(bool active,object module,object subtype,object choice){if(active)OnChoiceWithRows(true,Payload(),module,subtype,choice);}
 }
 [HarmonyPatch] internal static class CreatorSubtypeTitlePatch {
  static bool Prepare(){var m=CreatorSubtypeTitleDisplay.Target();return CreatorHeadingDisplay.Supported()&&m!=null&&m.ReturnType.IsClass&&m.ReturnType.GetField("Title",BindingFlags.Public|BindingFlags.Instance)?.FieldType==typeof(string);}
  static MethodBase TargetMethod(){return CreatorSubtypeTitleDisplay.Target();}
  static void Postfix(object __instance,object __0,object __result){CreatorSubtypeTitleDisplay.OnChoice(DiasporaOptionalText.IsActive,__instance,__0,__result);}
 }
}
