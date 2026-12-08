using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Phase 3 templates: search sets and clash tests exported to / imported from a portable JSON document
    /// (format "navisworks-mcp-template", version 1). Search sets keep their exact native conditions (internal and
    /// display names, comparison, options, typed value) so they re-evaluate in another project. Clash tests keep type,
    /// tolerance and options and reference their sides by set path. Explicit (static) selection sets are not portable
    /// across projects; they are exported only on request, as instance GUIDs.
    /// </summary>
    internal static class TemplateHandlers
    {
        internal const string Format = "navisworks-mcp-template";
        internal const int FormatVersion = 1;

        // ================================================================== value (de)serialisation

        private static string Num(double d)
        {
            return d.ToString("R", CultureInfo.InvariantCulture);
        }

        private static Dictionary<string, object> ValueOut(VariantData v)
        {
            if (v == null) return null;
            var d = new Dictionary<string, object> { { "type", v.DataType.ToString() } };
            switch (v.DataType)
            {
                case VariantDataType.None: break;
                case VariantDataType.DisplayString: d["value"] = v.ToDisplayString(); break;
                case VariantDataType.IdentifierString: d["value"] = v.ToIdentifierString(); break;
                case VariantDataType.Boolean: d["value"] = v.ToBoolean(); break;
                case VariantDataType.Int32: d["value"] = v.ToInt32(); break;
#if !NAVISWORKS2024   // 64-bit and unsigned property values exist from 2025/2027 (not in the 2024 API)
                case VariantDataType.Int64: d["value"] = v.ToInt64().ToString(CultureInfo.InvariantCulture); break;
                case VariantDataType.Nat32: d["value"] = v.ToNat32().ToString(CultureInfo.InvariantCulture); break;
                case VariantDataType.Nat64: d["value"] = v.ToNat64().ToString(CultureInfo.InvariantCulture); break;
#endif
                case VariantDataType.Double:
                case VariantDataType.DoubleLength:
                case VariantDataType.DoubleArea:
                case VariantDataType.DoubleVolume:
                case VariantDataType.DoubleAngle:
                    d["value"] = Num(v.ToAnyDouble()); break;
                case VariantDataType.DateTime:
                    d["value"] = v.ToDateTime().ToString("o", CultureInfo.InvariantCulture); break;
                case VariantDataType.NamedConstant:
                {
                    var nc = v.ToNamedConstant();
                    d["value"] = nc == null ? null : nc.Name;
                    d["display"] = nc == null ? null : nc.DisplayName;
                    break;
                }
                default:
                    d["value"] = Nw.Display(v);
                    d["note"] = "exported as display text";
                    break;
            }
            return d;
        }

        private static double D(object o)
        {
            return Convert.ToDouble(o, CultureInfo.InvariantCulture);
        }

        /// <summary>A value that does not fit its declared type is a fault in the template, not in the plugin.</summary>
        private static VariantData ValueIn(Params v)
        {
            if (v == null) return VariantData.FromNone();
            try { return ValueInCore(v); }
            catch (RpcException) { throw; }
            catch (Exception ex)
            {
                throw new RpcException("INVALID_TEMPLATE",
                    "Invalid " + (v.Str("type") ?? "None") + " value in a template condition: " + ex.Message);
            }
        }

        private static VariantData ValueInCore(Params v)
        {
            var type = v.Str("type") ?? "None";
            var raw = v.Raw("value");
            switch (type)
            {
                case "None": return VariantData.FromNone();
                case "DisplayString": return VariantData.FromDisplayString(v.Str("value") ?? "");
                case "IdentifierString": return VariantData.FromIdentifierString(v.Str("value") ?? "");
                case "Boolean": return VariantData.FromBoolean(Convert.ToBoolean(raw, CultureInfo.InvariantCulture));
                case "Int32": return VariantData.FromInt32(Convert.ToInt32(raw, CultureInfo.InvariantCulture));
#if NAVISWORKS2024
                // A template from 2025+ may carry 64-bit / unsigned values; 2024 only has Int32 and Double.
                case "Int64":
                case "Nat32":
                case "Nat64":
                {
                    var n = Convert.ToDecimal(raw, CultureInfo.InvariantCulture);
                    return n >= int.MinValue && n <= int.MaxValue ? VariantData.FromInt32((int)n) : VariantData.FromDouble((double)n);
                }
#else
                case "Int64": return VariantData.FromInt64(Convert.ToInt64(raw, CultureInfo.InvariantCulture));
                case "Nat32": return VariantData.FromNat32(Convert.ToUInt32(raw, CultureInfo.InvariantCulture));
                case "Nat64": return VariantData.FromNat64(Convert.ToUInt64(raw, CultureInfo.InvariantCulture));
#endif
                case "Double": return VariantData.FromDouble(D(raw));
                case "DoubleLength": return VariantData.FromDoubleLength(D(raw));
                case "DoubleArea": return VariantData.FromDoubleArea(D(raw));
                case "DoubleVolume": return VariantData.FromDoubleVolume(D(raw));
                case "DoubleAngle": return VariantData.FromDoubleAngle(D(raw));
                case "DateTime":
                    return VariantData.FromDateTime(DateTime.Parse(v.RequireStr("value"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                case "NamedConstant":
                    return VariantData.FromNamedConstant(new NamedConstant(v.Str("value") ?? "", v.Str("display") ?? v.Str("value") ?? ""));
                default:
                    return VariantData.FromDisplayString(v.Str("value") ?? "");
            }
        }

        private static Dictionary<string, object> NameOut(NamedConstant nc)
        {
            if (nc == null || (string.IsNullOrEmpty(nc.Name) && string.IsNullOrEmpty(nc.DisplayName))) return null;
            return new Dictionary<string, object> { { "name", nc.Name }, { "display", nc.DisplayName } };
        }

        private static NamedConstant NameIn(Params n)
        {
            if (n == null) return null;
            return new NamedConstant(n.Str("name") ?? "", n.Str("display") ?? n.Str("name") ?? "");
        }

        private static Dictionary<string, object> ConditionOut(SearchCondition c)
        {
            return new Dictionary<string, object>
            {
                { "category", NameOut(c.CategoryCombinedName) },
                { "property", NameOut(c.PropertyCombinedName) },
                { "comparison", c.Comparison.ToString() },
                { "options", c.Options.ToString() },
                { "value", ValueOut(c.Value) },
                { "text", SafeToString(c) }
            };
        }

        private static string SafeToString(object o)
        {
            try { return o.ToString(); } catch { return null; }
        }

        private static SearchCondition ConditionIn(Params c)
        {
            var cat = NameIn(c.Obj("category"));
            if (cat == null) throw new RpcException("INVALID_TEMPLATE", "A search condition has no category.");
            var prop = NameIn(c.Obj("property"));
            SearchConditionComparison cmp;
            if (!Nw.TryParseEnumName(c.Str("comparison") ?? "", out cmp))
                throw new RpcException("INVALID_TEMPLATE", "Unknown comparison '" + c.Str("comparison") + "'.");
            SearchConditionOptions opt = SearchConditionOptions.None;
            if (!string.IsNullOrEmpty(c.Str("options")) && !Nw.TryParseEnumName(c.Str("options"), out opt))
                throw new RpcException("INVALID_TEMPLATE", "Unknown options '" + c.Str("options") + "'.");

            if (prop == null)
            {
                // Category-only conditions (has / not has category).
                var sc = SearchCondition.HasCategoryByCombinedName(cat);
                if ((opt & SearchConditionOptions.NegateCondition) != 0 || cmp == SearchConditionComparison.NotHasCategory) sc = sc.Negate();
                if ((opt & SearchConditionOptions.StartGroup) != 0) sc = sc.StartGroup();
                return sc;
            }
            return new SearchCondition(cat, prop, opt, cmp, ValueIn(c.Obj("value")));
        }

        // ================================================================== export

        private static Dictionary<string, object> ScopeOut(Document doc, Search s)
        {
            try
            {
                var sel = s.Selection;
                if (sel == null || !sel.HasExplicitSelection) return new Dictionary<string, object> { { "kind", "all" } };
                var items = sel.ExplicitSelection.Cast<ModelItem>().ToList();
                var roots = new HashSet<ModelItem>();
                foreach (Model m in doc.Models) roots.Add(m.RootItem);
                if (items.Count > 0 && items.All(i => roots.Contains(i)) && items.Count == roots.Count)
                    return new Dictionary<string, object> { { "kind", "all" } };
                return new Dictionary<string, object>
                {
                    { "kind", "items" },
                    { "display_paths", items.Take(50).Select(i => (object)Nw.DisplayPath(i)).ToList() }
                };
            }
            catch
            {
                return new Dictionary<string, object> { { "kind", "all" } };
            }
        }

        private static string PathOfSet(Document doc, SavedItem item, List<ViewpointHandlers.SavedEntry> entries)
        {
            var e = entries.FirstOrDefault(x => x.Item.Guid == item.Guid);
            return e != null ? e.Path : item.DisplayName;
        }

        private static Dictionary<string, object> SideOut(Document doc, ClashSelection cs, List<ViewpointHandlers.SavedEntry> setEntries, List<string> warnings, string label)
        {
            var d = new Dictionary<string, object>();
            try { d["self_intersect"] = cs.SelfIntersect; } catch { }
            try { d["primitive_types"] = cs.PrimitiveTypes.ToString(); } catch { }
            var sel = cs.Selection;
            if (sel.HasSelectionSources && sel.SelectionSources.Count > 0)
            {
                var sets = new List<object>();
                foreach (SelectionSource src in sel.SelectionSources)
                {
                    SavedItem resolved = null;
                    try { resolved = doc.SelectionSets.ResolveSelectionSource(src); } catch { }
                    if (resolved != null) sets.Add(PathOfSet(doc, resolved, setEntries));
                    else warnings.Add(label + ": a linked source '" + SafeToString(src) + "' is not a selection set and was skipped.");
                }
                d["sets"] = sets;
                return d;
            }
            var items = sel.GetSelectedItems(doc);
            var guids = new List<object>();
            foreach (ModelItem i in items)
            {
                if (i.InstanceGuid != Guid.Empty) guids.Add(i.InstanceGuid.ToString());
                if (guids.Count >= 20000) break;
            }
            d["instance_guids"] = guids;
            d["portable"] = false;
            warnings.Add(label + " uses explicit items (" + items.Count + "); exported as instance GUIDs, which only match the same models.");
            return d;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ExportTemplate(Params p)
        {
            var doc = Nw.RequireDocument();
            bool includeSets = p.Bool("include_search_sets", true);
            bool includeExplicit = p.Bool("include_selection_sets", false);
            bool includeTests = p.Bool("include_clash_tests", true);
            var folder = p.Str("set_folder");
            var testNames = p.StrList("test_names");
            var warnings = new List<string>();

            var setEntries = ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets));
            var sets = new List<object>();
            var neededSets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var tests = new List<object>();
            if (includeTests)
            {
                List<ClashTest> all;
                try { all = ClashHandlers.AllTests(doc.GetClash()); }
                catch (System.IO.FileNotFoundException) { all = new List<ClashTest>(); warnings.Add("Clash Detective is not available."); }
                foreach (var t in all)
                {
                    if (testNames.Count > 0 && !testNames.Contains(t.DisplayName, StringComparer.OrdinalIgnoreCase)) continue;
                    var a = SideOut(doc, t.SelectionA, setEntries, warnings, "'" + t.DisplayName + "' A");
                    var b = SideOut(doc, t.SelectionB, setEntries, warnings, "'" + t.DisplayName + "' B");
                    foreach (var side in new[] { a, b })
                    {
                        object s;
                        if (side.TryGetValue("sets", out s)) foreach (var path in (List<object>)s) neededSets.Add((string)path);
                    }
                    var td = new Dictionary<string, object>
                    {
                        { "name", t.DisplayName },
                        { "test_type", t.TestType.ToString() },
                        { "tolerance", t.Tolerance },
                        { "selection_a", a },
                        { "selection_b", b }
                    };
                    try { td["merge_composites"] = t.MergeComposites; } catch { }
#if !NAVISWORKS2024
                    try { td["priority"] = t.Priority; } catch { }   // no clash-test priority in the 2024 API
#endif
                    try
                    {
                        var rules = new List<object>();
                        foreach (Rule rule in t.IgnoreRules)
                            rules.Add(new Dictionary<string, object>
                            {
                                { "name", rule.DisplayName }, { "enabled", rule.IsEnabled },
#if !NAVISWORKS2024
                                { "has_parameters", rule.SomeParamsAreSet }
#endif
                            });
                        td["ignore_rules"] = rules;
                    }
                    catch (Exception ex) { warnings.Add("'" + t.DisplayName + "': ignore rules could not be read (" + ex.Message + ")."); }
                    tests.Add(td);
                }
            }

            foreach (var e in setEntries)
            {
                var set = e.Item as SelectionSet;
                if (set == null) continue;
                bool inFolder = folder == null || NamePath.IsAtOrUnder(e.Path, folder);
                bool needed = neededSets.Contains(e.Path);
                if (!needed && !(includeSets && inFolder)) continue;

                if (set.HasSearch)
                {
                    var s = set.Search;
                    var conditions = new List<object>();
                    foreach (SearchCondition c in s.SearchConditions) conditions.Add(ConditionOut(c));
                    var sd = new Dictionary<string, object>
                    {
                        { "path", e.Path }, { "kind", "search" }, { "conditions", conditions },
                        { "prune_below_match", s.PruneBelowMatch }, { "locations", s.Locations.ToString() },
                        { "scope", ScopeOut(doc, s) }
                    };
                    sets.Add(sd);
                }
                else if (includeExplicit || needed)
                {
                    var guids = new List<object>();
                    foreach (ModelItem i in set.GetSelectedItems(doc))
                    {
                        if (i.InstanceGuid != Guid.Empty) guids.Add(i.InstanceGuid.ToString());
                        if (guids.Count >= 20000) break;
                    }
                    sets.Add(new Dictionary<string, object>
                    {
                        { "path", e.Path }, { "kind", "explicit" }, { "instance_guids", guids }, { "portable", false }
                    });
                    if (needed && !includeExplicit)
                        warnings.Add("Set '" + e.Path + "' is a static selection used by a clash test; exported as instance GUIDs (same models only).");
                }
            }

            var template = new Dictionary<string, object>
            {
                { "format", Format }, { "version", FormatVersion },
                { "created_utc", DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) },
                { "source_document", doc.Title }, { "source_units", doc.Units.ToString() },
                { "navisworks_version", BridgeHost.PluginVersion },
                { "sets", sets }, { "clash_tests", tests }
            };
            return new Dictionary<string, object>
            {
                { "template", template },
                { "set_count", sets.Count }, { "clash_test_count", tests.Count }, { "warnings", warnings }
            };
        }

        // ================================================================== import

        private static ViewpointHandlers.SavedEntry FindSetByPath(Document doc, string path)
        {
            return ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets))
                .FirstOrDefault(e => e.Item is SelectionSet && NamePath.Same(e.Path, path));
        }

        private static void SplitPath(string path, out string folder, out string name)
        {
            var parts = NamePath.Split(path);
            name = parts.Count > 0 ? parts[parts.Count - 1] : "";
            folder = parts.Count > 1 ? string.Join("/", parts.Take(parts.Count - 1).Select(NamePath.Escape)) : null;
        }

        private static string UniqueName(Func<string, bool> exists, string name)
        {
            for (int i = 2; i < 1000; i++)
            {
                var candidate = name + " (" + i + ")";
                if (!exists(candidate)) return candidate;
            }
            throw new RpcException("ALREADY_EXISTS", "Could not find a free name for '" + name + "'.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ImportTemplate(Params p)
        {
            bool dryRun = p.Bool("dry_run", true);
            // Nothing here can be rolled back (the API has no rollback), so a real import first runs as a dry run:
            // a conflict with on_conflict=fail, an unknown comparison or a bad value in the LAST entry is then
            // reported before the first set is created, not after half the template went in.
            if (!dryRun) ImportCore(p, true);
            return ImportCore(p, dryRun);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object ImportCore(Params p, bool dryRun)
        {
            var doc = Nw.RequireDocument();
            var t = p.Obj("template");
            if (t == null) throw new RpcException("INVALID_PARAMS", "template is required.");
            if (!string.Equals(t.Str("format"), Format, StringComparison.Ordinal))
                throw new RpcException("INVALID_TEMPLATE", "Not a navisworks-mcp template (format must be '" + Format + "').");
            if (t.Int("version", 0, 0, 1000) > FormatVersion)
                throw new RpcException("INVALID_TEMPLATE", "Template version " + t.Int("version", 0, 0, 1000) + " is newer than this plugin supports (" + FormatVersion + ").");

            var onConflict = (p.Str("on_conflict") ?? "skip").ToLowerInvariant();
            if (onConflict != "skip" && onConflict != "rename" && onConflict != "fail")
                throw new RpcException("INVALID_PARAMS", "on_conflict must be skip, rename or fail.");
            var folderPrefix = NamePath.Normalize(p.Str("target_folder"));
            var setsIn = t.ObjList("sets");
            var testsIn = t.ObjList("clash_tests");

            var actions = new List<object>();
            var warnings = new List<string>();
            var setPathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // template path -> doc path
            int setsCreated = 0, testsCreated = 0, skipped = 0;
            var srcUnits = t.Str("source_units");
            double lengthScale = 1.0;   // template length -> document length
            if (srcUnits != null && !string.Equals(srcUnits, doc.Units.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                double from = ClashAuthoringHandlers.MetresPerUnit(srcUnits), to = ClashAuthoringHandlers.MetresPerUnit(doc.Units.ToString());
                if (from > 0 && to > 0)
                {
                    lengthScale = from / to;
                    warnings.Add("Units differ (template " + srcUnits + ", document " + doc.Units + "): clash tolerances are converted (x" +
                                 lengthScale.ToString("R", CultureInfo.InvariantCulture) + "); length values inside search conditions are used as stored, not converted.");
                }
                else
                    warnings.Add("Units differ (template " + srcUnits + ", document " + doc.Units + ") and could not be converted: clash tolerances and length values in search conditions are used as stored.");
            }

            // ---- sets
            foreach (var s in setsIn)
            {
                var srcPath = NamePath.Normalize(s.RequireStr("path"));
                var docPath = folderPrefix.Length > 0 ? folderPrefix + "/" + srcPath : srcPath;
                string folder, name;
                SplitPath(docPath, out folder, out name);
                var kind = s.Str("kind") ?? "search";
                var existing = FindSetByPath(doc, docPath);
                var action = new Dictionary<string, object> { { "type", "set" }, { "path", docPath }, { "kind", kind } };

                if (existing != null)
                {
                    if (onConflict == "fail") throw new RpcException("ALREADY_EXISTS", "Set '" + docPath + "' already exists.", "Use on_conflict=skip or rename.");
                    if (onConflict == "skip")
                    {
                        action["action"] = "skip (exists; the existing set is used)";
                        setPathMap[srcPath] = docPath;
                        actions.Add(action);
                        skipped++;
                        continue;
                    }
                    var parentEntry = folder == null ? null : SavedItemOps.FindFolder(doc.SelectionSets, folder);
                    var siblings = parentEntry == null ? SavedItemOps.Top(doc.SelectionSets) : parentEntry.Children;
                    name = UniqueName(n => siblings.Cast<SavedItem>().Any(x => string.Equals(x.DisplayName, n, StringComparison.OrdinalIgnoreCase)), name);
                    docPath = NamePath.Join(folder, name);
                    action["path"] = docPath;
                }
                setPathMap[srcPath] = docPath;

                SelectionSet newSet;
                if (kind == "search")
                {
                    var search = new Search();
                    bool prune = s.Bool("prune_below_match", true);
                    search.PruneBelowMatch = prune;
                    SearchLocations loc;
                    search.Locations = Nw.TryParseEnumName(s.Str("locations") ?? "", out loc) ? loc : SearchLocations.DescendantsAndSelf;
                    var scope = s.Obj("scope");
                    if (scope != null && string.Equals(scope.Str("kind"), "items", StringComparison.OrdinalIgnoreCase))
                        warnings.Add("Set '" + docPath + "' was scoped to specific items in the source; it searches the whole model here.");
                    search.Selection.SelectAll();
                    var conds = s.ObjList("conditions");
                    if (conds.Count == 0) throw new RpcException("INVALID_TEMPLATE", "Search set '" + srcPath + "' has no conditions.");
                    foreach (var c in conds) search.SearchConditions.Add(ConditionIn(c));
                    int matches = search.FindAll(doc, false).Count;
                    action["match_count"] = matches;
                    if (matches == 0) warnings.Add("Search set '" + docPath + "' matches 0 items in this document (property names or values may differ).");
                    newSet = new SelectionSet(search) { DisplayName = name };
                }
                else
                {
                    var guids = s.StrList("instance_guids");
                    var notFound = new List<string>();
                    var items = Nw.FindByGuids(doc, guids, notFound);
                    action["matched_items"] = items.Count;
                    action["missing_guids"] = notFound.Count;
                    if (items.Count == 0) warnings.Add("Static set '" + docPath + "': none of its " + guids.Count + " items exist in this document.");
                    var col = Nw.ToCollection(items);
                    newSet = new SelectionSet(col) { DisplayName = name };
                }
                action["action"] = "create";
                actions.Add(action);
                if (dryRun) continue;
                var parent = folder == null ? null : SavedItemOps.EnsureFolder(doc.SelectionSets, folder, true);
                SavedItemOps.Insert(doc.SelectionSets, parent, newSet);
                setsCreated++;
            }

            // ---- clash tests
            List<ClashTest> existingTests = null;
            // Names in use, including tests this import creates: two tests of one template must not get the same name.
            var takenTestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (testsIn.Count > 0)
            {
                try { existingTests = ClashHandlers.AllTests(doc.GetClash()); }
                catch (System.IO.FileNotFoundException)
                {
                    throw new RpcException("CLASH_UNAVAILABLE", "Clash Detective is not available; the template's clash tests cannot be imported.");
                }
                foreach (var et in existingTests) takenTestNames.Add(et.DisplayName);
            }
            foreach (var ti in testsIn)
            {
                var name = ti.RequireStr("name");
                var action = new Dictionary<string, object> { { "type", "clash_test" }, { "name", name } };
                if (takenTestNames.Contains(name))
                {
                    if (onConflict == "fail") throw new RpcException("ALREADY_EXISTS", "Clash test '" + name + "' already exists.");
                    if (onConflict == "skip") { action["action"] = "skip (exists)"; actions.Add(action); skipped++; continue; }
                    name = UniqueName(n => takenTestNames.Contains(n), name);
                    action["name"] = name;
                }
                takenTestNames.Add(name);

                var test = new ClashTest { DisplayName = name };
                ClashTestType type;
                if (!Nw.TryParseEnumName(ti.Str("test_type") ?? "Hard", out type))
                    throw new RpcException("INVALID_TEMPLATE", "Unknown test_type '" + ti.Str("test_type") + "'.");
                test.TestType = type;
                var tol = ti.Dbl("tolerance");
                if (tol.HasValue)
                {
                    if (tol.Value < 0) throw new RpcException("INVALID_TEMPLATE", "Clash test '" + name + "' has a negative tolerance.");
                    test.Tolerance = tol.Value * lengthScale;
                }
                if (ti.Has("merge_composites")) test.MergeComposites = ti.Bool("merge_composites", false);

                bool sidesOk = true;
                foreach (var pair in new[] { Tuple.Create("selection_a", test.SelectionA), Tuple.Create("selection_b", test.SelectionB) })
                {
                    var side = ti.Obj(pair.Item1);
                    if (side == null) { warnings.Add("'" + name + "' has no " + pair.Item1 + "."); sidesOk = false; continue; }
                    if (side.Has("self_intersect")) pair.Item2.SelfIntersect = side.Bool("self_intersect", false);
                    var prim = side.Str("primitive_types");
                    if (prim != null)
                    {
                        try { pair.Item2.PrimitiveTypes = (PrimitiveTypes)Enum.Parse(typeof(PrimitiveTypes), prim, true); }
                        catch { warnings.Add("'" + name + "' " + pair.Item1 + ": unknown primitive_types '" + prim + "', default kept."); }
                    }
                    var setPaths = side.StrList("sets");
                    if (setPaths.Count > 0)
                    {
                        var sources = new SelectionSourceCollection();
                        var described = new List<object>();
                        foreach (var sp in setPaths)
                        {
                            string mapped;
                            var docPath = setPathMap.TryGetValue(NamePath.Normalize(sp), out mapped) ? mapped : NamePath.Normalize(sp);
                            var entry = FindSetByPath(doc, docPath);
                            if (entry == null && dryRun && setPathMap.ContainsValue(docPath)) { described.Add(docPath + " (created by this import)"); continue; }
                            if (entry == null) { warnings.Add("'" + name + "' " + pair.Item1 + ": set '" + docPath + "' not found."); sidesOk = false; continue; }
                            sources.Add(doc.SelectionSets.CreateSelectionSource(entry.Item));
                            described.Add(docPath);
                        }
                        if (sources.Count > 0) pair.Item2.Selection.CopyFrom(sources);
                        action[pair.Item1] = described;
                    }
                    else
                    {
                        var guids = side.StrList("instance_guids");
                        var notFound = new List<string>();
                        var items = Nw.FindByGuids(doc, guids, notFound);
                        var col = Nw.ToCollection(items);
                        pair.Item2.Selection.CopyFrom(col);
                        action[pair.Item1] = items.Count + " explicit items (" + notFound.Count + " GUIDs missing)";
                        if (items.Count == 0) sidesOk = false;
                    }
                }
                // Ignore rules: the API cannot create a rule, only copy one. Take the same-named rule from a test that
                // already exists in this document (keeps its parameters) and set its enabled state from the template.
                var ruleRows = ti.ObjList("ignore_rules");
                if (ruleRows.Count > 0)
                {
                    var applied = new List<object>();
                    foreach (var rr in ruleRows)
                    {
                        var rn = rr.Str("name");
                        if (string.IsNullOrEmpty(rn)) continue;
                        Rule source = null;
                        foreach (var et in existingTests)
                        {
                            foreach (Rule r0 in et.IgnoreRules)
                                if (string.Equals(r0.DisplayName, rn, StringComparison.OrdinalIgnoreCase)) { source = r0; break; }
                            if (source != null) break;
                        }
                        if (source == null)
                        {
                            warnings.Add("'" + name + "': ignore rule '" + rn + "' not added - no test in this document has it to copy " +
                                         "(the Navisworks API cannot create rules). Set it in Clash Detective > Rules.");
                            continue;
                        }
                        var copy = source.CreateCopy();
                        copy.IsEnabled = rr.Bool("enabled", true);
                        test.IgnoreRules.Add(copy);
                        applied.Add(rn + (copy.IsEnabled ? "" : " (disabled)"));
                    }
                    action["ignore_rules"] = applied;
                }
                action["action"] = sidesOk ? "create" : "create (incomplete sides, see warnings)";
                actions.Add(action);
                if (dryRun) continue;
                doc.GetClash().TestsData.TestsAddCopy(doc.GetClash().TestsData.Value.TestsRoot, test);
                existingTests = ClashHandlers.AllTests(doc.GetClash());   // an edit replaces the stored test objects
                testsCreated++;
            }

            return new Dictionary<string, object>
            {
                { "dry_run", dryRun }, { "on_conflict", onConflict }, { "actions", actions }, { "warnings", warnings },
                { "sets_created", setsCreated }, { "clash_tests_created", testsCreated }, { "skipped", skipped },
                { "source_document", t.Str("source_document") }, { "source_units", t.Str("source_units") },
                { "document_units", doc.Units.ToString() },
                { "next", dryRun ? "Review the actions, then call again with dry_run=false." : "Run the imported tests with run_clash_test (needs confirmation)." }
            };
        }
    }
}
