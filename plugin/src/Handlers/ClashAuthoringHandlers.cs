using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Phase 2 "Close the clash loop": author tests, triage results, group results, report data.
    /// Edits go through DocumentClashTests.Tests* methods (undo-aware) and are late-bound so a renamed
    /// member surfaces as UNSUPPORTED (see probe_api) instead of breaking the plugin.
    /// </summary>
    internal static class ClashAuthoringHandlers
    {
        // ================================================================== selections

        private sealed class Side
        {
            public ModelItemCollection Items = new ModelItemCollection();
            public SavedItem Set;
            public string Description;
        }

        private static Side ResolveSide(Document doc, ItemIndex index, Params side, string label)
        {
            if (side == null) throw new RpcException("INVALID_PARAMS", label + " is required.");
            var result = new Side();
            var setRef = side.Str("set");
            if (setRef != null)
            {
                var entries = ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets)).Where(e => e.Item is SelectionSet).ToList();
                List<ViewpointHandlers.SavedEntry> ambiguous;
                var hit = ViewpointHandlers.FindSet(entries, setRef, out ambiguous);
                if (ambiguous != null)
                    throw new RpcException("AMBIGUOUS", label + ": " + ambiguous.Count + " sets are named '" + setRef + "'.",
                        "Use the full path: " + string.Join(" | ", ambiguous.Take(10).Select(b => b.Path)));
                if (hit == null)
                    throw new RpcException("NOT_FOUND", label + ": no selection/search set '" + setRef + "'.", "Use list_selection_sets.");
                var set = (SelectionSet)hit.Item;
                result.Set = set;
                foreach (ModelItem i in set.GetSelectedItems(doc)) result.Items.Add(i);
                result.Description = "set '" + hit.Path + "' (" + result.Items.Count + " items now)";
                return result;
            }

            var notFound = new List<string>();
            Dictionary<string, object> res;
            var targets = Nw.ResolveTargets(doc, index, side, notFound, 5000000, out res);
            foreach (var t in targets) result.Items.Add(t);
            result.Description = targets.Count + " explicit items";
            return result;
        }

        private static string ApplySide(Document doc, ClashSelection clashSel, Side side, bool linkSets)
        {
            if (linkSets && side.Set != null)
            {
                try
                {
                    var sources = new SelectionSourceCollection();
                    sources.Add(doc.SelectionSets.CreateSelectionSource(side.Set));
                    clashSel.Selection.CopyFrom(sources);
                    return "linked to " + side.Description + " (updates when the set changes)";
                }
                catch (Exception ex)
                {
                    Log.Write("Set link failed, using explicit items: " + ex.Message);
                }
            }
            clashSel.Selection.CopyFrom(side.Items);
            return side.Description + (side.Set != null ? " (copied as explicit items)" : "");
        }

        private static ClashTestFolder Root(Document doc)
        {
            return doc.GetClash().TestsData.Value.TestsRoot;
        }

        private static string CurrentUser()
        {
            return Environment.UserName;
        }

        private static DocumentClashTests Tests(Document doc)
        {
            return doc.GetClash().TestsData;
        }

        private static ClashTest Refetch(Document doc, Guid guid)
        {
            var t = ClashHandlers.AllTests(doc.GetClash()).FirstOrDefault(x => x.Guid == guid);
            if (t == null) throw new RpcException("NOT_FOUND", "The clash test disappeared while editing.", "Re-list the tests.");
            return t;
        }

        // ================================================================== create / update / delete tests

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object CreateClashTest(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var name = p.RequireStr("name");
            if (ClashHandlers.AllTests(doc.GetClash()).Any(t => string.Equals(t.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException("ALREADY_EXISTS", "A clash test named '" + name + "' already exists.", "Use update_clash_test or another name.");

            var a = ResolveSide(doc, index, p.Obj("selection_a"), "selection_a");
            var b = ResolveSide(doc, index, p.Obj("selection_b"), "selection_b");
            var type = p.Str("test_type", "hard");
            var tol = p.Dbl("tolerance");
            if (tol.HasValue && tol.Value < 0) throw new RpcException("INVALID_PARAMS", "tolerance must be >= 0.");

            var result = new Dictionary<string, object>
            {
                { "name", name }, { "test_type", type }, { "tolerance", tol },
                { "selection_a", a.Description }, { "selection_b", b.Description },
                { "dry_run", p.Bool("dry_run", false) }
            };
            if (a.Items.Count == 0 || b.Items.Count == 0)
                result["warning"] = "One side is empty; the test would find nothing.";
            if (p.Bool("dry_run", false)) return result;

            var test = new ClashTest { DisplayName = name };
            test.TestType = (ClashTestType)Late.EnumValue(typeof(ClashTestType), type);
            if (tol.HasValue) test.Tolerance = tol.Value;
            bool link = p.Bool("link_sets", true);
            result["selection_a"] = ApplySide(doc, test.SelectionA, a, link);
            result["selection_b"] = ApplySide(doc, test.SelectionB, b, link);
            Tests(doc).TestsAddCopy(Root(doc), test);

            var created = ClashHandlers.AllTests(doc.GetClash()).FirstOrDefault(t => t.DisplayName == name);
            result["created"] = created != null;
            if (created != null) result["test"] = ClashHandlers.TestSummary(created);
            result["next"] = "Run it with run_clash_test (needs the user's confirmation).";
            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object UpdateClashTest(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var test = ClashHandlers.FindTest(doc.GetClash(), p);
            var copy = (ClashTest)test.CreateCopy();

            var changes = new List<string>();
            var newName = p.Str("new_name");
            if (newName != null)
            {
                if (ClashHandlers.AllTests(doc.GetClash()).Any(t => t.Guid != test.Guid && string.Equals(t.DisplayName, newName, StringComparison.OrdinalIgnoreCase)))
                    throw new RpcException("ALREADY_EXISTS", "Another test is already named '" + newName + "'.");
                copy.DisplayName = newName;
                changes.Add("name → " + newName);
            }
            var type = p.Str("test_type");
            if (type != null) { copy.TestType = (ClashTestType)Late.EnumValue(typeof(ClashTestType), type); changes.Add("type → " + type); }
            var tol = p.Dbl("tolerance");
            if (tol.HasValue)
            {
                if (tol.Value < 0) throw new RpcException("INVALID_PARAMS", "tolerance must be >= 0.");
                copy.Tolerance = tol.Value;
                changes.Add("tolerance → " + tol.Value);
            }
            bool link = p.Bool("link_sets", true);
            if (p.Has("selection_a")) changes.Add("selection A → " + ApplySide(doc, copy.SelectionA, ResolveSide(doc, index, p.Obj("selection_a"), "selection_a"), link));
            if (p.Has("selection_b")) changes.Add("selection B → " + ApplySide(doc, copy.SelectionB, ResolveSide(doc, index, p.Obj("selection_b"), "selection_b"), link));
            if (changes.Count == 0) throw new RpcException("INVALID_PARAMS", "Nothing to change.", "Pass new_name, test_type, tolerance, selection_a or selection_b.");

            Tests(doc).TestsEditTestFromCopy(test, copy);
            var after = Refetch(doc, test.Guid);
            return new Dictionary<string, object>
            {
                { "changes", changes }, { "test", ClashHandlers.TestSummary(after) },
                { "note", "Changing type, tolerance or selections makes existing results out of date; re-run the test." }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object DeleteClashTest(Params p)
        {
            var doc = Nw.RequireDocument();
            var test = ClashHandlers.FindTest(doc.GetClash(), p);
            var summary = ClashHandlers.TestSummary(test);
            if (!p.Bool("confirm", false))
                throw new RpcException("CONFIRMATION_REQUIRED",
                    "Deleting test '" + test.DisplayName + "' removes its " + summary["total"] + " results and their statuses/comments.",
                    "Ask the user to confirm, then call again with confirm=true.");
            Tests(doc).TestsRemove(test.Parent ?? Root(doc), test);
            return new Dictionary<string, object> { { "deleted", test.DisplayName }, { "had", summary } };
        }

        // ================================================================== result triage

        private static List<ClashHandlers.ResultRow> SelectRows(ClashTest test, Params p, out bool explicitSelection)
        {
            var rows = ClashHandlers.Flatten(test);
            var guids = new HashSet<string>(p.StrList("result_guids"), StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(p.StrList("result_names"), StringComparer.OrdinalIgnoreCase);
            var statuses = ClashHandlers.ParseStatuses(p);
            var group = p.Str("group");
            explicitSelection = guids.Count > 0 || names.Count > 0 || statuses.Count > 0 || group != null;

            IEnumerable<ClashHandlers.ResultRow> q = rows;
            if (guids.Count > 0 || names.Count > 0)
                q = q.Where(r => guids.Contains(r.Result.Guid.ToString()) || names.Contains(r.Result.DisplayName));
            if (statuses.Count > 0) q = q.Where(r => statuses.Contains(r.Result.Status.ToString().ToLowerInvariant()));
            if (group != null) q = q.Where(r => string.Equals(r.Group, group, StringComparison.OrdinalIgnoreCase));
            return q.ToList();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object UpdateClashResults(Params p)
        {
            var doc = Nw.RequireDocument();
            var test = ClashHandlers.FindTest(doc.GetClash(), p);
            bool explicitSel;
            var rows = SelectRows(test, p, out explicitSel);
            if (!explicitSel && !p.Bool("all_results", false))
                throw new RpcException("INVALID_PARAMS", "Select results with result_guids, result_names, statuses or group (or all_results=true).");
            int max = p.Int("max_results", 1000, 1, 20000);
            if (rows.Count > max)
                throw new RpcException("TOO_MANY_TARGETS", rows.Count + " results match; the limit is " + max + ".", "Narrow the selection or raise max_results.");

            var setStatus = p.Str("set_status");
            var assignTo = p.Raw("assigned_to") != null ? Convert.ToString(p.Raw("assigned_to")) : null;
            var description = p.Raw("description") != null ? Convert.ToString(p.Raw("description")) : null;
            var comment = p.Str("comment");
            if (setStatus == null && assignTo == null && description == null && comment == null)
                throw new RpcException("INVALID_PARAMS", "Nothing to change.", "Pass set_status, assigned_to, description and/or comment.");

            object statusValue = null;
            if (setStatus != null)
            {
                if (Array.IndexOf(ClashHandlers.StatusNames, setStatus.ToLowerInvariant()) < 0)
                    throw new RpcException("INVALID_PARAMS", "set_status must be one of: " + string.Join(", ", ClashHandlers.StatusNames));
                statusValue = Late.EnumValue(typeof(ClashResultStatus), setStatus);
            }

            var preview = new Dictionary<string, object>
            {
                { "test", test.DisplayName }, { "matched", rows.Count },
                { "changes", new Dictionary<string, object> { { "status", setStatus }, { "assigned_to", assignTo }, { "description", description }, { "comment", comment } } },
                { "sample", rows.Take(20).Select(r => (object)new Dictionary<string, object>
                    { { "name", r.Result.DisplayName }, { "guid", r.Result.Guid.ToString() }, { "status", r.Result.Status.ToString().ToLowerInvariant() }, { "group", r.Group } }).ToList() }
            };
            if (p.Bool("dry_run", true)) { preview["dry_run"] = true; return preview; }
            if (!p.Bool("confirm", false))
                throw new RpcException("CONFIRMATION_REQUIRED", "This would change " + rows.Count + " clash results in '" + test.DisplayName + "'.",
                    "Show the user the dry_run preview, get confirmation, then call again with confirm=true.");

            var guids = rows.Select(r => r.Result.Guid).ToList();
            var td = Tests(doc);
            var applied = new Dictionary<string, object>();
            var errors = new List<string>();

            Action<string, Action<ClashResult>> pass = (field, edit) =>
            {
                // Re-read live results before each field: edits replace the stored result objects.
                var live = new Dictionary<Guid, ClashResult>();
                foreach (var row in ClashHandlers.Flatten(Refetch(doc, test.Guid)))
                    if (!live.ContainsKey(row.Result.Guid)) live[row.Result.Guid] = row.Result;
                int n = 0;
                foreach (var g in guids)
                {
                    ClashResult r;
                    if (!live.TryGetValue(g, out r)) continue;
                    try
                    {
                        edit(r);
                        n++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add(field + ": " + ex.Message);
                        break;
                    }
                }
                applied[field] = n;
            };

            var me = CurrentUser();
            // One document transaction for the whole bulk edit: one undo step in Navisworks, and open windows are
            // notified once. Navisworks has no rollback, so Commit runs in finally (audit M8).
            using (var tx = doc.BeginTransaction("MCP: update clash results"))
            {
                try
                {
                    if (statusValue != null) pass("status", r => Compat.EditStatus(td, r, (ClashResultStatus)statusValue, me));
                    if (assignTo != null) pass("assigned_to", r => Compat.EditAssignedTo(td, r, assignTo));
                    if (description != null) pass("description", r => td.TestsEditResultDescription(r, description));
                    if (comment != null) pass("comment", r =>
                    {
                        var col = new CommentCollection(r.Comments);
                        col.Add(Compat.NewComment(comment, CommentStatus.New, me));
                        td.TestsEditResultComments(r, col);
                    });
                }
                finally { tx.Commit(); }
            }

            preview["applied"] = applied;
            if (errors.Count > 0)
            {
                preview["errors"] = errors.Distinct().ToList();
                preview["partial_write"] = true;
                preview["hint"] = "Some results were changed before the error (see 'applied'); one Ctrl+Z in Navisworks undoes the whole edit.";
            }
            preview["test_after"] = ClashHandlers.TestSummary(Refetch(doc, test.Guid));
            return preview;
        }

        // ================================================================== grouping

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object GroupClashResults(Params p)
        {
            var doc = Nw.RequireDocument();
            var test = ClashHandlers.FindTest(doc.GetClash(), p);
            var by = (p.Str("by", "level") ?? "level").ToLowerInvariant();
            var valid = new[] { "level", "grid", "level_grid", "model_pair", "item1_model", "item2_model", "property", "status", "assigned_to", "none" };
            if (Array.IndexOf(valid, by) < 0)
                throw new RpcException("INVALID_PARAMS", "by must be one of: " + string.Join(", ", valid));
            var prefix = p.Str("prefix") ?? "";
            var unassigned = p.Str("unassigned_group");  // null = leave ungroupable results loose
            var prop = p.Obj("property");
            if (by == "property" && prop == null)
                throw new RpcException("INVALID_PARAMS", "by='property' needs property {side: item1|item2, category, property}.");

            var grid = (by == "level" || by == "grid" || by == "level_grid") ? new GridLocator(doc) : null;
            if (grid != null && !grid.Available)
                throw new RpcException("NO_GRIDS", "Grid/level grouping needs grids in the document and the grid API.", "Group by model_pair or property instead.");

            var rows = ClashHandlers.Flatten(test);
            var buckets = new SortedDictionary<string, List<ClashResult>>(StringComparer.OrdinalIgnoreCase);
            var loose = new List<ClashResult>();
            foreach (var row in rows.OrderBy(r => r.Result.Distance))
            {
                var key = by == "none" ? null : KeyFor(doc, row.Result, by, grid, prop);
                if (string.IsNullOrEmpty(key))
                {
                    if (by != "none" && unassigned != null) key = unassigned;
                    else { loose.Add(row.Result); continue; }
                }
                key = prefix + key;
                List<ClashResult> list;
                if (!buckets.TryGetValue(key, out list)) { list = new List<ClashResult>(); buckets[key] = list; }
                list.Add(row.Result);
            }

            var preview = new Dictionary<string, object>
            {
                { "test", test.DisplayName }, { "by", by }, { "total_results", rows.Count },
                { "group_count", buckets.Count }, { "ungrouped", loose.Count },
                { "groups", buckets.Take(200).Select(kv => (object)new Dictionary<string, object> { { "name", kv.Key }, { "count", kv.Value.Count } }).ToList() }
            };
            if (p.Bool("dry_run", true)) { preview["dry_run"] = true; return preview; }
            if (!p.Bool("confirm", false))
                throw new RpcException("CONFIRMATION_REQUIRED",
                    "Regrouping replaces the existing groups of '" + test.DisplayName + "' (statuses, assignees and comments are kept).",
                    "Show the dry_run preview, get the user's confirmation, then call again with confirm=true.");

            var copy = (ClashTest)test.CreateCopy();
            copy.Children.Clear();
            foreach (var kv in buckets)
            {
                var g = new ClashResultGroup { DisplayName = kv.Key };
                foreach (var r in kv.Value) g.Children.Add(r.CreateCopy());
                copy.Children.Add(g);
            }
            foreach (var r in loose) copy.Children.Add(r.CreateCopy());
            Tests(doc).TestsEditTestFromCopy(test, copy);

            preview["applied"] = true;
            preview["test_after"] = ClashHandlers.TestSummary(Refetch(doc, test.Guid));
            return preview;
        }

        private static string KeyFor(Document doc, ClashResult r, string by, GridLocator grid, Params prop)
        {
            switch (by)
            {
                case "level":
                case "grid":
                case "level_grid":
                {
                    Point3D c = null;
                    try { c = r.Center; } catch { }
                    var loc = c != null ? grid.Locate(c) : null;
                    if (loc == null) return null;
                    if (by == "level") return loc.Level;
                    if (by == "grid") return loc.Grid;
                    return loc.Label;
                }
                case "model_pair":
                {
                    var m1 = ModelName(doc, r.Item1);
                    var m2 = ModelName(doc, r.Item2);
                    if (m1 == null && m2 == null) return null;
                    var pair = new[] { m1 ?? "?", m2 ?? "?" }.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                    return pair[0] + " vs " + pair[1];
                }
                case "item1_model": return ModelName(doc, r.Item1);
                case "item2_model": return ModelName(doc, r.Item2);
                case "status": return r.Status.ToString();
                case "assigned_to": return Compat.AssignedTo(r);
                case "property":
                {
                    var item = (prop.Str("side", "item1") ?? "item1").ToLowerInvariant() == "item2" ? r.Item2 : r.Item1;
                    if (item == null) return null;
                    var dp = Nw.FindPropertyUp(item, prop.RequireStr("category"), prop.RequireStr("property"),
                        (prop.Str("match_by", "display_name") ?? "") == "internal_name");
                    if (dp == null) return null;
                    var v = Nw.Display(dp.Value);
                    return string.IsNullOrWhiteSpace(v) ? null : Nw.Truncate(v.Trim(), 120);
                }
                default:
                    return null;
            }
        }

        /// <summary>Metres per document unit, for minimum framing sizes.</summary>
        private static double MetresPerUnit(Document doc)
        {
            var m = MetresPerUnit(doc.Units.ToString());
            return m > 0 ? m : 1.0;
        }

        /// <summary>Metres per unit for a Units enum name (any case); 0 when the name is not a known linear unit.</summary>
        internal static double MetresPerUnit(string unitsName)
        {
            switch ((unitsName ?? "").Trim().ToLowerInvariant())
            {
                case "micrometers": return 0.000001;
                case "millimeters": return 0.001;
                case "centimeters": return 0.01;
                case "meters": return 1.0;
                case "kilometers": return 1000.0;
                case "microinches": return 0.0000000254;
                case "mils": return 0.0000254;
                case "inches": return 0.0254;
                case "feet": return 0.3048;
                case "yards": return 0.9144;
                case "miles": return 1609.344;
                default: return 0.0;
            }
        }

        /// <summary>
        /// Report snapshot per clash: section box and zoom around the two clashing items, Item 1 red and Item 2 green
        /// (temporary colours), rendered with View.GenerateImage. The user's viewpoint, sectioning and the two items'
        /// temporary colours are restored afterwards.
        /// </summary>
        private static int CaptureFramed(Document doc, List<ClashHandlers.ResultRow> rows, List<Dictionary<string, object>> output,
                                         int maxImages, int w, int h, out string imageError)
        {
            imageError = null;
            var view = doc.ActiveView;
            if (view == null) { imageError = "No active 3D view."; return 0; }
            var savedVp = doc.CurrentViewpoint.CreateCopy();
            string savedClip = null;
            try { savedClip = view.GetClippingPlanes(); } catch { }
            double minPad = 1.0 / MetresPerUnit(doc);   // at least ~1 m of context around the clash
            var red = new Color(1.0, 0.0, 0.0);
            var green = new Color(0.0, 0.75, 0.0);
            int captured = 0;
            try
            {
                for (int i = 0; i < rows.Count && captured < maxImages; i++)
                {
                    var r = rows[i].Result;
                    var items = new List<ModelItem>();
                    if (r.Item1 != null) items.Add(r.Item1);
                    if (r.Item2 != null) items.Add(r.Item2);
                    var box = Nw.BoxOf(items);
                    if (box == null)
                    {
                        Point3D c = null;
                        try { c = r.Center; } catch { }
                        if (c == null) continue;
                        box = new BoundingBox3D(c, c);
                    }
                    // Frame on the clash point: crop long members (a 20 m pipe) to the region around the contact.
                    Point3D centre = null;
                    try { centre = r.Center; } catch { }
                    if (centre != null)
                    {
                        double half = Math.Max(minPad * 1.5, 0);
                        var focus = new BoundingBox3D(
                            new Point3D(Math.Max(box.Min.X, centre.X - half), Math.Max(box.Min.Y, centre.Y - half), Math.Max(box.Min.Z, centre.Z - half)),
                            new Point3D(Math.Min(box.Max.X, centre.X + half), Math.Min(box.Max.Y, centre.Y + half), Math.Min(box.Max.Z, centre.Z + half)));
                        if (Nw.IsValid(focus)) box = focus;
                    }
                    box = Nw.Pad(box, 40, minPad);
                    try
                    {
                        view.TrySetClippingPlanes(ViewHandlers.BoxJson(box));
                        ViewHandlers.ZoomTo(doc, Nw.Pad(box, 5));
                        if (r.Item1 != null) doc.Models.OverrideTemporaryColor(new[] { r.Item1 }, red);
                        if (r.Item2 != null) doc.Models.OverrideTemporaryColor(new[] { r.Item2 }, green);
                        var bmp = view.GenerateImage(ImageGenerationStyle.Scene, w, h, true);
                        try
                        {
                            doc.Models.ResetTemporaryMaterials(items);
                        }
                        catch
                        {
                            if (bmp != null) bmp.Dispose();
                            throw;
                        }
                        if (bmp == null) continue;
                        string mime;
                        output[i]["image_base64"] = ViewHandlers.Encode(bmp, "jpeg", 80, out mime);
                        output[i]["image_mime"] = mime;
                        captured++;
                    }
                    catch (Exception ex)
                    {
                        try { doc.Models.ResetTemporaryMaterials(items); } catch { }
                        imageError = ex.Message;
                        break;
                    }
                }
            }
            finally
            {
                try { doc.CurrentViewpoint.CopyFrom(savedVp); } catch { }
                try
                {
                    if (!string.IsNullOrEmpty(savedClip)) view.TrySetClippingPlanes(savedClip);
                    else view.TrySetClippingPlanes(ViewHandlers.ClippingOffJson);
                }
                catch { }
            }
            return captured;
        }

        private static string ModelName(Document doc, ModelItem item)
        {
            if (item == null) return null;
            // Inside an NWD/NWF the discipline is the nested file (NWC/RVT), not the single appended root.
            var nested = Nw.SourceFileOf(item);
            if (nested != null) return nested;
            int i = Nw.ModelIndexOf(doc, item);
            return i >= 0 ? Nw.Name(doc.Models[i].RootItem) : null;
        }

        // ================================================================== report data (+ snapshots)

        /// <summary>
        /// Moves snapshots out of the reply into %TEMP%\NavisworksMcp\report-*\ (audit M14): rows keep "image_file"
        /// instead of a base64 string. The MCP server reads them into the report and deletes the folder.
        /// </summary>
        private static string ImagesToFiles(List<Dictionary<string, object>> output)
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NavisworksMcp", "report-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            int n = 0;
            foreach (var row in output)
            {
                object b64;
                if (!row.TryGetValue("image_base64", out b64) || !(b64 is string)) continue;
                var ext = string.Equals(row.ContainsKey("image_mime") ? row["image_mime"] as string : null, "image/png", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";
                var file = System.IO.Path.Combine(dir, "clash_" + (n++).ToString("D4", CultureInfo.InvariantCulture) + ext);
                System.IO.File.WriteAllBytes(file, Convert.FromBase64String((string)b64));
                row.Remove("image_base64");
                row["image_file"] = file;
            }
            return dir;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ClashReportData(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var test = ClashHandlers.FindTest(doc.GetClash(), p);
            int maxResults = p.Int("max_results", 2000, 1, 20000);
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int pageSize = p.Int("limit", 20000, 1, 20000);
            bool toFiles = string.Equals(p.Str("image_output"), "files", StringComparison.OrdinalIgnoreCase);
            bool images = p.Bool("include_images", true);
            int maxImages = p.Int("max_images", 30, 0, 200);
            int w = p.Int("image_width", 800, 200, 1600);
            int h = p.Int("image_height", 500, 150, 1200);
            var statuses = ClashHandlers.ParseStatuses(p);

            var rows = ClashHandlers.Flatten(test);
            if (statuses.Count > 0) rows = rows.Where(r => statuses.Contains(r.Result.Status.ToString().ToLowerInvariant())).ToList();
            bool truncated = rows.Count > maxResults;
            rows = rows.Take(maxResults).ToList();
            int total = rows.Count;
            // Paging (audit M14): rows offset..offset+limit; snapshots only for the first max_images rows overall.
            rows = rows.Skip(offset).Take(pageSize).ToList();
            maxImages = Math.Max(0, maxImages - offset);

            var grid = new GridLocator(doc);
            var output = rows.Select(r => ClashHandlers.BuildRow(r, index, grid, true)).ToList();

            int captured = 0;
            string imageError = null;
            var mode = (p.Str("image_mode") ?? "framed").ToLowerInvariant();
            if (images && maxImages > 0)
            {
                if (mode == "native")
                {
                    var td = Tests(doc);
                    for (int i = 0; i < rows.Count && captured < maxImages; i++)
                    {
                        try
                        {
                            var bmp = td.TestsImageForResult(rows[i].Result, ImageGenerationStyle.Scene, w, h);
                            if (bmp == null) continue;
                            string mime;
                            output[i]["image_base64"] = ViewHandlers.Encode(bmp, "jpeg", 75, out mime);
                            output[i]["image_mime"] = mime;
                            captured++;
                        }
                        catch (Exception ex) { imageError = ex.Message; break; }
                    }
                }
                else
                    captured = CaptureFramed(doc, rows, output, maxImages, w, h, out imageError);
            }
            string imageFolder = toFiles && captured > 0 ? ImagesToFiles(output) : null;
            return new Dictionary<string, object>
            {
                { "test", ClashHandlers.TestSummary(test) },
                { "total_results", total },
                { "offset", offset },
                { "has_more", offset + output.Count < total },
                { "image_folder", imageFolder },
                { "document", doc.Title },
                { "document_units", doc.Units.ToString() },
                { "generated", DateTime.Now.ToString("yyyy-MM-dd HH:mm") },
                { "status_filter", statuses.ToList() },
                { "result_count", output.Count },
                { "truncated", truncated },
                { "images_captured", captured },
                { "image_error", imageError },
                { "image_mode", mode },
                { "image_legend", mode == "native" ? "Clash Detective result view (Item 1 / Item 2 highlighted as set in Clash Detective)"
                                                   : "Section box around the clash; Item 1 red, Item 2 green" },
                { "results", output }
            };
        }
    }
}
