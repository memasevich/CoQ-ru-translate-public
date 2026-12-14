using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using XRL;

namespace RussianLocalization {
 // Only scratch output inside GetDescription/GetLevelText. Never alter templates,
 // collectors, factory entries, ability descriptions, events, or saved objects.
 internal static class MutationTemplateDisplay {
  internal sealed class Scope { internal string Type, Section; }
  internal sealed class Frame {
   internal readonly Dictionary<object,JObject> Nodes = new Dictionary<object,JObject>(BerryLevelTextDisplay.RefComparer.Instance);
  }
  internal sealed class SpanState { internal JObject Node; internal int Start; }
  [ThreadStatic] internal static Scope CurrentScope;
  [ThreadStatic] internal static Frame CurrentFrame;
  static Dictionary<string,JObject> baseRows, dlcRows;
  static readonly object Sync = new object();
  static readonly BindingFlags Flags = BindingFlags.Public | BindingFlags.Instance;
  static readonly Regex Number = new Regex(@"[+-]?[0-9]+", RegexOptions.CultureInvariant);
  static readonly Dictionary<string,string[]> Units = new Dictionary<string,string[]>(StringComparer.Ordinal) {
   {"round",new[]{"ход","хода","ходов"}}, {"day",new[]{"день","дня","дней"}},
   {"rank",new[]{"ранг","ранга","рангов"}}, {"square",new[]{"клетку","клетки","клеток"}},
   {"degree",new[]{"градус","градуса","градусов"}}, {"serving",new[]{"порцию","порции","порций"}},
   {"seed",new[]{"семя","семени","семян"}}, {"hit point",new[]{"очко здоровья","очка здоровья","очков здоровья"}},
   {"penetrating hit",new[]{"пробивающее попадание","пробивающих попадания","пробивающих попаданий"}},
   {"move action",new[]{"действие перемещения","действия перемещения","действий перемещения"}}
  };
  internal static bool Supported() {
   var v=typeof(ModManager).Assembly.GetName().Version;
   return (v == new System.Version(2,0,213,22) || v == new System.Version(2,0,213,23))
    && FlatMutationLevelDisplay.MatchIL(BerryLevelTextDisplay.TemplateTarget(),"189B7F23F1D2F3BC2C747C0AA4866DC95076D6FD7A9D129EEDE1AE85BAD7C7E8");
  }
  internal static bool Enabled() { return TranslationEngine.Initialized && TranslationEngine.IsEnabled && !ProceduralHistoryScope.Active; }
  internal static Dictionary<string,JObject> Load(bool authorized, Func<string> read) {
   var result = new Dictionary<string,JObject>(StringComparer.Ordinal);
   if (!authorized || read == null) return result;
   string json = read(); if (String.IsNullOrEmpty(json) || json.Length > 2097152) return result;
   var rows = JArray.Parse(json); if (rows.Count > 256) throw new InvalidDataException("Too many display templates");
   foreach (JObject row in rows) {
    string id = (string)row["TemplateID"], type = (string)row["MutationType"];
    if (id == null || !id.StartsWith("Mutation.",StringComparison.Ordinal) || id.Length > 256 ||
        type == null || !type.StartsWith("XRL.World.Parts.Mutation.",StringComparison.Ordinal) ||
        !(row["Nodes"] is JArray)) throw new InvalidDataException("Invalid mutation display template");
    result.Add(id,row);
   }
   return result;
  }
  static Dictionary<string,JObject> Payload(bool dlc) {
   lock(Sync) {
    var rows = dlc ? dlcRows : baseRows; if (rows != null) return rows;
    try {
     var self = ModManager.GetMod(typeof(MutationTemplateDisplay).Assembly);
     if (self == null || !Object.ReferenceEquals(self.Assembly,typeof(MutationTemplateDisplay).Assembly) || String.IsNullOrEmpty(self.Path)) return null;
     var file = new FileInfo(Path.Combine(self.Path,"Optional",dlc?"Diaspora":"Base213","mutation-templates.ru.json"));
     rows = Load(true,delegate {return file.Exists && file.Length <= 2097152 ? File.ReadAllText(file.FullName) : null;});
    } catch {rows = new Dictionary<string,JObject>(StringComparer.Ordinal);}
    if(dlc) dlcRows=rows; else baseRows=rows; return rows;
   }
  }
  // Existing individually tested renderers retain ownership of these templates.
  internal static bool Existing(string id, bool dlc) {
   if(id=="Mutation.Beak.Description") return true;
   if(!dlc) return false;
   if(id=="Mutation.Claws.Description" || id=="Mutation.Explosive Berries.LevelText" || id=="Mutation.Tail.LevelText" || id=="Mutation.Electrical Generation.LevelText") return true;
   // Other DLC level templates already use their own qualified renderer.
   if (id.EndsWith(".LevelText",StringComparison.Ordinal) && id!="Mutation.Cloning.LevelText" && id!="Mutation.Gas Bags.LevelText" && id!="Mutation.Motile Roots.LevelText" && id!="Mutation.Electrical Generation.LevelText") {
    var data=Payload(true);
    if(data!=null && data.ContainsKey(id))return true;
   }
   return false;
  }
  internal static Frame Bind(bool active, JObject definition, object template) {
   if(!active || definition==null || template==null || (string)definition["TemplateID"] != CreatorHeadingDisplay.Get(template,"ID") as string) return null;
   var frame = new Frame(); return BindNodes((JArray)definition["Nodes"],CreatorHeadingDisplay.Get(template,"Nodes") as IEnumerable,frame,0) ? frame : null;
  }
  static bool BindNodes(JArray expected, IEnumerable native, Frame frame, int depth) {
   if(expected==null || native==null || depth>12 || expected.Count>512)return false;
   var nodes=new List<object>();foreach(var n in native)nodes.Add(n);if(nodes.Count!=expected.Count)return false;
   for(int i=0;i<nodes.Count;i++) {
    var want=expected[i] as JObject;var node=nodes[i];if(want==null || node==null || node.GetType().FullName!="XRL.Templates."+(string)want["Kind"])return false;
    foreach(var p in want.Properties()) {
     if(p.Name=="Kind" || p.Name=="Russian" || p.Name=="RussianLabel" || p.Name=="Words")continue;
     if(p.Name=="Nodes") {if(!BindNodes((JArray)p.Value,CreatorHeadingDisplay.Get(node,"Nodes") as IEnumerable,frame,depth+1))return false;continue;}
     if(p.Name=="Cases") {
      var cases=CreatorHeadingDisplay.Get(node,"caseNodes") as IDictionary;var obj=(JObject)p.Value;if(cases==null || cases.Count!=obj.Count)return false;
      foreach(var c in obj.Properties()) {if(!cases.Contains(c.Name))return false;var item=cases[c.Name];if(item==null || item.GetType().FullName!="XRL.Templates.CaseNode" || (string)CreatorHeadingDisplay.Get(item,"Value")!=c.Name || !BindNodes((JArray)c.Value,CreatorHeadingDisplay.Get(item,"Nodes") as IEnumerable,frame,depth+1))return false;}continue;
     }
     if(p.Name=="Default") {var d=CreatorHeadingDisplay.Get(node,"defaultNode");if(d==null || d.GetType().FullName!="XRL.Templates.CaseNode" || CreatorHeadingDisplay.Get(d,"Value")!=null || !BindNodes((JArray)p.Value,CreatorHeadingDisplay.Get(d,"Nodes") as IEnumerable,frame,depth+1))return false;continue;}
     var value=CreatorHeadingDisplay.Get(node,p.Name);
     if(p.Name=="Filters") {var filters=new JArray();if(value is IEnumerable list)foreach(var x in list)if(!String.IsNullOrEmpty(x as string))filters.Add((string)x);if(!JToken.DeepEquals(p.Value,filters))return false;}
     else if(!JToken.DeepEquals(p.Value,value==null?JValue.CreateNull():JToken.FromObject(value)))return false;
    }
    if((string)want["Kind"]=="SwitchNode" && want["Default"]==null && CreatorHeadingDisplay.Get(node,"defaultNode")!=null)return false;
    frame.Nodes[node]=want;
   }return true;
  }
  internal static Frame RuntimeFrame(object template) {
   if(CurrentScope==null || !Enabled())return null;
   string id=CreatorHeadingDisplay.Get(template,"ID") as string;
   bool dlc=DiasporaOptionalText.IsActive;
   if(id==null || Existing(id,dlc))return null;
   JObject row=null;var data=dlc?Payload(true):null;
   if(data==null || !data.TryGetValue(id,out row)){data=Payload(false);if(data==null || !data.TryGetValue(id,out row))return null;}
   if((string)row["MutationType"]!=CurrentScope.Type || (string)row["Section"]!=CurrentScope.Section)return null;
   return Bind(true,row,template);
  }
  internal static string Unit(string raw,string unit) {
   string[] forms;if(raw==null || String.IsNullOrEmpty(unit) || !Units.TryGetValue(unit,out forms))return raw;
   var m=Regex.Match(raw,@"\A(?<value>.*[0-9][^\r\n]*?) (?<unit>"+Regex.Escape(unit)+@"s?)(?<end>\}\})?\z",RegexOptions.CultureInvariant);
   if(!m.Success)return raw;
   var nums=Number.Matches(m.Groups["value"].Value);long n;
   if(nums.Count==0 || !Int64.TryParse(nums[nums.Count-1].Value,out n))return raw;n=Math.Abs(n%100);
   int form=n>=11&&n<=14?2:n%10==1?0:n%10>=2&&n%10<=4?1:2;
   string scalar=Regex.Replace(m.Groups["value"].Value,@"\{\{(?:rules|[A-Za-z])\||\}\}","");
   if(!Regex.IsMatch(scalar,@"\A[+-]?[0-9]+\z",RegexOptions.CultureInvariant))form=2;
   return m.Groups["value"].Value+" "+forms[form]+m.Groups["end"].Value;
  }
  static string Value(JObject row,string text) {
   var words=row["Words"] as JObject;
   if(words!=null) {
    var m=Regex.Match(text,@"\A(?<open>\{\{(?:rules|[a-zA-Z])\|)(?<key>[^{}|]+)\}\}\z");
    string ru=(string)words[m.Success?m.Groups["key"].Value:text];
    if(ru!=null)return m.Success?m.Groups["open"].Value+ru+"}}":ru;
   }
   return Unit(text,(string)row["Unit"]);
  }
  internal static string Project(JObject row,string raw) {
   if(row==null || raw==null || raw.Length>32768)return raw;
   string kind=(string)row["Kind"];
   if(kind=="TextNode")return raw==(string)row["Text"] ? ((string)row["Russian"]??raw) : raw;
   if(kind=="StatNode" || kind=="StatLineNode") {
    string end=raw.EndsWith("\n",StringComparison.Ordinal)?"\n":"", text=end.Length==0?raw:raw.Substring(0,raw.Length-1);
    if(kind=="StatLineNode") {string prefix=(string)row["DisplayName"]+": ";if(!text.StartsWith(prefix,StringComparison.Ordinal))return raw;string label=(string)row["RussianLabel"];if(String.IsNullOrEmpty(label))return raw;return label+": "+Value(row,text.Substring(prefix.Length))+end;}
    return Value(row,text)+end;
   }
   return raw;
  }
  internal static SpanState Start(object node,object builder) {
   JObject row;if(CurrentFrame==null || !Enabled() || !CurrentFrame.Nodes.TryGetValue(node,out row))return null;
   if((string)row["Kind"]=="TextNode" && (string)row["Text"]==(string)row["Russian"])return null;
   var length=builder?.GetType().GetField("Length",Flags);if(length==null)return null;
   return new SpanState {Node=row,Start=(int)length.GetValue(builder)};
  }
  internal static void Finish(object builder,SpanState state) {
   if(state==null || builder==null || !Enabled())return;
   var type=builder.GetType();var length=type.GetField("Length",Flags);if(length==null)return;
   int count=(int)length.GetValue(builder)-state.Start;if(count<0 || count>32768)return;
   var toString=type.GetMethod("ToString",Flags,null,new[]{typeof(int),typeof(int)},null);
   var remove=type.GetMethod("Remove",Flags,null,new[]{typeof(int),typeof(int)},null);
   var append=type.GetMethod("Append",Flags,null,new[]{typeof(string)},null);if(toString==null || remove==null || append==null)return;
   string raw=(string)toString.Invoke(builder,new object[]{state.Start,count}), ru=Project(state.Node,raw);if(ru==raw)return;
   remove.Invoke(builder,new object[]{state.Start,count});append.Invoke(builder,new object[]{ru});
  }
 }
 [HarmonyPatch] internal static class MutationTemplateDisplayScopePatch {
  static bool Prepare(){return MutationTemplateDisplay.Supported();}
  static IEnumerable<MethodBase> TargetMethods(){yield return BerryLevelTextDisplay.Native("XRL.World.Parts.Mutation.BaseMutation","GetDescription");yield return BerryLevelTextDisplay.Native("XRL.World.Parts.Mutation.BaseMutation","GetLevelText",typeof(int));}
  static void Prefix(object __instance,MethodBase __originalMethod,out MutationTemplateDisplay.Scope __state){__state=MutationTemplateDisplay.CurrentScope;MutationTemplateDisplay.CurrentScope=MutationTemplateDisplay.Enabled()?new MutationTemplateDisplay.Scope{Type=__instance.GetType().FullName,Section=__originalMethod.Name=="GetDescription"?"description":"leveltext"}:null;}
  static Exception Finalizer(Exception __exception,MutationTemplateDisplay.Scope __state){MutationTemplateDisplay.CurrentScope=__state;return __exception;}
 }
 [HarmonyPatch] internal static class MutationTemplateDisplayBuildPatch {
  static bool Prepare(){return MutationTemplateDisplay.Supported();}
  static MethodBase TargetMethod(){return BerryLevelTextDisplay.TemplateTarget();}
  static void Prefix(object __instance,out MutationTemplateDisplay.Frame __state){__state=MutationTemplateDisplay.CurrentFrame;MutationTemplateDisplay.CurrentFrame=null;try{MutationTemplateDisplay.CurrentFrame=MutationTemplateDisplay.RuntimeFrame(__instance);}catch{ /* Unrecognized third-party template. */ }}
  static Exception Finalizer(Exception __exception,MutationTemplateDisplay.Frame __state){MutationTemplateDisplay.CurrentFrame=__state;return __exception;}
 }
 [HarmonyPatch] internal static class MutationTemplateDisplayNodePatch {
  static bool Prepare(){return MutationTemplateDisplay.Supported();}
  static IEnumerable<MethodBase> TargetMethods(){foreach(var name in new[]{"TextNode","StatNode","StatLineNode"})yield return BerryLevelTextDisplay.NodeTarget(name);}
  static void Prefix(object __instance,object __0,out MutationTemplateDisplay.SpanState __state){__state=MutationTemplateDisplay.Start(__instance,__0);}
  static void Postfix(object __0,MutationTemplateDisplay.SpanState __state){MutationTemplateDisplay.Finish(__0,__state);}
 }
}
