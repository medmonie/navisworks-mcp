using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Timeliner;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Phase 4 "TimeLiner 4D QA": read the task tree, find model geometry that no task covers, check task links and
    /// dates, create tasks from sets or schedule rows, list data sources. Facts only: the tools report what is linked
    /// and scheduled; whether a sequence is buildable is the planner's call. In its own class so a missing
    /// Timeliner assembly disables only these tools.
    /// </summary>
    internal static class TimelinerHandlers
    {
        internal sealed class TaskEntry
        {
            public TimelinerTask Task;
            public GroupItem Parent;   // null = top level
            public int Index;          // position in Parent / top level
            public string Path;        // "Phase 1/Level 2/Slab"
            public string IndexPath;   // "0/3/1"
            public int Depth;
            public TaskEntry ParentEntry;
            public bool IsLeaf;
        }

        private static DocumentTimeliner Tl(Document doc)
        {
            DocumentTimeliner tl;
            try { tl = doc.GetTimeliner(); }
            catch (System.IO.FileNotFoundException)
            {
                throw new RpcException("TIMELINER_UNAVAILABLE", "The TimeLiner assembly is not available in this Navisworks product.");
            }
            if (tl == null) throw new RpcException("TIMELINER_UNAVAILABLE", "TimeLiner is not available for this document.");
            return tl;
        }

        internal static List<TaskEntry> Flatten(DocumentTimeliner tl)
        {
            var list = new List<TaskEntry>();
            Walk(tl.Tasks, null, null, null, "", 0, list);
            return list;
        }

        private static void Walk(SavedItemCollection items, GroupItem parent, TaskEntry parentEntry, string parentPath, string parentIdx, int depth, List<TaskEntry> list)
        {
            int i = 0;
            foreach (SavedItem si in items)
            {
                var t = si as TimelinerTask;
                if (t != null)
                {
                    var name = string.IsNullOrEmpty(t.DisplayName) ? "(unnamed)" : t.DisplayName;
                    var e = new TaskEntry
                    {
                        Task = t, Parent = parent, Index = i, Depth = depth, ParentEntry = parentEntry,
                        Path = NamePath.Join(parentPath, name),
                        IndexPath = parentIdx.Length == 0 ? i.ToString(CultureInfo.InvariantCulture) : parentIdx + "/" + i
                    };
                    e.IsLeaf = t.Children.Count == 0;
                    list.Add(e);
                    if (!e.IsLeaf) Walk(t.Children, t, e, e.Path, e.IndexPath, depth + 1, list);
                }
                i++;
            }
        }

        private static string Date(DateTime? d)
        {
            return d.HasValue ? d.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        }

        private static string SelectionKind(TimelinerSelection s)
        {
            if (s == null || s.IsClear) return "none";
            if (s.HasSelectionSources) return "sets";
            if (s.HasSearch) return "search";
            if (s.HasExplicitSelection) return "explicit";
            return "other";
        }

        private static Dictionary<string, object> Describe(Document doc, TaskEntry e, bool counts)
        {
            var t = e.Task;
            var d = new Dictionary<string, object>
            {
                { "name", t.DisplayName }, { "path", e.Path }, { "index_path", e.IndexPath }, { "depth", e.Depth },
                { "guid", t.Guid == Guid.Empty ? null : t.Guid.ToString() }, { "display_id", t.DisplayId }, { "is_leaf", e.IsLeaf },
                { "enabled", t.IsEnabled }, { "task_type", t.SimulationTaskTypeName },
                { "planned_start", Date(t.PlannedStartDate) }, { "planned_end", Date(t.PlannedEndDate) },
                { "actual_start", Date(t.ActualStartDate) }, { "actual_end", Date(t.ActualEndDate) },
                { "progress_percent", t.ProgressPercent }, { "status", t.TaskStatus.ToString() },
                { "data_source", t.DataSourceName }
            };
            var sel = t.Selection;
            d["attached"] = SelectionKind(sel);
            try { if (sel != null && !sel.IsClear) d["attached_to"] = sel.DisplayString; } catch { }
            if (counts && sel != null && !sel.IsClear)
            {
                try { d["attached_item_count"] = sel.GetSelectedItems(doc).Count; }
                catch (Exception ex) { d["attached_item_count_error"] = ex.Message; }
            }
            return d;
        }

        // ================================================================== list_timeliner_tasks

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ListTasks(Params p)
        {
            var doc = Nw.RequireDocument();
            var tl = Tl(doc);
            var all = Flatten(tl);
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 100, 1, 1000);
            bool counts = p.Bool("include_counts", false);
            bool leavesOnly = p.Bool("leaves_only", false);
            var text = p.Str("name_contains");
            var filtered = all.Where(e => (!leavesOnly || e.IsLeaf) &&
                (text == null || (e.Task.DisplayName ?? "").IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            var result = Nw.Page(filtered.Count, offset, limit);
            result["task_total"] = all.Count;
            result["tasks"] = filtered.Skip(offset).Take(limit).Select(e => (object)Describe(doc, e, counts)).ToList();
            var dates = all.Where(e => e.Task.PlannedStartDate.HasValue).Select(e => e.Task.PlannedStartDate.Value).ToList();
            var ends = all.Where(e => e.Task.PlannedEndDate.HasValue).Select(e => e.Task.PlannedEndDate.Value).ToList();
            if (dates.Count > 0) result["planned_from"] = Date(dates.Min());
            if (ends.Count > 0) result["planned_to"] = Date(ends.Max());
            result["task_types"] = tl.SimulationTaskTypes.Cast<SavedItem>().Select(s => (object)s.DisplayName).ToList();
            result["data_source_count"] = tl.DataSources.Count;
            return result;
        }

        // ================================================================== find_unattached_items

        private static HashSet<ModelItem> AttachedItems(Document doc, List<TaskEntry> tasks, bool includeDisabled, Dictionary<ModelItem, int> useCount)
        {
            var set = new HashSet<ModelItem>();
            foreach (var e in tasks)
            {
                if (!includeDisabled && !e.Task.IsEnabled) continue;
                var sel = e.Task.Selection;
                if (sel == null || sel.IsClear) continue;
                ModelItemCollection items;
                try { items = sel.GetSelectedItems(doc); } catch { continue; }
                foreach (ModelItem i in items)
                {
                    set.Add(i);
                    if (useCount != null)
                    {
                        int n;
                        useCount[i] = useCount.TryGetValue(i, out n) ? n + 1 : 1;
                    }
                }
            }
            return set;
        }

        private static bool Covered(ModelItem item, HashSet<ModelItem> attached)
        {
            for (var cur = item; cur != null; cur = cur.Parent)
                if (attached.Contains(cur)) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object FindUnattachedItems(Params p)
        {
            var doc = Nw.RequireDocument();
            var tl = Tl(doc);
            var index = new ItemIndex(doc);
            var tasks = Flatten(tl);
            var attached = AttachedItems(doc, tasks, p.Bool("include_disabled_tasks", false), null);
            var scope = Nw.ResolveScope(index, p.Str("scope_item_id"));
            int summaryDepth = p.Int("summary_depth", 2, 1, 6);

            // Non-physical Selection Tree branches (Revit categories exported as lines/boundaries) are not work to
            // schedule; skipped by default so they do not drown the real gaps. Matched by node name, case-insensitive.
            var excluded = new HashSet<string>(p.Has("exclude_categories") ? (IEnumerable<string>)p.StrList("exclude_categories") : DefaultNonPhysical,
                StringComparer.OrdinalIgnoreCase);

            // One top-down pass: a node is covered if it or any ancestor is attached to a task; the flag is carried
            // down instead of walking each geometry item's ancestors (was ~25 s on 40k items).
            int geometry = 0, excludedGeometry = 0;
            var unattached = new List<ModelItem>();
            var summary = new Dictionary<string, int>(StringComparer.Ordinal);
            var excludedSummary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<Tuple<ModelItem, bool, string[], string>>();  // item, covered, names below root, excluded-by
            if (scope != null)
            {
                bool cov = Covered(scope, attached);
                var chain = new List<string>();
                for (var cur = scope; cur != null; cur = cur.Parent) chain.Add(Nw.Name(cur));
                chain.Reverse();
                string ex = chain.Skip(1).FirstOrDefault(n => excluded.Contains(n));
                stack.Push(Tuple.Create(scope, cov, chain.Skip(1).ToArray(), ex));
            }
            else
                foreach (Model m in doc.Models)
                    stack.Push(Tuple.Create(m.RootItem, attached.Contains(m.RootItem), new string[0], (string)null));

            while (stack.Count > 0)
            {
                var t = stack.Pop();
                var item = t.Item1;
                bool covered = t.Item2 || attached.Contains(item);
                if (item.HasGeometry)
                {
                    if (t.Item4 != null)
                    {
                        excludedGeometry++;
                        int en;
                        excludedSummary[t.Item4] = excludedSummary.TryGetValue(t.Item4, out en) ? en + 1 : 1;
                    }
                    else
                    {
                        geometry++;
                        if (!covered)
                        {
                            unattached.Add(item);
                            var key = string.Join(" > ", t.Item3.Take(summaryDepth));
                            int n;
                            summary[key] = summary.TryGetValue(key, out n) ? n + 1 : 1;
                        }
                    }
                }
                // push children last-first so they pop in Selection Tree order
                foreach (ModelItem child in item.Children.Reverse())
                {
                    var cname = Nw.Name(child);
                    var childNames = t.Item3.Length < 8 ? t.Item3.Concat(new[] { cname }).ToArray() : t.Item3;
                    var ex = t.Item4 ?? (excluded.Contains(cname) ? cname : null);
                    stack.Push(Tuple.Create(child, covered, childNames, ex));
                }
            }
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 50, 1, 500);
            var result = Nw.Page(unattached.Count, offset, limit);
            result["geometry_items"] = geometry;
            result["unattached_items"] = unattached.Count;
            result["excluded_geometry_items"] = excludedGeometry;
            result["excluded_by_category"] = excludedSummary;
            result["attached_percent"] = geometry == 0 ? 0 : Math.Round(100.0 * (geometry - unattached.Count) / geometry, 1);
            result["task_count"] = tasks.Count;
            result["summary"] = summary.OrderByDescending(kv => kv.Value).Take(p.Int("summary_limit", 50, 1, 500))
                .Select(kv => (object)new Dictionary<string, object> { { "group", kv.Key }, { "count", kv.Value } }).ToList();
            result["items"] = unattached.Skip(offset).Take(limit).Select(i =>
            {
                var d = Nw.Summary(i, index, p.Bool("include_paths", true));
                d["element"] = Nw.ElementSummary(i, index);
                return (object)d;
            }).ToList();
            if (p.Bool("select_in_navisworks", false))
            {
                var col = Nw.ToCollection(unattached);
                doc.CurrentSelection.CopyFrom(col);
                result["selected"] = col.Count;
            }
            return result;
        }

        /// <summary>Selection Tree branches that are not physical work (MEP centre lines, boundaries, annotation, spaces).</summary>
        internal static readonly string[] DefaultNonPhysical =
        {
            "Center line", "Center Line", "Centerline", "<Area Based Load Boundary>", "<Room Separation>", "<Space Separation>",
            "<Area Boundary>", "<Sketch>", "Lines", "Rooms", "Spaces", "MEP Spaces", "Areas", "HVAC Zones", "Levels", "Grids",
            "Analytical Nodes", "Analytical Links", "Analytical Members", "Analytical Panels", "Cameras", "Reference Planes"
        };

        // ================================================================== check_task_links

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object CheckTaskLinks(Params p)
        {
            var doc = Nw.RequireDocument();
            var tl = Tl(doc);
            var tasks = Flatten(tl);
            bool checkOverlaps = p.Bool("check_overlaps", true);
            var typeNames = new HashSet<string>(tl.SimulationTaskTypes.Cast<SavedItem>().Select(s => s.DisplayName), StringComparer.OrdinalIgnoreCase);

            var issues = new List<Dictionary<string, object>>();
            Action<TaskEntry, string, string> add = (e, code, detail) => issues.Add(new Dictionary<string, object>
            {
                { "issue", code }, { "task", e.Path }, { "index_path", e.IndexPath }, { "display_id", e.Task.DisplayId }, { "detail", detail }
            });

            foreach (var e in tasks)
            {
                var t = e.Task;
                if (!t.IsEnabled) { if (p.Bool("report_disabled", true)) add(e, "disabled", "Task is not active in the simulation."); continue; }
                var sel = t.Selection;
                if (e.IsLeaf)
                {
                    if (sel == null || sel.IsClear) add(e, "no_attachment", "Leaf task has no model items attached.");
                    else
                    {
                        int n = -1;
                        try { n = sel.GetSelectedItems(doc).Count; } catch (Exception ex) { add(e, "broken_attachment", ex.Message); }
                        if (n == 0) add(e, "empty_attachment", "Attached " + SelectionKind(sel) + " '" + Safe(() => sel.DisplayString) + "' resolves to 0 items (deleted set or changed model?).");
                    }
                    if (string.IsNullOrEmpty(t.SimulationTaskTypeName)) add(e, "no_task_type", "Task type is empty; the simulation will not show it.");
                    else if (!typeNames.Contains(t.SimulationTaskTypeName)) add(e, "unknown_task_type", "Task type '" + t.SimulationTaskTypeName + "' is not defined in the Configure tab.");
                }
                if (!t.PlannedStartDate.HasValue || !t.PlannedEndDate.HasValue)
                    add(e, "missing_planned_dates", "Planned start/end missing.");
                else if (t.PlannedEndDate.Value < t.PlannedStartDate.Value)
                    add(e, "planned_end_before_start", Date(t.PlannedStartDate) + " -> " + Date(t.PlannedEndDate));
                if (t.ActualStartDate.HasValue && t.ActualEndDate.HasValue && t.ActualEndDate.Value < t.ActualStartDate.Value)
                    add(e, "actual_end_before_start", Date(t.ActualStartDate) + " -> " + Date(t.ActualEndDate));
                var pe = e.ParentEntry;
                if (pe != null && t.PlannedStartDate.HasValue && t.PlannedEndDate.HasValue &&
                    pe.Task.PlannedStartDate.HasValue && pe.Task.PlannedEndDate.HasValue &&
                    (t.PlannedStartDate.Value < pe.Task.PlannedStartDate.Value || t.PlannedEndDate.Value > pe.Task.PlannedEndDate.Value))
                    add(e, "outside_parent_dates", "Planned " + Date(t.PlannedStartDate) + "-" + Date(t.PlannedEndDate) +
                        " is outside parent '" + pe.Path + "' (" + Date(pe.Task.PlannedStartDate) + "-" + Date(pe.Task.PlannedEndDate) + ").");
            }

            int overlapItems = 0, sharedGroups = 0;
            if (checkOverlaps)
            {
                // Geometry that two or more leaf tasks animate (often double counting, sometimes intended, e.g. temporary works).
                var perTask = new Dictionary<ModelItem, List<TaskEntry>>();
                foreach (var e in tasks.Where(x => x.IsLeaf && x.Task.IsEnabled))
                {
                    var sel = e.Task.Selection;
                    if (sel == null || sel.IsClear) continue;
                    ModelItemCollection items;
                    try { items = sel.GetSelectedItems(doc); } catch { continue; }
                    var geo = new HashSet<ModelItem>();
                    foreach (ModelItem i in items)
                        foreach (var g in i.DescendantsAndSelf) if (g.HasGeometry) geo.Add(g);
                    foreach (var g in geo)
                    {
                        List<TaskEntry> l;
                        if (!perTask.TryGetValue(g, out l)) perTask[g] = l = new List<TaskEntry>();
                        l.Add(e);
                    }
                }
                var pairs = new Dictionary<string, int>();
                foreach (var kv in perTask.Where(kv => kv.Value.Count > 1))
                {
                    overlapItems++;
                    var key = string.Join(" | ", kv.Value.Select(x => x.Path).Distinct().OrderBy(x => x));
                    int n;
                    pairs[key] = pairs.TryGetValue(key, out n) ? n + 1 : 1;
                }
                sharedGroups = pairs.Count;   // counted before the 100-issue cap (audit L12)
                foreach (var kv in pairs.OrderByDescending(x => x.Value).Take(100))
                    issues.Add(new Dictionary<string, object>
                    {
                        { "issue", "shared_geometry" }, { "task", kv.Key }, { "detail", kv.Value + " geometry items are attached to all of these tasks." }
                    });
            }

            var counts = issues.GroupBy(i => (string)i["issue"]).ToDictionary(g => g.Key, g => (object)g.Count());
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 200, 1, 2000);
            var result = Nw.Page(issues.Count, offset, limit);
            result["task_count"] = tasks.Count;
            result["leaf_task_count"] = tasks.Count(e => e.IsLeaf);
            result["issue_counts"] = counts;
            result["shared_geometry_items"] = overlapItems;
            result["shared_geometry_task_groups"] = sharedGroups;
            result["issues"] = issues.Skip(offset).Take(limit).Cast<object>().ToList();
            return result;
        }

        private static string Safe(Func<string> f)
        {
            try { return f(); } catch { return "?"; }
        }

        // ================================================================== create_timeliner_tasks

        private static DateTime? ParseDate(Params row, string key, string format, List<string> errors, string label)
        {
            var s = row.Str(key);
            if (string.IsNullOrWhiteSpace(s)) return null;
            DateTime d;
            if (format != null)
            {
                if (DateTime.TryParseExact(s.Trim(), format, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out d)) return d;
            }
            else if (DateTime.TryParseExact(s.Trim(), new[] { "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ssZ", "o" },
                         CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out d)) return d;
            errors.Add(label + ": cannot read " + key + " '" + s + "'" + (format != null ? " with format '" + format + "'" : " (use yyyy-MM-dd or pass date_format)") + ".");
            return null;
        }

        private static TaskEntry FindTask(List<TaskEntry> tasks, string reference)
        {
            if (string.IsNullOrWhiteSpace(reference)) return null;
            var r = reference.Trim();
            // TimeLiner tasks usually have an empty GUID: never match the all-zero GUID (audit L12).
            Guid g;
            bool byGuid = Guid.TryParse(r, out g) && g != Guid.Empty;
            return (byGuid ? tasks.FirstOrDefault(e => e.Task.Guid == g) : null)
                ?? tasks.FirstOrDefault(e => string.Equals(e.IndexPath, r, StringComparison.Ordinal))
                ?? tasks.FirstOrDefault(e => NamePath.Same(e.Path, r))
                ?? tasks.FirstOrDefault(e => !string.IsNullOrEmpty(e.Task.DisplayId) && string.Equals(e.Task.DisplayId, r, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Parent reference to an existing task: FindTask, else the last task with that name.</summary>
        private static TaskEntry FindParent(List<TaskEntry> tasks, string reference)
        {
            if (string.IsNullOrWhiteSpace(reference)) return null;
            return FindTask(tasks, reference)
                ?? tasks.LastOrDefault(e => string.Equals(e.Task.DisplayName, reference.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Rows: {name, display_id?, planned_start?, planned_end?, actual_start?, actual_end?, task_type?, set?,
        /// parent?, parent_display_id?}. "parent" refers to an existing task (path, index path, guid or id) or to a
        /// row earlier in the same call (by display_id or name). Rows are created in order.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object CreateTasks(Params p)
        {
            var doc = Nw.RequireDocument();
            var tl = Tl(doc);
            var rows = p.ObjList("tasks");
            if (rows.Count == 0) throw new RpcException("INVALID_PARAMS", "tasks is empty.");
            if (rows.Count > 2000) throw new RpcException("INVALID_PARAMS", "At most 2000 tasks per call.");
            bool dryRun = p.Bool("dry_run", true);
            var format = p.Str("date_format");
            var defaultType = p.Str("default_task_type") ?? "Construct";
            bool linkSets = p.Bool("link_sets", true);
            var typeNames = tl.SimulationTaskTypes.Cast<SavedItem>().Select(s => s.DisplayName).ToList();
            var existing = Flatten(tl);
            var rootParent = p.Str("parent_task");
            TaskEntry rootEntry = null;
            if (rootParent != null)
            {
                rootEntry = FindTask(existing, rootParent);
                if (rootEntry == null) throw new RpcException("NOT_FOUND", "parent_task '" + rootParent + "' not found.", "Use list_timeliner_tasks.");
            }

            var setEntries = ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets)).Where(e => e.Item is SelectionSet).ToList();
            var errors = new List<string>();
            var warnings = new List<string>();
            var planned = new List<Dictionary<string, object>>();
            var built = new List<Tuple<TimelinerTask, string, string>>(); // task, parent ref, key (display id or name)
            var parentRows = new List<int>();                               // per built row: its parent row in 'built', or -1
            var rowKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // display_id / name -> row in 'built'

            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                var label = "row " + (r + 1);
                var name = row.Str("name");
                if (string.IsNullOrWhiteSpace(name)) { errors.Add(label + ": name is required."); continue; }
                label += " '" + name + "'";
                var task = new TimelinerTask { DisplayName = name.Trim() };
                if (row.Str("display_id") != null) task.DisplayId = row.Str("display_id");
                var ps = ParseDate(row, "planned_start", format, errors, label);
                var pe = ParseDate(row, "planned_end", format, errors, label);
                var a1 = ParseDate(row, "actual_start", format, errors, label);
                var a2 = ParseDate(row, "actual_end", format, errors, label);
                if (ps.HasValue) task.PlannedStartDate = ps;
                if (pe.HasValue) task.PlannedEndDate = pe;
                if (a1.HasValue) task.ActualStartDate = a1;
                if (a2.HasValue) task.ActualEndDate = a2;
                // Navisworks silently clamps a start after the end (start := end), so refuse instead of storing a different date.
                if (ps.HasValue && pe.HasValue && pe.Value < ps.Value) errors.Add(label + ": planned end " + Date(pe) + " is before planned start " + Date(ps) + ".");
                if (a1.HasValue && a2.HasValue && a2.Value < a1.Value) errors.Add(label + ": actual end " + Date(a2) + " is before actual start " + Date(a1) + ".");
                var type = row.Str("task_type") ?? defaultType;
                var matchType = typeNames.FirstOrDefault(n => string.Equals(n, type, StringComparison.OrdinalIgnoreCase));
                if (matchType == null) errors.Add(label + ": task type '" + type + "' is not defined (available: " + string.Join(", ", typeNames) + ").");
                else task.SimulationTaskTypeName = matchType;
                task.IsEnabled = true;

                var info = new Dictionary<string, object>
                {
                    { "name", name }, { "display_id", row.Str("display_id") }, { "planned_start", Date(ps) }, { "planned_end", Date(pe) },
                    { "task_type", matchType ?? type }
                };

                var setRef = row.Str("set");
                if (setRef != null)
                {
                    List<ViewpointHandlers.SavedEntry> ambiguous;
                    var hit = ViewpointHandlers.FindSet(setEntries, setRef, out ambiguous);
                    if (ambiguous != null) errors.Add(label + ": " + ambiguous.Count + " sets are named '" + setRef + "'; use the full path.");
                    if (hit == null) errors.Add(label + ": set '" + setRef + "' not found.");
                    else
                    {
                        if (linkSets)
                        {
                            var src = new SelectionSourceCollection();
                            src.Add(doc.SelectionSets.CreateSelectionSource(hit.Item));
                            task.Selection.CopyFrom(src);
                        }
                        else
                        {
                            task.Selection.CopyFrom(((SelectionSet)hit.Item).GetSelectedItems(doc));
                        }
                        info["attached_set"] = hit.Path;
                        try { info["attached_item_count"] = ((SelectionSet)hit.Item).GetSelectedItems(doc).Count; } catch { }
                    }
                }
                else warnings.Add(label + ": no set given; the task is created without attached items.");

                var parentRef = row.Str("parent") ?? row.Str("parent_display_id");
                // An earlier row of this call wins over an existing task: schedule ids are often plain numbers ("3"),
                // which FindTask would read as the index path of the 4th existing top-level task. A parent that is
                // neither is an error here, in the dry run, instead of a task silently created at the top level.
                int parentRow = -1;
                if (parentRef != null && !rowKeys.TryGetValue(parentRef.Trim(), out parentRow))
                {
                    parentRow = -1;
                    if (FindParent(existing, parentRef) == null)
                        errors.Add(label + ": parent '" + parentRef + "' is neither an earlier row (display_id or name) nor an existing task.");
                }
                info["parent"] = parentRef ?? (rootEntry != null ? rootEntry.Path : null);
                planned.Add(info);
                built.Add(Tuple.Create(task, parentRef, row.Str("display_id") ?? name));
                parentRows.Add(parentRow);
                var rowId = row.Str("display_id");
                if (rowId != null && !rowKeys.ContainsKey(rowId)) rowKeys[rowId] = built.Count - 1;
                if (!rowKeys.ContainsKey(name.Trim())) rowKeys[name.Trim()] = built.Count - 1;
            }

            var result = new Dictionary<string, object>
            {
                { "dry_run", dryRun }, { "task_count", built.Count }, { "tasks", planned.Take(200).Cast<object>().ToList() },
                { "errors", errors }, { "warnings", warnings.Take(200).ToList() }
            };
            if (errors.Count > 0)
            {
                result["created"] = 0;
                result["next"] = "Fix the errors; nothing was created.";
                return result;
            }
            if (dryRun)
            {
                result["next"] = "Review, then call again with dry_run=false.";
                return result;
            }

            // Edits run inside one document transaction: without it the TimeLiner window keeps its own copy and the
            // tasks are not saved (live-tested on 2024 and 2027). The other write strategies were removed (audit M9).
            int created = 0;
            // Index path of every task created by this call. TaskAddCopy appends, so a new task's position is its
            // parent's child count before the add; a later row finds its parent row by that path (not by name).
            var createdPaths = new string[built.Count];
            using (var tx = doc.BeginTransaction("MCP: create TimeLiner tasks"))
            {
                try
                {
                    for (int i = 0; i < built.Count; i++)
                    {
                        var b = built[i];
                        bool wantsParent = parentRows[i] >= 0 || b.Item2 != null || rootEntry != null;
                        TaskEntry pe = null;
                        if (wantsParent)
                        {
                            var now = Flatten(tl);   // live objects: saved items are replaced by every edit
                            if (parentRows[i] >= 0)
                            {
                                var parentPath = createdPaths[parentRows[i]];
                                pe = now.FirstOrDefault(e => e.IndexPath == parentPath);
                            }
                            else if (b.Item2 != null) pe = FindParent(now, b.Item2);
                            else pe = now.FirstOrDefault(e => e.IndexPath == rootEntry.IndexPath);
                            if (pe == null)
                                throw new RpcException("STALE_OBJECT",
                                    "The parent of '" + b.Item1.DisplayName + "' could not be found again while writing.",
                                    "The TimeLiner task list changed during the call; check it with list_timeliner_tasks.");
                        }
                        if (pe == null)
                        {
                            createdPaths[i] = tl.Tasks.Count.ToString(CultureInfo.InvariantCulture);
                            tl.TaskAddCopy(b.Item1);
                        }
                        else
                        {
                            createdPaths[i] = pe.IndexPath + "/" + pe.Task.Children.Count.ToString(CultureInfo.InvariantCulture);
                            tl.TaskAddCopy(pe.Task, b.Item1);
                        }
                        created++;
                    }
                }
                catch (Exception ex)
                {
                    if (created == 0) throw;
                    throw new RpcException("PARTIAL_WRITE",
                        created + " of " + built.Count + " tasks were created before the write failed: " + ex.Message,
                        "Undo in Navisworks (Ctrl+Z) or delete_timeliner_tasks removes them; fix the cause, then retry.");
                }
                finally
                {
                    // Navisworks requires Commit on every transaction, also after a failure (there is no rollback).
                    tx.Commit();
                }
            }

            result["created"] = created;
            result["warnings"] = warnings.Take(200).ToList();
            return result;
        }

        // ================================================================== delete_timeliner_tasks

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object DeleteTasks(Params p)
        {
            var doc = Nw.RequireDocument();
            var tl = Tl(doc);
            var refs = p.StrList("tasks");
            if (refs.Count == 0) throw new RpcException("INVALID_PARAMS", "tasks: give task paths, index paths, guids or display ids.");
            var all = Flatten(tl);
            var hits = new List<TaskEntry>();
            var missing = new List<string>();
            foreach (var r in refs)
            {
                var e = FindTask(all, r);
                if (e == null) missing.Add(r); else if (!hits.Contains(e)) hits.Add(e);
            }
            // Drop hits that are already descendants of another hit so child counts and deletions are not double-counted.
            var topHits = hits.Where(h => !hits.Any(other => other != h && h.IndexPath.StartsWith(other.IndexPath + "/", StringComparison.Ordinal))).ToList();
            int contained = topHits.Sum(h => all.Count(x => x.IndexPath.StartsWith(h.IndexPath + "/", StringComparison.Ordinal)));
            var result = new Dictionary<string, object>
            {
                { "tasks", topHits.Select(h => (object)h.Path).ToList() }, { "not_found", missing }, { "child_tasks_also_deleted", contained }
            };
            if (p.Bool("dry_run", false)) { result["dry_run"] = true; return result; }
            if (!p.Bool("confirm", false))
                throw new RpcException("CONFIRMATION_REQUIRED",
                    "Deleting " + topHits.Count + " task(s)" + (contained > 0 ? " and " + contained + " child task(s)" : "") + " needs confirmation.",
                    "Ask the user, then call again with confirm=true. Ctrl+Z in Navisworks can undo it.");
            // Delete deepest / last first (by index path; tasks have no GUIDs) so earlier indexes stay valid.
            var order = topHits.Select(h => h.IndexPath).OrderByDescending(x => x.Split('/').Length)
                .ThenByDescending(x => x, Comparer<string>.Create(ComparePaths)).ToList();
            int before = all.Count;
            int deleted = 0;
            using (var tx = doc.BeginTransaction("MCP: delete TimeLiner tasks"))
            {
                try
                {
                    foreach (var ip in order)
                    {
                        var now = Flatten(tl).FirstOrDefault(x => x.IndexPath == ip);
                        if (now == null) continue;
                        if (now.Parent == null) tl.TaskRemoveAt(now.Index);
                        else tl.TaskRemoveAt(now.Parent, now.Index);
                        deleted++;
                    }
                }
                catch (Exception ex)
                {
                    if (deleted == 0) throw;
                    throw new RpcException("PARTIAL_WRITE",
                        deleted + " of " + order.Count + " tasks were deleted before the write failed: " + ex.Message,
                        "Undo in Navisworks (Ctrl+Z) restores them.");
                }
                finally
                {
                    // Navisworks requires Commit on every transaction, also after a failure (there is no rollback).
                    tx.Commit();
                }
            }
            result["deleted"] = deleted;
            int removed = before - Flatten(tl).Count;   // checked, not assumed (incl. child tasks)
            result["tasks_removed_total"] = removed;
            if (removed != topHits.Count + contained)
                result["warning"] = "Expected " + (topHits.Count + contained) + " tasks to be removed, " + removed + " were.";
            return result;
        }

        private static int ComparePaths(string a, string b)
        {
            var pa = a.Split('/').Select(int.Parse).ToArray();
            var pb = b.Split('/').Select(int.Parse).ToArray();
            for (int i = 0; i < Math.Min(pa.Length, pb.Length); i++)
                if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
            return pa.Length.CompareTo(pb.Length);
        }

        // ================================================================== list_timeliner_data_sources

        private static string Field(Func<TimelinerDataSourceField> f)
        {
            try
            {
                var v = f();
                if (v == null || v.IsUndefined) return null;
                return string.IsNullOrEmpty(v.DisplayName) ? v.Id : v.DisplayName;
            }
            catch { return null; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ListDataSources(Params p)
        {
            var doc = Nw.RequireDocument();
            var tl = Tl(doc);
            var list = new List<object>();
            var allTasks = Flatten(tl);
            foreach (SavedItem si in tl.DataSources)
            {
                var ds = si as TimelinerDataSource;
                if (ds == null) continue;
                var d = new Dictionary<string, object>
                {
                    { "name", ds.DisplayName }, { "provider", ds.DataSourceProviderName }, { "provider_id", ds.DataSourceProviderId },
                    { "project", ds.ProjectIdentifier }
                };
                try { d["last_sync"] = ds.LastSyncTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); } catch { }
                d["field_map"] = new Dictionary<string, object>
                {
                    { "planned_start", Field(() => ds.TaskPlannedStartField) }, { "planned_end", Field(() => ds.TaskPlannedEndField) },
                    { "actual_start", Field(() => ds.TaskActualStartField) }, { "actual_end", Field(() => ds.TaskActualEndField) },
                    { "task_type", Field(() => ds.TaskTypeField) }, { "sync_id", Field(() => ds.TaskSynchronizationIdField) }
                };
                d["linked_tasks"] = allTasks.Count(e => string.Equals(e.Task.DataSourceName, ds.DisplayName, StringComparison.OrdinalIgnoreCase));
                list.Add(d);
            }
            return new Dictionary<string, object>
            {
                { "data_sources", list },
                { "note", list.Count == 0 ? "No data sources. Tasks were added by hand, by rules or by this MCP." : "Refresh/rebuild from a source is done in the TimeLiner Data Sources tab." }
            };
        }
    }
}
