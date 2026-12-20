using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RussianLocalization {
 // Entry is guarded by DiasporaOptionalText.TryGet, including the history scope.
 internal static class DiasporaCompositeDisplay {
  // .26 AbilityManagerScreen.HandleHighlightLeft composes the Type row, optional
  // cooldown row, then the native CommandMutatedBearRoar description.
  const string BearBody="You attempt to knock adjacent opponents prone with your ferocious roar.";
  const string BearBodyMixed="Вы пытаетесь knock adjacent opponents prone with your ferocious roar.";
  const string BearBodyBroken="Вы пытаетесь сбивает соседних противников с ногой своим свирепым рёвомом.";
  const string BearCardKey="{{y|Type:}} Maneuvers\n\n"+BearBody;
  const string CooldownKey="{{C|Cooldown Remaining Rounds:}}";
  static readonly Regex BearCard=new Regex(
   @"\A\{\{y\|(?:Type:|Тип:)\}\} (?:Maneuvers|Маневры|Манёвры)(?:(?<line>\r?\n)\{\{C\|(?:Cooldown Remaining Rounds:|До перезарядки осталось ходов:|Перезарядка Оставшийся Раундов:)\}\}(?<value> (?:[0-9]{1,9}|\{\{rules\|[0-9]{1,9}\}\})))?(?<gap>\r?\n\r?\n)(?<body>"+
   Regex.Escape(BearBody)+"|"+Regex.Escape(BearBodyMixed)+"|"+Regex.Escape(BearBodyBroken)+@")(?<end>\r?\n)?\z",
   RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(20));

  static bool LooksLikeBearCard(string text){
   return text!=null && text.Length>=BearBody.Length && text.Length<=384 &&
    (text==BearBody || text==BearBody+"\n" || (text.StartsWith("{{y|",StringComparison.Ordinal) &&
     (text.IndexOf(BearBody,StringComparison.Ordinal)>=0 || text.IndexOf(BearBodyMixed,StringComparison.Ordinal)>=0 ||
      text.IndexOf(BearBodyBroken,StringComparison.Ordinal)>=0)));
  }

  // This call is intentionally before general text caches, only for this known
  // card. A previously cached English/mixed value cannot hide the active DLC text.
  // Never save a gated result into general caches, where it could survive DLC off.
  internal static bool TryGetNativeBear(string text,out string translated){
   translated=null;
   return LooksLikeBearCard(text) && DiasporaOptionalText.TryGet(text,out translated);
  }

  static string ProjectBear(string text,Dictionary<string,string> data){
   if(!LooksLikeBearCard(text))return text;
   var m=BearCard.Match(text);
   if(!m.Success || !data.TryGetValue(BearCardKey,out string card) ||
      !data.TryGetValue(BearBody,out string body))return text;
   int split=card.IndexOf("\n\n",StringComparison.Ordinal);
   if(split<=0 || card.Substring(split+2)!=body)return text;
   string cooldown="";
   if(m.Groups["line"].Success){
    if(!data.TryGetValue(CooldownKey,out string header))return text;
    cooldown=m.Groups["line"].Value+header+m.Groups["value"].Value;
   }
   return card.Substring(0,split)+cooldown+m.Groups["gap"].Value+body+m.Groups["end"].Value;
  }

  static readonly Regex Opening=new Regex(@"\AOn the (?<day>[0-9]{1,3})(?:st|nd|rd|th) of (?<month>[\p{L} '\-’]{1,64}), (?<place>you [^\r\n]{1,240})\z",RegexOptions.CultureInvariant);
  static readonly Regex Tendril=new Regex(@"\AA new tendril sprouts from your (?<open>\{\{[a-zA-Z]\|)?(?<order>first |second |third |fourth |[1-9][0-9]?(?:st|nd|rd|th) )?(?<side>left |right )?bine(?(open)\}\})(?<stop>\.?)\z",RegexOptions.CultureInvariant);
  static readonly Regex DamagedOpening=new Regex(
   @"\A&yOn the (?<day>[0-9]{1,3})-го ""(?<month>[\p{L} '\-’]{1,64}), you cut across a verdant patch (?:(?<good>of )|"")loam on the far rim of Moghra'yi, the Great Salt Desert\.""(?(good)|"")\z",RegexOptions.CultureInvariant);
  static readonly Regex LevelChange=new Regex(
   @"\AYou (?:gain|lose|can now subdue up to) (?<value>\{\{rules\|[0-9]{1,9}\}\}) (?:Pounce Range|jump distance|creatures by growling)\z",RegexOptions.CultureInvariant);
  internal static string Project(string text,Dictionary<string,string> data) {
   if(data==null || String.IsNullOrEmpty(text) || text.Length>8192)return text;
   string bear=ProjectBear(text,data);if(!String.Equals(bear,text,StringComparison.Ordinal))return bear;
   if(text.StartsWith("&yOn the ",StringComparison.Ordinal)){
    var m=DamagedOpening.Match(text);
    if(!m.Success)return text;
    string month;
    if(!TranslationEngine.staticDictionary.TryGetValue(m.Groups["month"].Value,out month))return text;
    string ru;
    if(!data.TryGetValue("On the =day= of =month=, you cut across a verdant patch of loam on the far rim of {{Y|Moghra'yi, the Great Salt Desert}}.",out ru))return text;
    return "&y"+ru.Replace("=day=",m.Groups["day"].Value).Replace("=month=",month).Replace("{{Y|","").Replace("}}","");
   }
   bool intro=text.StartsWith("On the ",StringComparison.Ordinal) && text.Contains("Moghra'yi");
   bool level=text.Contains("A new tendril sprouts from your ");
   bool changed=false;
   int split=text.StartsWith("{{C|Cooldown Remaining Rounds:}} ",StringComparison.Ordinal)?text.IndexOf("\n\n",StringComparison.Ordinal):-1;
   if(split>0 && split<256 && text.StartsWith("{{C|Cooldown Remaining Rounds:}} ",StringComparison.Ordinal)) {
    string tail=text.Substring(split+2),value;
    string header;
    if(data.TryGetValue(tail,out value) && data.TryGetValue("{{C|Cooldown Remaining Rounds:}}",out header))
     return header+text.Substring("{{C|Cooldown Remaining Rounds:}}".Length,split+2-"{{C|Cooldown Remaining Rounds:}}".Length)+value;
   }
   if(!intro && !level && !text.Contains(" Pounce Range") && !text.Contains(" jump distance") && !text.Contains(" creatures by growling"))return text;
   var lines=text.Split('\n');
   for(int i=0;i<lines.Length;i++) {
    string end=lines[i].EndsWith("\r",StringComparison.Ordinal)?"\r":"";
    string line=end==""?lines[i]:lines[i].Substring(0,lines[i].Length-1);
    if(intro) {
     if(line.Length==0)continue;
     string ru;
     if(i==0) {
      var m=Opening.Match(line);
      if(!m.Success || !data.TryGetValue("On the =day= of =month=, "+m.Groups["place"].Value,out ru))return text;
      string month=m.Groups["month"].Value,local;
      if(TranslationEngine.staticDictionary.TryGetValue(month,out local) && !String.IsNullOrEmpty(local))month=local;
      ru=ru.Replace("=day=",m.Groups["day"].Value).Replace("=month=",month);
     } else if(!(line.StartsWith("On the horizon,",StringComparison.Ordinal)||line.StartsWith("All around you,",StringComparison.Ordinal))||!data.TryGetValue(line,out ru))return text;
     lines[i]=ru+end;
    } else {
     var number=LevelChange.Match(line);
     if(number.Success) {
      string amount=number.Groups["value"].Value,phrase;
      if(data.TryGetValue(line.Replace(amount,"{value}"),out phrase)){
       lines[i]=phrase.Replace("{value}",amount)+end;
       changed=true;
      }
      continue;
     }
     var m=Tendril.Match(line);if(!m.Success)continue;
     string limb,order="",open=m.Groups["open"].Value;
     if(!data.TryGetValue("Vine.Limb."+m.Groups["side"].Value+"bine",out limb))continue;
     string ordinal=m.Groups["order"].Value.TrimEnd();
     if(ordinal.Length>0) {
      if(Char.IsDigit(ordinal[0]))order=ordinal.Substring(0,ordinal.Length-2)+"-й ";
      else if(data.TryGetValue("Vine.Order."+ordinal,out order))order+=" ";
      else continue;
     }
     string pattern;
     if(!data.TryGetValue("A new tendril sprouts from your {bine}",out pattern))continue;
     lines[i]=pattern.Replace("{bine}",open+order+limb+(open.Length>0?"}}":""))+m.Groups["stop"].Value+end;
     changed=true;
    }
   }
   if(changed && lines.Length>1) {
    var original=text.Split('\n');
    for(int i=0;i<lines.Length;i++)
     if(lines[i]==original[i] && !String.IsNullOrWhiteSpace(lines[i]))
      lines[i]=TranslationEngine.Translate(lines[i])??lines[i];
   }
   return intro||changed?String.Join("\n",lines):text;
  }
 }
}
