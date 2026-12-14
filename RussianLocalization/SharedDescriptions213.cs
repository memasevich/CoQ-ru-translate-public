using System;
using System.IO;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using XRL;
using HarmonyLib;
using System.Reflection;

namespace RussianLocalization {
 // Only detached display strings. Never assign to a Description, historic event or faction.
 internal static class SharedDescriptions213 {
  static readonly Regex Interest = new Regex(
   @"\A(?<name>\{\{rules\|[^{}\r\n=|]{1,200}\}\}) (?:is|are) interested in (?<action>trading secrets about|sharing secrets about|learning about|hearing|the resources necessary for building new societies:) (?<list>[^{}\r\n=]{1,1600})\.\z",
   RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  static readonly Regex Separators = new Regex(@", and | and |, ", RegexOptions.CultureInvariant);
  static readonly Regex Robe = new Regex(
   @"\ARust-flaked trash from a cross-section of eons functions as (?<p>her|his|its|their) habit, contoured to \k<p> body by a lifetime of wear\.(?=\z|\r?\n)",
   RegexOptions.CultureInvariant);
  const string Identity = @"[\p{L}\p{M}0-9][\p{L}\p{M}0-9 ’'.,\-]{0,150}";
  static readonly Regex Shrine = new Regex(
   @"\A(?:Эта святыня изображает важное событие из жизни древнего султана |The shrine depicts a significant event from the life of the ancient sultan )(?<name>"+Identity+@"):(?<break>\r?\n\r?\n)(?:(?<far>Удаленно обсерватория|At a remote observatory)|While visiting an obscure observatory), \k<name> (?:(?:встретил с группа ""astrologists and commissioned (?:a )?чтение гороскопов that evoked the presence of a white-hot пылинка свет\."")|(?:met with a group of astrologists and commissioned a horoscope reading that evoked the presence of a white-hot mote of light\.)) (?<who>She|He) named it (?<title>"+Identity+@")\.\z",
   RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  static readonly object Sync=new object();
  static volatile Dictionary<string,string> topics;
  static Dictionary<string,string> Topics() {
   if(topics==null)lock(Sync)if(topics==null) {
    var self=ModManager.GetMod(typeof(SharedDescriptions213).Assembly);
    if(self==null || !Object.ReferenceEquals(self.Assembly,typeof(SharedDescriptions213).Assembly) || String.IsNullOrEmpty(self.Path))return null;
    var file=new FileInfo(Path.Combine(self.Path,"Optional","Base213","secret-topics.ru.json"));
    topics=DiasporaOptionalText.Load(true,delegate{return file.Exists && file.Length<65536 ? File.ReadAllText(file.FullName) : null;});
   }
   return topics;
  }
  internal static string SecretLine(string line,Dictionary<string,string> terms) {
   if(terms==null || String.IsNullOrEmpty(line) || line.Length>2048)return line;
   const string extra=" They're also interested in hearing gossip that's about them.";
   bool gossip=line.EndsWith(extra,StringComparison.Ordinal);
   var m=Interest.Match(gossip?line.Substring(0,line.Length-extra.Length):line);
   if(!m.Success)return line;
   var parts=Separators.Split(m.Groups["list"].Value);
   if(parts.Length>40)return line;
   for(int i=0;i<parts.Length;i++) {
    string term;
    if(!terms.TryGetValue(parts[i],out term))return line;
    parts[i]=term;
   }
   string verb;
   switch(m.Groups["action"].Value) {
    case "trading secrets about":verb="Темы для обмена секретами";break;
    case "sharing secrets about":verb="Темы, по которым фракция делится секретами";break;
    case "learning about":verb="Фракцию интересуют следующие темы";break;
    case "hearing":verb="Фракцию интересуют";break;
    default:verb="Интересуют ресурсы для создания новых обществ";break;
   }
   return m.Groups["name"].Value+". "+verb+" — "+String.Join(", ",parts)+"."+(gossip?" Фракцию также интересуют слухи о ней самой.":"");
  }
  internal static string Project(string text) {
   if(String.IsNullOrEmpty(text)||text.Length>12288)return text;
   if(text.StartsWith("{{rules|",StringComparison.Ordinal) && text.Contains(" interested in ")) {
    string[] lines=text.Split('\n');var terms=Topics();
    for(int i=0;i<lines.Length;i++){
     bool cr=lines[i].EndsWith("\r",StringComparison.Ordinal);
     lines[i]=SecretLine(cr?lines[i].Substring(0,lines[i].Length-1):lines[i],terms)+(cr?"\r":"");
    }
    return String.Join("\n",lines);
   }
   bool wrap=text.StartsWith("{{y|",StringComparison.Ordinal) && text.EndsWith("}}",StringComparison.Ordinal) && text.Length>=6;
   string body=wrap?text.Substring(4,text.Length-6):text;
   string result;
   if(body.StartsWith("Rust-flaked trash from",StringComparison.Ordinal)) {
    Match m=Robe.Match(body);if(!m.Success)return text;
    string tail=body.Substring(m.Length);
    if(tail.Length!=0) {
     var equipment=Regex.Match(tail,@"\A(?<br>(?:\r?\n){2,3})(?:Equipped|Экипировано): ");
     if(!equipment.Success)return text;
     tail=equipment.Groups["br"].Value+"Экипировано: "+tail.Substring(equipment.Length);
    }
    result="Вместо рясы — покрытый хлопьями ржавчины хлам, в котором спрессовались целые эпохи. За долгие годы носки он принял форму тела."+tail;
   } else if(body.Contains("astrologists and commissioned")) {
    Match m=Shrine.Match(body);if(!m.Success)return text;
    string name=m.Groups["name"].Value;
    bool she=m.Groups["who"].Value=="She";
    result="Святыня изображает важное событие из жизни древнего султана по имени "+name+":"+m.Groups["break"].Value+
     (m.Groups["far"].Success?"В отдалённой обсерватории ":"В одной малоизвестной обсерватории ")+name+
     (she?" встретилась с астрологами и заказала":" встретился с астрологами и заказал")+
     " им гороскоп, навевавший образ раскалённой добела крупицы света. "+(she?"Она назвала":"Он назвал")+" его «"+m.Groups["title"].Value+"».";
   } else return text;
   return wrap?"{{y|"+result+"}}":result;
  }
  internal static bool TryGet(string text,out string result) {
   result=null;
   if(String.IsNullOrEmpty(text) || text.Length>12288 ||
      !(text.StartsWith("{{rules|",StringComparison.Ordinal)||text.StartsWith("{{y|",StringComparison.Ordinal)||
        text.StartsWith("Rust-flaked trash",StringComparison.Ordinal)||text.StartsWith("Эта святыня",StringComparison.Ordinal)||
        text.StartsWith("The shrine depicts",StringComparison.Ordinal)))return false;
   try{result=Project(text);return result!=text;}catch{return false;}
  }
 }
 [HarmonyPatch] internal static class PreferredSecretDisplayPatch {
  static MethodBase TargetMethod(){return typeof(ModManager).Assembly.GetType("XRL.World.Faction")?.GetMethod("GetPreferredSecretDescription",BindingFlags.Static|BindingFlags.Public,null,new[]{typeof(string)},null);}
  static bool Prepare(){var v=typeof(ModManager).Assembly.GetName().Version;return v>=new System.Version(2,0,211,0) && TargetMethod()!=null;}
  static void Postfix(ref string __result){
   string result;
   if(MutationTemplateDisplay.Enabled() && SharedDescriptions213.TryGet(__result,out result))__result=result;
  }
 }
}
