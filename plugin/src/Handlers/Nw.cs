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
    /// <summary>Shared Navisworks helpers. Everything here runs on the UI thread.</summary>
    internal static class Nw
    {
        public const int MaxPathChars = 400;

        public static Document RequireDocument()
        {
            var doc = NwApp.ActiveDocument;
            if (doc == null || doc.Models == null || doc.Models.Count == 0)
                throw new RpcException("NO_DOCUMENT", "No model is open in Navisworks.",
                    "Open or append an .nwd / .nwf / .nwc file in Navisworks, then retry.");
            UnitLabel = UnitAbbreviation(doc.Units);
            return doc;
        }

        public static string UnitAbbreviation(Units u)
        {
            switch (u)
            {
                case Units.Meters: return "m";
                case Units.Centimeters: return "cm";
                case Units.Millimeters: return "mm";
                case Units.Feet: return "ft";
                case Units.Inches: return "in";
                case Units.Yards: return "yd";
                case Units.Kilometers: return "km";
                case Units.Miles: return "mi";
                default: return u.ToString();
            }
        }

        public static string Name(ModelItem item)
        {
            var n = item.DisplayName;
            if (string.IsNullOrEmpty(n)) n = item.ClassDisplayName;
            return string.IsNullOrEmpty(n) ? "(unnamed)" : n;
        }

        public static string GuidOrNull(ModelItem item)
        {
            var g = item.InstanceGuid;
            return g == Guid.Empty ? null : g.ToString();
        }

        public static string DisplayPath(ModelItem item)
        {
            var names = new List<string>();
            for (var cur = item; cur != null; cur = cur.Parent) names.Add(Name(cur));
            names.Reverse();
            var path = string.Join(" > ", names);
            return path.Length <= MaxPathChars ? path : "..." + path.Substring(path.Length - MaxPathChars);
        }

        public static Dictionary<string, object> Summary(ModelItem item, ItemIndex index, bool includePath)
        {
            var d = new Dictionary<string, object>
            {
                { "id", index != null ? index.IdOf(item) : null },
                { "name", Name(item) },
                { "class", item.ClassDisplayName },
                { "guid", GuidOrNull(item) },
                { "has_geometry", item.HasGeometry },
                { "hidden", item.IsHidden }
            };
            if (includePath) d["path"] = DisplayPath(item);
            return d;
        }

        // ---------------------------------------------------------------- element resolution (1.2.1)

        /// <summary>
        /// The element a geometry item belongs to: the item itself when it carries an Element/IFC tab, else the nearest
        /// composite ancestor (a Revit/IFC element in the Selection Tree), else the item. Clash results and many finds
        /// point at the geometry child ("Solid", a material name) that has no element properties.
        /// </summary>
        public static ModelItem ElementOf(ModelItem item)
        {
            if (item == null) return null;
            if (HasElementTab(item)) return item;
            // Nearest ancestor with an Element/IFC tab wins (a nested family's inner composite has none);
            // the nearest composite is the fallback for formats without element tabs.
            ModelItem firstComposite = null;
            int guard = 0;
            for (var cur = item.Parent; cur != null && guard < 16; cur = cur.Parent, guard++)
            {
                if (IsFileNode(cur)) break;
                if (HasElementTab(cur)) return cur;
                if (firstComposite == null && cur.IsComposite) firstComposite = cur;
            }
            return firstComposite ?? item;
        }

        private static bool HasElementTab(ModelItem item)
        {
            try
            {
                return item.PropertyCategories.FindCategoryByName("LcRevitData_Element") != null ||
                       item.PropertyCategories.FindCategoryByName("LcIFCProperty") != null;
            }
            catch { return false; }
        }

        public static bool IsFileNode(ModelItem item)
        {
            try { return string.Equals(item.ClassName, "LcOaPartition", StringComparison.Ordinal) || string.Equals(item.ClassDisplayName, "File", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>Nearest file node above the item (the NWC/RVT/IFC inside an NWD or NWF), its display name.</summary>
        public static string SourceFileOf(ModelItem item)
        {
            for (var cur = item; cur != null; cur = cur.Parent)
                if (IsFileNode(cur)) return Name(cur);
            return null;
        }

        /// <summary>Property on the item, else on its ancestors up to and including its element (not past the file node).</summary>
        public static DataProperty FindPropertyUp(ModelItem item, string category, string property, bool internalNames)
        {
            var element = ElementOf(item);
            for (var cur = item; cur != null; cur = cur.Parent)
            {
                var dp = FindProperty(cur, category, property, internalNames);
                if (dp != null) return dp;
                if (cur == element || IsFileNode(cur)) break;
            }
            return null;
        }

        /// <summary>Element-level summary for a geometry item: element id path, name, type, category, source element id, file.</summary>
        public static Dictionary<string, object> ElementSummary(ModelItem item, ItemIndex index)
        {
            var e = ElementOf(item);
            if (e == null) return null;
            var d = new Dictionary<string, object>
            {
                { "id", index != null ? index.IdOf(e) : null },
                { "name", Name(e) },
                { "type", e.ClassDisplayName },
                { "guid", GuidOrNull(e) },
                { "source_file", SourceFileOf(e) }
            };
            var cat = FindProperty(e, "LcRevitData_Element", "LcRevitPropertyElementCategory", true) ?? FindProperty(e, "Element", "Category", false);
            if (cat != null) d["category"] = Display(cat.Value);
            var eid = FindProperty(e, "LcRevitData_Element", "LcRevitPropertyElementId", true) ?? FindProperty(e, "Element", "Id", false)
                      ?? FindProperty(e, "Element ID", "Value", false);
            if (eid != null) d["element_id"] = Display(eid.Value);
            return d;
        }

        // ---------------------------------------------------------------- property values

        /// <summary>Unit label of the active document, set by RequireDocument (UI thread only).</summary>
        public static string UnitLabel = "";

        private static string Num(double d)
        {
            return Math.Round(d, 6).ToString("0.######", CultureInfo.InvariantCulture);
        }

        /// <summary>Human-readable value, as close to the Properties panel as the API allows.</summary>
        public static string Display(VariantData v)
        {
            if (v == null) return null;
            try
            {
                switch (v.DataType)
                {
                    case VariantDataType.None: return "";
                    case VariantDataType.DisplayString: return v.ToDisplayString();
                    case VariantDataType.IdentifierString: return v.ToIdentifierString();
                    case VariantDataType.Boolean: return v.ToBoolean() ? "Yes" : "No";
                    case VariantDataType.Int32: return v.ToInt32().ToString(CultureInfo.InvariantCulture);
                    case VariantDataType.Int64: return v.ToInt64().ToString(CultureInfo.InvariantCulture);
                    case VariantDataType.Nat32: return v.ToNat32().ToString(CultureInfo.InvariantCulture);
                    case VariantDataType.Nat64: return v.ToNat64().ToString(CultureInfo.InvariantCulture);
                    case VariantDataType.Double: return Num(v.ToDouble());
                    case VariantDataType.DoubleLength: return Num(v.ToDoubleLength()) + Suffix("");
                    case VariantDataType.DoubleArea: return Num(v.ToDoubleArea()) + Suffix("²");
                    case VariantDataType.DoubleVolume: return Num(v.ToDoubleVolume()) + Suffix("³");
                    case VariantDataType.DoubleAngle: return Num(v.ToDoubleAngle() * 180.0 / Math.PI) + "°";
                    case VariantDataType.DateTime: return v.ToDateTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    case VariantDataType.NamedConstant:
                    {
                        var nc = v.ToNamedConstant();
                        return nc == null ? "" : (string.IsNullOrEmpty(nc.DisplayName) ? nc.Name : nc.DisplayName);
                    }
                    case VariantDataType.Point3D:
                    {
                        var pt = v.ToPoint3D();
                        return Num(pt.X) + ", " + Num(pt.Y) + ", " + Num(pt.Z);
                    }
                    case VariantDataType.Point2D:
                    {
                        var pt = v.ToPoint2D();
                        return Num(pt.X) + ", " + Num(pt.Y);
                    }
                }
            }
            catch { }
            try
            {
                var t = v.ToString();
                int c = t.IndexOf(':');
                return c > 0 && c < 20 ? t.Substring(c + 1) : t;
            }
            catch
            {
                return null;
            }
        }

        private static string Suffix(string power)
        {
            return string.IsNullOrEmpty(UnitLabel) ? "" : " " + UnitLabel + power;
        }

        private static readonly Regex FirstNumber =
            new Regex(@"[-+]?\d+(?:[.,]\d+)?(?:[eE][-+]?\d+)?", RegexOptions.Compiled);

        /// <summary>
        /// Numeric comparison value: the raw number for numeric types (lengths, areas and volumes in document
        /// units, angles in degrees), else the first number in the display text.
        /// </summary>
        public static double? Numeric(VariantData v)
        {
            if (v == null) return null;
            try
            {
                if (v.DataType == VariantDataType.DoubleAngle) return v.ToDoubleAngle() * 180.0 / Math.PI;
                if (v.IsAnyDouble) return v.ToAnyDouble();
                if (v.DataType == VariantDataType.Int32) return v.ToInt32();
                if (v.DataType == VariantDataType.Int64) return v.ToInt64();
                if (v.DataType == VariantDataType.Nat32) return v.ToNat32();
            }
            catch { }
            return ParseNumber(Display(v));
        }

        public static double? ParseNumber(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var m = FirstNumber.Match(s);
            if (!m.Success) return null;
            var t = m.Value;
            if (t.IndexOf('.') < 0) t = t.Replace(',', '.');
            double d;
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : (double?)null;
        }

        public static DataProperty FindProperty(ModelItem item, string category, string property, bool internalNames)
        {
            try
            {
                return internalNames
                    ? item.PropertyCategories.FindPropertyByName(category, property)
                    : item.PropertyCategories.FindPropertyByDisplayName(category, property);
            }
            catch
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- property filters / search

        public static readonly string[] FindOperators =
            { "equals", "not_equals", "contains", "exists", "missing", "greater_than", "less_than" };

        public static readonly string[] SearchSetOperators =
            { "equals", "not_equals", "contains", "exists", "missing" };

        internal sealed class Filter
        {
            public string Category;
            public string Property;
            public string Operator;
            public string Value;
            public bool InternalNames;
            public bool CaseSensitive;
            public double? NumericValue;

            public static Filter From(Params p, string[] allowedOperators)
            {
                var f = new Filter
                {
                    Category = p.RequireStr("category"),
                    Property = p.Str("property"),
                    Operator = (p.Str("operator", "equals") ?? "equals").ToLowerInvariant(),
                    Value = p.Raw("value") == null ? null : Convert.ToString(p.Raw("value"), CultureInfo.InvariantCulture),
                    CaseSensitive = p.Bool("case_sensitive", false)
                };
                var matchBy = (p.Str("match_by", "display_name") ?? "display_name").ToLowerInvariant();
                if (matchBy != "display_name" && matchBy != "internal_name")
                    throw new RpcException("INVALID_PARAMS", "match_by must be 'display_name' or 'internal_name'.");
                f.InternalNames = matchBy == "internal_name";

                if (Array.IndexOf(allowedOperators, f.Operator) < 0)
                    throw new RpcException("INVALID_PARAMS", "Unsupported operator '" + f.Operator + "'.",
                        "Use one of: " + string.Join(", ", allowedOperators));

                bool needsValue = f.Operator != "exists" && f.Operator != "missing";
                if (f.Property == null && needsValue)
                    throw new RpcException("INVALID_PARAMS", "'property' is required for operator '" + f.Operator + "'.");
                if (needsValue && f.Value == null)
                    throw new RpcException("INVALID_PARAMS", "'value' is required for operator '" + f.Operator + "'.");

                if (f.Operator == "greater_than" || f.Operator == "less_than")
                {
                    f.NumericValue = ParseNumber(f.Value);
                    if (f.NumericValue == null)
                        throw new RpcException("INVALID_PARAMS", "'value' must be numeric for " + f.Operator + ".");
                }
                return f;
            }

            /// <summary>Native Navisworks condition (also what gets saved into a search set).</summary>
            public SearchCondition ToNativeCondition()
            {
                SearchCondition c;
                if (Property == null)
                    c = InternalNames ? SearchCondition.HasCategoryByName(Category) : SearchCondition.HasCategoryByDisplayName(Category);
                else
                    c = InternalNames ? SearchCondition.HasPropertyByName(Category, Property) : SearchCondition.HasPropertyByDisplayName(Category, Property);

                switch (Operator)
                {
                    case "exists":
                        return c;
                    case "missing":
                        return c.Negate();
                    case "contains":
                        c = c.DisplayStringContains(Value);
                        return CaseSensitive ? c : c.IgnoreStringValueCase();
                    case "equals":
                        c = c.EqualValue(VariantData.FromDisplayString(Value));
                        return CaseSensitive ? c : c.IgnoreStringValueCase();
                    case "not_equals":
                        c = c.EqualValue(VariantData.FromDisplayString(Value));
                        if (!CaseSensitive) c = c.IgnoreStringValueCase();
                        return c.Negate();
                    default:
                        // greater_than / less_than: native search only narrows to items that have the property,
                        // the comparison is applied in managed code (see Matches).
                        return c;
                }
            }

            /// <summary>Managed post-filter. Only needed for operators the native search cannot express robustly.</summary>
            public bool NeedsManagedFilter
            {
                get { return Operator == "equals" || Operator == "not_equals" || Operator == "greater_than" || Operator == "less_than"; }
            }

            public bool Matches(ModelItem item)
            {
                var prop = FindProperty(item, Category, Property, InternalNames);
                if (prop == null) return false;
                switch (Operator)
                {
                    case "equals":
                    case "not_equals":
                    {
                        var s = (Display(prop.Value) ?? "").Trim();
                        bool eq = string.Equals(s, Value.Trim(),
                            CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                        return Operator == "equals" ? eq : !eq;
                    }
                    case "greater_than":
                    {
                        var n = Numeric(prop.Value);
                        return n.HasValue && n.Value > NumericValue.Value;
                    }
                    case "less_than":
                    {
                        var n = Numeric(prop.Value);
                        return n.HasValue && n.Value < NumericValue.Value;
                    }
                    default:
                        return true;
                }
            }

            public Dictionary<string, object> Describe()
            {
                return new Dictionary<string, object>
                {
                    { "category", Category }, { "property", Property }, { "operator", Operator },
                    { "value", Value }, { "match_by", InternalNames ? "internal_name" : "display_name" },
                    { "case_sensitive", CaseSensitive }
                };
            }
        }

        /// <summary>
        /// prune = Navisworks' "prune below result": a matching item hides its matching descendants (the top-most
        /// match is returned, e.g. the Revit instance rather than its geometry). Off when geometry leaves are wanted.
        /// </summary>
        public static Search NewSearch(ModelItem scope, bool prune = true)
        {
            var s = new Search();
            s.PruneBelowMatch = prune;
            if (scope != null)
            {
                var col = new ModelItemCollection();
                col.Add(scope);
                s.Selection.CopyFrom(col);
            }
            else
            {
                s.Selection.SelectAll();
            }
            s.Locations = SearchLocations.DescendantsAndSelf;
            return s;
        }

        /// <summary>
        /// Native search for presence/contains, then a managed filter for exact/numeric comparisons. The managed
        /// equals is used instead of native EqualValue because native equality is type-sensitive (a Double property
        /// never equals the string "300").
        /// </summary>
        public static List<ModelItem> Find(Document doc, Filter f, ModelItem scope, bool geometryOnly, bool prune = true)
        {
            var s = NewSearch(scope, prune && !geometryOnly);
            SearchCondition cond;
            if (f.NeedsManagedFilter)
                cond = f.InternalNames
                    ? SearchCondition.HasPropertyByName(f.Category, f.Property)
                    : SearchCondition.HasPropertyByDisplayName(f.Category, f.Property);
            else
                cond = f.ToNativeCondition();
            s.SearchConditions.Add(cond);

            var found = s.FindAll(doc, false);
            var result = new List<ModelItem>();
            foreach (ModelItem item in found)
            {
                if (geometryOnly && !item.HasGeometry) continue;
                if (f.NeedsManagedFilter && !f.Matches(item)) continue;
                result.Add(item);
            }
            return result;
        }

        // ---------------------------------------------------------------- AND / OR condition groups

        /// <summary>
        /// Reads condition_groups (OR of AND-groups). A plain "conditions" array is one AND-group.
        /// </summary>
        public static List<List<Filter>> ParseGroups(Params p, string[] operators, int maxGroups = 10, int maxPerGroup = 20)
        {
            var raw = p.GroupList("condition_groups");
            var single = p.ObjList("conditions");
            if (single.Count > 0) raw.Add(single);
            if (raw.Count > maxGroups)
                throw new RpcException("INVALID_PARAMS", "At most " + maxGroups + " condition groups are supported.");
            var groups = new List<List<Filter>>();
            foreach (var g in raw)
            {
                if (g.Count > maxPerGroup)
                    throw new RpcException("INVALID_PARAMS", "At most " + maxPerGroup + " conditions per group are supported.");
                groups.Add(g.Select(c => Filter.From(c, operators)).ToList());
            }
            return groups;
        }

        public static List<object> DescribeGroups(List<List<Filter>> groups)
        {
            return groups.Select(g => (object)g.Select(f => (object)f.Describe()).ToList()).ToList();
        }

        /// <summary>One native search per AND-group (managed post-filter for equals / numeric), union across groups.</summary>
        public static List<ModelItem> FindGroups(Document doc, ItemIndex index, List<List<Filter>> groups, ModelItem scope, bool geometryOnly, bool prune = true)
        {
            var result = new List<ModelItem>();
            var seen = groups.Count > 1 ? new HashSet<string>() : null;
            foreach (var group in groups)
            {
                var s = NewSearch(scope, prune && !geometryOnly);
                foreach (var f in group)
                {
                    if (f.NeedsManagedFilter)
                        s.SearchConditions.Add(f.InternalNames
                            ? SearchCondition.HasPropertyByName(f.Category, f.Property)
                            : SearchCondition.HasPropertyByDisplayName(f.Category, f.Property));
                    else
                        s.SearchConditions.Add(f.ToNativeCondition());
                }
                foreach (ModelItem item in s.FindAll(doc, false))
                {
                    if (geometryOnly && !item.HasGeometry) continue;
                    bool ok = true;
                    foreach (var f in group)
                        if (f.NeedsManagedFilter && !f.Matches(item)) { ok = false; break; }
                    if (!ok) continue;
                    if (seen != null && !seen.Add(index.IdOf(item))) continue;
                    result.Add(item);
                }
            }
            return result;
        }

        /// <summary>
        /// Native search for a search set. One group = AND conditions. Several groups = OR via
        /// SearchConditionCollection.AddGroup (each group is ANDed inside, groups are ORed).
        /// </summary>
        public static Search NativeSearch(List<List<Filter>> groups, ModelItem scope, bool prune = true)
        {
            var s = NewSearch(scope, prune);
            if (groups.Count == 1)
            {
                foreach (var f in groups[0]) s.SearchConditions.Add(f.ToNativeCondition());
                return s;
            }
            foreach (var g in groups)
            {
                s.SearchConditions.AddGroup(g.Select(f => f.ToNativeCondition()).ToList());
            }
            return s;
        }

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

        /// <summary>Single pass over all items. One InstanceGuid can map to several instances; all are returned.</summary>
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

            var remaining = new HashSet<Guid>(wanted.Keys);
            foreach (Model model in doc.Models)
            {
                foreach (ModelItem item in model.RootItem.DescendantsAndSelf)
                {
                    var g = item.InstanceGuid;
                    if (g != Guid.Empty && remaining.Contains(g))
                    {
                        result.Add(item);
                        // keep searching: one InstanceGuid can map to several instances, collect them all
                    }
                }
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

        public static bool IsValid(BoundingBox3D b)
        {
            return b != null && b.Min != null && b.Max != null &&
                   b.Min.X <= b.Max.X && b.Min.Y <= b.Max.Y && b.Min.Z <= b.Max.Z &&
                   !double.IsInfinity(b.Min.X) && !double.IsNaN(b.Min.X);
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
            return new Dictionary<string, object>
            {
                { "total", total }, { "offset", offset }, { "limit", limit },
                { "returned", Math.Max(0, Math.Min(limit, total - offset)) },
                { "has_more", offset + limit < total },
                { "next_offset", offset + limit < total ? (object)(offset + limit) : null }
            };
        }

        public static string Truncate(string s, int max)
        {
            if (s == null || s.Length <= max) return s;
            return s.Substring(0, max) + "…";
        }
    }

    /// <summary>
    /// Stable-per-session item ids of the form "m{model}/{child}/{child}..." (indices in the Selection Tree).
    /// Ids stay valid until models are appended/removed/reloaded. Child-index maps are cached per request.
    /// </summary>
    internal sealed class ItemIndex
    {
        private static readonly Regex IdPattern = new Regex(@"^m(\d+)((?:/\d+)*)$", RegexOptions.Compiled);

        private readonly Document _doc;
        private readonly List<ModelItem> _roots = new List<ModelItem>();
        private readonly Dictionary<ModelItem, Dictionary<ModelItem, int>> _childMaps =
            new Dictionary<ModelItem, Dictionary<ModelItem, int>>();

        public ItemIndex(Document doc)
        {
            _doc = doc;
            for (int i = 0; i < doc.Models.Count; i++) _roots.Add(doc.Models[i].RootItem);
        }

        public string IdOf(ModelItem item)
        {
            var parts = new List<int>();
            var cur = item;
            while (cur.Parent != null)
            {
                parts.Add(IndexInParent(cur));
                cur = cur.Parent;
            }
            int modelIndex = -1;
            for (int i = 0; i < _roots.Count; i++)
                if (_roots[i].Equals(cur)) { modelIndex = i; break; }

            parts.Reverse();
            var sb = new StringBuilder("m").Append(modelIndex);
            foreach (var p in parts) sb.Append('/').Append(p);
            return sb.ToString();
        }

        private int IndexInParent(ModelItem item)
        {
            var parent = item.Parent;
            Dictionary<ModelItem, int> map;
            if (!_childMaps.TryGetValue(parent, out map))
            {
                map = new Dictionary<ModelItem, int>();
                int i = 0;
                foreach (ModelItem c in parent.Children)
                {
                    if (!map.ContainsKey(c)) map[c] = i;
                    i++;
                }
                _childMaps[parent] = map;
            }
            int idx;
            if (map.TryGetValue(item, out idx)) return idx;

            // Fallback if hashing of wrapper objects is not identity-stable: linear Equals scan.
            int j = 0;
            foreach (ModelItem c in parent.Children)
            {
                if (c.Equals(item)) return j;
                j++;
            }
            return -1;
        }

        public ModelItem TryResolve(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            var m = IdPattern.Match(id.Trim());
            if (!m.Success) return null;
            int modelIndex = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            if (modelIndex < 0 || modelIndex >= _roots.Count) return null;
            var cur = _roots[modelIndex];
            var rest = m.Groups[2].Value;
            if (rest.Length == 0) return cur;
            foreach (var part in rest.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int idx = int.Parse(part, CultureInfo.InvariantCulture);
                cur = cur.Children.ElementAtOrDefault(idx);
                if (cur == null) return null;
            }
            return cur;
        }

        public ModelItem Resolve(string id)
        {
            var item = TryResolve(id);
            if (item == null)
                throw new RpcException("ITEM_NOT_FOUND", "Item id '" + id + "' does not exist in the current document.",
                    "Ids look like 'm0/2/5' and change when models are appended or reloaded. Re-query with get_model_hierarchy or find_items_by_property.");
            return item;
        }
    }
}
