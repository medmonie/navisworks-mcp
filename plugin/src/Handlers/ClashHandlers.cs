using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Clash Detective access. Kept in its own class and NoInlining so a missing Autodesk.Navisworks.Clash.dll
    /// (Simulate) only fails these calls, not the whole plugin.
    /// </summary>
    internal static class ClashHandlers
    {
        internal static readonly string[] StatusNames = { "new", "active", "reviewed", "approved", "resolved" };

        /// <summary>The "statuses" filter, lower-cased and validated (cleanup: was parsed in three handlers).</summary>
        internal static HashSet<string> ParseStatuses(Params p)
        {
            var statuses = new HashSet<string>(p.StrList("statuses").Select(s => s.ToLowerInvariant()));
            foreach (var s in statuses)
                if (Array.IndexOf(StatusNames, s) < 0)
                    throw new RpcException("INVALID_PARAMS", "Unknown status '" + s + "'.", "Use: " + string.Join(", ", StatusNames));
            return statuses;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int CountTests(Document doc)
        {
            return AllTests(doc.GetClash()).Count;
        }

        internal static List<ClashTest> AllTests(DocumentClash clash)
        {
            var list = new List<ClashTest>();
            Collect(clash.TestsData.Value.TestsRoot.Children, list);
            return list;
        }

        private static void Collect(SavedItemCollection items, List<ClashTest> list)
        {
            foreach (SavedItem si in items)
            {
                var test = si as ClashTest;
                if (test != null) { list.Add(test); continue; }
                var group = si as GroupItem;
                if (group != null) Collect(group.Children, list);
            }
        }

        internal static ClashTest FindTest(DocumentClash clash, Params p)
        {
            var tests = AllTests(clash);
            if (tests.Count == 0)
                throw new RpcException("NO_CLASH_TESTS", "This document has no Clash Detective tests.",
                    "Create tests in Clash Detective first.");
            var guid = p.Str("test_guid");
            var name = p.Str("test_name");
            ClashTest hit = null;
            if (guid != null)
                hit = tests.FirstOrDefault(t => string.Equals(t.Guid.ToString(), guid, StringComparison.OrdinalIgnoreCase));
            else if (name != null)
            {
                var hits = tests.Where(t => string.Equals(t.DisplayName, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count > 1)
                    throw new RpcException("AMBIGUOUS", hits.Count + " clash tests are named '" + name + "'.", "Use test_guid.");
                hit = hits.FirstOrDefault();
            }
            else
                throw new RpcException("INVALID_PARAMS", "Pass test_name or test_guid.");

            if (hit == null)
                throw new RpcException("NOT_FOUND", "Clash test not found.",
                    "Available tests: " + string.Join(" | ", tests.Take(30).Select(t => t.DisplayName)));
            return hit;
        }

        internal sealed class ResultRow
        {
            public ClashResult Result;
            public string Group;
        }

        internal static List<ResultRow> Flatten(ClashTest test)
        {
            var rows = new List<ResultRow>();
            foreach (SavedItem si in test.Children)
            {
                var r = si as ClashResult;
                if (r != null) { rows.Add(new ResultRow { Result = r }); continue; }
                var g = si as ClashResultGroup;
                if (g == null) continue;
                foreach (SavedItem ci in g.Children)
                {
                    var cr = ci as ClashResult;
                    if (cr != null) rows.Add(new ResultRow { Result = cr, Group = g.DisplayName });
                }
            }
            return rows;
        }

        internal static Dictionary<string, object> TestSummary(ClashTest t)
        {
            var counts = StatusNames.ToDictionary(s => s, s => 0);
            var rows = Flatten(t);
            foreach (var row in rows)
            {
                var s = row.Result.Status.ToString().ToLowerInvariant();
                int c;
                counts[s] = counts.TryGetValue(s, out c) ? c + 1 : 1;
            }
            var d = new Dictionary<string, object>
            {
                { "name", t.DisplayName },
                { "guid", t.Guid.ToString() },
                { "status", t.Status.ToString() },
                { "test_type", t.TestType.ToString() },
                { "tolerance", t.Tolerance },
                { "total", rows.Count }
            };
            foreach (var kv in counts) d[kv.Key] = kv.Value;
            if (t.LastRun.HasValue) d["last_run"] = t.LastRun.Value.ToString("yyyy-MM-dd HH:mm");
            return d;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object GetClashTests(Params p)
        {
            var doc = Nw.RequireDocument();
            var clash = doc.GetClash();
            var tests = AllTests(clash).Select(t => (object)TestSummary(t)).ToList();
            return new Dictionary<string, object>
            {
                { "test_count", tests.Count },
                { "document_units", doc.Units.ToString() },
                { "tests", tests },
                { "note", "tolerance and distance are in document units (negative distance = penetration depth)." }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object GetClashResults(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var clash = doc.GetClash();
            var test = FindTest(clash, p);
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 50, 1, 200);
            bool includePaths = p.Bool("include_item_paths", true);
            bool includeGrid = p.Bool("include_grid", true);
            var statuses = ParseStatuses(p);

            var rows = Flatten(test);
            if (statuses.Count > 0)
                rows = rows.Where(r => statuses.Contains(r.Result.Status.ToString().ToLowerInvariant())).ToList();

            var grid = includeGrid ? new GridLocator(doc) : null;
            var items = new List<object>();
            foreach (var row in rows.Skip(offset).Take(limit))
                items.Add(BuildRow(row, index, grid, includePaths));

            var result = Nw.Page(rows.Count, offset, limit);
            result["test"] = TestSummary(test);
            result["status_filter"] = statuses.ToList();
            result["results"] = items;
            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object RunClashTest(Params p)
        {
            var doc = Nw.RequireDocument();
            var clash = doc.GetClash();
            var test = FindTest(clash, p);
            if (!p.Bool("confirm", false))
                throw new RpcException("CONFIRMATION_REQUIRED",
                    "Running '" + test.DisplayName + "' recomputes results and can take minutes on large models.",
                    "Ask the user to confirm, then call again with confirm=true.");

            var before = TestSummary(test);
            var guid = test.Guid;
            var name = test.DisplayName;   // test is disposed by the run; read everything first
            var started = DateTime.Now;
            clash.TestsData.TestsRunTest(test);
            var elapsed = DateTime.Now - started;

            // Saved items are replaced on update; fetch the live test again.
            object after = null;
            var live = AllTests(Nw.RequireDocument().GetClash()).FirstOrDefault(t => t.Guid == guid);
            if (live != null) after = TestSummary(live);
            return new Dictionary<string, object>
            {
                { "test", name },
                { "guid", guid.ToString() },
                { "run_seconds", Math.Round(elapsed.TotalSeconds, 1) },
                { "before", before },
                { "after", after }
            };
        }

        // ------------------------------------------------------------------ helpers

        internal static Dictionary<string, object> BuildRow(ResultRow row, ItemIndex index, GridLocator grid, bool includePaths)
        {
            var r = row.Result;
            var d = new Dictionary<string, object>
            {
                { "name", r.DisplayName },
                { "guid", r.Guid.ToString() },
                { "status", r.Status.ToString().ToLowerInvariant() },
                { "distance", Math.Round(r.Distance, 6) },
                { "group", row.Group }
            };
            Point3D c = null;
            try { c = r.Center; } catch { }
            if (c != null)
                d["center"] = new Dictionary<string, object>
                {
                    { "x", Math.Round(c.X, 4) }, { "y", Math.Round(c.Y, 4) }, { "z", Math.Round(c.Z, 4) }
                };
            if (grid != null && c != null) d["grid_location"] = grid.Describe(c);

            AddIfPresent(d, "description", r.Description);
            AddIfPresent(d, "assigned_to", Compat.AssignedTo(r));
            AddIfPresent(d, "approved_by", Compat.ApprovedBy(r));
            if (r.CreatedTime.HasValue) d["created"] = r.CreatedTime.Value.ToString("yyyy-MM-dd HH:mm");
            if (r.Comments != null && r.Comments.Count > 0)
                d["comments"] = r.Comments.Select(cm => (object)Nw.Truncate(cm.Body, 300)).Take(10).ToList();

            d["item1"] = r.Item1 != null ? (object)Nw.Summary(r.Item1, index, includePaths) : null;
            d["item2"] = r.Item2 != null ? (object)Nw.Summary(r.Item2, index, includePaths) : null;
            // The element each geometry item belongs to (Revit element id, category, source file): what triage needs.
            d["element1"] = r.Item1 != null ? (object)Nw.ElementSummary(r.Item1, index) : null;
            d["element2"] = r.Item2 != null ? (object)Nw.ElementSummary(r.Item2, index) : null;
            return d;
        }


        internal static void AddIfPresent(Dictionary<string, object> d, string key, object value)
        {
            if (value == null) return;
            var s = value.ToString();
            if (!string.IsNullOrEmpty(s)) d[key] = Nw.Truncate(s, 500);
        }
    }
}

