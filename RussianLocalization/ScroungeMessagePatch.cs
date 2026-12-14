using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using HarmonyLib;
using XRL.Messages;

namespace RussianLocalization
{
    // "You scrounge around and find some ..." is assembled from the English
    // frame plus already-translated item names. Rebuild it in Russian and put
    // the items into the accusative case.
    internal static class ScroungeText
    {
        private const string MessagePrefix = "You scrounge around and find ";
        private static readonly Regex Split = new Regex(@",\s*|\s+and\s+(?:some\s+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Article = new Regex(@"^(?:some|a|an|the)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static void Fix(ref string Message)
        {
            try
            {
                if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || string.IsNullOrEmpty(Message)) return;
                int at = Message.IndexOf(MessagePrefix, StringComparison.OrdinalIgnoreCase);
                if (at < 0) return;

                string head = Message.Substring(0, at);
                string list = Message.Substring(at + MessagePrefix.Length).Trim();
                if (list.EndsWith(".")) list = list.Substring(0, list.Length - 1);
                if (string.IsNullOrEmpty(list)) return;

                var items = new List<string>();
                foreach (string raw in Split.Split(list))
                {
                    string item = Article.Replace(raw.Trim(), "").Trim();
                    if (string.IsNullOrEmpty(item)) continue;
                    string ru = TranslationEngine.Translate(item);
                    if (string.IsNullOrEmpty(ru)) ru = item;
                    ru = MorphologyService.Decline(ru, MorphCase.Acc);
                    if (!string.IsNullOrEmpty(ru)) items.Add(ru);
                }
                if (items.Count == 0) return;

                string joined;
                if (items.Count == 1) joined = items[0];
                else joined = string.Join(", ", items.GetRange(0, items.Count - 1)) + " и " + items[items.Count - 1];

                Message = head + "Вы роетесь вокруг и находите " + joined + ".";
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(MessageQueue), "AddPlayerMessage", new Type[] { typeof(string), typeof(char), typeof(bool) })]
    public static class ScroungeMessagePatch
    {
        static void Prefix(ref string Message) { ScroungeText.Fix(ref Message); }
    }

    [HarmonyPatch(typeof(MessageQueue), "AddPlayerMessage", new Type[] { typeof(string), typeof(string), typeof(bool) })]
    public static class ScroungeMessageStringColorPatch
    {
        static void Prefix(ref string Message) { ScroungeText.Fix(ref Message); }
    }

    [HarmonyPatch(typeof(MessageQueue), "Add", new Type[] { typeof(string) })]
    public static class ScroungeMessageAddPatch
    {
        static void Prefix(ref string Message) { ScroungeText.Fix(ref Message); }
    }
}
