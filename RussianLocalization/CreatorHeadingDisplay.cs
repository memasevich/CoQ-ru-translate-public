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
 // Qualified final presentation only: stock is a weapon noun elsewhere and must stay so.
 internal static class CreatorHeadingDisplay {
  const BindingFlags Public=BindingFlags.Public|BindingFlags.Instance;
  internal sealed class Row {public string Category,Title,Noun,Russian;}
  static readonly List<Row> Empty=new List<Row>();static List<Row> rows;static readonly object Sync=new object();
  internal static List<Row> Load(bool active,Func<string> read){
   if(!active||read==null)return Empty;string json=read();if(String.IsNullOrEmpty(json)||json.Length>32768)return Empty;
   var raw=JsonConvert.DeserializeObject<List<Row>>(json);if(raw==null||raw.Count>64)return Empty;
   var result=new List<Row>();var keys=new HashSet<string>(StringComparer.Ordinal);
   foreach(var row in raw){if(row==null||String.IsNullOrEmpty(row.Category)||String.IsNullOrEmpty(row.Title)||String.IsNullOrEmpty(row.Noun)||String.IsNullOrEmpty(row.Russian)||row.Category.Length>256||row.Title.Length>256||row.Noun.Length>128||row.Russian.Length>1024)continue;
    if(!keys.Add(row.Category+"\0"+row.Title+"\0"+row.Noun))throw new InvalidDataException("Duplicate creator heading role");result.Add(row);}
   return result;
  }
  static List<Row> Payload(){
   if(rows==null)lock(Sync)if(rows==null)try{
    var self=ModManager.GetMod(typeof(CreatorHeadingDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(CreatorHeadingDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return Empty;
    var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","creator-headings.ru.json"));rows=Load(true,delegate{return f.Exists&&f.Length<=32768?File.ReadAllText(f.FullName):null;});
   }catch{rows=Empty;}return rows??Empty;
  }
  internal static string HeadingFromRows(bool active,IEnumerable<Row> candidates,string category,string title,string noun,bool selected,bool breadcrumb) {
   if(!active||candidates==null||(breadcrumb&&selected))return null;
   foreach(var row in candidates)if(row.Category==category&&row.Title==title&&row.Noun==noun)return row.Russian;
   return null;
  }
  internal static string Heading(bool active,string category,string title,string noun,bool selected,bool breadcrumb){return active?HeadingFromRows(true,Payload(),category,title,noun,selected,breadcrumb):null;}
  internal static object Get(object obj,string name){if(obj==null)return null;var t=obj.GetType();var f=t.GetField(name,Public);return f!=null?f.GetValue(obj):t.GetProperty(name,Public)?.GetValue(obj,null);}
  static string Select(object window,bool active,bool breadcrumb,IEnumerable<Row> candidates) {
   var module=Get(window,"module");var rows=Get(module,"Genotypes") as IEnumerable;if(rows==null)return null;
   bool selected=false;if(breadcrumb){var m=module?.GetType().GetMethod("getSelected",Public,null,Type.EmptyTypes,null);selected=!String.IsNullOrEmpty(m?.Invoke(module,null) as string);}
   foreach(object row in rows){var c=Get(row,"Category");return HeadingFromRows(active,candidates,Get(c,"Name") as string,Get(c,"GenotypeDisplayName") as string,Get(c,"GenotypeNoun") as string,selected,breadcrumb);}
   return null;
  }
  internal static void HeaderRows(bool active,IEnumerable<Row> candidates,object window) {
   if(!active)return;try {string text=Select(window,true,false,candidates);if(text==null)return;var label=Get(Get(window,"prefabComponent"),"titleText");label?.GetType().GetMethod("SetText",Public,null,new Type[]{typeof(string)},null)?.Invoke(label,new object[]{text});}catch{/* original native title stays */}
  }
  internal static void BreadcrumbRows(bool active,IEnumerable<Row> candidates,object window,object result) {
   if(!active||result==null)return;try {string text=Select(window,true,true,candidates);if(text==null)return;var field=result.GetType().GetField("Title",Public);if(field!=null&&field.FieldType==typeof(string))field.SetValue(result,text);}catch{/* original native breadcrumb stays */}
  }
  internal static void Header(bool active,object window){if(active)HeaderRows(true,Payload(),window);}
  internal static void Breadcrumb(bool active,object window,object result){if(active)BreadcrumbRows(true,Payload(),window,result);}
  internal static bool Supported(){return DiasporaOptionalText.SchemaSupported(typeof(ModManager).Assembly.GetName().Version);}
  internal static MethodInfo Target(string name){
   var t=typeof(ModManager).Assembly.GetType("XRL.CharacterBuilds.Qud.UI.QudGenotypeModuleWindow");if(t==null)return null;
   if(name=="BeforeShow")return t.GetMethods(Public|BindingFlags.DeclaredOnly).FirstOrDefault(m=>m.Name==name&&m.ReturnType==typeof(void)&&m.GetParameters().Length==1&&m.GetParameters()[0].ParameterType.FullName=="XRL.CharacterBuilds.EmbarkBuilderModuleWindowDescriptor");
   var method=t.GetMethod(name,Public|BindingFlags.DeclaredOnly,null,Type.EmptyTypes,null);return method!=null&&method.ReturnType.IsClass&&method.ReturnType.GetField("Title",Public)?.FieldType==typeof(string)?method:null;
  }
 }
 [HarmonyPatch] internal static class CreatorHeadingBeforeShowPatch {
  static bool Prepare(){return CreatorHeadingDisplay.Supported()&&CreatorHeadingDisplay.Target("BeforeShow")!=null;}
  static MethodBase TargetMethod(){return CreatorHeadingDisplay.Target("BeforeShow");}
  static void Postfix(object __instance){CreatorHeadingDisplay.Header(DiasporaOptionalText.IsActive,__instance);}
 }
 [HarmonyPatch] internal static class CreatorHeadingBreadcrumbPatch {
  static bool Prepare(){return CreatorHeadingDisplay.Supported()&&CreatorHeadingDisplay.Target("GetBreadcrumb")!=null;}
  static MethodBase TargetMethod(){return CreatorHeadingDisplay.Target("GetBreadcrumb");}
  static void Postfix(object __instance,object __result){CreatorHeadingDisplay.Breadcrumb(DiasporaOptionalText.IsActive,__instance,__result);}
 }
}
