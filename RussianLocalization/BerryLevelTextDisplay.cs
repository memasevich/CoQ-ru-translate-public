using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;

namespace RussianLocalization {
 // One authored display graph. Never change the template, stat provider or generated values.
 internal static class BerryLevelTextDisplay {
  internal const string TemplateID="Mutation.Explosive Berries.LevelText";
  internal sealed class Node {public string Kind,Text,Russian,Name,Unit;}
  internal sealed class Forms {public string One,Few,Many;}
  internal sealed class Definition {public string TemplateID;public List<Node> Nodes;public Forms RoundForms;}
  internal sealed class RefComparer:IEqualityComparer<object> {
   internal static readonly RefComparer Instance=new RefComparer();
   public new bool Equals(object a,object b){return Object.ReferenceEquals(a,b);}
   public int GetHashCode(object x){return RuntimeHelpers.GetHashCode(x);}
  }
  internal sealed class Frame {
   internal readonly Dictionary<object,string> Text=new Dictionary<object,string>(RefComparer.Instance);
   internal readonly HashSet<object> Rounds=new HashSet<object>(RefComparer.Instance);
   internal Forms RoundForms;
  }
  internal sealed class DisplayState {internal bool Previous;}
  internal sealed class TemplateState {internal Frame Previous;}
  [ThreadStatic] internal static bool Display;
  [ThreadStatic] internal static Frame Current;
  static Definition definition;static volatile bool loaded;static readonly object Sync=new object();
  static readonly BindingFlags Public=BindingFlags.Public|BindingFlags.Instance;
  internal static Definition Load(bool active,Func<string> read){
   if(!active||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>32768)return null;
   var d=JsonConvert.DeserializeObject<Definition>(json);if(d==null||d.TemplateID!=TemplateID||d.Nodes==null||d.Nodes.Count!=22||d.RoundForms==null||String.IsNullOrEmpty(d.RoundForms.One)||String.IsNullOrEmpty(d.RoundForms.Few)||String.IsNullOrEmpty(d.RoundForms.Many))return null;
   foreach(var n in d.Nodes){
    if(n==null)return null;
    if(n.Kind=="Text"){if(String.IsNullOrEmpty(n.Text)||n.Russian==null||n.Text.Length>4096||n.Russian.Length>8192)return null;}
    else if(n.Kind=="Stat"){if(String.IsNullOrEmpty(n.Name)||n.Unit==null)return null;}
    else return null;
   }return d;
  }
  static Definition Payload(){
   if(!loaded)lock(Sync)if(!loaded){try{
    var self=ModManager.GetMod(typeof(BerryLevelTextDisplay).Assembly);
    if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(BerryLevelTextDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;
    var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","berry-level.ru.json"));
    definition=Load(true,delegate{return f.Exists&&f.Length<=32768?File.ReadAllText(f.FullName):null;});
   }catch{definition=null;}finally{loaded=true;}}
   return definition;
  }
  internal static Frame Bind(bool active,Definition d,object template){
   if(!active||d==null||template==null||(CreatorHeadingDisplay.Get(template,"ID")as string)!=TemplateID)return null;
   var collection=CreatorHeadingDisplay.Get(template,"Nodes")as IEnumerable;if(collection==null)return null;
   var nodes=new List<object>();foreach(var n in collection)nodes.Add(n);if(nodes.Count!=d.Nodes.Count)return null;
   var frame=new Frame {RoundForms=d.RoundForms};
   for(int i=0;i<nodes.Count;i++){
    var expected=d.Nodes[i];var n=nodes[i];if(n==null)return null;
    if(expected.Kind=="Text"){
     if(n.GetType().FullName!="XRL.Templates.TextNode"||(CreatorHeadingDisplay.Get(n,"Text")as string)!=expected.Text)return null;
     if(expected.Text!=expected.Russian)frame.Text[n]=expected.Russian;
    }else{
     if(n.GetType().FullName!="XRL.Templates.StatNode"||(CreatorHeadingDisplay.Get(n,"Name")as string)!=expected.Name||
        (CreatorHeadingDisplay.Get(n,"Unit")as string??"")!=expected.Unit)return null;
     var filters=CreatorHeadingDisplay.Get(n,"Filters")as IEnumerable;
     if(filters!=null)foreach(var filter in filters)if(!String.IsNullOrEmpty(filter as string))return null;
     if(expected.Name=="GrowthRounds"&&expected.Unit=="round")frame.Rounds.Add(n);
    }
   }return frame;
  }
  internal static bool EnterDisplay(bool active,bool exactType){bool old=Display;Display=active&&exactType;return old;}
  internal static void ExitDisplay(bool old){Display=old;}
  internal static Frame EnterFrame(Frame next){var old=Current;Current=next;return old;}
  internal static void ExitFrame(Frame old){Current=old;}
  internal static string Text(bool active,object node){return active&&!ProceduralHistoryScope.Active&&Display&&Current!=null&&node!=null&&Current.Text.TryGetValue(node,out var text)?text:null;}
  internal static string RoundWord(string raw,Forms forms){
   if(forms==null)return null;
   int n;if(String.IsNullOrEmpty(raw)||!Int32.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out n)||n<=0)return null;
   int h=n%100,t=n%10;return h>=11&&h<=14?forms.Many:t==1?forms.One:t>=2&&t<=4?forms.Few:forms.Many;
  }
  static object Invoke(MethodInfo m,object instance,object[] args){
   try{return m.Invoke(instance,args);}catch(TargetInvocationException e){if(e.InnerException!=null)ExceptionDispatchInfo.Capture(e.InnerException).Throw();throw;}
  }
  internal static bool Append(object sb,string text){
   var method=sb?.GetType().GetMethod("Append",Public,null,new Type[]{typeof(string)},null);if(method==null)return false;
   Invoke(method,sb,new object[]{text});return true;
  }
  internal static string Unit(bool active,object node,object stats){
   if(!active||ProceduralHistoryScope.Active||!Display||Current==null||node==null||stats==null||!Current.Rounds.Contains(node))return null;
   var get=stats.GetType().GetMethod("Get",Public,null,new Type[]{typeof(string)},null);if(get==null)return null;
   string raw=Invoke(get,stats,new object[]{"GrowthRounds"})as string;string unit=RoundWord(raw,Current.RoundForms);if(unit==null)return null;
   var type=node.GetType();var ctor=type.GetConstructor(new Type[]{typeof(string),typeof(string)});if(ctor==null)return null;
   var copy=ctor.Invoke(new object[]{"GrowthRounds",null}); // Separate unitless display node; original stays unchanged.
   var builderType=typeof(ModManager).Assembly.GetType("XRL.World.Text.TextBuilder");
   var getBuilder=builderType?.GetMethod("Get",BindingFlags.Public|BindingFlags.Static,null,new Type[]{typeof(int)},null);if(getBuilder==null)return null;
   object sb=Invoke(getBuilder,null,new object[]{64});
   try{
    var build=type.GetMethod("Build",Public,null,new Type[]{builderType,stats.GetType()},null);if(build==null)return null;
    Invoke(build,copy,new object[]{sb,stats});return sb.ToString()+" "+unit;
   }finally{(sb as IDisposable)?.Dispose();}
  }
  internal static MethodInfo Native(string type,string method,params Type[] args){return typeof(ModManager).Assembly.GetType(type)?.GetMethod(method,Public|BindingFlags.DeclaredOnly,null,args,null);}
  internal static MethodInfo TemplateTarget(){var stats=typeof(ModManager).Assembly.GetType("XRL.Templates.StatCollector");return stats==null?null:Native("XRL.Templates.Template","Build",stats);}
  internal static MethodInfo NodeTarget(string type){var a=typeof(ModManager).Assembly;var sb=a.GetType("XRL.World.Text.TextBuilder");var stats=a.GetType("XRL.Templates.StatCollector");return sb==null||stats==null?null:Native("XRL.Templates."+type,"Build",sb,stats);}
  internal static bool Enabled(){return !ProceduralHistoryScope.Active&&TranslationEngine.Initialized&&TranslationEngine.IsEnabled&&DiasporaOptionalText.IsActive;}
  internal static Frame BindRuntime(object template){return Bind(Display,Payload(),template);}
 }
 [HarmonyPatch] internal static class BerryMutationLevelScopePatch {
  static MethodInfo Method(){return BerryLevelTextDisplay.Native("XRL.World.Parts.Mutation.BaseMutation","GetLevelText",typeof(int));}
  static bool Prepare(){return CreatorHeadingDisplay.Supported()&&Method()?.ReturnType==typeof(string);}
  static MethodBase TargetMethod(){return Method();}
  static void Prefix(object __instance,ref BerryLevelTextDisplay.DisplayState __state){
   __state=new BerryLevelTextDisplay.DisplayState {Previous=BerryLevelTextDisplay.Display};
   bool exact=__instance?.GetType().FullName=="XRL.World.Parts.Mutation.ExplodingFruit";
   BerryLevelTextDisplay.EnterDisplay(exact&&BerryLevelTextDisplay.Enabled(),exact);
  }
  static Exception Finalizer(Exception __exception,BerryLevelTextDisplay.DisplayState __state){if(__state!=null)BerryLevelTextDisplay.ExitDisplay(__state.Previous);return __exception;}
 }
 [HarmonyPatch] internal static class BerryTemplateScopePatch {
  static bool Prepare(){return CreatorHeadingDisplay.Supported()&&BerryLevelTextDisplay.TemplateTarget()?.ReturnType==typeof(string);}
  static MethodBase TargetMethod(){return BerryLevelTextDisplay.TemplateTarget();}
  static void Prefix(object __instance,ref BerryLevelTextDisplay.TemplateState __state){
   __state=new BerryLevelTextDisplay.TemplateState {Previous=BerryLevelTextDisplay.Current};
   BerryLevelTextDisplay.EnterFrame(BerryLevelTextDisplay.Display?BerryLevelTextDisplay.BindRuntime(__instance):null);
  }
  static Exception Finalizer(Exception __exception,BerryLevelTextDisplay.TemplateState __state){if(__state!=null)BerryLevelTextDisplay.ExitFrame(__state.Previous);return __exception;}
 }
 [HarmonyPatch] internal static class BerryLiteralDisplayPatch {
  static bool Prepare(){return CreatorHeadingDisplay.Supported()&&BerryLevelTextDisplay.NodeTarget("TextNode")?.ReturnType==typeof(void);}
  static MethodBase TargetMethod(){return BerryLevelTextDisplay.NodeTarget("TextNode");}
  static bool Prefix(object __instance,object __0){string text=BerryLevelTextDisplay.Text(BerryLevelTextDisplay.Display,__instance);return text==null||!BerryLevelTextDisplay.Append(__0,text);}
 }
 [HarmonyPatch] internal static class BerryRoundUnitDisplayPatch {
  static bool Prepare(){return CreatorHeadingDisplay.Supported()&&BerryLevelTextDisplay.NodeTarget("StatNode")?.ReturnType==typeof(void);}
  static MethodBase TargetMethod(){return BerryLevelTextDisplay.NodeTarget("StatNode");}
  static bool Prefix(object __instance,object __0,object __1){string text=BerryLevelTextDisplay.Unit(BerryLevelTextDisplay.Display,__instance,__1);return text==null||!BerryLevelTextDisplay.Append(__0,text);}
 }
}
