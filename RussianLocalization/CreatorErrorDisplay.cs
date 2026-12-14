using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Only the already assembled red diagnostics suffix of the native creator option.
 // Never translate/write compatibility event Messages, Valid, Modified, Entry or Exemplar.
 internal static class CreatorErrorDisplay {
  internal sealed class Row {public string MutationType,English,Russian;}
  static readonly object Sync=new object();static bool loaded;static List<Row> rows;
  internal static bool Allowed(Row row){return row!=null&&((row.MutationType=="XRL.World.Parts.Mutation.SharpClaws"&&row.English=="Must have at least one hand or foot.")||(row.MutationType=="XRL.World.Parts.Mutation.PrehensileTail"&&row.English=="Must have Tail rank 2.")||(row.MutationType=="XRL.World.Parts.Mutation.Muzzle"&&row.English=="Must have at least one face."));}
  internal static List<Row> Load(bool active,Func<string> read){
   if(!active||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>16384)return null;var result=JsonConvert.DeserializeObject<List<Row>>(json);if(result==null||result.Count!=3)return null;var keys=new HashSet<string>(StringComparer.Ordinal);
   foreach(var row in result)if(!Allowed(row)||String.IsNullOrEmpty(row.Russian)||row.Russian.Length>2048||row.Russian.IndexOfAny(new[]{'{','}','='})>=0||!keys.Add(row.MutationType+"\0"+row.English))return null;return result;
  }
  static List<Row> Payload(){
   if(!loaded)lock(Sync)if(!loaded){try{var self=ModManager.GetMod(typeof(CreatorErrorDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(CreatorErrorDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","creator-errors.ru.json"));rows=Load(true,delegate{return f.Exists&&f.Length<=16384?File.ReadAllText(f.FullName):null;});}catch{rows=null;}finally{loaded=true;}}return rows;
  }
  internal static string Project(bool active,List<Row> data,string type,string raw,IEnumerable<string> messages){
   if(!active||data==null||type==null||raw==null||messages==null)return raw;var source=new List<string>();foreach(var message in messages){if(message==null||message.Length>8192||source.Count>=32)return raw;source.Add(message);}if(source.Count==0)return raw;
   string suffix="\n\n{{R|"+String.Join("\n",source.ToArray())+"}}";if(!raw.EndsWith(suffix,StringComparison.Ordinal))return raw;
   var translated=new string[source.Count];bool changed=false;for(int i=0;i<source.Count;i++){var row=data.FirstOrDefault(r=>r.MutationType==type&&r.English==source[i]);translated[i]=row==null?source[i]:row.Russian;changed|=row!=null;}
   return changed?raw.Substring(0,raw.Length-suffix.Length)+"\n\n{{R|"+String.Join("\n",translated)+"}}":raw;
  }
  internal static bool Apply(bool active,List<Row> data,object instance){
   if(!active||instance==null||instance.GetType().FullName!="XRL.CharacterBuilds.Qud.QudMutationsModule+Mutation")return false;
   var exemplar=CreatorHeadingDisplay.Get(instance,"Exemplar");var messages=CreatorHeadingDisplay.Get(instance,"Messages")as IEnumerable<string>;var option=CreatorHeadingDisplay.Get(instance,"Option");if(exemplar==null||messages==null||option==null)return false;
   var field=option.GetType().GetField("LongDescription",BindingFlags.Public|BindingFlags.Instance);if(field==null||field.FieldType!=typeof(string)||field.IsInitOnly)return false;string raw=field.GetValue(option)as string;string value=Project(active,data,exemplar.GetType().FullName,raw,messages);if(value==raw)return false;field.SetValue(option,value);return true;
  }
  internal static MethodInfo Target(){return typeof(ModManager).Assembly.GetType("XRL.CharacterBuilds.Qud.QudMutationsModule+Mutation")?.GetMethod("UpdateDescription",BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly,null,Type.EmptyTypes,null);}
  internal static bool Known(){var m=Target();var version=typeof(ModManager).Assembly.GetName().Version;if((version!=new System.Version(2,0,213,21)&&version!=new System.Version(2,0,213,22)&&version!=new System.Version(2,0,213,23))||m==null||m.ReturnType!=typeof(void))return false;byte[] il=m.GetMethodBody()?.GetILAsByteArray();if(il==null)return false;using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(il)).Replace("-","")==(version==new System.Version(2,0,213,23)?"5A428B44677C8AD413558CF10050AEE6815C019E5746596FC7C506988C871FD7":"0687FE42FE0DEED57897C677419BC8E14926FF990F22E3BEF2BCAB447CE11458");}
  internal static void Runtime(object instance){bool active=!ProceduralHistoryScope.Active&&TranslationEngine.Initialized&&TranslationEngine.IsEnabled&&DiasporaOptionalText.IsActive;if(active)Apply(true,Payload(),instance);}
 }
 [HarmonyPatch] internal static class CreatorCompatibilityDescriptionPatch {
  static bool Prepare(){return CreatorErrorDisplay.Known();}
  static MethodBase TargetMethod(){return CreatorErrorDisplay.Target();}
  static void Postfix(object __instance){CreatorErrorDisplay.Runtime(__instance);}
 }
}
