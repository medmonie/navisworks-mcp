using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.Navisworks.Api;

namespace NavisworksMcp.Handlers
{
    internal static class SelectionHandlers
    {
        // ------------------------------------------------------------------ select_items

        public static object SelectItems(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var mode = (p.Str("mode", "replace") ?? "replace").ToLowerInvariant();
            if (mode != "replace" && mode != "add" && mode != "remove" && mode != "clear")
                throw new RpcException("INVALID_PARAMS", "mode must be replace, add, remove or clear.");

            if (mode == "clear")
            {
                doc.CurrentSelection.Clear();
                return new Dictionary<string, object> { { "mode", mode }, { "selected_count", 0 } };
            }

            var notFound = new List<string>();
            Dictionary<string, object> resolution;
            int maxTargets = p.Int("max_targets", 100000, 1, 5000000);
            var targets = Nw.ResolveTargets(doc, index, p, notFound, maxTargets, out resolution);

            var col = new ModelItemCollection();
            foreach (var t in targets) col.Add(t);

            switch (mode)
            {
                case "replace":
                    doc.CurrentSelection.CopyFrom(col);
                    break;
                case "add":
                    doc.CurrentSelection.AddRange(col);
                    break;
                case "remove":
                {
                    var removeIds = new HashSet<string>();
                    foreach (var t in targets) removeIds.Add(index.IdOf(t));
                    var keep = new ModelItemCollection();
                    foreach (ModelItem s in doc.CurrentSelection.SelectedItems)
                        if (!removeIds.Contains(index.IdOf(s))) keep.Add(s);
                    doc.CurrentSelection.CopyFrom(keep);
                    break;
                }
            }

            var result = new Dictionary<string, object>
            {
                { "mode", mode },
                { "selected_count", doc.CurrentSelection.SelectedItems.Count },
                { "resolution", resolution }
            };

            if (p.Bool("zoom_to", false) && col.Count > 0)
            {
                try
                {
                    var box = col.BoundingBox();
                    var vp = doc.CurrentViewpoint.CreateCopy();
                    vp.ZoomBox(box);
                    doc.CurrentViewpoint.CopyFrom(vp);
                    result["zoomed"] = true;
                }
                catch (Exception ex)
                {
                    result["zoomed"] = false;
                    result["zoom_warning"] = ex.Message;
                }
            }
            return result;
        }

        // ------------------------------------------------------------------ set_visibility_and_override

        private static readonly string[] Actions =
        {
            "hide", "unhide", "isolate", "unhide_all",
            "override_color", "override_transparency", "reset_appearance", "reset_all_appearance"
        };

        public static object SetVisibilityAndOverride(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var action = (p.RequireStr("action") ?? "").ToLowerInvariant();
            if (Array.IndexOf(Actions, action) < 0)
                throw new RpcException("INVALID_PARAMS", "Unknown action '" + action + "'.", "Use one of: " + string.Join(", ", Actions));

            var result = new Dictionary<string, object> { { "action", action } };

            if (action == "unhide_all")
            {
                doc.Models.ResetAllHidden();
                return result;
            }
            if (action == "reset_all_appearance")
            {
                doc.Models.ResetAllPermanentMaterials();
                return result;
            }

            var notFound = new List<string>();
            Dictionary<string, object> resolution;
            int maxTargets = p.Int("max_targets", 200000, 1, 5000000);
            var targets = Nw.ResolveTargets(doc, index, p, notFound, maxTargets, out resolution);
            result["resolution"] = resolution;
            if (targets.Count == 0)
            {
                result["changed"] = 0;
                result["hint"] = "No items resolved; nothing changed.";
                return result;
            }

            var col = new ModelItemCollection();
            foreach (var t in targets) col.Add(t);

            switch (action)
            {
                case "hide":
                    doc.Models.SetHidden(col, true);
                    break;

                case "unhide":
                {
                    // An item stays invisible while any ancestor is hidden, so unhide the ancestor chain too.
                    var withAncestors = new ModelItemCollection();
                    var seen = new HashSet<string>();
                    foreach (var t in targets)
                        for (var cur = t; cur != null; cur = cur.Parent)
                            if (seen.Add(index.IdOf(cur))) withAncestors.Add(cur);
                    doc.Models.SetHidden(withAncestors, false);
                    break;
                }

                case "isolate":
                    result["hidden_item_count"] = Isolate(doc, index, targets);
                    break;

                case "override_color":
                    doc.Models.OverridePermanentColor(col, ParseColor(p));
                    break;

                case "override_transparency":
                {
                    var t = p.Dbl("transparency");
                    if (t == null || t < 0 || t > 100)
                        throw new RpcException("INVALID_PARAMS", "transparency (0-100 %) is required for override_transparency.");
                    doc.Models.OverridePermanentTransparency(col, t.Value / 100.0);
                    break;
                }

                case "reset_appearance":
                    doc.Models.ResetPermanentMaterials(col);
                    break;
            }

            result["changed"] = targets.Count;
            return result;
        }

        /// <summary>
        /// Navisworks has no single "isolate" API call: hide every sibling along each target's ancestor chain
        /// (and every model root that contains no target), after clearing previous hides.
        /// </summary>
        private static int Isolate(Document doc, ItemIndex index, List<ModelItem> targets)
        {
            var keep = new HashSet<string>();
            foreach (var t in targets)
                for (var cur = t; cur != null; cur = cur.Parent)
                    keep.Add(index.IdOf(cur));

            var toHide = new ModelItemCollection();
            var considered = new HashSet<string>();
            int hidden = 0;

            foreach (var t in targets)
            {
                for (var cur = t; cur != null && cur.Parent != null; cur = cur.Parent)
                {
                    var parentId = index.IdOf(cur.Parent);
                    if (!considered.Add(parentId)) continue; // siblings of this parent already handled
                    int i = 0;
                    foreach (ModelItem sib in cur.Parent.Children)
                    {
                        var sibId = parentId + "/" + i;
                        if (!keep.Contains(sibId)) { toHide.Add(sib); hidden++; }
                        i++;
                    }
                }
            }
            for (int m = 0; m < doc.Models.Count; m++)
            {
                if (!keep.Contains("m" + m)) { toHide.Add(doc.Models[m].RootItem); hidden++; }
            }

            doc.Models.ResetAllHidden();
            if (toHide.Count > 0) doc.Models.SetHidden(toHide, true);
            return hidden;
        }

        private static Color ParseColor(Params p)
        {
            var hex = p.Str("color_hex");
            var obj = p.Obj("color");
            if (hex != null)
            {
                var h = hex.TrimStart('#');
                int rgb;
                if (h.Length != 6 || !int.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb))
                    throw new RpcException("INVALID_PARAMS", "color_hex must look like #FF8800.");
                return new Color(((rgb >> 16) & 0xFF) / 255.0, ((rgb >> 8) & 0xFF) / 255.0, (rgb & 0xFF) / 255.0);
            }
            if (obj != null)
            {
                int r = obj.Int("r", 0, 0, 255), g = obj.Int("g", 0, 0, 255), b = obj.Int("b", 0, 0, 255);
                return new Color(r / 255.0, g / 255.0, b / 255.0);
            }
            throw new RpcException("INVALID_PARAMS", "override_color needs color_hex (e.g. '#FF0000') or color {r,g,b} (0-255).");
        }
    }
}
