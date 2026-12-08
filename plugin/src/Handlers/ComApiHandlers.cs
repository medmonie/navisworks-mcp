using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Autodesk.Navisworks.Api;
using ComBridge = Autodesk.Navisworks.Api.ComApi.ComApiBridge;
using Com = Autodesk.Navisworks.Api.Interop.ComApi;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Phase 3 write-back through the COM API (the .NET API cannot write properties or hyperlinks):
    /// user-defined property tabs and hyperlink overrides. Kept in its own class so a missing ComApi assembly
    /// disables only these tools (the CLR loads it the first time one of these methods is JIT-compiled).
    /// Both are stored in the NWF/NWD on save, like edits made in the Properties panel.
    /// </summary>
    internal static class ComApiHandlers
    {
        private const int DefaultMaxTargets = 2000;

        private static string InternalName(string prefix, string userName)
        {
            var s = Regex.Replace(userName ?? "", @"[^A-Za-z0-9_]", "_");
            return prefix + s;
        }

        private static void ReleaseCom(object o)
        {
            try { if (o != null && System.Runtime.InteropServices.Marshal.IsComObject(o)) System.Runtime.InteropServices.Marshal.ReleaseComObject(o); }
            catch { /* already released */ }
        }

        private sealed class UserTab
        {
            public int Index;  // 1-based among user-defined tabs; 0 = not present
            public List<KeyValuePair<string, object>> Props = new List<KeyValuePair<string, object>>();
        }

        private static Dictionary<string, object> PropsToDict(List<KeyValuePair<string, object>> props)
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var kv in props) d[kv.Key] = ToJson(kv.Value);
            return d;
        }

        private static UserTab ReadTab(Com.InwGUIPropertyNode2 node, string tab)
        {
            var result = new UserTab();
            int userIndex = 0;
            var attrs = node.GUIAttributes();
            try
            {
                foreach (Com.InwGUIAttribute2 attr in attrs)
                {
                    try
                    {
                        if (!attr.UserDefined) continue;
                        userIndex++;
                        if (!string.Equals(attr.ClassUserName, tab, StringComparison.OrdinalIgnoreCase)) continue;
                        result.Index = userIndex;
                        var props = attr.Properties();
                        try
                        {
                            foreach (Com.InwOaProperty prop in props)
                            {
                                try { result.Props.Add(new KeyValuePair<string, object>(prop.UserName, prop.value)); }
                                finally { ReleaseCom(prop); }
                            }
                        }
                        finally { ReleaseCom(props); }
                        break;
                    }
                    finally { ReleaseCom(attr); }
                }
            }
            finally { ReleaseCom(attrs); }
            return result;
        }

        private static List<string> UserTabNames(Com.InwGUIPropertyNode2 node)
        {
            var names = new List<string>();
            var attrs = node.GUIAttributes();
            try
            {
                foreach (Com.InwGUIAttribute2 attr in attrs)
                {
                    try { if (attr.UserDefined) names.Add(attr.ClassUserName); }
                    finally { ReleaseCom(attr); }
                }
            }
            finally { ReleaseCom(attrs); }
            return names;
        }

        /// <summary>JSON value -> COM variant. Numbers stay numbers (so Navisworks can sort/search them), booleans stay booleans.</summary>
        private static object ToVariant(object v)
        {
            if (v == null) return null;
            if (v is bool || v is string) return v;
            if (v is int || v is long || v is decimal || v is double || v is float)
                return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        private static object ToJson(object v)
        {
            if (v == null || v is string || v is bool || v is double || v is int) return v;
            if (v is float || v is long || v is short || v is decimal) return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        // ================================================================== set_user_properties

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object SetUserProperties(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var tab = (p.Str("tab") ?? "MCP Review").Trim();
            if (tab.Length == 0) throw new RpcException("INVALID_PARAMS", "tab must not be empty.");
            bool removeTab = p.Bool("remove_tab", false);
            var mode = (p.Str("mode") ?? "merge").ToLowerInvariant();
            if (mode != "merge" && mode != "replace")
                throw new RpcException("INVALID_PARAMS", "mode must be 'merge' or 'replace'.");

            var raw = p.Raw("properties") as IDictionary<string, object>;
            if (!removeTab && (raw == null || raw.Count == 0))
                throw new RpcException("INVALID_PARAMS", "Give properties as {name: value} (value null removes that property), or remove_tab=true.");
            if (raw != null && raw.Count > 50)
                throw new RpcException("INVALID_PARAMS", "At most 50 properties per call.");
            if (raw != null)
                foreach (var kv in raw)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key)) throw new RpcException("INVALID_PARAMS", "Property names must not be empty.");
                    if (kv.Value is IDictionary<string, object> || (kv.Value is System.Collections.IEnumerable && !(kv.Value is string)))
                        throw new RpcException("INVALID_PARAMS", "Property '" + kv.Key + "' must be a string, number or boolean.");
                }

            var notFound = new List<string>();
            Dictionary<string, object> resolution;
            var targets = Nw.ResolveTargets(doc, index, p, notFound, p.Int("max_targets", DefaultMaxTargets, 1, 20000), out resolution);
            if (targets.Count == 0) throw new RpcException("NO_ITEMS", "No items resolved.", "Check the targets with find_items first.");

            bool dryRun = p.Bool("dry_run", false);
            var result = new Dictionary<string, object>
            {
                { "tab", tab }, { "mode", mode }, { "remove_tab", removeTab }, { "target_count", targets.Count },
                { "resolution", resolution }, { "dry_run", dryRun }
            };
            if (raw != null) result["properties"] = raw;
            if (removeTab && !dryRun && !p.Bool("confirm", false))
                throw new RpcException("CONFIRMATION_REQUIRED",
                    "Removing the '" + tab + "' tab from " + targets.Count + " items needs confirmation.",
                    "Show the user the dry run, then call again with confirm=true.");

            var state = ComBridge.State;
            int created = 0, updated = 0, removed = 0, unchanged = 0;
            var samples = new List<object>();
            foreach (var item in targets)
            {
                // COM wrappers are released per item: up to 20,000 items per call (audit M13).
                var path = ComBridge.ToInwOaPath(item);
                Com.InwGUIPropertyNode2 node = null;
                Com.InwOaPropertyVec vec = null;
                try
                {
                node = (Com.InwGUIPropertyNode2)state.GetGUIPropertyNode(path, true);
                var existing = ReadTab(node, tab);

                if (removeTab)
                {
                    if (existing.Index == 0) { unchanged++; continue; }
                    if (!dryRun) node.RemoveUserDefined(existing.Index);
                    removed++;
                    continue;
                }

                // Merge: keep existing order, overwrite/remove the named ones, append new ones.
                var merged = new List<KeyValuePair<string, object>>();
                if (mode == "merge")
                    foreach (var kv in existing.Props)
                    {
                        object nv;
                        var key = raw.Keys.FirstOrDefault(k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase));
                        if (key == null) merged.Add(kv);
                        else if (raw.TryGetValue(key, out nv) && nv != null) merged.Add(new KeyValuePair<string, object>(kv.Key, ToVariant(nv)));
                    }
                foreach (var kv in raw)
                {
                    if (kv.Value == null) continue;
                    if (merged.Any(m => string.Equals(m.Key, kv.Key, StringComparison.OrdinalIgnoreCase))) continue;
                    merged.Add(new KeyValuePair<string, object>(kv.Key, ToVariant(kv.Value)));
                }

                if (samples.Count < 5)
                    samples.Add(new Dictionary<string, object>
                    {
                        { "id", index.IdOf(item) }, { "name", Nw.Name(item) },
                        { "before", PropsToDict(existing.Props) },
                        { "after", PropsToDict(merged) }
                    });

                if (existing.Index == 0) created++; else updated++;
                if (dryRun) continue;

                if (merged.Count == 0)
                {
                    if (existing.Index != 0) node.RemoveUserDefined(existing.Index);
                    continue;
                }
                vec = (Com.InwOaPropertyVec)state.ObjectFactory(Com.nwEObjectType.eObjectType_nwOaPropertyVec, null, null);
                var vecProps = vec.Properties();
                try
                {
                    foreach (var kv in merged)
                    {
                        var prop = (Com.InwOaProperty)state.ObjectFactory(Com.nwEObjectType.eObjectType_nwOaProperty, null, null);
                        try
                        {
                            prop.name = InternalName("Mcp_", kv.Key);
                            prop.UserName = kv.Key;
                            prop.value = kv.Value;
                            vecProps.Add(prop);
                        }
                        finally { ReleaseCom(prop); }
                    }
                }
                finally { ReleaseCom(vecProps); }
                node.SetUserDefined(existing.Index, tab, InternalName("LcMcp_", tab), vec);
                }
                finally
                {
                    ReleaseCom(vec);
                    ReleaseCom(node);
                    ReleaseCom(path);
                }
            }

            result["tabs_created"] = created;
            result["tabs_updated"] = updated;
            result["tabs_removed"] = removed;
            result["unchanged"] = unchanged;
            result["samples"] = samples;
            if (!dryRun)
                result["note"] = "Saved with the document (NWF/NWD) when the user saves. Visible in the Properties panel as the '" + tab + "' tab.";
            return result;
        }

        // ================================================================== get_user_properties

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object GetUserProperties(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var tab = p.Str("tab");
            var notFound = new List<string>();
            Dictionary<string, object> resolution;
            var targets = Nw.ResolveTargets(doc, index, p, notFound, p.Int("max_targets", 500, 1, 5000), out resolution);
            var state = ComBridge.State;
            var items = new List<object>();
            foreach (var item in targets)
            {
                var path = ComBridge.ToInwOaPath(item);
                Com.InwGUIPropertyNode2 node = null;
                var tabs = new Dictionary<string, object>();
                try
                {
                    node = (Com.InwGUIPropertyNode2)state.GetGUIPropertyNode(path, true);
                    foreach (var name in UserTabNames(node))
                    {
                        if (tab != null && !string.Equals(name, tab, StringComparison.OrdinalIgnoreCase)) continue;
                        tabs[name] = PropsToDict(ReadTab(node, name).Props);
                    }
                }
                finally { ReleaseCom(node); ReleaseCom(path); }
                items.Add(new Dictionary<string, object> { { "id", index.IdOf(item) }, { "name", Nw.Name(item) }, { "user_tabs", tabs } });
            }
            return new Dictionary<string, object> { { "resolution", resolution }, { "items", items } };
        }

        // ================================================================== hyperlinks

        private static readonly HashSet<string> BlockedLinkExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".bat", ".cmd", ".com", ".ps1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".msi", ".scr", ".hta", ".lnk", ".pif", ".reg"
        };

        private static List<Dictionary<string, object>> ReadLinks(Com.InwOpState10 state, Com.InwOaPath path, bool includeModel)
        {
            var list = new List<Dictionary<string, object>>();
            Com.InwURLOverride ov = null;
            try { ov = state.GetOverrideURL(path, includeModel); } catch { }
            if (ov == null) return list;
            Com.InwURLColl urls = null;
            try
            {
                urls = ov.URLs();
                foreach (object o in urls)
                {
                    try
                    {
                        var u = o as Com.InwURL2;
                        if (u == null) continue;
                        list.Add(new Dictionary<string, object>
                        {
                            { "name", u.name }, { "url", u.URL }, { "category", u.CategoryUserName }
                        });
                    }
                    finally { ReleaseCom(o); }
                }
            }
            finally { ReleaseCom(urls); ReleaseCom(ov); }
            return list;
        }

        /// <summary>Hyperlinks open with one click in Navisworks, so only web pages and existing non-executable local
        /// files/folders are allowed - no other URI schemes (javascript:, file:// to shares, custom protocol handlers). Audit H4.</summary>
        private static void CheckLinkTarget(string url)
        {
            Uri u;
            if (Uri.TryCreate(url, UriKind.Absolute, out u))
            {
                if (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) return;
                if (u.IsFile && !u.IsUnc)
                {
                    var ext = System.IO.Path.GetExtension(u.LocalPath);
                    if (!string.IsNullOrEmpty(ext) && BlockedLinkExts.Contains(ext))
                        throw new RpcException("INVALID_PARAMS", "Executable/script file hyperlinks (" + ext + ") are not allowed.",
                            "Link to a document (PDF, image, spreadsheet, web page) instead.");
                    if (System.IO.File.Exists(u.LocalPath) || System.IO.Directory.Exists(u.LocalPath)) return;
                }
            }
            throw new RpcException("INVALID_PARAMS", "Hyperlinks must be http(s) web addresses or existing local files/folders.",
                "Use kind='label' for other text.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object AttachLink(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            bool remove = p.Bool("remove_all", false);
            var url = p.Str("url");
            var name = p.Str("name");
            var kind = (p.Str("kind") ?? "hyperlink").ToLowerInvariant();
            if (!remove)
            {
                if (string.IsNullOrWhiteSpace(url)) throw new RpcException("INVALID_PARAMS", "url is required (or remove_all=true).");
                if (kind != "hyperlink" && kind != "label") throw new RpcException("INVALID_PARAMS", "kind must be 'hyperlink' or 'label'.");
                if (string.IsNullOrWhiteSpace(name)) name = url;
                if (kind == "hyperlink") CheckLinkTarget(url);
            }

            var notFound = new List<string>();
            Dictionary<string, object> resolution;
            var targets = Nw.ResolveTargets(doc, index, p, notFound, p.Int("max_targets", 500, 1, 5000), out resolution);
            if (targets.Count == 0) throw new RpcException("NO_ITEMS", "No items resolved.");
            bool dryRun = p.Bool("dry_run", false);
            var result = new Dictionary<string, object>
            {
                { "target_count", targets.Count }, { "resolution", resolution }, { "dry_run", dryRun },
                { "url", url }, { "name", name }, { "kind", kind }, { "remove_all", remove }
            };
            if (remove && !dryRun && !p.Bool("confirm", false))
                throw new RpcException("CONFIRMATION_REQUIRED",
                    "Removing all added links from " + targets.Count + " items needs confirmation.",
                    "Links that came from the source model are not affected. Call again with confirm=true.");
            if (dryRun) return result;

            var state = ComBridge.State;
            int added = 0, skipped = 0;
            foreach (var item in targets)
            {
                var col = Nw.ToCollection(new[] { item });
                Com.InwOpSelection sel = null;
                Com.InwOaPath path = null;
                Com.InwURLOverride existing = null;
                Com.InwURLOverride ov = null;
                Com.InwURLColl ovUrls = null;
                Com.InwURL2 link = null;
                try
                {
                    sel = ComBridge.ToInwOpSelection(col);
                    if (remove)
                    {
                        state.OverrideURLReset(sel);
                        added++;
                        continue;
                    }
                    path = ComBridge.ToInwOaPath(item);
                    try { existing = state.GetOverrideURL(path, false); } catch { }

                    ov = (Com.InwURLOverride)state.ObjectFactory(Com.nwEObjectType.eObjectType_nwURLOverride, null, null);
                    ovUrls = ov.URLs();
                    bool duplicate = false;
                    if (existing != null)
                    {
                        var exUrls = existing.URLs();
                        try
                        {
                            foreach (object o in exUrls)
                            {
                                object copied = null;
                                try
                                {
                                    var u = o as Com.InwURL2;
                                    if (u == null) continue;
                                    if (string.Equals(u.URL, url, StringComparison.OrdinalIgnoreCase)) duplicate = true;
                                    copied = u.Copy();
                                    ovUrls.Add(copied);
                                }
                                finally { ReleaseCom(copied); ReleaseCom(o); }
                            }
                        }
                        finally { ReleaseCom(exUrls); }
                    }
                    if (duplicate) { skipped++; continue; }

                    link = (Com.InwURL2)state.ObjectFactory(Com.nwEObjectType.eObjectType_nwURL, null, null);
                    link.name = name;
                    link.URL = url;
                    if (kind == "label") link.SetCategory("Label", "LcOaURLCategoryTag");
                    else link.SetCategory("Hyperlink", "LcOaURLCategoryHyperlink");
                    ovUrls.Add(link);
                    state.SetOverrideURL(sel, ov);
                    added++;
                }
                finally
                {
                    ReleaseCom(link); ReleaseCom(ovUrls); ReleaseCom(ov);
                    ReleaseCom(existing); ReleaseCom(path); ReleaseCom(sel);
                }
            }
            result[remove ? "items_cleared" : "links_added"] = added;
            result["already_linked"] = skipped;
            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ListLinks(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var notFound = new List<string>();
            Dictionary<string, object> resolution;
            var targets = Nw.ResolveTargets(doc, index, p, notFound, p.Int("max_targets", 500, 1, 5000), out resolution);
            var state = ComBridge.State;
            bool includeModel = p.Bool("include_model_links", true);
            var items = new List<object>();
            foreach (var item in targets)
            {
                var path = ComBridge.ToInwOaPath(item);
                List<Dictionary<string, object>> links;
                try { links = ReadLinks(state, path, includeModel); }
                finally { ReleaseCom(path); }
                if (links.Count == 0 && p.Bool("only_with_links", true)) continue;
                items.Add(new Dictionary<string, object> { { "id", index.IdOf(item) }, { "name", Nw.Name(item) }, { "links", links } });
            }
            return new Dictionary<string, object> { { "resolution", resolution }, { "items", items } };
        }
    }
}
