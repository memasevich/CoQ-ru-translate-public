using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;

namespace RussianLocalization
{
    /// <summary>
    /// Translates XML description templates (XRL.Templates.Template) node-by-node.
    /// Templates such as ability/mutation descriptions mix literal text with &lt;stat&gt;,
    /// &lt;statline&gt;, &lt;switch&gt; and &lt;gametext&gt; nodes; translating the final rendered
    /// string with regexes is fragile because values are already substituted. Instead we
    /// replace literal TextNode.Text values once per Template using a table keyed by the
    /// full template signature with placeholder markers (built offline from game XML).
    ///
    /// All access is late-bound through reflection: on older game builds (e.g. 2.0.211.x
    /// without Diaspora) XRL.Templates is a static type with a different, nested API, so
    /// compile-time references to the newer XRL.Templates.* namespace break mod loading.
    /// When the expected types are unavailable the feature simply stays inert.
    /// </summary>
    internal static class XmlTemplateTranslation
    {
        private sealed class RefComparer : IEqualityComparer<object>
        {
            internal static readonly RefComparer Instance = new RefComparer();
            public new bool Equals(object a, object b) { return Object.ReferenceEquals(a, b); }
            public int GetHashCode(object x) { return RuntimeHelpers.GetHashCode(x); }
        }

        private static readonly Assembly GameAssembly = typeof(XRL.ModManager).Assembly;
        internal static readonly Type NodeInterfaceType = GameAssembly.GetType("XRL.Templates.ITemplateNode");
        internal static readonly Type TemplateType = GameAssembly.GetType("XRL.Templates.Template");
        internal static readonly Type TemplateFactoryType = GameAssembly.GetType("XRL.Templates.TemplateFactory");
        internal static readonly Type StatCollectorType = GameAssembly.GetType("XRL.Templates.StatCollector");
        internal static readonly Type XmlDataHelperType = GameAssembly.GetType("XRL.XmlDataHelper");
        private static readonly Type TextNodeType = GameAssembly.GetType("XRL.Templates.TextNode");
        private static readonly Type SaveLineNodeType = GameAssembly.GetType("XRL.Templates.SaveLineNode");
        private static readonly Type StatLineNodeType = GameAssembly.GetType("XRL.Templates.StatLineNode");
        private static readonly Type StatNodeType = GameAssembly.GetType("XRL.Templates.StatNode");
        private static readonly Type SwitchNodeType = GameAssembly.GetType("XRL.Templates.SwitchNode");
        private static readonly Type GameTextNodeType = GameAssembly.GetType("XRL.Templates.GameTextNode");
        private static readonly Type TemplateNodeType = GameAssembly.GetType("XRL.Templates.TemplateNode");
        private static readonly ConstructorInfo TextNodeCtor = TextNodeType?.GetConstructor(new[] { typeof(string) });
        private static readonly MethodInfo TemplateTryGet = FindTemplateTryGet();

        private static MethodInfo FindTemplateTryGet()
        {
            try
            {
                if (TemplateType == null) return null;
                Type byRef = TemplateType.MakeByRefType();
                foreach (MethodInfo m in TemplateType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name != "TryGet") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == byRef)
                        return m;
                }
            }
            catch { }
            return null;
        }

        internal static bool Supported
        {
            get { return NodeInterfaceType != null && TemplateType != null && TextNodeType != null && TextNodeCtor != null; }
        }

        private static Dictionary<string, string> _table;
        private static HashSet<string> _skipIds;
        private static readonly object Sync = new object();
        private static readonly HashSet<object> _doneTemplates = new HashSet<object>(RefComparer.Instance);
        private static readonly Regex MarkerRegex = new Regex("⟦[^⟧]*⟧", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static void Initialize(string modPath)
        {
            lock (Sync)
            {
                _table = null;
                _skipIds = null;
                _doneTemplates.Clear();
                if (!Supported) return;
                try
                {
                    if (!string.IsNullOrEmpty(modPath))
                    {
                        bool specializedMutationTemplates = false;
                        try { specializedMutationTemplates = MutationTemplateDisplay.Supported(); } catch { }
                        if (specializedMutationTemplates)
                        {
                            var skip = new HashSet<string>(StringComparer.Ordinal);
                            string[] rels = { "Base213/mutation-templates.ru.json", "Diaspora/mutation-templates.ru.json" };
                            for (int i = 0; i < rels.Length; i++)
                            {
                                try
                                {
                                    string f = Path.Combine(modPath, "Optional", rels[i].Replace('/', Path.DirectorySeparatorChar));
                                    if (!File.Exists(f)) continue;
                                    var arr = Newtonsoft.Json.Linq.JArray.Parse(File.ReadAllText(f, Encoding.UTF8));
                                    for (int j = 0; j < arr.Count; j++)
                                    {
                                        string id = (string)arr[j]["TemplateID"];
                                        if (!string.IsNullOrEmpty(id)) skip.Add(id);
                                    }
                                }
                                catch { }
                            }
                            skip.Add("Mutation.Beak.Description");
                            skip.Add("Mutation.Claws.Description");
                            skip.Add("Mutation.Explosive Berries.LevelText");
                            skip.Add("Mutation.Tail.LevelText");
                            skip.Add("Mutation.Electrical Generation.LevelText");
                            if (skip.Count > 0) _skipIds = skip;
                        }
                    }
                    if (string.IsNullOrEmpty(modPath)) return;
                    string path = Path.Combine(modPath, "xml_templates.ru.json");
                    if (!File.Exists(path)) return;
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    if (string.IsNullOrEmpty(json) || json.Length > 8 * 1024 * 1024) return;
                    var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(json);
                    if (loaded != null && loaded.Count > 0)
                    {
                        _table = loaded;
                        TranslationEngine.LogInfo("[RussianLocalization] XML templates loaded: " + loaded.Count);
                    }
                }
                catch (Exception ex)
                {
                    try { TranslationEngine.LogError("[RussianLocalization] XML templates load failed: " + ex.Message); } catch { }
                }
            }
        }

        private static bool IsType(object value, Type type)
        {
            return value != null && type != null && type.IsInstanceOfType(value);
        }

        private static object GetMember(object obj, string name)
        {
            if (obj == null) return null;
            Type t = obj.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            FieldInfo f = t.GetField(name, flags);
            if (f != null) return f.GetValue(obj);
            PropertyInfo p = t.GetProperty(name, flags);
            if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(obj, null);
            return null;
        }

        private static string GetString(object obj, string name)
        {
            return GetMember(obj, name) as string;
        }

        private static bool SetString(object obj, string name, string value)
        {
            if (obj == null) return false;
            Type t = obj.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            FieldInfo f = t.GetField(name, flags);
            if (f != null && !f.IsInitOnly && f.FieldType == typeof(string))
            {
                f.SetValue(obj, value);
                return true;
            }
            PropertyInfo p = t.GetProperty(name, flags);
            if (p != null && p.CanWrite && p.PropertyType == typeof(string) && p.GetIndexParameters().Length == 0)
            {
                p.SetValue(obj, value, null);
                return true;
            }
            return false;
        }

        private static string MarkerFor(object node)
        {
            if (node == null) return "⟦node⟧";
            if (IsType(node, SaveLineNodeType)) return "⟦saveline:" + (GetString(node, "Name") ?? "") + "⟧";
            if (IsType(node, StatLineNodeType))
            {
                string name = GetString(node, "Name");
                if (name == null) name = GetString(node, "DisplayName");
                return "⟦statline:" + (name ?? "") + "⟧";
            }
            if (IsType(node, StatNodeType)) return "⟦stat:" + (GetString(node, "Name") ?? "") + "⟧";
            if (IsType(node, SwitchNodeType)) return "⟦switch:" + (GetString(node, "Key") ?? "") + "⟧";
            if (IsType(node, GameTextNodeType)) return "⟦gametext⟧";
            if (IsType(node, TemplateNodeType)) return "⟦template:" + (GetString(node, "ID") ?? "") + "⟧";
            return "⟦node⟧";
        }

        private static bool IsMarkerNode(object node)
        {
            if (node == null || IsType(node, TextNodeType)) return false;
            return IsType(node, SaveLineNodeType) || IsType(node, StatLineNodeType) || IsType(node, StatNodeType) ||
                   IsType(node, SwitchNodeType) || IsType(node, GameTextNodeType) || IsType(node, TemplateNodeType);
        }

        private static string BuildKey(IList nodes)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < nodes.Count; i++)
            {
                object node = nodes[i];
                if (node == null) continue;
                if (IsType(node, TextNodeType))
                {
                    string s = GetString(node, "Text");
                    if (s == "\n")
                    {
                        sb.Append('\n');
                    }
                    else if (!string.IsNullOrWhiteSpace(s))
                    {
                        sb.Append(s);
                    }
                    continue;
                }
                if (!IsMarkerNode(node)) continue;
                sb.Append(MarkerFor(node));
                if (IsType(node, SaveLineNodeType)) sb.Append('\n');
            }
            return sb.ToString();
        }

        private static bool HasCyrillic(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '\u0400' && c <= '\u04FF') return true;
            }
            return false;
        }

        private static void LocalizeStatLineLabel(object node)
        {
            if (node == null) return;
            try
            {
                string display = GetString(node, "DisplayName");
                string label = string.IsNullOrEmpty(display) ? GetString(node, "Name") : display;
                if (string.IsNullOrEmpty(label) || HasCyrillic(label)) return;
                string tr = TranslationEngine.Translate(label);
                if (string.IsNullOrEmpty(tr) || !HasCyrillic(tr)) return;
                tr = tr.Trim();
                if (tr.Length == 0) return;
                tr = char.ToUpperInvariant(tr[0]) + tr.Substring(1);
                SetString(node, "DisplayName", tr);
            }
            catch { }
        }

        private static void ProcessNodeChildren(object node)
        {
            if (node == null) return;
            if (IsType(node, StatLineNodeType))
            {
                LocalizeStatLineLabel(node);
                return;
            }
            if (IsType(node, SwitchNodeType))
            {
                object caseNodes = GetMember(node, "caseNodes");
                IDictionary dict = caseNodes as IDictionary;
                if (dict != null)
                {
                    foreach (DictionaryEntry kv in dict)
                    {
                        if (kv.Value != null) ProcessNodeList(GetMember(kv.Value, "Nodes"));
                    }
                }
                else
                {
                    IEnumerable entries = caseNodes as IEnumerable;
                    if (entries != null)
                    {
                        foreach (object kv in entries)
                        {
                            object caseNode = GetMember(kv, "Value");
                            if (caseNode != null) ProcessNodeList(GetMember(caseNode, "Nodes"));
                        }
                    }
                }
                object defaultNode = GetMember(node, "defaultNode");
                if (defaultNode != null) ProcessNodeList(GetMember(defaultNode, "Nodes"));
            }
            else if (IsType(node, GameTextNodeType))
            {
                ProcessNodeList(GetMember(node, "Nodes"));
            }
            else if (IsType(node, TemplateNodeType))
            {
                object nested = TryGetTemplate(GetString(node, "ID"));
                if (nested != null) EnsureTemplate(nested);
            }
        }

        private static object NewTextNode(string text)
        {
            if (TextNodeCtor == null) throw new InvalidOperationException("TextNode constructor unavailable");
            return TextNodeCtor.Invoke(new object[] { text });
        }

        private static void ProcessNodeList(object nodesArg)
        {
            IList nodes = nodesArg as IList;
            if (nodes == null || nodes.Count == 0) return;
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i] != null) ProcessNodeChildren(nodes[i]);
            }
            if (_table == null || _table.Count == 0) return;
            string key = BuildKey(nodes);
            if (string.IsNullOrEmpty(key)) return;
            string translated;
            if (!_table.TryGetValue(key, out translated) || string.IsNullOrEmpty(translated) || translated == key)
                return;

            var placeholders = new List<object>();
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i] != null && IsMarkerNode(nodes[i])) placeholders.Add(nodes[i]);
            }
            var rebuilt = new List<object>(nodes.Count + 4);
            int placeholderIndex = 0;
            int pos = 0;
            bool ok = true;
            while (pos < translated.Length)
            {
                int mStart = translated.IndexOf('⟦', pos);
                if (mStart < 0)
                {
                    string tail = translated.Substring(pos);
                    if (tail.Length > 0) rebuilt.Add(NewTextNode(tail));
                    pos = translated.Length;
                    break;
                }
                int mEnd = translated.IndexOf('⟧', mStart + 1);
                if (mEnd < 0) { ok = false; break; }
                if (mStart > pos)
                {
                    rebuilt.Add(NewTextNode(translated.Substring(pos, mStart - pos)));
                }
                if (placeholderIndex >= placeholders.Count)
                {
                    ok = false; break;
                }
                string marker = translated.Substring(mStart, mEnd - mStart + 1);
                string expected = MarkerFor(placeholders[placeholderIndex]);
                if (!string.Equals(marker, expected, StringComparison.Ordinal))
                {
                    ok = false; break;
                }
                rebuilt.Add(placeholders[placeholderIndex]);
                placeholderIndex++;
                pos = mEnd + 1;
            }
            if (!ok || placeholderIndex != placeholders.Count) return;
            nodes.Clear();
            for (int i = 0; i < rebuilt.Count; i++) nodes.Add(rebuilt[i]);
        }

        internal static object TryGetTemplate(string id)
        {
            if (string.IsNullOrEmpty(id) || TemplateTryGet == null) return null;
            try
            {
                object[] args = new object[] { id, null };
                object ok = TemplateTryGet.Invoke(null, args);
                if (ok is bool && (bool)ok) return args[1];
            }
            catch { }
            return null;
        }

        public static void EnsureTemplate(object template)
        {
            if (template == null) return;
            lock (Sync)
            {
                if (_table == null || _table.Count == 0) return;
                string id = GetString(template, "ID");
                if (_skipIds != null && !string.IsNullOrEmpty(id) && _skipIds.Contains(id)) return;
                if (_doneTemplates.Contains(template)) return;
                _doneTemplates.Add(template);
                try
                {
                    ProcessNodeList(GetMember(template, "Nodes"));
                }
                catch (Exception ex)
                {
                    try { TranslationEngine.LogError("[RussianLocalization] XML template translate failed: " + ex.Message); } catch { }
                }
            }
        }
    }

    [HarmonyPatch]
    internal static class XmlTemplateBuild_Patch
    {
        private static MethodInfo Target()
        {
            Type template = XmlTemplateTranslation.TemplateType;
            Type collector = XmlTemplateTranslation.StatCollectorType;
            if (template == null || collector == null) return null;
            MethodInfo m = template.GetMethod("Build", BindingFlags.Public | BindingFlags.Instance, null, new[] { collector }, null);
            return m != null && m.ReturnType == typeof(string) ? m : null;
        }
        static bool Prepare() { return XmlTemplateTranslation.Supported && Target() != null; }
        static MethodBase TargetMethod() { return Target(); }
        static void Prefix(object __instance)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
            try { XmlTemplateTranslation.EnsureTemplate(__instance); } catch { }
        }
    }

    [HarmonyPatch]
    internal static class XmlTemplateFactoryLoad_Patch
    {
        private static MethodInfo Target()
        {
            Type factory = XmlTemplateTranslation.TemplateFactoryType;
            Type helper = XmlTemplateTranslation.XmlDataHelperType;
            if (factory == null || helper == null) return null;
            return factory.GetMethod("LoadTemplateFromExternal", BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance, null, new[] { typeof(string), helper }, null);
        }
        static bool Prepare() { return XmlTemplateTranslation.Supported && Target() != null; }
        static MethodBase TargetMethod() { return Target(); }
        static void Postfix(string __0)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || string.IsNullOrEmpty(__0)) return;
            try
            {
                object template = XmlTemplateTranslation.TryGetTemplate(__0);
                if (template != null) XmlTemplateTranslation.EnsureTemplate(template);
            }
            catch { }
        }
    }

    [HarmonyPatch]
    internal static class XmlTemplateHandleNode_Patch
    {
        private static MethodInfo Target()
        {
            Type template = XmlTemplateTranslation.TemplateType;
            Type helper = XmlTemplateTranslation.XmlDataHelperType;
            if (template == null || helper == null) return null;
            MethodInfo m = template.GetMethod("HandleTemplateNode", BindingFlags.Public | BindingFlags.Instance, null, new[] { helper }, null);
            return m != null && template.IsAssignableFrom(m.ReturnType) ? m : null;
        }
        static bool Prepare() { return XmlTemplateTranslation.Supported && Target() != null; }
        static MethodBase TargetMethod() { return Target(); }
        static void Postfix(object __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
            try { XmlTemplateTranslation.EnsureTemplate(__result); } catch { }
        }
    }
}
