using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace RussianLocalization
{
    // Game releases use different representations: 211 has writable fields; 213.20 exposes
    // computed strings and structured SortedLine rows. Never put translated strings into IDs,
    // serialized blueprints or sorted row objects in the latter.
    internal static class DiasporaDisplayCompat
    {
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        internal static void TranslateLegacyFields(object entry, Func<string,string> translate)
        {
            if (entry == null || translate == null) return;
            var t = entry.GetType();
            var name = t.GetField("DisplayName", Instance);
            if (name != null && !name.IsInitOnly && name.FieldType == typeof(string))
            {
                var old = (string)name.GetValue(entry);
                if (!String.IsNullOrEmpty(old)) name.SetValue(entry, translate(old) ?? old);
            }
            var info = t.GetField("ExtraInfo", Instance);
            if (info == null || info.FieldType != typeof(List<string>)) return;
            var entries = (List<string>)info.GetValue(entry);
            if (entries == null) return;
            for (int i = 0; i < entries.Count; i++)
                if (!String.IsNullOrEmpty(entries[i])) entries[i] = translate(entries[i]) ?? entries[i];
        }

        // MutationEntry.DisplayName aliases the stable Name ID on current ordinary builds.
        // Never set that property; the dedicated XML display field is presentation-only.
        internal static void TranslateMutationDisplay(object entry, Func<string,string> translate)
        {
            if (entry == null || translate == null) return;
            const BindingFlags fields = BindingFlags.Public | BindingFlags.Instance;
            var type = entry.GetType();
            var display = type.GetField("XMLDisplayName", fields);
            if (display == null || display.IsInitOnly || display.FieldType != typeof(string)) return;
            string source = display.GetValue(entry) as string;
            if (String.IsNullOrEmpty(source)) source = type.GetField("Name", fields)?.GetValue(entry) as string;
            if (String.IsNullOrEmpty(source)) return;
            string value = translate(source);
            if (!String.IsNullOrEmpty(value)) display.SetValue(entry,value);
        }

        internal sealed class Binding
        {
            public MethodInfo target, callback;
        }

        // Resolve only actual signatures, not hardcoded declarative targets that PatchAll must
        // resolve even if the body is never executed. This method only inspects metadata.
        internal static List<Binding> SelectTargets(out bool modern)
        {
            const BindingFlags stat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            const BindingFlags cb = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var genotype = typeof(XRL.GenotypeEntry);
            var factory = typeof(XRL.MutationFactory);
            var finish = factory.GetMethod("Finish", Instance, null, Type.EmptyTypes, null);
            modern = finish != null && finish.ReturnType == typeof(void) &&
                     factory.GetField("Categories", stat) != null;
            var list = new List<Binding>();
            Action<MethodInfo,Type,string> add = (target,host,name) => {
                if (target == null) return;
                var callback = host.GetMethod(name,cb);
                if (callback != null) list.Add(new Binding {target=target,callback=callback});
            };
            if (!modern)
            {
                add(typeof(XRL.GenotypeFactory).GetMethod("Init",stat,null,Type.EmptyTypes,null),typeof(GenotypeFactory_Patch),"Init_Postfix");
                add(factory.GetMethod("Init",stat,null,Type.EmptyTypes,null),typeof(MutationFactory_Patch),"Init_Postfix");
                var st=typeof(XRL.SubtypeFactory);
                add(st.GetProperty("Classes",stat)?.GetGetMethod(true),typeof(SubtypeFactory_Patch),"Classes_Getter_Postfix");
                add(st.GetProperty("Subtypes",stat)?.GetGetMethod(true),typeof(SubtypeFactory_Patch),"Subtypes_Getter_Postfix");
                return list;
            }
            var owner=typeof(DiasporaDisplayCompat);
            // Do not patch beta factory methods during bootstrap: preparing them can
            // initialize mutation templates before TemplateFactory.Init clears its repository.
            // Actual UI strings already pass through the presentation text hooks.
            foreach(var t in new[]{genotype,typeof(XRL.SubtypeEntry)})
            {
                var name=t==genotype?t.GetMethod("GetDisplayName",Instance,null,Type.EmptyTypes,null):
                                     t.GetProperty("DisplayName",Instance)?.GetGetMethod();
                var info=t.GetMethod("GetFlatChargenInfo",Instance,null,new[]{typeof(string)},null);
                if(name!=null && name.ReturnType==typeof(string)) add(name,owner,nameof(OnDisplay));
                if(info!=null && info.ReturnType==typeof(string)) add(info,owner,nameof(OnLines));
            }
            return list;
        }

        internal static bool Install()
        {
            bool modern;
            var bindings=SelectTargets(out modern);
            // Register under the game's own mod owner: on rebuild its UnapplyHarmonyPatches
            // removes these callbacks together with the declarative ones.
            var self=XRL.ModManager.GetMod(typeof(DiasporaDisplayCompat).Assembly);
            if(self==null || !Object.ReferenceEquals(self.Assembly,typeof(DiasporaDisplayCompat).Assembly) ||
                String.IsNullOrEmpty(self.ID)) return modern;
            var h=self.Harmony ?? (self.Harmony=new Harmony(self.ID));
            if(h.Id!=self.ID) return modern;
            foreach(var binding in bindings)
            {
                try
                {
                    var current=Harmony.GetPatchInfo(binding.target);
                    bool hooked=false;
                    if(current!=null) foreach(var patch in current.Postfixes)
                        if(patch.owner==h.Id && patch.PatchMethod==binding.callback){hooked=true;break;}
                    if(!hooked) h.Patch(binding.target,postfix:new HarmonyMethod(binding.callback));
                }
                catch(Exception e) { UnityEngine.Debug.LogWarning("[RussianLocalization] Optional presentation hook skipped: "+binding.target.Name+" ("+e.GetType().Name+")"); }
            }
            return modern;
        }

        private static void OnDisplay(ref string __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || String.IsNullOrEmpty(__result)) return;
            try { __result = TranslationEngine.TranslateTextStrict(__result) ?? __result; } catch { /* retain game text */ }
        }

        internal static string TranslateLines(string lines, Func<string,string> translate)
        {
            if (String.IsNullOrEmpty(lines) || translate == null) return lines;
            string[] parts = lines.Split('\n'); bool changed = false;
            for (int i = 0; i < parts.Length; i++)
            {
                bool cr = parts[i].EndsWith("\r", StringComparison.Ordinal);
                string original = cr ? parts[i].Substring(0, parts[i].Length - 1) : parts[i];
                if (original.Length == 0) continue;
                string result = translate(original);
                if (result != null && result != original) { parts[i] = result + (cr ? "\r" : ""); changed = true; }
            }
            return changed ? String.Join("\n", parts) : lines;
        }

        // Preserve the exact observed beta display decoration outside the authored key.
        internal static string ExactChargenLine(string original, Func<string,string> optional, Func<string,string> fallback)
        {
            const string bullet = "{{c|\u2219}} ";
            if (original != null && original.StartsWith(bullet,StringComparison.Ordinal))
            {
                string key = original.Substring(bullet.Length);
                if (key.Length > 0) { string translated = optional(key); if (translated != null) return bullet + translated; }
            }
            return fallback(original);
        }
        private static string OptionalValue(string key) { return DiasporaOptionalText.TryGet(key,out var value) ? value : null; }

        private static void OnLines(ref string __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || String.IsNullOrEmpty(__result)) return;
            try { __result = TranslateLines(__result, line => ExactChargenLine(line, OptionalValue, TranslationEngine.TranslateTextStrict)); } catch { /* retain game text */ }
        }
    }
}
