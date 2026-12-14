using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using XRL;

namespace RussianLocalization
{
    // Private exact-display layer inside the same mod; no extra mods, override tables,
    // serialized names, workshop flags, store queries or installed-content toggles.
    internal static class DiasporaOptionalText
    {
        private const string Id = "Diaspora";
        private static readonly object Sync = new object();
        private static readonly Dictionary<string,string> Empty = new Dictionary<string,string>(0, StringComparer.Ordinal);
        private static volatile Dictionary<string,string> rows = Empty;
        private static volatile ModInfo owner;
        private static volatile bool available;
        private static DateTime coreStamp;
        private static long coreBytes;
        private static int checkAfter;
        private static volatile bool first = true;
        private const long MaxBytes = 8388608;

        internal static bool SchemaSupported(System.Version v) { return v != null && v >= new System.Version(2,0,213,20); }
        private static readonly bool Supported = SchemaSupported(typeof(ModManager).Assembly.GetName().Version);
        internal static bool Matches(bool isActive, bool isEnabled, bool embedded, string id, string manifestId, string path, string expectedPath)
        {
            if (!isActive || !isEnabled || !embedded || id != Id || manifestId != Id ||
                String.IsNullOrEmpty(path) || String.IsNullOrEmpty(expectedPath)) return false;
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            try { return String.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar),
                       Path.GetFullPath(expectedPath).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar),comparison); }
            catch {return false;}
        }

        // An enabled zero-byte embedded placeholder is not installed DLC content.
        // Called only after the native active/ownership/source/path contract has passed.
        internal static bool HasRuntimePayload(bool authorized, Func<string,bool> nonEmpty)
        {
            return authorized && nonEmpty != null && nonEmpty("manifest.json") &&
                nonEmpty("Genotypes/MutatedApe.xml") && nonEmpty("Mutations/AnimalMutations.xml");
        }
        internal static bool CoreRowsReady(Dictionary<string,string> parsed) {return parsed!=null && parsed.Count>0;}

        internal static Dictionary<string,string> Load(bool authorized, Func<string> read)
        {
            if (!authorized || read == null) return Empty;
            var json = read(); if (String.IsNullOrWhiteSpace(json)) return Empty;
            var raw = JsonConvert.DeserializeObject<Dictionary<string,string>>(json);
            if (raw == null || raw.Count > 65536) return Empty;
            var safe = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var kv in raw)
                if (!String.IsNullOrWhiteSpace(kv.Key) && !String.IsNullOrWhiteSpace(kv.Value) &&
                    kv.Key.Length <= 32768 && kv.Value.Length <= 65536)
                    safe.Add(kv.Key,kv.Value);
            return safe;
        }

        private static void Refresh(int now)
        {
            lock (Sync)
            {
                if (!first && unchecked(now - Volatile.Read(ref checkAfter)) < 0) return;
                first = false; Volatile.Write(ref checkAfter,unchecked(now+3000));
                try
                {
                    if (!ModManager.Initialized) {Reset();return;}
                    ModInfo m = ModManager.GetMod(Id);
                    if (m == null || !Matches(m.Active,m.IsEnabled,m.Source==ModSource.Embedded,m.ID,m.Manifest?.ID,
                            m.Path,DataManager.DLCPath(Id)) || !ModManager.ActiveMods.Contains(m))
                    {Reset();return;}
                    if (!HasRuntimePayload(true,delegate(string relative) {
                        var asset=new FileInfo(Path.Combine(m.Path,relative));return asset.Exists && asset.Length>0;
                    })) {Reset();return;}
                    // Do not fall back to another mod's folder. Only our registered source owns the data.
                    var self=ModManager.GetMod(typeof(DiasporaOptionalText).Assembly);
                    if (self==null || !Object.ReferenceEquals(self.Assembly,typeof(DiasporaOptionalText).Assembly) || String.IsNullOrEmpty(self.Path)) { Reset();return; }
                    var file=Path.Combine(self.Path,"Optional",Id,"exact.ru.json");
                    var coreFile=new FileInfo(file);
                    if (!coreFile.Exists || coreFile.Length<=0 || coreFile.Length>MaxBytes) {Reset();return;}
                    if (available && Object.ReferenceEquals(m,owner) && coreStamp==coreFile.LastWriteTimeUtc && coreBytes==coreFile.Length) return;
                    var local=Load(true,delegate {
                        var fi=new FileInfo(file);
                        return fi.Exists && fi.Length>0 && fi.Length<=MaxBytes ? File.ReadAllText(file,Encoding.UTF8) : null;
                    });
                    if (!CoreRowsReady(local)) {Reset();return;}
                    owner=m;available=true;rows=local;coreStamp=coreFile.LastWriteTimeUtc;coreBytes=coreFile.Length;
                }
                catch { Reset(); }
            }
        }

        private static void Reset(){available=false;rows=Empty;owner=null;coreStamp=default(DateTime);coreBytes=0;}

        // A context-keyed native display label may be built during chargen. Its exact
        // context/ID contract is presentation-only; never apply generic producer translation here.
        internal static bool IsActive {
            get {
                if (!Supported || !TranslationEngine.IsEnabled || !TranslationEngine.Initialized) return false;
                int now=Environment.TickCount;
                if (first || unchecked(now - Volatile.Read(ref checkAfter))>=0) Refresh(now);
                var active=owner;
                if (!available || active==null) return false;
                try {return active.Active && active.IsEnabled && ModManager.Initialized &&
                    Object.ReferenceEquals(active,ModManager.GetMod(Id)) && ModManager.ActiveMods.Contains(active);}
                catch {return false;}
            }
        }
        internal static bool TryGet(string key,out string translated)
        {
            translated=null;
            if (ProceduralHistoryScope.Active || String.IsNullOrEmpty(key) || !IsActive ||
                TranslationEngine.staticDictionary.ContainsKey(key)) return false;
            var data=rows;
            if (key.StartsWith("Vine.",StringComparison.Ordinal))return false;
            if (data.TryGetValue(key,out translated)) return true;
            if (key.Length<7 || key.Length>8192) return false;
            translated=DiasporaCompositeDisplay.Project(key,data);
            if(translated!=key)return true;
            translated=null;
            return false;
        }
    }
}
