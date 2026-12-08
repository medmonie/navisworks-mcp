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
    /// <summary>Shared Navisworks helpers: document access, names, element resolution. Everything here runs on the UI thread.</summary>
    internal static partial class Nw
    {
        public const int MaxPathChars = 400;

        public static Document RequireDocument()
        {
            var doc = NwApp.ActiveDocument;
            if (doc == null || doc.Models == null || doc.Models.Count == 0)
                throw new RpcException("NO_DOCUMENT", "No model is open in Navisworks.",
                    "Open or append an .nwd / .nwf / .nwc file in Navisworks, then retry.");
            return doc;
        }

        /// <summary>Items as a ModelItemCollection (cleanup: was the same loop in eight handlers).</summary>
        public static ModelItemCollection ToCollection(IEnumerable<ModelItem> items)
        {
            var col = new ModelItemCollection();
            foreach (var i in items) col.Add(i);
            return col;
        }

        public static string UnitAbbreviation(Units u)
        {
            switch (u)
            {
                case Units.Meters: return "m";
                case Units.Centimeters: return "cm";
                case Units.Millimeters: return "mm";
                case Units.Feet: return "ft";
                case Units.Inches: return "in";
                case Units.Yards: return "yd";
                case Units.Kilometers: return "km";
                case Units.Miles: return "mi";
                default: return u.ToString();
            }
        }

        public static string Name(ModelItem item)
        {
            var n = item.DisplayName;
            if (string.IsNullOrEmpty(n)) n = item.ClassDisplayName;
            return string.IsNullOrEmpty(n) ? "(unnamed)" : n;
        }

        public static string GuidOrNull(ModelItem item)
        {
            var g = item.InstanceGuid;
            return g == Guid.Empty ? null : g.ToString();
        }

        public static string DisplayPath(ModelItem item)
        {
            var names = new List<string>();
            for (var cur = item; cur != null; cur = cur.Parent) names.Add(Name(cur));
            names.Reverse();
            var path = string.Join(" > ", names);
            return path.Length <= MaxPathChars ? path : "..." + path.Substring(path.Length - MaxPathChars);
        }

        public static Dictionary<string, object> Summary(ModelItem item, ItemIndex index, bool includePath)
        {
            var d = new Dictionary<string, object>
            {
                { "id", index != null ? index.IdOf(item) : null },
                { "name", Name(item) },
                { "class", item.ClassDisplayName },
                { "guid", GuidOrNull(item) },
                { "has_geometry", item.HasGeometry },
                { "hidden", item.IsHidden }
            };
            if (includePath) d["path"] = DisplayPath(item);
            return d;
        }

        // ---------------------------------------------------------------- element resolution (1.2.1)

        /// <summary>
        /// The element a geometry item belongs to: the item itself when it carries an Element/IFC tab, else the nearest
        /// composite ancestor (a Revit/IFC element in the Selection Tree), else the item. Clash results and many finds
        /// point at the geometry child ("Solid", a material name) that has no element properties.
        /// </summary>
        public static ModelItem ElementOf(ModelItem item)
        {
            if (item == null) return null;
            if (HasElementTab(item)) return item;
            // Nearest ancestor with an Element/IFC tab wins (a nested family's inner composite has none);
            // the nearest composite is the fallback for formats without element tabs.
            ModelItem firstComposite = null;
            int guard = 0;
            for (var cur = item.Parent; cur != null && guard < 16; cur = cur.Parent, guard++)
            {
                if (IsFileNode(cur)) break;
                if (HasElementTab(cur)) return cur;
                if (firstComposite == null && cur.IsComposite) firstComposite = cur;
            }
            return firstComposite ?? item;
        }

        private static bool HasElementTab(ModelItem item)
        {
            try
            {
                return item.PropertyCategories.FindCategoryByName("LcRevitData_Element") != null ||
                       item.PropertyCategories.FindCategoryByName("LcIFCProperty") != null;
            }
            catch { return false; }
        }

        public static bool IsFileNode(ModelItem item)
        {
            try { return string.Equals(item.ClassName, "LcOaPartition", StringComparison.Ordinal) || string.Equals(item.ClassDisplayName, "File", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>Nearest file node above the item (the NWC/RVT/IFC inside an NWD or NWF), its display name.</summary>
        public static string SourceFileOf(ModelItem item)
        {
            for (var cur = item; cur != null; cur = cur.Parent)
                if (IsFileNode(cur)) return Name(cur);
            return null;
        }

        /// <summary>Property on the item, else on its ancestors up to and including its element (not past the file node).</summary>
        public static DataProperty FindPropertyUp(ModelItem item, string category, string property, bool internalNames)
        {
            var element = ElementOf(item);
            for (var cur = item; cur != null; cur = cur.Parent)
            {
                var dp = FindProperty(cur, category, property, internalNames);
                if (dp != null) return dp;
                if (cur == element || IsFileNode(cur)) break;
            }
            return null;
        }

        /// <summary>
        /// Same walk for callers that already resolved the item's element (a scan over many items resolves it once
        /// per item instead of once per property).
        /// </summary>
        public static DataProperty FindPropertyUp(ModelItem item, ModelItem element, string category, string property, bool internalNames)
        {
            for (var cur = item; cur != null; cur = cur.Parent)
            {
                var dp = FindProperty(cur, category, property, internalNames);
                if (dp != null) return dp;
                if (cur == element || IsFileNode(cur)) break;
            }
            return null;
        }

        /// <summary>Element-level summary for a geometry item: element id path, name, type, category, source element id, file.</summary>
        public static Dictionary<string, object> ElementSummary(ModelItem item, ItemIndex index)
        {
            var e = ElementOf(item);
            if (e == null) return null;
            var d = new Dictionary<string, object>
            {
                { "id", index != null ? index.IdOf(e) : null },
                { "name", Name(e) },
                { "type", e.ClassDisplayName },
                { "guid", GuidOrNull(e) },
                { "source_file", SourceFileOf(e) }
            };
            var cat = FindProperty(e, "LcRevitData_Element", "LcRevitPropertyElementCategory", true) ?? FindProperty(e, "Element", "Category", false);
            if (cat != null) d["category"] = Display(cat.Value);
            var eid = FindProperty(e, "LcRevitData_Element", "LcRevitPropertyElementId", true) ?? FindProperty(e, "Element", "Id", false)
                      ?? FindProperty(e, "Element ID", "Value", false);
            if (eid != null) d["element_id"] = Display(eid.Value);
            return d;
        }
    }
}
