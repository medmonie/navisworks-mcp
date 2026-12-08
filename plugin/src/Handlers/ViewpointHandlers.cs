using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Navisworks.Api;

namespace NavisworksMcp.Handlers
{
    internal static class ViewpointHandlers
    {
        internal sealed class SavedEntry
        {
            public SavedItem Item;
            public string Path;
            public int Depth;
            public GroupItem Parent; // null = top level
            public int Index;        // position inside Parent (or the top level)
        }

        /// <summary>Depth-first flatten of a saved-item tree (viewpoints or selection sets) with "Folder/Sub/Name" paths.</summary>
        internal static List<SavedEntry> Flatten(SavedItemCollection items)
        {
            var list = new List<SavedEntry>();
            Walk(items, null, null, 0, list);
            return list;
        }

        private static void Walk(SavedItemCollection items, GroupItem parent, string parentPath, int depth, List<SavedEntry> list)
        {
            int index = 0;
            foreach (SavedItem it in items)
            {
                var name = string.IsNullOrEmpty(it.DisplayName) ? "(unnamed)" : it.DisplayName;
                var path = NamePath.Join(parentPath, name);
                list.Add(new SavedEntry { Item = it, Path = path, Depth = depth, Parent = parent, Index = index });
                var group = it as GroupItem;
                if (group != null && it.IsGroup && !IsLeafGroup(it)) Walk(group.Children, group, path, depth + 1, list);
                index++;
            }
        }

        /// <summary>Groups whose children are not saved items a user manages (clash tests, viewpoint animations).</summary>
        private static bool IsLeafGroup(SavedItem it)
        {
            var t = it.GetType().Name;
            return t.IndexOf("ClashTest", StringComparison.Ordinal) >= 0;
        }

        internal static string Kind(SavedItem it)
        {
            if (it is SavedViewpoint) return "viewpoint";
            if (it is FolderItem) return "folder";
            var t = it.GetType().Name;
            if (t.IndexOf("Animation", StringComparison.OrdinalIgnoreCase) >= 0) return "animation";
            return it.IsGroup ? "group" : t;
        }

        public static object ListSavedViewpoints(Params p)
        {
            var doc = Nw.RequireDocument();
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 200, 1, 1000);
            var folder = p.Str("folder");
            bool viewpointsOnly = p.Bool("viewpoints_only", false);

            var all = Flatten(doc.SavedViewpoints.Value);
            IEnumerable<SavedEntry> q = all;
            if (folder != null)
            {
                q = q.Where(e => NamePath.IsAtOrUnder(e.Path, folder) && !NamePath.Same(e.Path, folder));
            }
            if (viewpointsOnly) q = q.Where(e => e.Item is SavedViewpoint);
            var filtered = q.ToList();

            string current = null;
            try
            {
                var cur = doc.SavedViewpoints.CurrentSavedViewpoint;
                if (cur != null) current = cur.Guid.ToString();
            }
            catch { }

            var items = filtered.Skip(offset).Take(limit).Select(e => (object)new Dictionary<string, object>
            {
                { "name", e.Item.DisplayName },
                { "path", e.Path },
                { "guid", e.Item.Guid.ToString() },
                { "kind", Kind(e.Item) },
                { "depth", e.Depth },
                { "is_current", current != null && e.Item.Guid.ToString() == current }
            }).ToList();

            var result = Nw.Page(filtered.Count, offset, limit);
            result["viewpoint_count"] = all.Count(e => e.Item is SavedViewpoint);
            result["current_viewpoint_guid"] = current;
            result["items"] = items;
            return result;
        }

        public static object ActivateSavedViewpoint(Params p)
        {
            var doc = Nw.RequireDocument();
            var entries = Flatten(doc.SavedViewpoints.Value).Where(e => e.Item is SavedViewpoint).ToList();
            var match = FindOne(entries, p, "viewpoint");
            var sv = (SavedViewpoint)match.Item;

            // Setting CurrentSavedViewpoint applies camera plus any hide/required/override states saved with it.
            doc.SavedViewpoints.CurrentSavedViewpoint = sv;

            return new Dictionary<string, object>
            {
                { "activated", match.Path },
                { "guid", sv.Guid.ToString() }
            };
        }

        /// <summary>
        /// One set from a single reference: path (either escaping form), then GUID, then a unique name. A name shared by
        /// several sets returns null with the candidates in 'ambiguous' (cleanup: one lookup instead of three copies).
        /// </summary>
        internal static SavedEntry FindSet(List<SavedEntry> entries, string reference, out List<SavedEntry> ambiguous)
        {
            ambiguous = null;
            var hit = entries.FirstOrDefault(e => NamePath.Same(e.Path, reference))
                      ?? entries.FirstOrDefault(e => string.Equals(e.Item.Guid.ToString(), reference, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
            var byName = entries.Where(e => string.Equals(e.Item.DisplayName, reference, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count > 1) { ambiguous = byName; return null; }
            return byName.FirstOrDefault();
        }

        /// <summary>Find exactly one saved item by guid, full path or name (name must be unambiguous).</summary>
        internal static SavedEntry FindOne(List<SavedEntry> entries, Params p, string what)
        {
            var guid = p.Str("guid");
            var path = p.Str("path");
            var name = p.Str("name");

            if (guid != null)
            {
                var e = entries.FirstOrDefault(x => string.Equals(x.Item.Guid.ToString(), guid, StringComparison.OrdinalIgnoreCase));
                if (e == null) throw new RpcException("NOT_FOUND", "No " + what + " with guid " + guid + ".", "List them first.");
                return e;
            }
            if (path != null)
            {
                var e = entries.FirstOrDefault(x => NamePath.Same(x.Path, path));
                if (e == null) throw new RpcException("NOT_FOUND", "No " + what + " at path '" + path + "'.", "Paths look like 'Folder/Sub/Name'; a '/' inside a name is written '\\/'.");
                return e;
            }
            if (name != null)
            {
                var hits = entries.Where(x => string.Equals(x.Item.DisplayName, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count == 0) throw new RpcException("NOT_FOUND", "No " + what + " named '" + name + "'.", "List them first.");
                if (hits.Count > 1)
                    throw new RpcException("AMBIGUOUS", hits.Count + " " + what + "s are named '" + name + "'.",
                        "Use guid or path instead: " + string.Join(" | ", hits.Take(10).Select(h => h.Path)));
                return hits[0];
            }
            throw new RpcException("INVALID_PARAMS", "Pass guid, path or name.");
        }
    }
}
