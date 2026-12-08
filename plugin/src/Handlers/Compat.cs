using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// API differences between Navisworks releases, kept in one place so the handlers read the same for every build.
    /// Verified by diffing the public API of Navisworks Manage 2024 (series 21) against 2027 (series 24):
    /// in 2024, clash "Assigned To" / "Approved By" and comment authors are plain strings, status edits take no user,
    /// and there is no Assignee type. Everything else the plugin calls is present in both.
    /// </summary>
    internal static class Compat
    {
#if NAVISWORKS2024
        public static string AssignedTo(IClashResult r) { try { return Clean(r.AssignedTo); } catch { return null; } }
        public static string ApprovedBy(IClashResult r) { try { return Clean(r.ApprovedBy); } catch { return null; } }

        public static void EditStatus(DocumentClashTests td, IClashResult r, ClashResultStatus status, string user)
        {
            td.TestsEditResultStatus(r, status);
        }

        /// <summary>Empty string removes the assignment.</summary>
        public static void EditAssignedTo(DocumentClashTests td, IClashResult r, string who)
        {
            td.TestsEditResultAssignedTo(r, who ?? "");
        }

        public static Comment NewComment(string body, CommentStatus status, string author)
        {
            return new Comment(body, status, author);
        }

        public static Comment UniqueComment(Document doc, string body, CommentStatus status, string author)
        {
            return doc.CreateCommentWithUniqueId(body, status, author);
        }

        public static string AuthorOf(Comment c) { try { return Clean(c.Author); } catch { return null; } }

        private static string Clean(string s) { return string.IsNullOrWhiteSpace(s) ? null : s; }
#else
        public static string AssignedTo(IClashResult r) { try { return Who(r.AssignedTo); } catch { return null; } }
        public static string ApprovedBy(IClashResult r) { try { return Who(r.ApprovedBy); } catch { return null; } }

        public static void EditStatus(DocumentClashTests td, IClashResult r, ClashResultStatus status, string user)
        {
            td.TestsEditResultStatus(r, status, new Assignee(user));
        }

        /// <summary>Empty string removes the assignment.</summary>
        public static void EditAssignedTo(DocumentClashTests td, IClashResult r, string who)
        {
            td.TestsEditResultAssignedTo(r, string.IsNullOrEmpty(who) ? new Assignee() : new Assignee(who));
        }

        public static Comment NewComment(string body, CommentStatus status, string author)
        {
            return new Comment(body, status, new Assignee(author));
        }

        public static Comment UniqueComment(Document doc, string body, CommentStatus status, string author)
        {
            return doc.CreateCommentWithUniqueId(body, status, new Assignee(author));
        }

        public static string AuthorOf(Comment c) { try { return c.Author != null ? c.Author.DisplayName : null; } catch { return null; } }

        private static string Who(Assignee a) { return a != null && a.Assigned ? a.DisplayName : null; }
#endif
    }
}
