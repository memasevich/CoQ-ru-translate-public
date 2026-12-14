using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Native strings context + ID + exact fallback, never a global word replacement.
 internal static class DiasporaContextDisplay {
  internal sealed class Row {public string Context, ID, English, Russian;}
  private static List<Row> rows;
  private static readonly object Sync=new object();
  internal static List<Row> Load(bool authorized,Func<string> read) {
   if(!authorized || read==null)return new List<Row>();
   string json=read();if(String.IsNullOrEmpty(json)||json.Length>1048576)return new List<Row>();
   var raw=JsonConvert.DeserializeObject<List<Row>>(json);if(raw==null||raw.Count>4096)return new List<Row>();
   var result=new List<Row>();var keys=new HashSet<string>(StringComparer.Ordinal);
   foreach(var row in raw) {
    if(row==null||String.IsNullOrEmpty(row.Context)||String.IsNullOrEmpty(row.ID)||String.IsNullOrEmpty(row.English)||String.IsNullOrEmpty(row.Russian)||row.Context.Length>256||row.ID.Length>512||row.English.Length>4096||row.Russian.Length>8192)continue;
    if(!keys.Add(row.Context+"\0"+row.ID))throw new InvalidDataException("Duplicate context ID");result.Add(row);
   }
   return result;
  }
  internal static string Select(bool active,IEnumerable<Row> candidates,string context,string id,string rendered) {
   if(!active||candidates==null)return rendered;
   foreach(var row in candidates)if(row.Context==context&&row.ID==id&&row.English==rendered)return row.Russian;
   return rendered;
  }
  internal static string Translate(string context,string id,string rendered) {
   if(!DiasporaOptionalText.IsActive)return rendered;
   if(rows==null)lock(Sync)if(rows==null)try {
    var self=ModManager.GetMod(typeof(DiasporaContextDisplay).Assembly);
    if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(DiasporaContextDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return rendered;
    var file=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","context.ru.json"));
    rows=Load(true,delegate{return file.Exists&&file.Length<=1048576?File.ReadAllText(file.FullName):null;});
   }catch {rows=new List<Row>();}
   return Select(DiasporaOptionalText.IsActive,rows,context,id,rendered);
  }
 }
 [HarmonyPatch]
 internal static class DiasporaNativeLabelPatch {
  private static MethodInfo NativeMethod(){return typeof(ModManager).Assembly.GetType("XRL.Language.Strings")?.GetMethod("_S",BindingFlags.Public|BindingFlags.Static,null,new Type[]{typeof(string),typeof(string)},null);}
  static bool Prepare(){return DiasporaOptionalText.SchemaSupported(typeof(ModManager).Assembly.GetName().Version)&&NativeMethod()!=null;}
  static MethodBase TargetMethod(){return NativeMethod();}
  static void Postfix(string __0,string __1,ref string __result){__result=DiasporaContextDisplay.Translate(__0,__1,__result);}
 }
}
