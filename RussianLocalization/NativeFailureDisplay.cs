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
 // Three literal failure displays, not templates/generation or a global emitter patch.
 internal static class NativeFailureDisplay {
  internal sealed class Row {public string Context,English,Russian;}
  internal sealed class Site {public string Type,Method,Hash,Hash22,Hash23,Context,English,Wrapper;}
  static readonly Site[] Sites={
   new Site {Type="XRL.World.Parts.Genotype.MutatedDog",Method="Growl",Hash="DA60F3D8D53282987D8A121FE2F7E8022FCD225A96BD9B9C917C924024920E3E",Hash22="C50D3FB73B9E9EB29ABC54AE6E4E478A4FB185C8E8207DD0D004ACAE019DAF1E",Hash23="C50D3FB73B9E9EB29ABC54AE6E4E478A4FB185C8E8207DD0D004ACAE019DAF1E",Context="Growl Fail MaxCanines",English="You are already at your maximum number of canine followers.",Wrapper="EmitDog"},
   new Site {Type="XRL.World.Parts.Genotype.MutatedEquine",Method="AttemptKick",Hash="01C4F210884F11EF3868798348F5645C390C57FDD6DBA25220880E85985EDC3C",Hash22="F016AEBA5B9A09F2AB14D1F0ACA6C12953B1B30E6FA43D9038FB54159D849C2A",Hash23="C209D110E2D12B390D12C8F5212A9A58801D1CA2F9D9C1F60F4F661B0377D530",Context="MutatedEquine Kick NoHindWeapon",English="You do not have anything to kick with.",Wrapper="EmitKick"},
   new Site {Type="XRL.World.Parts.Skill.Spear_Impale",Method="TryImpaleInternal",Hash="2A231E7910EAD8945B621465F9AF7BFBBB4483C6CA0FD7EF764EF812E45FF227",Hash22="DCE75A24A51E6D206DB5F13165352267D41F0822253D562DB0259F8F72A69010",Hash23="60AB84B64696D982445CF2B970CD4D23338D710C7913B2C57A6C318DAC01651D",Context="Spear Impale No Target",English="There's nothing there to impale.",Wrapper="EmitImpale"}
  };
  const BindingFlags Public=BindingFlags.Public|BindingFlags.Instance;
  static readonly object Sync=new object();static bool loaded;static Dictionary<string,Row> rows;
  internal static Dictionary<string,Row> Load(bool active,Func<string> read){
   if(!active||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>16384)return null;
   var raw=JsonConvert.DeserializeObject<List<Row>>(json);if(raw==null||raw.Count!=3)return null;
   var result=new Dictionary<string,Row>(StringComparer.Ordinal);
   foreach(var row in raw){
    if(row==null||String.IsNullOrEmpty(row.Context)||String.IsNullOrEmpty(row.English)||String.IsNullOrEmpty(row.Russian)||row.Russian.Length>2048||row.Russian.IndexOfAny(new[]{'{','}','='})>=0)return null;
    if(!Sites.Any(s=>s.Context==row.Context&&s.English==row.English)||result.ContainsKey(row.Context))return null;
    result.Add(row.Context,row);
   }return result;
  }
  static Dictionary<string,Row> Payload(){
   if(!loaded)lock(Sync)if(!loaded){try{
    var self=ModManager.GetMod(typeof(NativeFailureDisplay).Assembly);
    if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(NativeFailureDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;
    var f=new FileInfo(Path.Combine(self.Path,"Optional","Diaspora","native-failures.ru.json"));
    rows=Load(true,delegate{return f.Exists&&f.Length<=16384?File.ReadAllText(f.FullName):null;});
   }catch{rows=null;}finally{loaded=true;}}return rows;
  }
  internal static string Select(bool active,Dictionary<string,Row> data,string context,string raw){
   return active&&data!=null&&context!=null&&data.TryGetValue(context,out var row)&&row.English==raw?row.Russian:null;
  }
  static object Invoke(MethodInfo method,object instance,object[] args){try{return method.Invoke(instance,args);}catch(TargetInvocationException e){if(e.InnerException!=null)ExceptionDispatchInfo.Capture(e.InnerException).Throw();throw;}}
  internal static bool Apply(bool active,Dictionary<string,Row> data,string context,object builder){
   if(!active||data==null||builder==null||builder.GetType().FullName!="XRL.World.Text.ReplaceBuilder")return false;
   var core=builder.GetType().GetNestedType("Core",BindingFlags.Public);var target=core?.GetProperty("Target")?.GetValue(builder,null);if(target==null)return false;
   string raw=target.ToString();string text=Select(active,data,context,raw);if(text==null)return false;
   var clear=target.GetType().GetMethod("Clear",Public,null,Type.EmptyTypes,null);var append=target.GetType().GetMethod("Append",Public,null,new[]{typeof(string)},null);if(clear==null||append==null)return false;
   try{Invoke(clear,target,null);Invoke(append,target,new object[]{text});return true;}catch{Invoke(clear,target,null);Invoke(append,target,new object[]{raw});throw;}
  }
  internal static bool Dispatch(bool active,Dictionary<string,Row> data,string context,object builder,Func<object,bool> native){try{Apply(active,data,context,builder);}catch{}return native(builder);}
  static bool Original(object builder){var m=typeof(ModManager).Assembly.GetType("XRL.World.Text.ReplaceBuilder")?.GetMethod("EmitFail",Public,null,Type.EmptyTypes,null);return (bool)Invoke(m,builder,null);}
  static bool Emit(string context,object builder){bool active=!ProceduralHistoryScope.Active&&TranslationEngine.Initialized&&TranslationEngine.IsEnabled&&DiasporaOptionalText.IsActive;return Dispatch(active,active?Payload():null,context,builder,Original);}
  static bool EmitDog(object builder){return Emit("Growl Fail MaxCanines",builder);}
  static bool EmitKick(object builder){return Emit("MutatedEquine Kick NoHindWeapon",builder);}
  static bool EmitImpale(object builder){return Emit("Spear Impale No Target",builder);}
  internal static MethodInfo Target(Site site){
   var a=typeof(ModManager).Assembly;var v=a.GetName().Version;if(site==null||(v!=new System.Version(2,0,213,21)&&v!=new System.Version(2,0,213,22)&&v!=new System.Version(2,0,213,23)))return null;
   var type=a.GetType(site.Type);if(type==null)return null;
   var methods=type.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance|BindingFlags.DeclaredOnly).Where(m=>m.Name==site.Method).ToArray();
   return methods.Length==1?methods[0]:null;
  }
  internal static bool Known(MethodBase method){
   var v=typeof(ModManager).Assembly.GetName().Version;if(method==null||(v!=new System.Version(2,0,213,21)&&v!=new System.Version(2,0,213,22)&&v!=new System.Version(2,0,213,23)))return false;
   var site=Sites.FirstOrDefault(s=>Equals(method,Target(s)));byte[] il=method.GetMethodBody()?.GetILAsByteArray();if(site==null||il==null)return false;
   using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(il)).Replace("-","")== (v==new System.Version(2,0,213,22)?site.Hash22:v==new System.Version(2,0,213,23)?site.Hash23:site.Hash);
  }
  static string Operand(object operand,Dictionary<Label,int> labels){if(operand==null)return "null";if(operand is Label l)return labels.TryGetValue(l,out var i)?"branch:"+i:"unknown-label";if(operand is Label[] a)return String.Join(",",a.Select(x=>Operand(x,labels)).ToArray());if(operand is MemberInfo m)return m.Module.ModuleVersionId+":"+m.MetadataToken;if(operand is LocalBuilder b)return "local:"+b.LocalIndex+":"+b.LocalType.FullName;return operand.GetType().FullName+":"+Convert.ToString(operand,CultureInfo.InvariantCulture);}
  internal static bool SameIL(List<CodeInstruction> left,List<CodeInstruction> right){
   if(left.Count!=right.Count)return false;var l=new Dictionary<Label,int>();var r=new Dictionary<Label,int>();for(int i=0;i<left.Count;i++){foreach(var x in left[i].labels)l[x]=i;foreach(var x in right[i].labels)r[x]=i;}
   for(int i=0;i<left.Count;i++){if(left[i].opcode!=right[i].opcode||Operand(left[i].operand,l)!=Operand(right[i].operand,r)||left[i].blocks.Count!=right[i].blocks.Count)return false;for(int j=0;j<left[i].blocks.Count;j++)if(left[i].blocks[j].blockType!=right[i].blocks[j].blockType||left[i].blocks[j].catchType!=right[i].blocks[j].catchType)return false;}return true;
  }
  internal static IEnumerable<MethodBase> Targets(){foreach(var site in Sites){var m=Target(site);if(Known(m))yield return m;}}
  internal static List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> input,MethodBase original){
   var code=input.ToList();if(!Known(original))return code;try{if(!SameIL(code,PatchProcessor.GetOriginalInstructions(original,(ILGenerator)null)))return code;}catch{return code;}
   var site=Sites.First(s=>Equals(original,Target(s)));var emit=typeof(ModManager).Assembly.GetType("XRL.World.Text.ReplaceBuilder")?.GetMethod("EmitFail",Public,null,Type.EmptyTypes,null);if(emit==null||emit.ReturnType!=typeof(bool))return code;
   var hits=new List<int>();
   for(int i=2;i<code.Count;i++)if(code[i-2].opcode==OpCodes.Ldstr&&Equals(code[i-2].operand,site.Context)&&code[i-1].opcode==OpCodes.Ldstr&&Equals(code[i-1].operand,site.English)&&code[i].operand is MethodInfo m&&m.Name=="_T"&&m.GetParameters().Length==2){
    for(int j=i+1;j<code.Count&&j<i+30;j++){
     if(code[j].opcode==OpCodes.Callvirt&&Equals(code[j].operand,emit)){hits.Add(j);break;}
     if(code[j].operand is MethodInfo other&&other.Name=="_T")break;
    }
   }
   if(hits.Count!=1)return code;int at=hits[0];var replacement=new CodeInstruction(code[at]);replacement.opcode=OpCodes.Call;replacement.operand=typeof(NativeFailureDisplay).GetMethod(site.Wrapper,BindingFlags.NonPublic|BindingFlags.Static);code[at]=replacement;return code;
  }
 }
 [HarmonyPatch] internal static class NativeLiteralFailurePatch {
  static bool Prepare(){return NativeFailureDisplay.Targets().Any();}
  static IEnumerable<MethodBase> TargetMethods(){return NativeFailureDisplay.Targets();}
  static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase original){return NativeFailureDisplay.Rewrite(instructions,original);}
 }
}
