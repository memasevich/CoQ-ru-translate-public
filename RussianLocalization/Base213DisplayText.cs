using System;
using System.Collections.Generic;
using System.IO;
using XRL;
namespace RussianLocalization {
 // Source-exact additions for the revised base skill text in 213.20.
 // Separate from both immutable base dictionaries and optional DLC content.
 internal static class Base213DisplayText {
  private static volatile Dictionary<string,string> rows;
  private static readonly object Sync=new object();
  private static readonly System.Text.RegularExpressions.Regex RankIncrease = new System.Text.RegularExpressions.Regex(@"^(\+ )This (mutation|trait)'s rank is increased by ([0-9]{1,10})\.$",System.Text.RegularExpressions.RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
  internal static bool TryRankReason(string source,out string translated) {
   translated=null;if(String.IsNullOrEmpty(source)||source.Length>240)return false;
   var m=RankIncrease.Match(source);if(!m.Success)return false;
   string label=m.Groups[2].Value=="trait"?"\u0420\u0430\u043d\u0433 \u044d\u0442\u043e\u0439 \u0447\u0435\u0440\u0442\u044b \u0443\u0432\u0435\u043b\u0438\u0447\u0435\u043d \u043d\u0430 ":"\u0420\u0430\u043d\u0433 \u044d\u0442\u043e\u0439 \u043c\u0443\u0442\u0430\u0446\u0438\u0438 \u0443\u0432\u0435\u043b\u0438\u0447\u0435\u043d \u043d\u0430 ";
   translated=m.Groups[1].Value+label+m.Groups[3].Value+".";return true;
  }
  internal static bool TryGet(string key,out string translated) {
   translated=null;
   if(String.IsNullOrEmpty(key) || ProceduralHistoryScope.Active || !TranslationEngine.Initialized || !TranslationEngine.IsEnabled
      || typeof(ModManager).Assembly.GetName().Version < new System.Version(2,0,211,0)) return false;
   if(SharedDescriptions213.TryGet(key,out translated))return true;
   if(AbilityUiDisplay.TryGet(key,out translated))return true;
   if(rows==null)lock(Sync)if(rows==null){
    try {var self=ModManager.GetMod(typeof(Base213DisplayText).Assembly);
     if(self==null || !Object.ReferenceEquals(self.Assembly,typeof(Base213DisplayText).Assembly) || String.IsNullOrEmpty(self.Path))return false;
     string path=Path.Combine(self.Path,"Optional","Base213","exact.ru.json");
     rows=DiasporaOptionalText.Load(true,delegate {var f=new FileInfo(path);return f.Exists&&f.Length<=1048576?File.ReadAllText(path):null;});
    } catch {rows=new Dictionary<string,string>(0,StringComparer.Ordinal);}
   }
   return rows.TryGetValue(key,out translated) || TryRankReason(key,out translated);
  }
 }
}
