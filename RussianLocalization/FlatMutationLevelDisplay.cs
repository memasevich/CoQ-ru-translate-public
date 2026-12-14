using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Qualified final mutation-level rendering. Source templates/provider values stay unchanged.
 internal static class FlatMutationLevelDisplay {
  internal sealed class Node {public string Kind,Text,Russian,Name,Unit,DisplayName,HideValue,ValuePrefix;public string[] Filters;public bool OmitUnit;public string ValueShape;public Dictionary<string,string> ValueWords;public Dictionary<string,List<Node>> Cases;public List<Node> Default;}
  internal sealed class Definition {public string MutationType,TemplateID;public List<Node> Nodes;}
  internal sealed class Frame {internal readonly Dictionary<object,string> Text=new Dictionary<object,string>(BerryLevelTextDisplay.RefComparer.Instance);internal readonly Dictionary<object,Node> Values=new Dictionary<object,Node>(BerryLevelTextDisplay.RefComparer.Instance);}
  internal sealed class MutationState {internal string Previous;}
  internal sealed class TemplateState {internal Frame Previous;}
  [ThreadStatic] internal static string CurrentType;
  [ThreadStatic] internal static Frame Current;
  static bool loaded;static Dictionary<string,Definition> definitions;static readonly object Sync=new object();
  internal static bool MatchIL(MethodInfo method,string expected){if(method==null||expected==null)return false;byte[] il=method.GetMethodBody()?.GetILAsByteArray();if(il==null)return false;using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(il)).Replace("-","")==expected;}
  static bool Review22(){try{
   var a=typeof(ModManager).Assembly;var v=a.GetName().Version;if(v!=new System.Version(2,0,213,22)&&v!=new System.Version(2,0,213,23))return false;bool is23=v==new System.Version(2,0,213,23);
   if(!MatchIL(BerryLevelTextDisplay.Native("XRL.World.Parts.Mutation.BaseMutation","GetLevelText",typeof(int)),is23?"1AE4AF2D4336E4CF0705AA4820ADA09957B0A5776BA9FB3B55C0D24C4BEF26B3":"05F3917945E8A998923C8ED2F37EB5E1C32872DB290C9C7A95347AC1ADEE1A6F")||!MatchIL(BerryLevelTextDisplay.TemplateTarget(),"189B7F23F1D2F3BC2C747C0AA4866DC95076D6FD7A9D129EEDE1AE85BAD7C7E8"))return false;
   string[] nodes={"TextNode","StatNode","StatLineNode","SwitchNode","CaseNode"};string[] hashes={"9D6ABF823C37391F75753BCB3FCEE1D8D49D6B61781763B115157F9E5C5E0182","563A1FB426DF519110C11D58132AFC7BC37A01AC40C2AD48415A7B998CAF7337","C122AA187CD29F176F06DB9621705B33C1DCE142B38FA9FAF31326DB860F237A","E3618D27A275193352CB309D53E424C9F9ABDAD73B41E695A03040A3D57CD7A7","C5F65C5F078466D81A8A8D5041580442DE60683B6C7BC81EB0DC43F7FE8EF737"};
   for(int i=0;i<nodes.Length;i++)if(!MatchIL(BerryLevelTextDisplay.NodeTarget(nodes[i]),hashes[i]))return false;return true;
  }catch{return false;}}
  static readonly bool Reviewed22=Review22();
  internal static bool Supported(){return typeof(ModManager).Assembly.GetName().Version==new System.Version(2,0,213,21)||Reviewed22;}
  internal static bool Allowed(string type,string template){return (type=="XRL.World.Parts.Mutation.PrehensileTail"&&template=="Mutation.Prehensile Tail.LevelText")||(type=="XRL.World.Parts.Mutation.IntoxicatingFragrance"&&template=="Mutation.Intoxicating Fragrance.LevelText")||(type=="XRL.World.Parts.Mutation.SeedSpitter"&&template=="Mutation.Seed Spitter.LevelText")||(type=="XRL.World.Parts.Mutation.DigestiveJuices"&&template=="Mutation.Digestive Juices.LevelText")||(type=="XRL.World.Parts.Mutation.SharpClaws"&&template=="Mutation.Claws.LevelText")||(type=="XRL.World.Parts.Mutation.Muzzle"&&template=="Mutation.Muzzle.LevelText")||(type=="XRL.World.Parts.Mutation.BroadPaws"&&template=="Mutation.Broad Paws.LevelText")||(type=="XRL.World.Parts.Mutation.BroadFists"&&template=="Mutation.Broad Fists.LevelText")||(type=="XRL.World.Parts.Mutation.GiantClaw"&&template=="Mutation.Giant Claw.LevelText")||(type=="XRL.World.Parts.Mutation.Hooves"&&template=="Mutation.Hooves.LevelText")||(type=="XRL.World.Parts.Mutation.ThickBark"&&template=="Mutation.Thick Bark.LevelText")||(type=="XRL.World.Parts.Mutation.Photosynthesis"&&template=="Mutation.Photosynthesis.LevelText")||(type=="XRL.World.Parts.Mutation.TeleportOthers"&&template=="Mutation.Teleport Others.LevelText");}
  static bool ValidNodes(List<Node> nodes,int depth){
   if(nodes==null||nodes.Count==0||nodes.Count>256||depth>2)return false;
   foreach(var n in nodes){if(n==null)return false;
    if(n.Kind=="Text"){if(n.Text==null||n.Russian==null||n.Text.Length>8192||n.Russian.Length>16384)return false;}
    else if(n.Kind=="Switch"){
     if(n.Cases==null||n.Cases.Count!=1)return false;
     if(n.Name=="LevelMatch"){if(n.Default!=null||!n.Cases.ContainsKey("raise")||!ValidNodes(n.Cases["raise"],depth+1))return false;}
     else if(n.Name=="BonusPhysical"||n.Name=="BonusMental"||n.Name=="BonusResist"||n.Name=="StarchServings"){if(!n.Cases.ContainsKey("0")||n.Cases["0"]==null||n.Cases["0"].Count!=0||!ValidNodes(n.Default,depth+1))return false;}
     else return false;
    }
    else if(n.Kind=="Stat"||n.Kind=="StatLine"){
     if(String.IsNullOrEmpty(n.Name)||n.Unit==null||n.Name.Length>256||n.Unit.Length>64)return false;
     if(n.Filters!=null&&(n.Kind!="Stat"||n.Unit!=""||n.Filters.Length!=1||n.Filters[0]!="signed"||(n.Name!="AV"&&n.Name!="AcidResist"&&n.Name!="ElectricResist"&&n.Name!="BonusPhysical"&&n.Name!="BonusMental"&&n.Name!="BonusResist"&&n.Name!="BonusCamoflage")))return false;
     if(n.OmitUnit&&n.Unit!="round"&&!(n.Unit=="seed"&&n.Name=="SpraySeeds")&&!(n.Unit=="day"&&n.Name=="DurationDay")&&!(n.Unit=="serving"&&n.Name=="StarchServings"))return false;
     if(n.ValueShape!=null&&!((n.ValueShape=="Area3x3"&&n.Name=="Area")||(n.ValueShape=="NativeDice"&&n.Name=="Damage")||(n.ValueShape=="NativeRadius"&&n.Name=="Radius")))return false;
     if(n.ValueWords!=null){string word;if(n.ValueShape!="NativeRadius"||n.Kind!="StatLine"||n.Name!="Radius"||n.Unit!=""||n.ValueWords.Count!=1||!n.ValueWords.TryGetValue("whole map",out word)||String.IsNullOrEmpty(word)||word.Length>128||System.Text.RegularExpressions.Regex.IsMatch(word,@"[A-Za-z0-9{}=|\r\n]"))return false;}else if(n.ValueShape=="NativeRadius")return false;
     if(n.Kind=="StatLine"){
      if((n.DisplayName!=n.Name&&!(n.Name=="Damage"&&n.DisplayName=="Damage increment"))||n.HideValue!=null||String.IsNullOrEmpty(n.ValuePrefix)||n.ValuePrefix.Length>1024)return false;
      if(n.Name=="Cooldown"){if(!n.OmitUnit||n.Unit!="round")return false;}
      else if(n.Name=="Area"||n.Name=="Range"||n.Name=="Radius"){if(n.OmitUnit||n.Unit!=""||(n.Name=="Radius"&&n.ValueShape!="NativeRadius"))return false;}else if(n.Name=="Damage"){if(n.OmitUnit||n.Unit!=""||n.ValueShape!="NativeDice")return false;}else return false;
     }
    }else return false;
   }return true;
  }
  internal static Dictionary<string,Definition> Load(bool active,Func<string> read){
   if(!active||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>131072)return null;
   var raw=JsonConvert.DeserializeObject<List<Definition>>(json);if(raw==null||raw.Count==0||raw.Count>16)return null;
   var result=new Dictionary<string,Definition>(StringComparer.Ordinal);
   foreach(var d in raw){
    if(d==null||!Allowed(d.MutationType,d.TemplateID)||d.Nodes==null||d.Nodes.Count==0||d.Nodes.Count>256||result.ContainsKey(d.MutationType))return null;
    if(!ValidNodes(d.Nodes,0))return null;
    result.Add(d.MutationType,d);
   }return result;
  }
  static Dictionary<string,Definition> Payload(){
   if(!loaded)lock(Sync)if(!loaded){try{
    var self=ModManager.GetMod(typeof(FlatMutationLevelDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(FlatMutationLevelDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;
    var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","mutation-level.ru.json"));definitions=Load(true,delegate{return f.Exists&&f.Length<=131072?File.ReadAllText(f.FullName):null;});
   }catch{definitions=null;}finally{loaded=true;}}return definitions;
  }
  internal static string Enter(bool active,string type,Dictionary<string,Definition> data){var old=CurrentType;CurrentType=active&&type!=null&&data!=null&&data.ContainsKey(type)?type:null;return old;}
  internal static void Exit(string previous){CurrentType=previous;}
  internal static Frame EnterFrame(Frame next){var old=Current;Current=next;return old;}
  internal static void ExitFrame(Frame old){Current=old;}
  internal static Frame Bind(bool active,Definition d,object template){
   if(!active||d==null||template==null||(CreatorHeadingDisplay.Get(template,"ID")as string)!=d.TemplateID)return null;
   var f=new Frame();return BindNodes(d.Nodes,CreatorHeadingDisplay.Get(template,"Nodes")as IEnumerable,f,0)?f:null;
  }
  static bool BindNodes(List<Node> expected,IEnumerable collection,Frame f,int depth){
   if(expected==null||collection==null||depth>2)return false;var nodes=new List<object>();foreach(var n in collection)nodes.Add(n);if(nodes.Count!=expected.Count)return false;
   for(int i=0;i<nodes.Count;i++){
    var n=nodes[i];var want=expected[i];if(n==null)return false;
    if(want.Kind=="Text"){
     if(n.GetType().FullName!="XRL.Templates.TextNode"||(CreatorHeadingDisplay.Get(n,"Text")as string)!=want.Text)return false;
     if(want.Russian!=want.Text)f.Text[n]=want.Russian;
    }else if(want.Kind=="Switch"){
     if(n.GetType().FullName!="XRL.Templates.SwitchNode"||(CreatorHeadingDisplay.Get(n,"Key")as string)!=want.Name||!Object.Equals(CreatorHeadingDisplay.Get(n,"IgnoreWhitespace"),true))return false;
     var fallback=CreatorHeadingDisplay.Get(n,"defaultNode");if(want.Default==null){if(fallback!=null)return false;}else if(fallback==null||fallback.GetType().FullName!="XRL.Templates.CaseNode"||CreatorHeadingDisplay.Get(fallback,"Value")!=null||!BindNodes(want.Default,CreatorHeadingDisplay.Get(fallback,"Nodes")as IEnumerable,f,depth+1))return false;
     var cases=CreatorHeadingDisplay.Get(n,"caseNodes")as IDictionary;if(cases==null||cases.Count!=want.Cases.Count)return false;
     foreach(var pair in want.Cases){if(!cases.Contains(pair.Key))return false;var native=cases[pair.Key];if(native==null||native.GetType().FullName!="XRL.Templates.CaseNode"||(CreatorHeadingDisplay.Get(native,"Value")as string)!=pair.Key||!BindNodes(pair.Value,CreatorHeadingDisplay.Get(native,"Nodes")as IEnumerable,f,depth+1))return false;}
    }else{
     string expectedType=want.Kind=="StatLine"?"XRL.Templates.StatLineNode":"XRL.Templates.StatNode";if(n.GetType().FullName!=expectedType||(CreatorHeadingDisplay.Get(n,"Name")as string)!=want.Name||(CreatorHeadingDisplay.Get(n,"Unit")as string??"")!=want.Unit)return false;
     if(want.Kind=="StatLine"&&((CreatorHeadingDisplay.Get(n,"DisplayName")as string)!=want.DisplayName||(CreatorHeadingDisplay.Get(n,"HideValue")as string)!=want.HideValue))return false;
     var filters=CreatorHeadingDisplay.Get(n,"Filters")as IEnumerable;var actualFilters=new List<string>();if(filters!=null)foreach(var x in filters)if(!String.IsNullOrEmpty(x as string))actualFilters.Add(x as string);var expectedFilters=want.Filters??new string[0];if(actualFilters.Count!=expectedFilters.Length)return false;for(int z=0;z<actualFilters.Count;z++)if(actualFilters[z]!=expectedFilters[z])return false;
     if(want.OmitUnit||want.Kind=="StatLine")f.Values[n]=want;
    }
   }return true;
  }
  internal static string Text(bool active,object node){return active&&!ProceduralHistoryScope.Active&&CurrentType!=null&&Current!=null&&node!=null&&Current.Text.TryGetValue(node,out var value)?value:null;}
  internal static bool Scalar(string raw){
   if(String.IsNullOrEmpty(raw)||raw.Length>32)return false;var parts=raw.Split('-');if(parts.Length>2)return false;int a,b;if(!Int32.TryParse(parts[0],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out a)||a<0)return false;
   return parts.Length==1||(Int32.TryParse(parts[1],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out b)&&b>=a);
  }
  internal static string Value(bool active,object node,object stats){
   if(!active||ProceduralHistoryScope.Active||CurrentType==null||Current==null||node==null||stats==null||!Current.Values.TryGetValue(node,out var d))return null;
   var get=stats.GetType().GetMethod("Get",BindingFlags.Public|BindingFlags.Instance,null,new[]{typeof(string)},null);if(get==null)return null;string raw=get.Invoke(stats,new object[]{d.Name})as string;string radiusWord=null;if(d.ValueShape=="Area3x3"){if(raw!="3x3")return null;}else if(d.ValueShape=="NativeDice"){if(raw==null||raw.Length>32||!System.Text.RegularExpressions.Regex.IsMatch(raw,@"\A[1-9][0-9]*d[1-9][0-9]*(?:\+[0-9]+)?\z"))return null;}else if(d.ValueShape=="NativeRadius"&&!Scalar(raw)){if(raw==null||d.ValueWords==null||(!d.ValueWords.TryGetValue(raw,out radiusWord)&&!d.ValueWords.ContainsValue(raw)))return null;}else if(!Scalar(raw))return null;
   var a=typeof(ModManager).Assembly;var type=a.GetType("XRL.Templates.StatNode");var bt=a.GetType("XRL.World.Text.TextBuilder");var ctor=type?.GetConstructor(new[]{typeof(string),typeof(string)});var builder=bt?.GetMethod("Get",BindingFlags.Public|BindingFlags.Static,null,new[]{typeof(int)},null);if(ctor==null||builder==null)return null;
   object copy=ctor.Invoke(new object[]{d.Name,null});object sb=builder.Invoke(null,new object[]{64});try{
    var build=type.GetMethod("Build",BindingFlags.Public|BindingFlags.Instance,null,new[]{bt,stats.GetType()},null);if(build==null)return null;build.Invoke(copy,new[]{sb,stats});
    if(radiusWord!=null){string rendered=sb.ToString();var m=System.Text.RegularExpressions.Regex.Match(rendered,@"\A(?<open>\{\{(?:[A-Za-z]|rules)\|)(?<value>[^{}|]{1,128})(?<close>\}\})\z");if(rendered!=raw&&(!m.Success||m.Groups["value"].Value!=raw))return null;string word=rendered==raw?radiusWord:m.Groups["open"].Value+radiusWord+m.Groups["close"].Value;var clear=bt.GetMethod("Clear",BindingFlags.Public|BindingFlags.Instance,null,Type.EmptyTypes,null);var append=bt.GetMethod("Append",BindingFlags.Public|BindingFlags.Instance,null,new[]{typeof(string)},null);if(clear==null||append==null)return null;clear.Invoke(sb,null);append.Invoke(sb,new object[]{word});}
    if(d.Kind=="StatLine"){var newline=bt.GetMethod("AppendLine",BindingFlags.Public|BindingFlags.Instance,null,Type.EmptyTypes,null);if(newline==null)return null;newline.Invoke(sb,null);}
    return (d.ValuePrefix??"")+sb.ToString();
   }catch(TargetInvocationException ex){if(ex.InnerException!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();throw;}finally{(sb as IDisposable)?.Dispose();}
  }
  internal static bool Enabled(){return Supported()&&!ProceduralHistoryScope.Active&&TranslationEngine.Initialized&&TranslationEngine.IsEnabled&&DiasporaOptionalText.IsActive;}
  internal static string EnterRuntime(object mutation){bool active=Enabled();return Enter(active,mutation?.GetType().FullName,active?Payload():null);}
  internal static Frame BindRuntime(object template){Definition d;var data=CurrentType==null?null:Payload();return data!=null&&data.TryGetValue(CurrentType,out d)?Bind(true,d,template):null;}
 }
 [HarmonyPatch] internal static class FlatMutationLevelScopePatch {
  static MethodInfo Method(){return BerryLevelTextDisplay.Native("XRL.World.Parts.Mutation.BaseMutation","GetLevelText",typeof(int));}
  static bool Prepare(){return FlatMutationLevelDisplay.Supported()&&Method()?.ReturnType==typeof(string);}
  static MethodBase TargetMethod(){return Method();}
  static void Prefix(object __instance,ref FlatMutationLevelDisplay.MutationState __state){__state=new FlatMutationLevelDisplay.MutationState{Previous=FlatMutationLevelDisplay.CurrentType};FlatMutationLevelDisplay.EnterRuntime(__instance);}
  static Exception Finalizer(Exception __exception,FlatMutationLevelDisplay.MutationState __state){if(__state!=null)FlatMutationLevelDisplay.Exit(__state.Previous);return __exception;}
 }
 [HarmonyPatch] internal static class FlatMutationTemplateScopePatch {
  static bool Prepare(){return FlatMutationLevelDisplay.Supported()&&BerryLevelTextDisplay.TemplateTarget()?.ReturnType==typeof(string);}
  static MethodBase TargetMethod(){return BerryLevelTextDisplay.TemplateTarget();}
  static void Prefix(object __instance,ref FlatMutationLevelDisplay.TemplateState __state){__state=new FlatMutationLevelDisplay.TemplateState{Previous=FlatMutationLevelDisplay.Current};FlatMutationLevelDisplay.EnterFrame(FlatMutationLevelDisplay.BindRuntime(__instance));}
  static Exception Finalizer(Exception __exception,FlatMutationLevelDisplay.TemplateState __state){if(__state!=null)FlatMutationLevelDisplay.ExitFrame(__state.Previous);return __exception;}
 }
 [HarmonyPatch] internal static class FlatMutationLiteralDisplayPatch {
  static bool Prepare(){return FlatMutationLevelDisplay.Supported()&&BerryLevelTextDisplay.NodeTarget("TextNode")?.ReturnType==typeof(void);}
  static MethodBase TargetMethod(){return BerryLevelTextDisplay.NodeTarget("TextNode");}
  static bool Prefix(object __instance,object __0){string text=FlatMutationLevelDisplay.Text(FlatMutationLevelDisplay.CurrentType!=null,__instance);return text==null||!BerryLevelTextDisplay.Append(__0,text);}
 }
}

namespace RussianLocalization {
 [HarmonyPatch] internal static class FlatMutationStatValuePatch {
  static bool Prepare(){return FlatMutationLevelDisplay.Supported()&&BerryLevelTextDisplay.NodeTarget("StatNode")?.ReturnType==typeof(void);}
  static MethodBase TargetMethod(){return BerryLevelTextDisplay.NodeTarget("StatNode");}
  static bool Prefix(object __instance,object __0,object __1){string text=FlatMutationLevelDisplay.Value(FlatMutationLevelDisplay.CurrentType!=null,__instance,__1);return text==null||!BerryLevelTextDisplay.Append(__0,text);}
 }
 [HarmonyPatch] internal static class FlatMutationStatLinePatch {
  static bool Prepare(){return FlatMutationLevelDisplay.Supported()&&BerryLevelTextDisplay.NodeTarget("StatLineNode")?.ReturnType==typeof(void);}
  static MethodBase TargetMethod(){return BerryLevelTextDisplay.NodeTarget("StatLineNode");}
  static bool Prefix(object __instance,object __0,object __1){string text=FlatMutationLevelDisplay.Value(FlatMutationLevelDisplay.CurrentType!=null,__instance,__1);return text==null||!BerryLevelTextDisplay.Append(__0,text);}
 }
}
