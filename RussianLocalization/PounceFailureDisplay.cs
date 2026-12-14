using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
namespace RussianLocalization {
 // Only the one proven player-facing failure emission in this exact official method.
 // No global template/string hook, no range/action/modifier writes, no ambient state.
 internal static class PounceFailureDisplay {
  internal sealed class Definition {public string Source,Frame,One,Few,Many;}
  const BindingFlags Public=BindingFlags.Public|BindingFlags.Instance;
  static readonly object Sync=new object();static bool loaded;static Definition definition;
  internal static Definition Load(bool active,Func<string> read){
   if(!active||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>16384)return null;
   var d=JsonConvert.DeserializeObject<Definition>(json);
   if(d==null||String.IsNullOrEmpty(d.Source)||d.Source.Length>2048||String.IsNullOrEmpty(d.Frame)||d.Frame.Length>2048||
      String.IsNullOrEmpty(d.One)||String.IsNullOrEmpty(d.Few)||String.IsNullOrEmpty(d.Many))return null;
   string rest=d.Frame.Replace("{minimum}","").Replace("{unit}","");
   if(rest.IndexOfAny(new[]{'{','}','='})>=0||d.Frame.IndexOf("{minimum}",StringComparison.Ordinal)<0||d.Frame.IndexOf("{minimum}",StringComparison.Ordinal)!=d.Frame.LastIndexOf("{minimum}",StringComparison.Ordinal)||
      d.Frame.IndexOf("{unit}",StringComparison.Ordinal)<0||d.Frame.IndexOf("{unit}",StringComparison.Ordinal)!=d.Frame.LastIndexOf("{unit}",StringComparison.Ordinal))return null;
   foreach(string unit in new[]{d.One,d.Few,d.Many})if(unit.Length>64||unit.IndexOfAny(new[]{'{','}','='})>=0)return null;
   return d;
  }
  static Definition Payload(){
   if(!loaded)lock(Sync)if(!loaded){try{
    var self=ModManager.GetMod(typeof(PounceFailureDisplay).Assembly);
    if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(PounceFailureDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;
    var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","pounce-failure.ru.json"));
    definition=Load(true,delegate{return f.Exists&&f.Length<=16384?File.ReadAllText(f.FullName):null;});
   }catch{definition=null;}finally{loaded=true;}}
   return definition;
  }
  internal static string Format(bool active,Definition d,string raw,object minimum){
   if(!active||d==null||raw!=d.Source||!(minimum is int n)||n<=0)return null;
   int h=n%100,t=n%10;string word=h>=11&&h<=14?d.Many:t==1?d.One:t>=2&&t<=4?d.Few:d.Many;
   return d.Frame.Replace("{minimum}",n.ToString(CultureInfo.InvariantCulture)).Replace("{unit}",word);
  }
  static object Invoke(MethodInfo method,object instance,object[] args){
   try{return method.Invoke(instance,args);}catch(TargetInvocationException e){if(e.InnerException!=null)ExceptionDispatchInfo.Capture(e.InnerException).Throw();throw;}
  }
  internal static bool Apply(bool active,Definition d,object builder){
   if(!active||d==null||builder==null||builder.GetType().FullName!="XRL.World.Text.ReplaceBuilder")return false;
   var type=builder.GetType();var core=type.GetNestedType("Core",BindingFlags.Public);if(core==null)return false;
   var target=core.GetProperty("Target")?.GetValue(builder,null);if(target==null)return false;
   var args=new object[]{"minrange",null};var get=core.GetMethod("TryGetArgument");
   if(get==null||!(Invoke(get,builder,args)is bool found)||!found)return false;
   string raw=target.ToString();string text=Format(true,d,raw,args[1]);if(text==null)return false;
   var clear=target.GetType().GetMethod("Clear",Public,null,Type.EmptyTypes,null);
   var append=target.GetType().GetMethod("Append",Public,null,new[]{typeof(string)},null);if(clear==null||append==null)return false;
   try{Invoke(clear,target,null);Invoke(append,target,new object[]{text});return true;}
   catch{Invoke(clear,target,null);Invoke(append,target,new object[]{raw});throw;}
  }
  internal static bool Dispatch(bool active,Definition d,object builder,Func<object,bool> native){
   // Transform failures fall back before the original emitter, never by emitting twice.
   try{Apply(active,d,builder);}catch{}
   return native(builder);
  }
  static bool Original(object builder){
   var method=typeof(ModManager).Assembly.GetType("XRL.World.Text.ReplaceBuilder")?.GetMethod("EmitFail",Public,null,Type.EmptyTypes,null);
   return (bool)Invoke(method,builder,null);
  }
  internal static bool Emit(object builder){
   bool active=!ProceduralHistoryScope.Active&&TranslationEngine.Initialized&&TranslationEngine.IsEnabled&&DiasporaOptionalText.IsActive;
   return Dispatch(active,active?Payload():null,builder,Original);
  }
  internal static MethodInfo Target(){
   var a=typeof(ModManager).Assembly;var cell=a.GetType("XRL.World.Cell");
   return cell==null?null:a.GetType("XRL.World.Parts.Skill.Acrobatics_Pounce")?.GetMethod("TryActivate",Public|BindingFlags.DeclaredOnly,null,new[]{cell,typeof(bool)},null);
  }
  internal static bool Known(MethodBase method){
   if(method==null||method!=Target()||!CreatorHeadingDisplay.Supported())return false;
   byte[] il=method.GetMethodBody()?.GetILAsByteArray();if(il==null)return false;
   using(var sha=SHA256.Create()) {
    string hash=BitConverter.ToString(sha.ComputeHash(il)).Replace("-","");
    var version=typeof(ModManager).Assembly.GetName().Version;
    return (version==new System.Version(2,0,213,20)&&hash=="F071A9813DCD00BE49135A86337AE13881045B7033352174E1ED4A8E4261B33A") ||
           (version==new System.Version(2,0,213,21)&&hash=="36A4D8869766C993732990D1FD96602CFE111FF7D1DC98F47540F584F40B127B") ||
           (version==new System.Version(2,0,213,22)&&hash=="F0FEA916546D650F514F93D519686E2A10113AF9F902121C76E327CDDC27401C") ||
           (version==new System.Version(2,0,213,23)&&hash=="E297169DD51238D68A5302F2F7E22D9F72EC43C5BE4010173CACECE5A3E977CA");
   }
  }
  static string Operand(object operand,Dictionary<Label,int> labels){
   if(operand==null)return "null";
   if(operand is Label label)return labels.TryGetValue(label,out var index)?"branch:"+index:"unknown-label";
   if(operand is Label[] targets)return String.Join(",",targets.Select(t=>Operand(t,labels)).ToArray());
   if(operand is MemberInfo member)return member.Module.ModuleVersionId+":"+member.MetadataToken;
   if(operand is LocalBuilder local)return "local:"+local.LocalIndex+":"+local.LocalType.FullName;
   return operand.GetType().FullName+":"+Convert.ToString(operand,CultureInfo.InvariantCulture);
  }
  static bool SameIL(List<CodeInstruction> code,List<CodeInstruction> baseline){
   if(code.Count!=baseline.Count)return false;
   var left=new Dictionary<Label,int>();var right=new Dictionary<Label,int>();
   for(int i=0;i<code.Count;i++){foreach(var label in code[i].labels)left[label]=i;foreach(var label in baseline[i].labels)right[label]=i;}
   for(int i=0;i<code.Count;i++){
    if(code[i].opcode!=baseline[i].opcode||Operand(code[i].operand,left)!=Operand(baseline[i].operand,right)||code[i].blocks.Count!=baseline[i].blocks.Count)return false;
    for(int j=0;j<code[i].blocks.Count;j++)if(code[i].blocks[j].blockType!=baseline[i].blocks[j].blockType||code[i].blocks[j].catchType!=baseline[i].blocks[j].catchType)return false;
   }
   return true;
  }
  internal static List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> input,MethodBase original){
   var code=input.ToList();if(!Known(original))return code;
   try{if(!SameIL(code,PatchProcessor.GetOriginalInstructions(original,(ILGenerator)null)))return code;}catch{return code;}
   var type=typeof(ModManager).Assembly.GetType("XRL.World.Text.ReplaceBuilder");
   var emit=type?.GetMethod("EmitFail",Public,null,Type.EmptyTypes,null);
   var hits=new List<int>();for(int i=0;i<code.Count;i++)if(code[i].opcode==OpCodes.Callvirt&&Equals(code[i].operand,emit))hits.Add(i);
   // Fingerprint pins the complete original argument/load/control-flow sequence; exactly one emission.
   if(emit==null||emit.ReturnType!=typeof(bool)||hits.Count!=1)return code;
   int at=hits[0];var replacement=new CodeInstruction(code[at]);replacement.opcode=OpCodes.Call;
   replacement.operand=typeof(PounceFailureDisplay).GetMethod("Emit",BindingFlags.NonPublic|BindingFlags.Static);code[at]=replacement;return code;
  }
 }
 [HarmonyPatch] internal static class PounceMinimumFailPatch {
  static bool Prepare(){return PounceFailureDisplay.Known(PounceFailureDisplay.Target());}
  static MethodBase TargetMethod(){return PounceFailureDisplay.Target();}
  static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase original){return PounceFailureDisplay.Rewrite(instructions,original);}
 }
}
