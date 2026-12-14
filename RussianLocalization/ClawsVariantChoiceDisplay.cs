using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using XRL;
namespace RussianLocalization {
 // Only names[] in the native choice UI; selection still returns original variants[index].
 internal static class ClawsVariantChoiceDisplay {
  internal static string Select(bool active,ClawsVariantDescriptionDisplay.Definition d,string type,string variant,string raw){
   if(!active||d==null||type!="XRL.World.Parts.Mutation.SharpClaws"||variant==null||raw==null)return raw;
   foreach(var row in d.Rows)if(row.Variant==variant){string source=Char.ToUpperInvariant(row.English[0])+row.English.Substring(1);return raw==source?Char.ToUpperInvariant(row.Russian[0])+row.Russian.Substring(1):raw;}return raw;
  }
  internal static string Dispatch(object instance,string variant,Func<object,string,string> original,Func<object,string,string,string> display){string raw=original(instance,variant);return display(instance,variant,raw);}
  internal static MethodInfo Getter(){return typeof(ModManager).Assembly.GetType("XRL.World.Parts.Mutation.BaseMutation")?.GetMethod("GetVariantName",new[]{typeof(string)});}
  internal static MethodInfo Target(){var a=typeof(ModManager).Assembly;var go=a.GetType("XRL.World.GameObject");return go==null?null:a.GetType("XRL.World.Parts.Mutation.BaseMutation")?.GetMethod("SelectVariantInternal",BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly,null,new[]{go,typeof(bool),typeof(bool)},null);}
  internal static bool Known(){var v=typeof(ModManager).Assembly.GetName().Version;if(v!=new System.Version(2,0,213,22)&&v!=new System.Version(2,0,213,23))return false;bool is23=v==new System.Version(2,0,213,23);return FlatMutationLevelDisplay.MatchIL(Target(),is23?"1F8092C92FB67BC7C0B91047148C1116D9B26DAFC471B29D61FF727994059B45":"60291ABFAD714D9433B504764D549F45411CB6CDCD57248A4AEC4008062765A7")&&FlatMutationLevelDisplay.MatchIL(Getter(),"09F8DFC6E8E0D309214E2CE5FFE76162E0E88DEF80B11615FFE17FD24070E7F3");}
  static string Native(object instance,string variant){try{return (string)Getter().Invoke(instance,new object[]{variant});}catch(TargetInvocationException ex){if(ex.InnerException!=null)ExceptionDispatchInfo.Capture(ex.InnerException).Throw();throw;}}
  static string Display(object instance,string variant,string raw){
   if(ProceduralHistoryScope.Active||!TranslationEngine.Initialized||!TranslationEngine.IsEnabled)return raw;try{string type=instance?.GetType().FullName;if(type=="XRL.World.Parts.Mutation.Beak")return BeakVariantDescriptionDisplay.Select(true,BeakVariantDescriptionDisplay.Payload(),type,variant,raw);if(!DiasporaOptionalText.IsActive)return raw;return Select(true,ClawsVariantDescriptionDisplay.Payload(),type,variant,raw);}catch{return raw;}
  }
  static string Name(object instance,string variant){return Dispatch(instance,variant,Native,Display);}
  internal static List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> input,MethodBase original){
   var code=input.ToList();if(original!=Target()||!Known())return code;try{if(!NativeFailureDisplay.SameIL(code,PatchProcessor.GetOriginalInstructions(original,(ILGenerator)null)))return code;}catch{return code;}
   var getter=Getter();var hits=new List<int>();for(int i=0;i<code.Count;i++)if(code[i].opcode==OpCodes.Callvirt&&Equals(code[i].operand,getter))hits.Add(i);if(hits.Count!=1)return code;
   int at=hits[0];var replacement=new CodeInstruction(code[at]);replacement.opcode=OpCodes.Call;replacement.operand=typeof(ClawsVariantChoiceDisplay).GetMethod("Name",BindingFlags.NonPublic|BindingFlags.Static);code[at]=replacement;return code;
  }
 }
 [HarmonyPatch] internal static class ClawsVariantChoiceLabelPatch {
  static bool Prepare(){return ClawsVariantChoiceDisplay.Known();}
  static MethodBase TargetMethod(){return ClawsVariantChoiceDisplay.Target();}
  static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod){return ClawsVariantChoiceDisplay.Rewrite(instructions,__originalMethod);}
 }
}
