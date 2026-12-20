using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json;
using XRL;
using XRL.UI;
using RussianLocalization.Patches;
namespace RussianLocalization {
 // Immutable display strings at two exact modern UI owners only. Never change stats/postfix/events.
 internal static class StructuredTooltipDisplay {
  internal sealed class Resistance {public string Id,Name,English,Russian,BaseRussian;}
  internal sealed class Definition {public List<Resistance> Resistances;public string Increased,Reduced,Minimum,Low,High;}
  static readonly object Sync=new object();static bool loaded;static Definition data;
  static readonly Regex Change=new Regex(@"\ACooldown (?<kind>increased|reduced) by (?<n>[0-9]{1,10})(?<pct>%)? due to (?<reason>low Willpower|high Willpower|низкая Сила воли|высокая Сила воли)\.\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  static readonly Regex Change26=new Regex(@"\ACooldown (?<kind>increased|reduced) by (?<n>[0-9]{1,10})(?<pct>%)? due to (?<reason>low Willpower|high Willpower|низкая сила воли|высокая сила воли|низкой силы воли|высокой силы воли)\.\z",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase,TimeSpan.FromMilliseconds(50));
  static readonly Regex Minimum=new Regex(@"\ACooldown cannot be reduced below (?<n>[0-9]{1,10}) rounds\.\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  static readonly Regex Signed=new Regex(@"\A-?[0-9]{1,10}\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  internal static bool Frame(string s,params string[] tokens){if(String.IsNullOrEmpty(s)||s.Length>2048)return false;foreach(string t in tokens){string mark="{"+t+"}";int at=s.IndexOf(mark,StringComparison.Ordinal);if(at<0||at!=s.LastIndexOf(mark,StringComparison.Ordinal))return false;s=s.Replace(mark,"");}return !Regex.IsMatch(s,@"[A-Za-z0-9{}=|\r\n]");}
  internal static Definition Load(bool enabled,Func<string> read){
   if(!enabled||read==null)return null;string json=read();if(String.IsNullOrEmpty(json)||json.Length>32768)return null;var d=JsonConvert.DeserializeObject<Definition>(json);
   if(d==null||d.Resistances==null||d.Resistances.Count!=4||!Frame(d.Increased,"value","reason")||!Frame(d.Reduced,"value","reason")||!Frame(d.Minimum,"value")||!Frame(d.Low)||!Frame(d.High))return null;
   var names=new Dictionary<string,string>{{"AcidResistance","acid resistance"},{"ColdResistance","cold resistance"},{"ElectricResistance","electric resistance"},{"HeatResistance","heat resistance"}};var ids=new HashSet<string>();
   foreach(var r in d.Resistances){if(r==null||!names.TryGetValue(r.Id??"",out var name)||name!=r.Name||!ids.Add(r.Id)||String.IsNullOrEmpty(r.English)||r.English.Length>2048||!r.English.StartsWith("Your {{W|",StringComparison.Ordinal)||String.IsNullOrEmpty(r.Russian)||r.Russian.Length>2048||!Frame(r.BaseRussian,"value"))return null;
    // Exactly one retained white emphasis pair and source threshold; no dynamic directives admitted.
    string ru=r.Russian.Replace("{{W|","").Replace("}}","");if(r.Russian.Split(new[]{"{{W|"},StringSplitOptions.None).Length!=2||r.Russian.Split(new[]{"}}"},StringSplitOptions.None).Length!=2||Regex.IsMatch(ru,@"[A-Za-z{}=|\r\n]")||Regex.Matches(ru,@"[0-9]+").Count!=1||Regex.Match(ru,@"[0-9]+").Value!="100")return null;
   }return d;
  }
  internal static Definition Payload(){if(!loaded)lock(Sync)if(!loaded){try{var self=ModManager.GetMod(typeof(StructuredTooltipDisplay).Assembly);if(self==null||!Object.ReferenceEquals(self.Assembly,typeof(StructuredTooltipDisplay).Assembly)||String.IsNullOrEmpty(self.Path))return null;var f=new FileInfo(Path.Combine(self.Path,"Optional","Base213","structured-tooltips.ru.json"));data=Load(true,delegate{return f.Exists&&f.Length<=32768?File.ReadAllText(f.FullName):null;});}catch{data=null;}finally{loaded=true;}}return data;}
  static string Rounds(string n){if(!Int32.TryParse(n,out var v))return null;return v%100>=11&&v%100<=14?"раундов":v%10==1?"раунд":v%10>=2&&v%10<=4?"раунда":"раундов";}
  internal static string Ability(bool enabled,Definition d,string raw){
   if(!enabled||d==null||raw==null||raw.Length>32768)return raw;
   // Keep exact delimiters, markup and all unrelated prose. Only complete native notice lines qualify.
   return Regex.Replace(raw,@"[^\r\n]+",delegate(Match line){var m=Change.Match(line.Value);if(m.Success&&Int32.TryParse(m.Groups["n"].Value,out var n)&&n>=0){string value=m.Groups["n"].Value+(m.Groups["pct"].Success?"%":" "+Rounds(m.Groups["n"].Value));string reason=m.Groups["reason"].Value.StartsWith("low ",StringComparison.Ordinal)||m.Groups["reason"].Value.StartsWith("низкая ",StringComparison.Ordinal)?d.Low:d.High;return (m.Groups["kind"].Value=="increased"?d.Increased:d.Reduced).Replace("{value}",value).Replace("{reason}",reason);}m=Minimum.Match(line.Value);return m.Success&&Int32.TryParse(m.Groups["n"].Value,out n)&&n>=0?d.Minimum.Replace("{value}",m.Groups["n"].Value+" "+Rounds(m.Groups["n"].Value)):line.Value;},RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  }
  internal static string Ability26(bool enabled,Definition d,string raw){
   if(!enabled||d==null||raw==null||raw.Length>32768)return raw;
   return Regex.Replace(raw,@"[^\r\n]+",delegate(Match line){
    var m=Change26.Match(line.Value);
    if(m.Success&&Int32.TryParse(m.Groups["n"].Value,out var n)&&n>=0){
     string amount=m.Groups["n"].Value+(m.Groups["pct"].Success?"%":" "+Rounds(m.Groups["n"].Value));
     bool low=m.Groups["reason"].Value.StartsWith("low ",StringComparison.OrdinalIgnoreCase)
       ||m.Groups["reason"].Value.StartsWith("низк",StringComparison.OrdinalIgnoreCase);
     string reason=low?"низкой силы воли":"высокой силы воли";
     return String.Equals(m.Groups["kind"].Value,"increased",StringComparison.OrdinalIgnoreCase)
       ?"Перезарядка увеличена на "+amount+" из-за "+reason+"."
       :"Перезарядка сокращена на "+amount+" за счёт "+reason+".";
    }
    m=Minimum.Match(line.Value);
    return m.Success&&Int32.TryParse(m.Groups["n"].Value,out n)&&n>=0
      ?"Минимальная перезарядка: "+m.Groups["n"].Value+" "+Rounds(m.Groups["n"].Value)+".":line.Value;
   },RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  }
  internal static string Attribute(bool enabled,Definition d,string raw){
   if(!enabled||d==null||raw==null||raw.Length>8192)return raw;foreach(var r in d.Resistances){if(raw==r.English)return r.Russian;if(!raw.StartsWith(r.English,StringComparison.Ordinal))continue;string rest=raw.Substring(r.English.Length);int i=0;while(i<rest.Length&&(rest[i]==' '||rest[i]=='\r'||rest[i]=='\n'))i++;string separator=rest.Substring(0,i);string prefix="Your base "+r.Name+" is ";if(separator.Length==0||!rest.Substring(i).StartsWith(prefix,StringComparison.Ordinal)||!rest.EndsWith(".",StringComparison.Ordinal))return raw;string value=rest.Substring(i+prefix.Length,rest.Length-i-prefix.Length-1);if(!Signed.IsMatch(value)||!Int32.TryParse(value,out var n))return raw;return r.Russian+separator+r.BaseRussian.Replace("{value}",value);}return raw;
  }
  internal static MethodInfo Setter(){return typeof(UITextSkin).GetMethod("SetText",new[]{typeof(string)});}
  internal static MethodInfo Target(string owner){return typeof(ModManager).Assembly.GetType(owner=="ability"?"Qud.UI.AbilityManagerScreen":"Qud.UI.CharacterStatusScreen")?.GetMethod(owner=="ability"?"HandleHighlightLeft":"HandleHighlightAttribute",BindingFlags.Public|BindingFlags.Instance);}
  static bool SameOperand(object a,object b){
   if(ReferenceEquals(a,b))return true;
   if(a==null||b==null)return false;
   if(a is LocalBuilder la&&b is LocalBuilder lb)return la.LocalIndex==lb.LocalIndex&&la.LocalType==lb.LocalType;
   return Equals(a,b);
  }
  static bool SameILAllowFlight(IEnumerable<CodeInstruction> code,IEnumerable<CodeInstruction> original){
   var cur=code as IList<CodeInstruction>??code?.ToList();var orig=original as IList<CodeInstruction>??original?.ToList();
   if(cur==null||orig==null||cur.Count!=orig.Count)return false;
   var field=AccessTools.Field(typeof(XRL.World.Parts.ActivatedAbilityEntry),"DisplayName");
   var getLabel=AccessTools.DeclaredMethod(typeof(FlightAbilityLabels),"GetLabel");
   if(field==null||getLabel==null)return false;
   for(int i=0;i<cur.Count;i++){
    if(Equals(cur[i].opcode,orig[i].opcode)&&SameOperand(cur[i].operand,orig[i].operand))continue;
    if(orig[i].opcode==OpCodes.Ldfld&&Equals(orig[i].operand,field)&&cur[i].opcode==OpCodes.Call&&Equals(cur[i].operand,getLabel))continue;
    return false;
   }return true;
  }
  static bool IsReviewed26(){return typeof(ModManager).Assembly.GetName().Version==new System.Version(2,0,213,26);}
  internal static bool Known(MethodBase owner){var version=typeof(ModManager).Assembly.GetName().Version;
   // Do not open the attribute handler with this change. Only the exact .26
   // ability description path, with the original setter contract verified.
   if(IsReviewed26())return owner!=null&&Equals(owner,Target("ability"))&&Setter()?.ReturnType==typeof(bool)
     && FlatMutationLevelDisplay.MatchIL(Setter(),"070385557B21C60775B5570B82E2E8C82A59A329FAD2B9F25628F2A68A95DA3A")
     && FlatMutationLevelDisplay.MatchIL(owner as MethodInfo,"DA31C174AD716197BDEDF7E3322BDB796A6C75C90843EE0B3C0FE47FAF9470CE");
   bool is23=version==new System.Version(2,0,213,23);if((version!=new System.Version(2,0,213,22)&&!is23)||Setter()?.ReturnType!=typeof(bool)||!FlatMutationLevelDisplay.MatchIL(Setter(),is23?"EC0B349EF805BBCCB97F073541FA1975BC808C618E4593FCB6F497DF35D5FA26":"18C40B840122F01F2C3C175770F8BC5AC4C65342AEEEE5ECB40DD01C4FEE8FBD"))return false;return Equals(owner,Target("ability"))?FlatMutationLevelDisplay.MatchIL(owner as MethodInfo,"01174D3CDD5FA8A28B0F7ED60FD1F16CA6503F5D1DF61730529DF10AF74BE84F"):Equals(owner,Target("attribute"))&&FlatMutationLevelDisplay.MatchIL(owner as MethodInfo,"32117259B4AC1B87AFFCE01BE4E89A55CE38B280920458A7B401E48657358776");}
  internal static bool Dispatch(object skin,string raw,Func<string,string> display,Func<object,string,bool> original){string text=raw;try{text=display(raw);}catch{text=raw;}return original(skin,text);}
  static bool Active(){return !ProceduralHistoryScope.Active&&TranslationEngine.Initialized&&TranslationEngine.IsEnabled;}
  static bool Native(object skin,string text){return ((UITextSkin)skin).SetText(text);}
  static bool AbilitySet(UITextSkin skin,string raw){return Dispatch(skin,raw,delegate(string s){bool active=Active();return IsReviewed26()?Ability26(active,active?Payload():null,s):Ability(active,active?Payload():null,s);},Native);}
  static bool AttributeSet(UITextSkin skin,string raw){return Dispatch(skin,raw,delegate(string s){bool active=Active();return Attribute(active,active?Payload():null,s);},Native);}
  internal static IEnumerable<MethodBase> Targets(){foreach(string s in new[]{"ability","attribute"}){var m=Target(s);if(Known(m))yield return m;}}
  internal static List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> input,MethodBase owner){var code=input.ToList();if(!Known(owner))return code;try{var original=PatchProcessor.GetOriginalInstructions(owner,(ILGenerator)null);if(!NativeFailureDisplay.SameIL(code,original)&&!SameILAllowFlight(code,original))return code;}catch{return code;}
   var hits=new List<int>();for(int i=0;i<code.Count;i++)if(code[i].opcode==OpCodes.Callvirt&&Equals(code[i].operand,Setter()))hits.Add(i);int expected=Equals(owner,Target("ability"))?4:6;if(hits.Count!=expected)return code;
   if(IsReviewed26()){
    // The title, category and empty reset setters must stay stock. The
    // second call consumes rightSideDescriptionArea and TextBuilder.ToString().
    int hit=hits[1];
    var description=AccessTools.DeclaredField(owner.DeclaringType,"rightSideDescriptionArea");
    var toString=typeof(object).GetMethod("ToString",Type.EmptyTypes);
    if(hit<3||description==null||code[hit-3].opcode!=OpCodes.Ldfld
      ||!Equals(code[hit-3].operand,description)||code[hit-1].opcode!=OpCodes.Callvirt
      ||!Equals(code[hit-1].operand,toString))return code;
    hits=new List<int>{hit};
   }
   var wrapper=typeof(StructuredTooltipDisplay).GetMethod(Equals(owner,Target("ability"))?"AbilitySet":"AttributeSet",BindingFlags.NonPublic|BindingFlags.Static);foreach(int i in hits){var item=new CodeInstruction(code[i]);item.opcode=OpCodes.Call;item.operand=wrapper;code[i]=item;}return code;
  }
 }
 [HarmonyPatch] internal static class StructuredModernTooltipPatch {
  static bool Prepare(){return StructuredTooltipDisplay.Targets().Any();}
  static IEnumerable<MethodBase> TargetMethods(){return StructuredTooltipDisplay.Targets();}
  static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod){return StructuredTooltipDisplay.Rewrite(instructions,__originalMethod);}
 }
}
