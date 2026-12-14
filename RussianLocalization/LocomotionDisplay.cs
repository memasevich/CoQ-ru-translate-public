using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;

namespace RussianLocalization {
 internal static class LocomotionDisplay {
  internal sealed class Row {public string Name;public int MoveSpeed;public string[] English,Russian;}
  internal sealed class Data {public string Title,SingularTitle,SpeedLabel;public List<Row> Rows;}
  static Data data;static readonly object Sync=new object();
  internal static Data Load(bool active,Func<string> read){
   if(!active||read==null)return null;
   var json=read();if(String.IsNullOrEmpty(json)||json.Length>32768)return null;
   var d=JsonConvert.DeserializeObject<Data>(json);
   if(d==null||String.IsNullOrEmpty(d.Title)||String.IsNullOrEmpty(d.SingularTitle)||String.IsNullOrEmpty(d.SpeedLabel)||d.Rows==null||d.Rows.Count!=3)return null;
   var names=new HashSet<string>(StringComparer.Ordinal);
   foreach(var row in d.Rows){if(row==null||String.IsNullOrEmpty(row.Name)||!names.Add(row.Name)||row.MoveSpeed<=0||row.English==null||row.Russian==null||row.English.Length!=row.Russian.Length||row.English.Length<1||row.English.Length>8)return null;for(int i=0;i<row.English.Length;i++)if(String.IsNullOrEmpty(row.English[i])||String.IsNullOrEmpty(row.Russian[i]))return null;}
   return d;
  }
  static Data Payload(){
   if(data==null)lock(Sync)if(data==null){
    var self=ModManager.GetMod(typeof(LocomotionDisplay).Assembly);
    if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(LocomotionDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;
    var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","locomotion.ru.json"));
    data=Load(true,delegate{return f.Exists&&f.Length<=32768?File.ReadAllText(f.FullName):null;});
   }return data;
  }
  internal static List<string> Project(bool active,Data d,object locomotion,List<string> native){
   if(!active||d==null||locomotion==null||native==null)return native;
   string name=CreatorHeadingDisplay.Get(locomotion,"Name")as string;
   var speed=CreatorHeadingDisplay.Get(locomotion,"MoveSpeed");var extras=CreatorHeadingDisplay.Get(locomotion,"Extras")as IEnumerable;
   if(!(speed is int)||extras==null)return native;
   var source=new List<string>();foreach(var item in extras){if(!(item is string))return native;source.Add((string)item);}
   foreach(var row in d.Rows){
    if(row.Name!=name||row.MoveSpeed!=(int)speed||source.Count!=row.English.Length||native.Count!=source.Count+1)continue;
    for(int i=0;i<source.Count;i++)if(source[i]!=row.English[i])return native;
    var translated=new List<string>(native.Count);
    for(int i=0;i<native.Count;i++){
     // Native _T expansion may already contain the old translator's mixed text.
     // The complete source model above identifies every authored row before
     // projecting this new list. Preserve the native bullet and its color.
     if(native[i]==null||native[i].Length>8192||native[i].IndexOf('\n')>=0)return native;
     var marker=Regex.Match(native[i],@"\A(?<bullet>\{\{[A-Za-z]\|∙\}\}|∙) ",RegexOptions.CultureInvariant);
     if(!marker.Success)return native;
     string prefix=marker.Groups["bullet"].Value;
     translated.Add(prefix+" "+(i==0?d.SpeedLabel+" "+row.MoveSpeed.ToString(System.Globalization.CultureInfo.InvariantCulture):row.Russian[i-1]));
    }
    return translated;
   }return native;
  }
  internal static MethodInfo Target(string name){
   var a=typeof(ModManager).Assembly;var t=a.GetType(name=="GetChargenInfo"?"XRL.CharacterBuilds.Qud.QudLocomotionModule":"XRL.CharacterBuilds.Qud.UI.QudLocomotionModuleWindow");
   return t?.GetMethod(name,BindingFlags.Public|BindingFlags.Instance|BindingFlags.DeclaredOnly,null,name=="GetChargenInfo"?new[]{a.GetType("XRL.Blueprints.Locomotion")}:Type.EmptyTypes,null);
  }
  internal static bool Known(){
   var v=typeof(ModManager).Assembly.GetName().Version;
   return (v==new System.Version(2,0,213,22)||v==new System.Version(2,0,213,23))&&
    FlatMutationLevelDisplay.MatchIL(Target("GetChargenInfo"),"1ACC80753F52CAB015F5B5F28AC1D95F184F257BD328458C3F0A6C4AA44C223C")&&
    FlatMutationLevelDisplay.MatchIL(Target("GetTitle"),"321AA6FB615A5DC5E87C64728E6922793F67B9AA4D6DB9E8205CF4482C3DE798")&&
    FlatMutationLevelDisplay.MatchIL(Target("GetSingularTitle"),"1A2DACC3C9CF46FA9A41F1873A9773FF2A6D200D2A0F80990457F649CF48C421");
  }
  internal static bool Enabled(){return MutationTemplateDisplay.Enabled()&&DiasporaOptionalText.IsActive;}
  internal static List<string> Runtime(object locomotion,List<string> native){if(!Enabled())return native;try{return Project(true,Payload(),locomotion,native);}catch{return native;}}
  internal static string Heading(string method,string native){if(!Enabled())return native;try{var d=Payload();return d==null?native:method=="GetTitle"?d.Title:d.SingularTitle;}catch{return native;}}
 }
 [HarmonyPatch] internal static class LocomotionInfoDisplayPatch {
  static bool Prepare(){return LocomotionDisplay.Known();}
  static MethodBase TargetMethod(){return LocomotionDisplay.Target("GetChargenInfo");}
  static void Postfix(object __0,ref List<string> __result){__result=LocomotionDisplay.Runtime(__0,__result);}
 }
 [HarmonyPatch] internal static class LocomotionHeadingDisplayPatch {
  static bool Prepare(){return LocomotionDisplay.Known();}
  static IEnumerable<MethodBase> TargetMethods(){yield return LocomotionDisplay.Target("GetTitle");yield return LocomotionDisplay.Target("GetSingularTitle");}
  static void Postfix(MethodBase __originalMethod,ref string __result){__result=LocomotionDisplay.Heading(__originalMethod.Name,__result);}
 }
}
