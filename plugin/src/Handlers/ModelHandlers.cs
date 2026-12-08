using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Navisworks.Api;

namespace NavisworksMcp.Handlers
{
    internal static class ModelHandlers
    {
        // ------------------------------------------------------------------ get_model_hierarchy

        public static object GetModelHierarchy(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            int maxDepth = p.Int("max_depth", 2, 0, 12);
            int maxItems = p.Int("max_items", 200, 1, 2000);
            int maxChildren = p.Int("max_children_per_node", 50, 1, 1000);
            var rootId = p.Str("root_item_id");

            var state = new WalkState { Budget = maxItems, MaxDepth = maxDepth, MaxChildren = maxChildren };
            var nodes = new List<object>();

            if (rootId != null)
            {
                var root = index.Resolve(rootId);
                nodes.Add(Walk(root, rootId.Trim(), 0, state));
            }
            else
            {
                for (int i = 0; i < doc.Models.Count && state.Budget > 0; i++)
                    nodes.Add(Walk(doc.Models[i].RootItem, "m" + i, 0, state));
                if (doc.Models.Count > nodes.Count) state.Truncated = true;
            }

            var result = new Dictionary<string, object>
            {
                { "root_item_id", rootId },
                { "max_depth", maxDepth },
                { "items_returned", maxItems - state.Budget },
                { "truncated", state.Truncated },
                { "nodes", nodes }
            };
            if (state.Truncated)
                result["hint"] = "Output was capped. Drill down by calling again with root_item_id set to a node id, or raise max_items / max_children_per_node.";
            return result;
        }

        private sealed class WalkState
        {
            public int Budget;
            public int MaxDepth;
            public int MaxChildren;
            public bool Truncated;
        }

        private static Dictionary<string, object> Walk(ModelItem item, string id, int depth, WalkState st)
        {
            st.Budget--;
            var node = new Dictionary<string, object>
            {
                { "id", id },
                { "name", Nw.Name(item) },
                { "class", item.ClassDisplayName },
                { "guid", Nw.GuidOrNull(item) },
                { "has_geometry", item.HasGeometry },
                { "hidden", item.IsHidden }
            };

            int childCount = 0;
            var children = new List<object>();
            bool expand = depth < st.MaxDepth;
            foreach (ModelItem child in item.Children)
            {
                if (expand && children.Count < st.MaxChildren && st.Budget > 0)
                    children.Add(Walk(child, id + "/" + childCount, depth + 1, st));
                childCount++;
            }
            node["child_count"] = childCount;
            if (expand)
            {
                node["children"] = children;
                if (children.Count < childCount)
                {
                    node["children_truncated"] = true;
                    st.Truncated = true;
                }
            }
            return node;
        }

        // ------------------------------------------------------------------ find_items_by_property

        public static object FindItemsByProperty(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var filter = Nw.Filter.From(p, Nw.FindOperators);
            var scope = Nw.ResolveScope(index, p.Str("scope_item_id"));
            bool geometryOnly = p.Bool("geometry_only", false);
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 50, 1, 500);
            bool includePaths = p.Bool("include_paths", true);

            var matches = Nw.Find(doc, filter, scope, geometryOnly, p.Bool("prune_below_match", true));

            var items = new List<object>();
            for (int i = offset; i < matches.Count && items.Count < limit; i++)
            {
                var s = Nw.Summary(matches[i], index, includePaths);
                if (filter.Property != null)
                {
                    var prop = Nw.FindProperty(matches[i], filter.Category, filter.Property, filter.InternalNames);
                    if (prop != null) s["value"] = Nw.Truncate(Nw.Display(prop.Value), 300);
                }
                items.Add(s);
            }

            var result = Nw.Page(matches.Count, offset, limit);
            result["filter"] = filter.Describe();
            result["scope_item_id"] = p.Str("scope_item_id");
            result["geometry_only"] = geometryOnly;
            result["items"] = items;
            if (matches.Count == 0)
                result["hint"] = "No matches. Check exact category/property names with get_selected_items_properties on a sample item (names are as shown in the Properties panel).";
            return result;
        }

        // ------------------------------------------------------------------ find_items (AND / OR)

        public static object FindItems(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var groups = Nw.ParseGroups(p, Nw.FindOperators);
            if (groups.Count == 0)
                throw new RpcException("INVALID_PARAMS", "Give conditions (AND) or condition_groups (OR of AND-groups).");
            var scope = Nw.ResolveScope(index, p.Str("scope_item_id"));
            bool geometryOnly = p.Bool("geometry_only", false);
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 50, 1, 500);
            bool includePaths = p.Bool("include_paths", true);
            var show = p.ObjList("return_properties").Take(10)
                .Select(x => new[] { x.RequireStr("category"), x.RequireStr("property"), x.Str("match_by", "display_name") ?? "" }).ToList();

            var matches = Nw.FindGroups(doc, index, groups, scope, geometryOnly, p.Bool("prune_below_match", true));
            var items = new List<object>();
            for (int i = offset; i < matches.Count && items.Count < limit; i++)
            {
                var s = Nw.Summary(matches[i], index, includePaths);
                if (show.Count > 0)
                {
                    var values = new Dictionary<string, object>();
                    foreach (var cp in show)
                    {
                        var prop = Nw.FindProperty(matches[i], cp[0], cp[1], cp[2] == "internal_name");
                        values[cp[0] + " > " + cp[1]] = prop != null ? Nw.Truncate(Nw.Display(prop.Value), 300) : null;
                    }
                    s["properties"] = values;
                }
                items.Add(s);
            }
            var result = Nw.Page(matches.Count, offset, limit);
            result["condition_groups"] = Nw.DescribeGroups(groups);
            result["logic"] = groups.Count > 1 ? "OR between groups, AND inside each group" : "AND";
            result["items"] = items;
            return result;
        }

        // ------------------------------------------------------------------ properties

        public static object GetSelectedItemsProperties(Params p)
        {
            var doc = Nw.RequireDocument();
            var selected = doc.CurrentSelection.SelectedItems;
            var items = new List<ModelItem>();
            foreach (ModelItem it in selected) items.Add(it);
            var result = DumpProperties(doc, items, p);
            result["total_selected"] = items.Count;
            if (items.Count == 0)
                result["hint"] = "Nothing is selected. Select items in Navisworks or call select_items first.";
            return result;
        }

        /// <summary>Same output as get_selected_items_properties, but for explicit item ids (e.g. clash Item 1 / Item 2).</summary>
        public static object GetItemProperties(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var ids = p.StrList("item_ids");
            if (ids.Count == 0) throw new RpcException("INVALID_PARAMS", "item_ids is required.");
            var items = ids.Select(index.Resolve).ToList();
            return DumpProperties(doc, items, p, index);
        }

        private static Dictionary<string, object> DumpProperties(Document doc, List<ModelItem> items, Params p, ItemIndex index = null)
        {
            index = index ?? new ItemIndex(doc);
            int maxItems = p.Int("max_items", 10, 1, 100);
            int maxProps = p.Int("max_properties_per_item", 300, 1, 5000);
            int maxValueChars = p.Int("max_value_chars", 500, 20, 20000);
            bool includeInternal = p.Bool("include_internal_names", false);
            var categoryFilter = new HashSet<string>(p.StrList("categories"), StringComparer.OrdinalIgnoreCase);

            var output = new List<object>();
            foreach (var item in items.Take(maxItems))
            {
                var summary = Nw.Summary(item, index, true);
                var cats = new List<object>();
                int propCount = 0;
                bool propsTruncated = false;

                foreach (PropertyCategory cat in item.PropertyCategories)
                {
                    if (categoryFilter.Count > 0 && !categoryFilter.Contains(cat.DisplayName ?? "") && !categoryFilter.Contains(cat.Name ?? ""))
                        continue;

                    var props = new List<object>();
                    foreach (DataProperty prop in cat.Properties)
                    {
                        if (propCount >= maxProps) { propsTruncated = true; break; }
                        var pd = new Dictionary<string, object>
                        {
                            { "name", prop.DisplayName },
                            { "value", Nw.Truncate(Nw.Display(prop.Value), maxValueChars) },
                            { "type", prop.Value != null ? prop.Value.DataType.ToString() : null }
                        };
                        if (includeInternal) pd["internal_name"] = prop.Name;
                        props.Add(pd);
                        propCount++;
                    }

                    var cd = new Dictionary<string, object> { { "category", cat.DisplayName }, { "properties", props } };
                    if (includeInternal) cd["internal_name"] = cat.Name;
                    cats.Add(cd);
                    if (propsTruncated) break;
                }

                summary["categories"] = cats;
                summary["property_count"] = propCount;
                if (propsTruncated) summary["properties_truncated"] = true;
                output.Add(summary);
            }

            return new Dictionary<string, object>
            {
                { "returned", output.Count },
                { "items_truncated", items.Count > maxItems },
                { "items", output }
            };
        }
    }
}
