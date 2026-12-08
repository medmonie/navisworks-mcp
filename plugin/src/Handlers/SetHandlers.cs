using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Navisworks.Api;

namespace NavisworksMcp.Handlers
{
    internal static class SetHandlers
    {
        // ------------------------------------------------------------------ list_selection_sets

        public static object ListSelectionSets(Params p)
        {
            var doc = Nw.RequireDocument();
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 200, 1, 1000);
            bool includeCounts = p.Bool("include_counts", false);

            var all = ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets));
            var page = all.Skip(offset).Take(limit).ToList();
            var items = new List<object>();

            foreach (var e in page)
            {
                var d = new Dictionary<string, object>
                {
                    { "name", e.Item.DisplayName },
                    { "path", e.Path },
                    { "guid", e.Item.Guid.ToString() },
                    { "depth", e.Depth }
                };
                var set = e.Item as SelectionSet;
                if (set != null)
                {
                    d["kind"] = set.HasSearch ? "search_set" : "selection_set";
                    if (set.HasExplicitModelItems) d["explicit_item_count"] = set.ExplicitModelItems.Count;
                    if (includeCounts)
                    {
                        try
                        {
                            d["item_count"] = set.GetSelectedItems(doc).Count;
                        }
                        catch (Exception ex)
                        {
                            d["item_count_error"] = ex.Message;
                        }
                    }
                }
                else
                {
                    d["kind"] = e.Item.IsGroup ? "folder" : e.Item.GetType().Name;
                }
                items.Add(d);
            }

            var result = Nw.Page(all.Count, offset, limit);
            result["items"] = items;
            return result;
        }

        // ------------------------------------------------------------------ helpers

        internal static ViewpointHandlers.SavedEntry FindSet(Document doc, Params p, bool setsOnly)
        {
            var entries = ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets))
                .Where(e => !setsOnly || e.Item is SelectionSet).ToList();
            return ViewpointHandlers.FindOne(entries, p, setsOnly ? "set" : "set or folder");
        }

        private static GroupItem PrepareTarget(Document doc, Params p, string name)
        {
            var folderPath = p.Str("folder");
            GroupItem parent = folderPath != null ? SavedItemOps.EnsureFolder(doc.SelectionSets, folderPath, p.Bool("create_folder", true)) : null;
            var siblings = parent == null ? SavedItemOps.Top(doc.SelectionSets) : parent.Children;
            foreach (SavedItem s in siblings)
                if (string.Equals(s.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                    throw new RpcException("ALREADY_EXISTS", "A set named '" + name + "' already exists in that folder.",
                        "Choose another name; existing sets are never overwritten by this tool.");
            return parent;
        }

        private static Dictionary<string, object> Created(Document doc, string folderPath, string name)
        {
            var path = NamePath.Join(folderPath == null ? null : NamePath.Normalize(folderPath), name);
            var created = ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets))
                .FirstOrDefault(e => e.Item is SelectionSet && NamePath.Same(e.Path, path));
            return new Dictionary<string, object>
            {
                { "created", true }, { "path", created != null ? created.Path : path },
                { "guid", created != null ? created.Item.Guid.ToString() : null }
            };
        }

        // ------------------------------------------------------------------ create_search_set (AND / OR)

        public static object CreateSearchSet(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var name = p.RequireStr("name");
            var folderPath = p.Str("folder");
            bool dryRun = p.Bool("dry_run", false);

            var groups = Nw.ParseGroups(p, Nw.SearchSetOperators);
            if (groups.Count == 0)
                throw new RpcException("INVALID_PARAMS", "Give conditions (AND) or condition_groups (OR of AND-groups).");
            var scope = Nw.ResolveScope(index, p.Str("scope_item_id"));

            var search = Nw.NativeSearch(groups, scope, p.Bool("prune_below_match", true));
            int matchCount = search.FindAll(doc, false).Count;
            var result = new Dictionary<string, object>
            {
                { "name", name }, { "folder", folderPath },
                { "condition_groups", Nw.DescribeGroups(groups) },
                { "match_count", matchCount }, { "dry_run", dryRun }
            };
            if (matchCount == 0)
                result["warning"] = "The search currently matches 0 items. Native search-set equality is type-sensitive " +
                                    "(numeric/length properties may not equal a text value); prefer 'contains' for those.";
            if (dryRun) return result;

            var parent = PrepareTarget(doc, p, name);
            var set = new SelectionSet(search) { DisplayName = name };
            SavedItemOps.Insert(doc.SelectionSets, parent, set);
            foreach (var kv in Created(doc, folderPath, name)) result[kv.Key] = kv.Value;
            return result;
        }

        // ------------------------------------------------------------------ create_selection_set (static items)

        public static object CreateSelectionSet(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var name = p.RequireStr("name");
            var notFound = new List<string>();
            Dictionary<string, object> resolution;
            var targets = Nw.ResolveTargets(doc, index, p, notFound, p.Int("max_targets", 200000, 1, 5000000), out resolution);
            var result = new Dictionary<string, object>
            {
                { "name", name }, { "folder", p.Str("folder") }, { "item_count", targets.Count },
                { "resolution", resolution }, { "dry_run", p.Bool("dry_run", false) }
            };
            if (targets.Count == 0) throw new RpcException("NO_ITEMS", "No items resolved; nothing to save.", "Check the targets with find_items first.");
            if (p.Bool("dry_run", false)) return result;

            var parent = PrepareTarget(doc, p, name);
            var col = Nw.ToCollection(targets);
            var set = new SelectionSet(col) { DisplayName = name };
            SavedItemOps.Insert(doc.SelectionSets, parent, set);
            foreach (var kv in Created(doc, p.Str("folder"), name)) result[kv.Key] = kv.Value;
            return result;
        }

        // ------------------------------------------------------------------ rename / move / delete

        public static object RenameSet(Params p)
        {
            var doc = Nw.RequireDocument();
            var e = FindSet(doc, p, false);
            var newName = p.RequireStr("new_name");
            var siblings = e.Parent == null ? SavedItemOps.Top(doc.SelectionSets) : e.Parent.Children;
            foreach (SavedItem s in siblings)
                if (s != e.Item && s.Guid != e.Item.Guid && string.Equals(s.DisplayName, newName, StringComparison.OrdinalIgnoreCase))
                    throw new RpcException("ALREADY_EXISTS", "'" + newName + "' already exists in that folder.");
            var old = e.Path;
            SavedItemOps.Rename(doc.SelectionSets, e.Item, newName);
            return new Dictionary<string, object> { { "renamed", old }, { "new_name", newName } };
        }

        public static object MoveSet(Params p)
        {
            var doc = Nw.RequireDocument();
            var e = FindSet(doc, p, false);
            var target = p.Str("target_folder");
            // Validate self/descendant containment BEFORE EnsureFolder so a rejected move never creates folders.
            if (target != null && e.Item.IsGroup)
            {
                var normTarget = NamePath.Normalize(target);
                if (NamePath.IsAtOrUnder(normTarget, e.Path))
                    throw new RpcException("INVALID_PARAMS", "A folder cannot be moved into itself.");
            }
            GroupItem newParent = target == null ? null : SavedItemOps.EnsureFolder(doc.SelectionSets, target, p.Bool("create_folder", true));
            // EnsureFolder may have modified the tree; re-resolve the source entry so its index and reference are live.
            var movedGuid = e.Item.Guid;
            var movedPath = e.Path;
            var live = ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets))
                .FirstOrDefault(x => (movedGuid != Guid.Empty && x.Item.Guid == movedGuid) || NamePath.Same(x.Path, movedPath));
            if (live == null)
                throw new RpcException("STALE_OBJECT", "The set '" + movedPath + "' could not be found after preparing the target folder.");
            if (newParent != null && live.Item.IsGroup)
            {
                // also on the resolved folder: the text check above cannot see every way a folder can be named
                var resolved = ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets))
                    .FirstOrDefault(x => ReferenceEquals(x.Item, newParent) || x.Item.Guid == newParent.Guid);
                if (resolved != null && (resolved.Path.Equals(live.Path, StringComparison.OrdinalIgnoreCase) ||
                                         resolved.Path.StartsWith(live.Path + "/", StringComparison.OrdinalIgnoreCase)))
                    throw new RpcException("INVALID_PARAMS", "A folder cannot be moved into itself.");
            }
            SavedItemOps.Move(doc.SelectionSets, live, newParent);
            return new Dictionary<string, object> { { "moved", movedPath }, { "to_folder", target ?? "(top level)" } };
        }

        public static object DeleteSet(Params p)
        {
            var doc = Nw.RequireDocument();
            var e = FindSet(doc, p, false);
            int contained = 0;
            var g = e.Item as GroupItem;
            if (g != null && !(e.Item is SelectionSet))
                contained = ViewpointHandlers.Flatten(g.Children).Count;
            if (!p.Bool("confirm", false))
                throw new RpcException("CONFIRMATION_REQUIRED",
                    "Deleting '" + e.Path + "'" + (contained > 0 ? " and the " + contained + " items inside it" : "") + " needs confirmation.",
                    "Ask the user to confirm, then call again with confirm=true. Ctrl+Z in Navisworks can undo it.");
            SavedItemOps.Remove(doc.SelectionSets, e);
            return new Dictionary<string, object> { { "deleted", e.Path }, { "contained_items_deleted", contained } };
        }
    }
}
