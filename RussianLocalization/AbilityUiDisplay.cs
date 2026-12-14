using System;
using System.Text.RegularExpressions;
namespace RussianLocalization {
 // Presentation only: source shapes observed in native AbilityBar and MenuOption.
 // Do not infer/change bindings, activation commands, cooldowns or counter values.
 internal static class AbilityUiDisplay {
  private const string C = @"<color=#[0-9A-Fa-f]{8}>";
  private static readonly Regex RichToggle = new Regex(
   @"^(?<lead>"+C+@")(?<name>[^<>\r\n]{1,120})(?<middle></color>"+C+@"\s+</color>"+C+@"\[</color>"+C+@")(?<state>off|on)(?<tail></color>"+C+@"\]</color>(?:"+C+@"\s+</color>"+C+@"<</color>"+C+@"[^<>\r\n{}=]{1,48}</color>"+C+@"></color>)?)$",
   RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(30));
  private static readonly Regex PlainToggle = new Regex(@"^(?<name>[A-Za-z\u0410-\u044f\u0401\u04510-9 '-]{1,120})(?<middle>\s+\[)(?<state>off|on)(?<tail>\](?:\s+<[^<>\r\n{}=]{1,48}>)?)$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(30));
  // Native keyboard modifiers are private-use glyphs, not translated Ctrl/Shift words.
  // Keep the entire originally supplied Latin key (including any real rebind).
  private static readonly Regex GlyphKey = new Regex(@"^(?:[\uE816\uE818\uE802]\+)+[A-Za-z0-9]$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(30));
  private static readonly Regex SearchKeyRow = new Regex(@"^(?<prefix>\[\{\{W\|(?:[\uE816\uE818\uE802]\+)+[A-Za-z0-9]\}\}\] )(?<label>Search|\u0418\u0441\u043a\u0430\u0442\u044c|\u041f\u043e\u0438\u0441\u043a)$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(30));
  internal static bool TryGet(string source,out string translated) {
   translated=null;if(String.IsNullOrEmpty(source)||source.Length>1800)return false;
   if(IsGlyphKey(source)){translated=source;return true;}
   Match search=SearchKeyRow.Match(source);if(search.Success){translated=search.Groups["prefix"].Value+TranslationEngine.TranslateTextStrict(search.Groups["label"].Value);return true;}
   Match m=RichToggle.Match(source);bool rich=m.Success;if(!rich)m=PlainToggle.Match(source);
   if(!m.Success)return false;
   string name=m.Groups["name"].Value;
   string ru=TranslationEngine.TranslateTextStrict(name);
   if(String.IsNullOrEmpty(ru)||ru.IndexOfAny(new[]{'<','>','{','}','\r','\n'})>=0)ru=name;
   string state=m.Groups["state"].Value=="off"?"\u0432\u044b\u043a\u043b":"\u0432\u043a\u043b";
   translated=(rich?m.Groups["lead"].Value:"")+ru+m.Groups["middle"].Value+state+m.Groups["tail"].Value;
   return true;
  }
  private static bool IsGlyphKey(string s) {
   if(GlyphKey.IsMatch(s))return true;
   if(s.StartsWith("[{{W|",StringComparison.Ordinal)&&s.EndsWith("}}]",StringComparison.Ordinal))
    return GlyphKey.IsMatch(s.Substring(5,s.Length-8));
   if(s.StartsWith("{{hotkey|",StringComparison.Ordinal)&&s.EndsWith("}}",StringComparison.Ordinal))
    return GlyphKey.IsMatch(s.Substring(9,s.Length-11));
   return false;
  }
 }
}