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
    /// <summary>Property filters, native search and AND/OR condition groups.</summary>
    internal static partial class Nw
    {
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
                            CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                            || NumericEquals(Value, prop.Value);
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
                var col = Nw.ToCollection(new[] { scope });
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
            // Native "prune below result" skips everything under the first item that satisfies the NATIVE condition.
            // With a managed post-filter the native condition is only "has the property", so an ancestor that has
            // the property with another value (the file node for Item > Source File, an IFC storey for an IFC
            // property) would hide every real match below it. Search unpruned, filter, then prune the real matches.
            bool wantPrune = prune && !geometryOnly;
            var s = NewSearch(scope, wantPrune && !f.NeedsManagedFilter);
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
            return wantPrune && f.NeedsManagedFilter ? PruneBelowMatches(result) : result;
        }

        /// <summary>Managed "prune below result": drops every match that has a matching ancestor.</summary>
        internal static List<ModelItem> PruneBelowMatches(List<ModelItem> matches)
        {
            if (matches.Count < 2) return matches;
            var set = new HashSet<ModelItem>(matches);   // ModelItem.Equals/GetHashCode compare the native object
            var kept = new List<ModelItem>(matches.Count);
            foreach (var m in matches)
            {
                bool below = false;
                for (var cur = m.Parent; cur != null; cur = cur.Parent)
                    if (set.Contains(cur)) { below = true; break; }
                if (!below) kept.Add(m);
            }
            return kept;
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
            bool wantPrune = prune && !geometryOnly;
            foreach (var group in groups)
            {
                // See Find(): native pruning is only correct when every condition of the group is native.
                bool managed = group.Any(c => c.NeedsManagedFilter);
                var s = NewSearch(scope, wantPrune && !managed);
                var hits = new List<ModelItem>();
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
                    hits.Add(item);
                }
                if (wantPrune && managed) hits = PruneBelowMatches(hits);
                foreach (var item in hits)
                {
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
    }
}
