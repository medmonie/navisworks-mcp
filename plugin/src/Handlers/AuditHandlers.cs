using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Navisworks.Api;

namespace NavisworksMcp.Handlers
{
    /// <summary>Phase 1 read-only QA: model freshness and property completeness. Facts only, no design judgement.</summary>
    internal static class AuditHandlers
    {
        // ------------------------------------------------------------------ audit_model_freshness

        public static object AuditModelFreshness(Params p)
        {
            var doc = Nw.RequireDocument();
            int staleDays = p.Int("stale_days", 7, 0, 3650);
            var now = DateTime.Now;
            var docUnits = doc.Units.ToString();

            var models = new List<object>();
            var counts = new Dictionary<string, int> { { "ok", 0 }, { "stale", 0 }, { "cache_older_than_source", 0 }, { "not_accessible", 0 } };

            // File checks run off the UI thread, in parallel, with one overall deadline: an offline network share
            // cannot freeze Navisworks (audit M12). Unfinished checks are reported as timed out.
            var paths = new List<string>();
            for (int i = 0; i < doc.Models.Count; i++)
            {
                paths.Add(doc.Models[i].FileName);
                paths.Add(doc.Models[i].SourceFileName);
            }
            if (!string.IsNullOrEmpty(doc.FileName)) paths.Add(doc.FileName);
            var checks = paths.Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x, x => System.Threading.Tasks.Task.Run(() => FileFacts(x, now)), StringComparer.OrdinalIgnoreCase);
            try { System.Threading.Tasks.Task.WaitAll(checks.Values.ToArray(), FileCheckDeadlineMs); } catch (AggregateException) { }
            Func<string, Dictionary<string, object>> facts = path =>
            {
                System.Threading.Tasks.Task<Dictionary<string, object>> t;
                if (string.IsNullOrEmpty(path) || !checks.TryGetValue(path, out t)) return FileFacts(null, now);
                if (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion) return new Dictionary<string, object>(t.Result);
                return new Dictionary<string, object> { { "path", path }, { "exists", false }, { "timed_out", true } };
            };

            for (int i = 0; i < doc.Models.Count; i++)
            {
                var m = doc.Models[i];
                var cache = facts(m.FileName);
                var source = string.Equals(m.SourceFileName, m.FileName, StringComparison.OrdinalIgnoreCase) ? null : facts(m.SourceFileName);

                var flags = new List<string>();
                string status = "ok";
                if (cache.ContainsKey("timed_out")) { status = "not_accessible"; flags.Add("file check timed out after " + FileCheckDeadlineMs / 1000 + " s (network share not responding?)"); }
                else if (!(bool)cache["exists"]) { status = "not_accessible"; flags.Add("loaded file not found on disk/network"); }
                else if ((double)cache["age_days"] > staleDays) { status = "stale"; flags.Add("older than " + staleDays + " days"); }
                if (source != null && (bool)source["exists"] && (bool)cache["exists"] &&
                    (DateTime)source["_t"] > ((DateTime)cache["_t"]).AddMinutes(1))
                {
                    status = "cache_older_than_source";
                    flags.Add("source file was saved after this cache/NWC was written - re-export or refresh");
                }
                var units = m.Units.ToString();
                if (units != docUnits) flags.Add("model units " + units + " differ from document units " + docUnits);
                counts[status]++;

                cache.Remove("_t");
                if (source != null) source.Remove("_t");
                models.Add(new Dictionary<string, object>
                {
                    { "id", "m" + i },
                    { "name", Nw.Name(m.RootItem) },
                    { "status", status },
                    { "flags", flags },
                    { "loaded_file", cache },
                    { "source_file", source },
                    { "units", units }
                });
            }

            var docFile = string.IsNullOrEmpty(doc.FileName) ? null : facts(doc.FileName);
            if (docFile != null) docFile.Remove("_t");
            return new Dictionary<string, object>
            {
                { "document_file", docFile },
                { "document_units", docUnits },
                { "stale_days", staleDays },
                { "summary", counts },
                { "models", models },
                { "note", "Dates are file system last-write times (local time). Models embedded in an NWD may show not_accessible." }
            };
        }

        private const int FileCheckDeadlineMs = 8000;

        private static Dictionary<string, object> FileFacts(string path, DateTime now)
        {
            var d = new Dictionary<string, object> { { "path", path } };
            bool exists = false;
            try { exists = !string.IsNullOrEmpty(path) && File.Exists(path); } catch { }
            d["exists"] = exists;
            if (!exists) return d;
            DateTime t;
            try { t = File.GetLastWriteTime(path); } catch { d["exists"] = false; return d; }
            d["_t"] = t;
            d["last_write"] = t.ToString("yyyy-MM-dd HH:mm");
            d["age_days"] = Math.Round((now - t).TotalDays, 1);
            try { d["size_mb"] = Math.Round(new FileInfo(path).Length / 1048576.0, 1); } catch { }
            return d;
        }

        // ------------------------------------------------------------------ check_property_completeness

        private sealed class PropCheck
        {
            public string Category, Property;
            public bool Internal;
            public int Checked, Missing;
            public readonly Dictionary<string, int[]> ByGroup = new Dictionary<string, int[]>();
            public readonly List<ModelItem> Samples = new List<ModelItem>();
        }

        public static object CheckPropertyCompleteness(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var propParams = p.ObjList("properties");
            if (propParams.Count == 0 || propParams.Count > 30)
                throw new RpcException("INVALID_PARAMS", "properties must list 1-30 {category, property} pairs.");
            var checks = propParams.Select(x => new PropCheck
            {
                Category = x.RequireStr("category"),
                Property = x.RequireStr("property"),
                Internal = (x.Str("match_by", "display_name") ?? "") == "internal_name"
            }).ToList();

            bool geometryOnly = p.Bool("geometry_only", true);
            bool emptyIsMissing = p.Bool("treat_empty_as_missing", true);
            int cap = p.Int("max_items_scanned", 300000, 1, 5000000);
            int samples = p.Int("sample_size", 10, 0, 100);
            var groupBy = (p.Str("group_by", "model") ?? "model").ToLowerInvariant();
            var gp = p.Obj("group_property");
            if (groupBy == "property" && gp == null)
                throw new RpcException("INVALID_PARAMS", "group_by='property' needs group_property {category, property}.");
            string gCat = gp != null ? gp.RequireStr("category") : null, gProp = gp != null ? gp.RequireStr("property") : null;
            bool gInternal = gp != null && (gp.Str("match_by", "display_name") ?? "") == "internal_name";

            // Scope: filter / condition groups, else every item under scope_item_id (or all models).
            IEnumerable<ModelItem> scopeItems;
            var scope = Nw.ResolveScope(index, p.Str("scope_item_id"));
            var groups = Nw.ParseGroups(p, Nw.FindOperators);
            var fp = p.Obj("filter");
            if (fp != null) groups.Add(new List<Nw.Filter> { Nw.Filter.From(fp, Nw.FindOperators) });
            if (groups.Count > 0)
                scopeItems = Nw.FindGroups(doc, index, groups, scope, geometryOnly, false);
            else
                scopeItems = scope != null
                    ? scope.DescendantsAndSelf.Where(i => !geometryOnly || i.HasGeometry)
                    : doc.Models.Cast<Model>().SelectMany(m => m.RootItem.DescendantsAndSelf).Where(i => !geometryOnly || i.HasGeometry);

            int scanned = 0;
            bool truncated = false;
            var modelNames = new Dictionary<int, string>();
            foreach (var item in scopeItems)
            {
                if (scanned >= cap) { truncated = true; break; }
                scanned++;
                // A geometry item ("Solid", a material name) carries only Item/Material/Geometry tabs; the Element /
                // IFC / user tabs are on the element it belongs to. Look on the item first, then up to that element,
                // otherwise every element property is reported missing on every geometry item.
                var element = Nw.ElementOf(item);
                string key = "all";
                if (groupBy == "model")
                {
                    int mi = Nw.ModelIndexOf(doc, item);
                    string mn;
                    if (!modelNames.TryGetValue(mi, out mn))
                    {
                        mn = mi >= 0 ? "m" + mi + " " + Nw.Name(doc.Models[mi].RootItem) : "unknown";
                        modelNames[mi] = mn;
                    }
                    key = mn;
                }
                else if (groupBy == "property")
                {
                    var g = Nw.FindPropertyUp(item, element, gCat, gProp, gInternal);
                    key = g != null ? (Nw.Display(g.Value) ?? "(empty)") : "(no " + gProp + ")";
                }

                foreach (var c in checks)
                {
                    c.Checked++;
                    var prop = Nw.FindPropertyUp(item, element, c.Category, c.Property, c.Internal);
                    bool missing = prop == null || (emptyIsMissing && string.IsNullOrWhiteSpace(Nw.Display(prop.Value)));
                    int[] bucket;
                    if (!c.ByGroup.TryGetValue(key, out bucket)) { bucket = new int[2]; c.ByGroup[key] = bucket; }
                    bucket[0]++;
                    if (missing)
                    {
                        c.Missing++;
                        bucket[1]++;
                        if (c.Samples.Count < samples) c.Samples.Add(item);
                    }
                }
            }

            var results = checks.Select(c => (object)new Dictionary<string, object>
            {
                { "category", c.Category },
                { "property", c.Property },
                { "checked", c.Checked },
                { "missing", c.Missing },
                { "missing_pct", c.Checked == 0 ? 0 : Math.Round(100.0 * c.Missing / c.Checked, 1) },
                { "by_group", c.ByGroup.OrderByDescending(kv => kv.Value[1]).Take(50).Select(kv => (object)new Dictionary<string, object>
                    {
                        { "group", kv.Key }, { "checked", kv.Value[0] }, { "missing", kv.Value[1] },
                        { "missing_pct", kv.Value[0] == 0 ? 0 : Math.Round(100.0 * kv.Value[1] / kv.Value[0], 1) }
                    }).ToList() },
                { "sample_missing", c.Samples.Select(s => (object)Nw.Summary(s, index, true)).ToList() }
            }).ToList();

            return new Dictionary<string, object>
            {
                { "items_scanned", scanned },
                { "truncated", truncated },
                { "geometry_only", geometryOnly },
                { "group_by", groupBy },
                { "results", results },
                { "hint", truncated ? "Scan cap reached; narrow with scope_item_id or a filter, or raise max_items_scanned." : null }
            };
        }
    }
}
