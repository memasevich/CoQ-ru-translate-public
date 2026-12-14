using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Exact source-role presentation at the final postfix formatter. No modifier/ID writes.
 internal static class StatSourceDisplay {
  internal sealed class Row {public string StatKey,What,SourceKey,EnglishSource,Positive,Negative;}
  static readonly List<Row> Empty=new List<Row>();static List<Row> rows;static readonly object Sync=new object();
  internal static List<Row> Load(bool active,Func<string> read){
   if(!active||read==null)return Empty;var json=read();if(String.IsNullOrEmpty(json)||json.Length>65536)return Empty;
   var raw=JsonConvert.DeserializeObject<List<Row>>(json);if(raw==null||raw.Count>128)return Empty;
   var result=new List<Row>();var keys=new HashSet<string>(StringComparer.Ordinal);
   foreach(var row in raw){if(row==null||String.IsNullOrEmpty(row.StatKey)||String.IsNullOrEmpty(row.What)||String.IsNullOrEmpty(row.SourceKey)||String.IsNullOrEmpty(row.EnglishSource)||!FrameValid(row.Positive)||!FrameValid(row.Negative))continue;
    if(!keys.Add(row.StatKey+"\0"+row.What+"\0"+row.EnglishSource))throw new InvalidDataException("Duplicate stat display source");result.Add(row);}
   return result;
  }
  static bool FrameValid(string frame){
   if(String.IsNullOrEmpty(frame)||frame.Length>4096||!frame.StartsWith("\n",StringComparison.Ordinal))return false;
   string rest=frame.Replace("{amount}","").Replace("{source}","");
   return frame.IndexOf("{amount}",StringComparison.Ordinal)>=0&&frame.IndexOf("{amount}",StringComparison.Ordinal)==frame.LastIndexOf("{amount}",StringComparison.Ordinal)&&
    frame.IndexOf("{source}",StringComparison.Ordinal)>=0&&frame.IndexOf("{source}",StringComparison.Ordinal)==frame.LastIndexOf("{source}",StringComparison.Ordinal)&&rest.IndexOf('{')<0&&rest.IndexOf('}')<0;
  }
  static List<Row> Payload(){
   if(rows==null)lock(Sync)if(rows==null)try{
    var self=ModManager.GetMod(typeof(StatSourceDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(StatSourceDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return Empty;
    var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","stat-change.ru.json"));rows=Load(true,delegate{return f.Exists&&f.Length<=65536?File.ReadAllText(f.FullName):null;});
   }catch{rows=Empty;}return rows??Empty;
  }
  internal static bool HasModifier(object stats,string key,int bonus,string source){
   var all=CreatorHeadingDisplay.Get(stats,"modifiers")as IDictionary;if(all==null||!all.Contains(key))return false;
   var list=all[key]as IEnumerable;if(list==null)return false;
   foreach(var row in list)if((CreatorHeadingDisplay.Get(row,"Source")as string)==source&&
      CreatorHeadingDisplay.Get(row,"Bonus")is int value&&value==bonus&&CreatorHeadingDisplay.Get(row,"Type")?.ToString()=="Linear")return true;
   return false;
  }
  internal static string Format(bool active,IEnumerable<Row> candidates,object stats,string what,int change,string source,Func<string,string> translate){
   if(!active||candidates==null||stats==null||translate==null||change==Int32.MinValue)return null;
   foreach(var row in candidates){
    if(row.What!=what||row.EnglishSource!=source||!HasModifier(stats,row.StatKey,change,source))continue;
    if(change==0)return "";
    string name=translate(row.SourceKey);if(String.IsNullOrEmpty(name)||name==row.EnglishSource)return null;
    string frame=change>0?row.Positive:row.Negative;
    return frame.Replace("{amount}",Math.Abs(change).ToString(CultureInfo.InvariantCulture)).Replace("{source}",name);
   }return null;
  }
  internal static bool Apply(bool active,IEnumerable<Row> candidates,object stats,string what,int change,string source,Func<string,string> translate,ref int result){
   string text=Format(active,candidates,stats,what,change,source,translate);if(text==null)return false;
   var field=stats.GetType().GetField("postfix",BindingFlags.Public|BindingFlags.Instance);if(field==null||field.FieldType!=typeof(string))return false;
   if(text.Length>0)field.SetValue(stats,(field.GetValue(stats)as string??"")+text);
   result=change>0?1:change<0?-1:0;return true;
  }
  static string Exact(string key){return DiasporaOptionalText.TryGet(key,out var value)?value:null;}
  internal static bool Runtime(object stats,string what,int change,string source,ref int result){
   if(ProceduralHistoryScope.Active||!DiasporaOptionalText.IsActive)return false;
   return Apply(true,Payload(),stats,what,change,source,Exact,ref result);
  }
  internal static MethodInfo Target(){return typeof(ModManager).Assembly.GetType("XRL.Templates.StatCollector")?.GetMethod("AddChangePostfix",BindingFlags.Public|BindingFlags.Instance|BindingFlags.DeclaredOnly,null,new Type[]{typeof(string),typeof(int),typeof(string)},null);}
 }
 [HarmonyPatch] internal static class StatSourcePostfixPatch {
  static bool Prepare(){return CreatorHeadingDisplay.Supported()&&StatSourceDisplay.Target()?.ReturnType==typeof(int);}
  static MethodBase TargetMethod(){return StatSourceDisplay.Target();}
  static bool Prefix(object __instance,string __0,int __1,string __2,ref int __result){return !StatSourceDisplay.Runtime(__instance,__0,__1,__2,ref __result);}
 }
}
