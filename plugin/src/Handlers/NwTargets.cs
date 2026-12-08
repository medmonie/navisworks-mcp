using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.Navisworks.Api;
using NwApp = Autodesk.Navisworks.Api.Application;

namespace NavisworksMcp.Handlers
{
    /// <summary>Target resolution (item ids, GUIDs, filters, current selection) and geometry helpers.</summary>
    internal static partial class Nw
    {
        // ---------------------------------------------------------------- target resolution

        /// <summary>
        /// Resolves a target set from any combination of item_ids, instance_guids, filter and use_current_selection.
        /// </summary>
        public static List<ModelItem> ResolveTargets(Document doc, ItemIndex index, Params p, List<string> notFound,
            int maxTargets, out Dictionary<string, object> resolution)
        {
            var result = new List<ModelItem>();
            var seen = new HashSet<string>();
            resolution = new Dictionary<string, object>();

            Action<ModelItem> add = item =>
            {
                var key = index.IdOf(item);
                if (seen.Add(key)) result.Add(item);
            };

            var ids = p.StrList("item_ids");
            foreach (var id in ids)
            {
                var item = index.TryResolve(id);
                if (item == null) notFound.Add(id); else add(item);
            }

            var guids = p.StrList("instance_guids");
            if (guids.Count > 0)
            {
                var found = FindByGuids(doc, guids, notFound);
                foreach (var item in found) add(item);
            }

            var groups = ParseGroups(p, FindOperators);
            if (groups.Count > 0)
            {
                var gm = FindGroups(doc, index, groups, ResolveScope(index, p.Str("scope_item_id")), p.Bool("geometry_only", false), p.Bool("prune_below_match", true));
                resolution["condition_group_matches"] = gm.Count;
                foreach (var item in gm) add(item);
            }

            var filterParams = p.Obj("filter");
            if (filterParams != null)
            {
                var f = Filter.From(filterParams, FindOperators);
                var scope = ResolveScope(index, filterParams.Str("scope_item_id"));
                var matches = Find(doc, f, scope, filterParams.Bool("geometry_only", false), filterParams.Bool("prune_below_match", true));
                resolution["filter_matches"] = matches.Count;
                foreach (var item in matches) add(item);
            }

            if (p.Bool("use_current_selection", false))
            {
                foreach (ModelItem item in doc.CurrentSelection.SelectedItems) add(item);
            }

            if (ids.Count == 0 && guids.Count == 0 && filterParams == null && groups.Count == 0 && !p.Bool("use_current_selection", false))
                throw new RpcException("INVALID_PARAMS", "No targets given.",
                    "Pass item_ids, instance_guids, filter, condition_groups or use_current_selection=true.");

            if (result.Count > maxTargets)
                throw new RpcException("TOO_MANY_TARGETS",
                    "Resolved " + result.Count + " items; the limit for this call is " + maxTargets + ".",
                    "Narrow the filter (e.g. add scope_item_id or geometry_only) or raise max_targets.");

            resolution["resolved"] = result.Count;
            resolution["not_found"] = notFound.Take(50).ToList();
            resolution["not_found_count"] = notFound.Count;
            return result;
        }

        public static ModelItem ResolveScope(ItemIndex index, string scopeId)
        {
            if (string.IsNullOrEmpty(scopeId)) return null;
            var scope = index.TryResolve(scopeId);
            if (scope == null)
                throw new RpcException("ITEM_NOT_FOUND", "scope_item_id '" + scopeId + "' does not exist.",
                    "Get valid ids from get_model_hierarchy.");
            return scope;
        }

        // InstanceGuid -> items, built once per id generation (audit M12): a model change rebuilds it.
        private static string _guidMapGeneration;
        private static Dictionary<Guid, List<ModelItem>> _guidMap;

        public static void ClearCaches()
        {
            _guidMap = null;
            _guidMapGeneration = null;
        }

        private static Dictionary<Guid, List<ModelItem>> GuidMap(Document doc)
        {
            var gen = IdGeneration.Current();
            if (_guidMap != null && _guidMapGeneration == gen) return _guidMap;
            var map = new Dictionary<Guid, List<ModelItem>>();
            foreach (Model model in doc.Models)
                foreach (ModelItem item in model.RootItem.DescendantsAndSelf)
                {
                    var g = item.InstanceGuid;
                    if (g == Guid.Empty) continue;
                    List<ModelItem> l;
                    if (!map.TryGetValue(g, out l)) { l = new List<ModelItem>(1); map[g] = l; }
                    l.Add(item);
                }
            _guidMap = map;
            _guidMapGeneration = gen;
            return map;
        }

        /// <summary>Items by InstanceGuid. One InstanceGuid can map to several instances; all are returned.</summary>
        public static List<ModelItem> FindByGuids(Document doc, List<string> guidStrings, List<string> notFound)
        {
            var wanted = new Dictionary<Guid, string>();
            foreach (var g in guidStrings)
            {
                Guid parsed;
                if (Guid.TryParse(g, out parsed) && parsed != Guid.Empty) wanted[parsed] = g;
                else notFound.Add(g);
            }
            var result = new List<ModelItem>();
            if (wanted.Count == 0) return result;

            var map = GuidMap(doc);
            foreach (var g in wanted.Keys)
            {
                List<ModelItem> hits;
                if (map.TryGetValue(g, out hits)) result.AddRange(hits);   // one InstanceGuid can map to several instances
            }
            var foundGuids = new HashSet<Guid>(result.Select(i => i.InstanceGuid));
            foreach (var kv in wanted)
                if (!foundGuids.Contains(kv.Key)) notFound.Add(kv.Value);
            return result;
        }

        // ---------------------------------------------------------------- geometry helpers

        public static BoundingBox3D BoxOf(ModelItem item)
        {
            try
            {
                var b = item.BoundingBox();
                return IsValid(b) ? b : null;
            }
            catch
            {
                return null;
            }
        }

        public static BoundingBox3D BoxOf(IEnumerable<ModelItem> items)
        {
            double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue;
            double x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
            bool any = false;
            foreach (var it in items)
            {
                var b = BoxOf(it);
                if (b == null) continue;
                any = true;
                x0 = Math.Min(x0, b.Min.X); y0 = Math.Min(y0, b.Min.Y); z0 = Math.Min(z0, b.Min.Z);
                x1 = Math.Max(x1, b.Max.X); y1 = Math.Max(y1, b.Max.Y); z1 = Math.Max(z1, b.Max.Z);
            }
            return any ? new BoundingBox3D(new Point3D(x0, y0, z0), new Point3D(x1, y1, z1)) : null;
        }

        private static bool IsFinite(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        public static bool IsValid(BoundingBox3D b)
        {
            return b != null && b.Min != null && b.Max != null &&
                   IsFinite(b.Min.X) && IsFinite(b.Min.Y) && IsFinite(b.Min.Z) &&
                   IsFinite(b.Max.X) && IsFinite(b.Max.Y) && IsFinite(b.Max.Z) &&
                   b.Min.X <= b.Max.X && b.Min.Y <= b.Max.Y && b.Min.Z <= b.Max.Z;
        }

        /// <summary>Grows a box by a percentage of its largest side (min growth = minPad, in document units).</summary>
        public static BoundingBox3D Pad(BoundingBox3D b, double percent, double minPad = 0)
        {
            var size = Math.Max(b.Max.X - b.Min.X, Math.Max(b.Max.Y - b.Min.Y, b.Max.Z - b.Min.Z));
            var d = Math.Max(size * percent / 100.0, minPad);
            return new BoundingBox3D(new Point3D(b.Min.X - d, b.Min.Y - d, b.Min.Z - d),
                                     new Point3D(b.Max.X + d, b.Max.Y + d, b.Max.Z + d));
        }

        public static Point3D CenterOf(BoundingBox3D b)
        {
            return new Point3D((b.Min.X + b.Max.X) / 2, (b.Min.Y + b.Max.Y) / 2, (b.Min.Z + b.Max.Z) / 2);
        }

        public static Dictionary<string, object> P(Point3D p, int digits = 4)
        {
            return new Dictionary<string, object>
            {
                { "x", Math.Round(p.X, digits) }, { "y", Math.Round(p.Y, digits) }, { "z", Math.Round(p.Z, digits) }
            };
        }

        public static Dictionary<string, object> BoxDict(BoundingBox3D b)
        {
            return new Dictionary<string, object>
            {
                { "min", P(b.Min) }, { "max", P(b.Max) }, { "center", P(CenterOf(b)) },
                { "size", new Dictionary<string, object>
                    {
                        { "x", Math.Round(b.Max.X - b.Min.X, 4) }, { "y", Math.Round(b.Max.Y - b.Min.Y, 4) }, { "z", Math.Round(b.Max.Z - b.Min.Z, 4) }
                    } }
            };
        }

        /// <summary>Index of the appended model that contains an item (walks up to the root).</summary>
        public static int ModelIndexOf(Document doc, ModelItem item)
        {
            var cur = item;
            while (cur.Parent != null) cur = cur.Parent;
            for (int i = 0; i < doc.Models.Count; i++)
                if (doc.Models[i].RootItem.Equals(cur)) return i;
            return -1;
        }

        public static Dictionary<string, object> Page(int total, int offset, int limit)
        {
            long next = (long)offset + limit;
            long remaining = Math.Max(0L, (long)total - offset);
            return new Dictionary<string, object>
            {
                { "total", total }, { "offset", offset }, { "limit", limit },
                { "returned", (int)Math.Min(limit, remaining) },
                { "has_more", next < total },
                { "next_offset", next < total ? (object)(int)next : null }
            };
        }

        public static string Truncate(string s, int max)
        {
            if (s == null || s.Length <= max) return s;
            return s.Substring(0, max) + "…";
        }
    }
}
