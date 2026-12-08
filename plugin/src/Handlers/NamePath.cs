using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Paths of sets, folders, viewpoints and TimeLiner tasks are names joined with '/'. A name that itself contains
    /// '/' (or '\') is escaped as '\/' ('\\') so the path splits back correctly (audit M11). Names without those
    /// characters are unchanged, and lookups also accept the old unescaped form ("Ducts/Supply" for a set named
    /// "Ducts/Supply") so existing references keep working.
    /// </summary>
    internal static class NamePath
    {
        public static string Escape(string name)
        {
            return (name ?? "").Replace("\\", "\\\\").Replace("/", "\\/");
        }

        public static string Join(string parentPath, string name)
        {
            return string.IsNullOrEmpty(parentPath) ? Escape(name) : parentPath + "/" + Escape(name);
        }

        /// <summary>Segments of an escaped path, unescaped and trimmed; empty segments (leading/trailing '/') dropped.</summary>
        public static List<string> Split(string path)
        {
            var parts = new List<string>();
            var sb = new StringBuilder();
            var s = path ?? "";
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length) { sb.Append(s[++i]); continue; }
                if (c == '/') { Flush(sb, parts); continue; }
                sb.Append(c);
            }
            Flush(sb, parts);
            return parts;
        }

        private static void Flush(StringBuilder sb, List<string> parts)
        {
            var seg = sb.ToString().Trim();
            if (seg.Length > 0) parts.Add(seg);
            sb.Clear();
        }

        /// <summary>Canonical escaped form of a user reference (no leading/trailing '/').</summary>
        public static string Normalize(string path)
        {
            return string.Join("/", Split(path).Select(Escape));
        }

        /// <summary>Joins segments of an escaped path back without escapes (the pre-1.4 form).</summary>
        public static string Legacy(string escapedPath)
        {
            return string.Join("/", Split(escapedPath));
        }

        /// <summary>True when a stored (escaped) path is the one the user referred to, in either form.</summary>
        public static bool Same(string entryPath, string reference)
        {
            if (reference == null) return false;
            return string.Equals(entryPath, Normalize(reference), StringComparison.OrdinalIgnoreCase)
                || string.Equals(Legacy(entryPath), reference.Trim().Trim('/'), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>True when a stored path is the folder itself or lies below it (folder in either form).</summary>
        public static bool IsAtOrUnder(string entryPath, string folderRef)
        {
            if (string.IsNullOrWhiteSpace(folderRef)) return true;
            var f = Normalize(folderRef);
            if (string.Equals(entryPath, f, StringComparison.OrdinalIgnoreCase) ||
                entryPath.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase)) return true;
            var legacy = Legacy(entryPath);
            var lf = folderRef.Trim().Trim('/');
            return string.Equals(legacy, lf, StringComparison.OrdinalIgnoreCase) ||
                   legacy.StartsWith(lf + "/", StringComparison.OrdinalIgnoreCase);
        }
    }
}
