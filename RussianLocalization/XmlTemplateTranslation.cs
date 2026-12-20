using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using XRL.Templates;
using XRL.World.Text;

namespace RussianLocalization
{
    /// <summary>
    /// Translates XML description templates (XRL.Templates.Template) node-by-node.
    /// Templates such as ability/mutation descriptions mix literal text with &lt;stat&gt;,
    /// &lt;statline&gt;, &lt;switch&gt; and &lt;gametext&gt; nodes; translating the final rendered
    /// string with regexes is fragile because values are already substituted. Instead we
    /// replace literal TextNode.Text values once per Template using a table keyed by the
    /// full template signature with placeholder markers (built offline from game XML).
    /// </summary>
    internal static class XmlTemplateTranslation
    {
        private static Dictionary<string, string> _table;
        private static HashSet<string> _skipIds;
        private static readonly object Sync = new object();
        private static readonly HashSet<XRL.Templates.Template> _doneTemplates = new HashSet<XRL.Templates.Template>();
        private static readonly Regex MarkerRegex = new Regex("⟦[^⟧]*⟧", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static void Initialize(string modPath)
        {
            lock (Sync)
            {
                _table = null;
                _skipIds = null;
                _doneTemplates.Clear();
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

        private static string MarkerFor(ITemplateNode node)
        {
            if (node is SaveLineNode sl) return "⟦saveline:" + (sl.Name ?? "") + "⟧";
            if (node is StatLineNode sll) return "⟦statline:" + (sll.Name ?? sll.DisplayName ?? "") + "⟧";
            if (node is StatNode sn) return "⟦stat:" + (sn.Name ?? "") + "⟧";
            if (node is SwitchNode sw) return "⟦switch:" + (sw.Key ?? "") + "⟧";
            if (node is GameTextNode) return "⟦gametext⟧";
            if (node is TemplateNode tn) return "⟦template:" + (tn.ID ?? "") + "⟧";
            return "⟦node⟧";
        }

        private static bool IsMarkerNode(ITemplateNode node)
        {
            return !(node is TextNode) && (node is SaveLineNode || node is StatLineNode || node is StatNode ||
                                           node is SwitchNode || node is GameTextNode || node is TemplateNode);
        }

        private static string BuildKey(List<ITemplateNode> nodes)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node == null) continue;
                if (node is TextNode textNode)
                {
                    string s = textNode.Text;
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
                if (node is SaveLineNode) sb.Append('\n');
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

        private static void LocalizeStatLineLabel(StatLineNode node)
        {
            if (node == null) return;
            try
            {
                string label = string.IsNullOrEmpty(node.DisplayName) ? node.Name : node.DisplayName;
                if (string.IsNullOrEmpty(label) || HasCyrillic(label)) return;
                string tr = TranslationEngine.Translate(label);
                if (string.IsNullOrEmpty(tr) || !HasCyrillic(tr)) return;
                tr = tr.Trim();
                if (tr.Length == 0) return;
                tr = char.ToUpperInvariant(tr[0]) + tr.Substring(1);
                node.DisplayName = tr;
            }
            catch { }
        }

        private static void ProcessNodeChildren(ITemplateNode node)
        {
            if (node is StatLineNode sll)
            {
                LocalizeStatLineLabel(sll);
                return;
            }
            if (node is SwitchNode sw)
            {
                if (sw.caseNodes != null)
                {
                    foreach (var kv in sw.caseNodes)
                    {
                        if (kv.Value != null) ProcessNodeList(kv.Value.Nodes);
                    }
                }
                if (sw.defaultNode != null) ProcessNodeList(sw.defaultNode.Nodes);
            }
            else if (node is GameTextNode gt)
            {
                ProcessNodeList(gt.Nodes);
            }
            else if (node is TemplateNode tn)
            {
                XRL.Templates.Template nested;
                if (!string.IsNullOrEmpty(tn.ID) && XRL.Templates.Template.TryGet(tn.ID, out nested))
                    EnsureTemplate(nested);
            }
        }

        private static void ProcessNodeList(List<ITemplateNode> nodes)
        {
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

            var placeholders = new List<ITemplateNode>();
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i] != null && IsMarkerNode(nodes[i])) placeholders.Add(nodes[i]);
            }
            var rebuilt = new List<ITemplateNode>(nodes.Count + 4);
            int placeholderIndex = 0;
            int pos = 0;
            bool ok = true;
            while (pos < translated.Length)
            {
                int mStart = translated.IndexOf('⟦', pos);
                if (mStart < 0)
                {
                    string tail = translated.Substring(pos);
                    if (tail.Length > 0) rebuilt.Add(new TextNode(tail));
                    pos = translated.Length;
                    break;
                }
                int mEnd = translated.IndexOf('⟧', mStart + 1);
                if (mEnd < 0) { ok = false; break; }
                if (mStart > pos)
                {
                    rebuilt.Add(new TextNode(translated.Substring(pos, mStart - pos)));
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
            nodes.AddRange(rebuilt);
        }

        public static void EnsureTemplate(XRL.Templates.Template template)
        {
            if (template == null) return;
            lock (Sync)
            {
                if (_table == null || _table.Count == 0) return;
                if (_skipIds != null && !string.IsNullOrEmpty(template.ID) && _skipIds.Contains(template.ID)) return;
                if (_doneTemplates.Contains(template)) return;
                _doneTemplates.Add(template);
                try
                {
                    ProcessNodeList(template.Nodes);
                }
                catch (Exception ex)
                {
                    try { TranslationEngine.LogError("[RussianLocalization] XML template translate failed: " + ex.Message); } catch { }
                }
            }
        }
    }

    [HarmonyPatch(typeof(XRL.Templates.Template), "Build", new Type[] { typeof(XRL.Templates.StatCollector) })]
    public static class XmlTemplateBuild_Patch
    {
        [HarmonyPrefix]
        public static void Prefix(XRL.Templates.Template __instance)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
            try { XmlTemplateTranslation.EnsureTemplate(__instance); } catch { }
        }
    }

    [HarmonyPatch(typeof(XRL.Templates.TemplateFactory), "LoadTemplateFromExternal", new Type[] { typeof(string), typeof(XRL.XmlDataHelper) })]
    public static class XmlTemplateFactoryLoad_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(string ID)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || string.IsNullOrEmpty(ID)) return;
            try
            {
                XRL.Templates.Template template;
                if (XRL.Templates.Template.TryGet(ID, out template))
                    XmlTemplateTranslation.EnsureTemplate(template);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(XRL.Templates.Template), "HandleTemplateNode", new Type[] { typeof(XRL.XmlDataHelper) })]
    public static class XmlTemplateHandleNode_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(XRL.Templates.Template __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
            try { XmlTemplateTranslation.EnsureTemplate(__result); } catch { }
        }
    }
}
