using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Data;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Phase 3 "memory": an append-only review log in the document's own database (DocumentDatabase, SQLite inside the
    /// NWF/NWD). Notes, decisions, issues and actions from AI-assisted review sessions travel with the file and can be
    /// queried by the next session. Entries are never edited or deleted by the MCP; a later entry can reference an
    /// earlier one (relates_to) to supersede or close it.
    /// </summary>
    internal static class ReviewLogHandlers
    {
        internal const string Table = "mcp_review_log";
        private static readonly string[] EntryKinds = { "note", "decision", "issue", "action", "question", "session" };
        private static readonly string[] EntryStatuses = { "open", "closed", "info" };

        private const string CreateSql =
            "CREATE TABLE IF NOT EXISTS " + Table + " (" +
            "id INTEGER PRIMARY KEY AUTOINCREMENT, created_utc TEXT NOT NULL, author TEXT, kind TEXT NOT NULL, " +
            "status TEXT, subject TEXT NOT NULL, body TEXT, refs TEXT, relates_to INTEGER, source TEXT)";

        private static void AddParam(DbCommand cmd, string name, object value)
        {
            var prm = cmd.CreateParameter();
            prm.ParameterName = name;
            prm.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(prm);
        }

        private static bool TableExists(Document doc)
        {
            using (var cmd = new NavisworksCommand("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='" + Table + "'", doc.Database.Value))
            {
                return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object LogReview(Params p)
        {
            var doc = Nw.RequireDocument();
            var kind = (p.Str("kind") ?? "note").ToLowerInvariant();
            if (Array.IndexOf(EntryKinds, kind) < 0)
                throw new RpcException("INVALID_PARAMS", "kind must be one of: " + string.Join(", ", EntryKinds) + ".");
            var status = (p.Str("status") ?? (kind == "issue" || kind == "action" || kind == "question" ? "open" : "info")).ToLowerInvariant();
            if (Array.IndexOf(EntryStatuses, status) < 0)
                throw new RpcException("INVALID_PARAMS", "status must be one of: " + string.Join(", ", EntryStatuses) + ".");
            var subject = p.RequireStr("subject");
            if (subject.Length > 300) throw new RpcException("INVALID_PARAMS", "subject is limited to 300 characters.");
            var body = p.Str("body");
            if (body != null && body.Length > 20000) throw new RpcException("INVALID_PARAMS", "body is limited to 20000 characters.");
            var refsRaw = p.Raw("refs");
            var refs = refsRaw == null ? null : Json.Serialize(refsRaw);
            if (refs != null && refs.Length > 20000) throw new RpcException("INVALID_PARAMS", "refs is too large (20000 characters max).");
            int? relates = p.Has("relates_to") ? (int?)p.Int("relates_to", 0, 1, int.MaxValue) : null;
            var author = p.Str("author") ?? Environment.UserName;
            var created = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

            long id;
            using (var tx = doc.Database.BeginTransaction(DatabaseChangedAction.Edited))
            {
                using (var cmd = tx.Connection.CreateCommand())
                {
                    cmd.CommandText = CreateSql;
                    cmd.ExecuteNonQuery();
                }
                if (relates.HasValue)
                    using (var cmd = tx.Connection.CreateCommand())
                    {
                        cmd.CommandText = "SELECT count(*) FROM " + Table + " WHERE id = @id";
                        AddParam(cmd, "@id", relates.Value);
                        if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
                        {
                            tx.Rollback();
                            throw new RpcException("NOT_FOUND", "relates_to entry " + relates.Value + " does not exist.");
                        }
                    }
                using (var cmd = tx.Connection.CreateCommand())
                {
                    cmd.CommandText = "INSERT INTO " + Table +
                        " (created_utc, author, kind, status, subject, body, refs, relates_to, source) " +
                        "VALUES (@c, @a, @k, @s, @sub, @b, @r, @rel, @src)";
                    AddParam(cmd, "@c", created);
                    AddParam(cmd, "@a", author);
                    AddParam(cmd, "@k", kind);
                    AddParam(cmd, "@s", status);
                    AddParam(cmd, "@sub", subject);
                    AddParam(cmd, "@b", body);
                    AddParam(cmd, "@r", refs);
                    AddParam(cmd, "@rel", relates.HasValue ? (object)relates.Value : null);
                    AddParam(cmd, "@src", "navisworks-mcp " + BridgeHost.PluginVersion);
                    cmd.ExecuteNonQuery();
                }
                using (var cmd = tx.Connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT max(id) FROM " + Table;
                    id = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
                tx.Commit();
            }
            return new Dictionary<string, object>
            {
                { "id", id }, { "created_utc", created }, { "kind", kind }, { "status", status }, { "subject", subject },
                { "relates_to", relates },
                { "note", "Stored in the document database; persists when the user saves the NWF/NWD." }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object QueryReviewLog(Params p)
        {
            var doc = Nw.RequireDocument();
            int offset = p.Int("offset", 0, 0, int.MaxValue);
            int limit = p.Int("limit", 50, 1, 500);
            if (!TableExists(doc))
            {
                var empty = Nw.Page(0, offset, limit);
                empty["entries"] = new List<object>();
                empty["note"] = "This document has no review log yet (log_review creates it).";
                return empty;
            }

            var where = new List<string>();
            var args = new List<KeyValuePair<string, object>>();
            Action<string, string, object> cond = (sql, name, value) => { where.Add(sql); args.Add(new KeyValuePair<string, object>(name, value)); };
            var kinds = p.StrList("kinds").Select(k => k.ToLowerInvariant()).ToList();
            if (kinds.Count > 0)
            {
                var names = new List<string>();
                for (int i = 0; i < kinds.Count; i++) { names.Add("@k" + i); args.Add(new KeyValuePair<string, object>("@k" + i, kinds[i])); }
                where.Add("kind IN (" + string.Join(",", names) + ")");
            }
            if (p.Str("status") != null) cond("status = @st", "@st", p.Str("status").ToLowerInvariant());
            if (p.Str("text_contains") != null)
            {
                // Escape LIKE wildcards so "50%" or "A_B" match literally (audit L14).
                var lit = p.Str("text_contains").Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                cond("(subject LIKE @t ESCAPE '\\' OR body LIKE @t ESCAPE '\\' OR refs LIKE @t ESCAPE '\\')", "@t", "%" + lit + "%");
            }
            if (p.Str("since") != null)
            {
                // created_utc is stored as yyyy-MM-ddTHH:mm:ssZ; compare in the same form (audit L14).
                DateTime since;
                if (!DateTime.TryParse(p.Str("since"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out since))
                    throw new RpcException("INVALID_PARAMS", "since must be a date or date-time, e.g. 2026-12-01 or 2026-12-01T08:00:00Z.");
                cond("created_utc >= @since", "@since", since.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
            }
            if (p.Has("relates_to")) cond("(relates_to = @rel OR id = @rel)", "@rel", p.Int("relates_to", 0, 1, int.MaxValue));
            if (p.Str("author") != null) cond("author = @au", "@au", p.Str("author"));
            var whereSql = where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
            var order = string.Equals(p.Str("order"), "oldest_first", StringComparison.OrdinalIgnoreCase) ? "ASC" : "DESC";

            long total;
            using (var cmd = new NavisworksCommand("SELECT count(*) FROM " + Table + whereSql, doc.Database.Value))
            {
                foreach (var a in args) AddParam(cmd, a.Key, a.Value);
                total = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            var entries = new List<object>();
            using (var cmd = new NavisworksCommand(
                "SELECT id, created_utc, author, kind, status, subject, body, refs, relates_to FROM " + Table + whereSql +
                " ORDER BY id " + order + " LIMIT @lim OFFSET @off", doc.Database.Value))
            {
                foreach (var a in args) AddParam(cmd, a.Key, a.Value);
                AddParam(cmd, "@lim", limit);
                AddParam(cmd, "@off", offset);
                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        object refs = null;
                        if (!r.IsDBNull(7))
                        {
                            try { refs = Json.DeserializeAny(r.GetString(7)); }
                            catch { refs = r.GetString(7); }
                        }
                        entries.Add(new Dictionary<string, object>
                        {
                            { "id", r.GetInt64(0) },
                            { "created_utc", r.IsDBNull(1) ? null : r.GetString(1) },
                            { "author", r.IsDBNull(2) ? null : r.GetString(2) },
                            { "kind", r.IsDBNull(3) ? null : r.GetString(3) },
                            { "status", r.IsDBNull(4) ? null : r.GetString(4) },
                            { "subject", r.IsDBNull(5) ? null : r.GetString(5) },
                            { "body", r.IsDBNull(6) ? null : r.GetString(6) },
                            { "refs", refs },
                            { "relates_to", r.IsDBNull(8) ? (object)null : r.GetInt64(8) }
                        });
                    }
                }
            }
            var result = Nw.Page((int)total, offset, limit);
            result["entries"] = entries;
            return result;
        }

        // ================================================================== save_document_as

        /// <summary>
        /// Saves the document to a NEW .nwf/.nwd path (Save As). Never overwrites an existing file and never writes over
        /// the file that is open, so the source model cannot be damaged. Afterwards Navisworks works on the new file.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object SaveDocumentAs(Params p)
        {
            var doc = Nw.RequireDocument();
            var path = p.RequireStr("file_path").Trim().Trim('"');
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception ex) { throw new RpcException("INVALID_PARAMS", "Invalid file_path: " + ex.Message); }
            var ext = Path.GetExtension(full).ToLowerInvariant();
            if (ext != ".nwf" && ext != ".nwd")
                throw new RpcException("INVALID_PARAMS", "Only .nwf or .nwd files can be saved.",
                    ".nwf keeps links to the source models (small); .nwd embeds everything.");
            if (File.Exists(full))
                throw new RpcException("ALREADY_EXISTS", "'" + full + "' already exists; this tool never overwrites files.", "Choose a new file name.");
            var current = doc.FileName ?? "";
            if (current.Length > 0)
            {
                string currentFull = null;
                try { currentFull = Path.GetFullPath(current); } catch { }
                if (currentFull != null && string.Equals(currentFull, full, StringComparison.OrdinalIgnoreCase))
                    throw new RpcException("INVALID_PARAMS", "That is the file that is open.", "Choose a new file name.");
            }
            var dir = Path.GetDirectoryName(full);
            if (!Directory.Exists(dir))
                throw new RpcException("NOT_FOUND", "Folder '" + dir + "' does not exist.");
            var result = new Dictionary<string, object>
            {
                { "file_path", full }, { "previous_file", current }, { "was_modified", doc.IsModified }, { "dry_run", p.Bool("dry_run", false) }
            };
            if (p.Bool("dry_run", false)) return result;
            if (!p.Bool("confirm", false))
                throw new RpcException("CONFIRMATION_REQUIRED", "Saving a copy to '" + full + "' needs confirmation.",
                    "After the save Navisworks continues on the new file. Call again with confirm=true.");

            doc.SaveFile(full);
            result["saved"] = File.Exists(full);
            result["size_bytes"] = File.Exists(full) ? new FileInfo(full).Length : 0;
            result["now_open"] = doc.FileName;
            return result;
        }
    }
}
