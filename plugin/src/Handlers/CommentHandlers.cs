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
    /// Phase 3: Navisworks comments (the Comments window) on saved viewpoints, selection/search sets and clash
    /// results. Comments are stored in the NWF/NWD and are visible to everyone who opens the file.
    /// </summary>
    internal static class CommentHandlers
    {
        private static readonly string[] Kinds = { "viewpoint", "set", "clash_result" };

        private static CommentStatus ParseStatus(string s)
        {
            if (string.IsNullOrEmpty(s)) return CommentStatus.New;
            CommentStatus st;
            if (Enum.TryParse(s, true, out st)) return st;
            throw new RpcException("INVALID_PARAMS", "Unknown comment status '" + s + "'.", "Use: new, active, approved, resolved.");
        }

        internal static Dictionary<string, object> Describe(Comment c)
        {
            var d = new Dictionary<string, object>
            {
                { "body", c.Body },
                { "status", c.Status.ToString().ToLowerInvariant() },
                { "author", c.Author != null ? c.Author.DisplayName : null }
            };
            try { d["id"] = c.Id.ToString(CultureInfo.InvariantCulture); } catch { }
            try { d["created"] = c.CreationDate.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); } catch { }
            return d;
        }

        private static List<object> DescribeAll(CommentCollection cc)
        {
            var list = new List<object>();
            if (cc == null) return list;
            foreach (Comment c in cc) list.Add(Describe(c));
            return list;
        }

        private sealed class Target
        {
            public string Kind;
            public string Label;
            public SavedItem Item;         // viewpoint or set
            public IClashResult Result;    // clash result
            public CommentCollection Comments;
        }

        private static Target Resolve(Document doc, Params p)
        {
            var kind = (p.Str("target_kind") ?? "").ToLowerInvariant();
            if (Array.IndexOf(Kinds, kind) < 0)
                throw new RpcException("INVALID_PARAMS", "target_kind must be one of: " + string.Join(", ", Kinds) + ".");
            if (kind == "viewpoint")
            {
                var entries = ViewpointHandlers.Flatten(doc.SavedViewpoints.Value).Where(x => x.Item is SavedViewpoint).ToList();
                var vp = ViewpointHandlers.FindOne(entries, p, "viewpoint");
                return new Target { Kind = kind, Label = vp.Path, Item = vp.Item, Comments = vp.Item.Comments };
            }
            if (kind == "set")
            {
                var e = SetHandlers.FindSet(doc, p, true);
                return new Target { Kind = kind, Label = e.Path, Item = e.Item, Comments = e.Item.Comments };
            }
            var clash = doc.GetClash();
            var test = ClashHandlers.FindTest(clash, p);
            var rguid = p.Str("result_guid");
            var rname = p.Str("result_name");
            if (rguid == null && rname == null)
                throw new RpcException("INVALID_PARAMS", "Pass result_guid or result_name for a clash result.");
            var row = ClashHandlers.Flatten(test).FirstOrDefault(r =>
                (rguid != null && string.Equals(r.Result.Guid.ToString(), rguid, StringComparison.OrdinalIgnoreCase)) ||
                (rguid == null && string.Equals(r.Result.DisplayName, rname, StringComparison.OrdinalIgnoreCase)));
            if (row == null)
                throw new RpcException("NOT_FOUND", "Clash result not found in '" + test.DisplayName + "'.", "Use get_clash_results.");
            return new Target
            {
                Kind = kind, Label = test.DisplayName + " / " + row.Result.DisplayName,
                Result = row.Result, Comments = row.Result.Comments
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object AddComment(Params p)
        {
            var doc = Nw.RequireDocument();
            var body = p.RequireStr("body");
            if (body.Length > 4000) throw new RpcException("INVALID_PARAMS", "Comment body is limited to 4000 characters.");
            var status = ParseStatus(p.Str("status"));
            var t = Resolve(doc, p);
            var author = new Assignee(p.Str("author") ?? Environment.UserName);

            Comment comment;
            try { comment = doc.CreateCommentWithUniqueId(body, status, author); }
            catch { comment = new Comment(body, status, author); }

            if (t.Kind == "viewpoint") doc.SavedViewpoints.AddComment(t.Item, comment);
            else if (t.Kind == "set") doc.SelectionSets.AddComment(t.Item, comment);
            else
            {
                var col = new CommentCollection(t.Comments);
                col.Add(comment);
                doc.GetClash().TestsData.TestsEditResultComments(t.Result, col);
            }
            return new Dictionary<string, object>
            {
                { "added_to", t.Label }, { "target_kind", t.Kind }, { "comment", Describe(comment) },
                { "note", "Stored in the document; saved with the NWF/NWD." }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ListComments(Params p)
        {
            var doc = Nw.RequireDocument();
            var statusFilter = p.Str("status");
            var text = p.Str("text_contains");
            Func<Comment, bool> keep = c =>
                (statusFilter == null || string.Equals(c.Status.ToString(), statusFilter, StringComparison.OrdinalIgnoreCase)) &&
                (text == null || (c.Body ?? "").IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0);

            if (p.Str("target_kind") != null)
            {
                var t = Resolve(doc, p);
                var list = new List<object>();
                if (t.Comments != null) foreach (Comment c in t.Comments) if (keep(c)) list.Add(Describe(c));
                return new Dictionary<string, object> { { "target", t.Label }, { "target_kind", t.Kind }, { "comments", list } };
            }

            // Whole document scan.
            var rows = new List<Dictionary<string, object>>();
            Action<string, string, CommentCollection> collect = (kind, label, cc) =>
            {
                if (cc == null) return;
                foreach (Comment c in cc)
                {
                    if (!keep(c)) continue;
                    var d = Describe(c);
                    d["target_kind"] = kind;
                    d["target"] = label;
                    rows.Add(d);
                }
            };
            var kinds = p.StrList("kinds");
            Func<string, bool> want = k => kinds.Count == 0 || kinds.Contains(k, StringComparer.OrdinalIgnoreCase);
            if (want("viewpoint"))
                foreach (var e in ViewpointHandlers.Flatten(doc.SavedViewpoints.Value).Where(e => e.Item is SavedViewpoint))
                    collect("viewpoint", e.Path, e.Item.Comments);
            if (want("set"))
                foreach (var e in ViewpointHandlers.Flatten(SavedItemOps.Top(doc.SelectionSets)).Where(e => e.Item is SelectionSet))
                    collect("set", e.Path, e.Item.Comments);
            if (want("clash_result"))
            {
                try
                {
                    foreach (var test in ClashHandlers.AllTests(doc.GetClash()))
                        foreach (var r in ClashHandlers.Flatten(test))
                            collect("clash_result", test.DisplayName + " / " + r.Result.DisplayName, r.Result.Comments);
                }
                catch (System.IO.FileNotFoundException) { }
            }
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 100, 1, 1000);
            var result = Nw.Page(rows.Count, offset, limit);
            result["comments"] = rows.Skip(offset).Take(limit).Cast<object>().ToList();
            return result;
        }
    }
}
