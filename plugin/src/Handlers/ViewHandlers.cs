using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Bitmap = System.Drawing.Bitmap;
using Image = System.Drawing.Image;
using Autodesk.Navisworks.Api;

namespace NavisworksMcp.Handlers
{
    /// <summary>Phase 1 "See &amp; locate": snapshots, bounding boxes, zoom, section box, save viewpoint.</summary>
    internal static class ViewHandlers
    {
        // ------------------------------------------------------------------ capture_view_image

        public static object CaptureViewImage(Params p)
        {
            var doc = Nw.RequireDocument();
            int width = p.Int("width", 1024, 64, 2048);
            int height = p.Int("height", 0, 0, 2048);
            var format = (p.Str("format", "jpeg") ?? "jpeg").ToLowerInvariant();
            if (format != "jpeg" && format != "png") throw new RpcException("INVALID_PARAMS", "format must be jpeg or png.");
            int quality = p.Int("quality", 80, 30, 95);
            bool overlay = p.Bool("include_overlay", false);

            if (height == 0) height = AspectHeight(doc, width);
            string mime;
            var data = Capture(doc, width, height, format, quality, overlay, out mime);
            return new Dictionary<string, object>
            {
                { "mime_type", mime }, { "width", width }, { "height", height },
                { "bytes", data.Length * 3 / 4 }, { "data_base64", data }
            };
        }

        /// <summary>Keeps the live view's aspect ratio when only a width is given.</summary>
        internal static int AspectHeight(Document doc, int width)
        {
            try
            {
                var view = doc.ActiveView;
                if (view != null && view.Width > 0 && view.Height > 0)
                    return Math.Max(64, Math.Min(2048, (int)Math.Round(width * (double)view.Height / view.Width)));
            }
            catch { }
            return Math.Max(64, width * 10 / 16);
        }

        /// <summary>View.GenerateImage(style, width, height, enableSectioning) encoded as base64 JPEG/PNG.</summary>
        internal static string Capture(Document doc, int width, int height, string format, int quality, bool overlay, out string mime)
        {
            var view = doc.ActiveView;
            if (view == null)
                throw new RpcException("CAPTURE_FAILED", "Navisworks has no active 3D view.", "Make sure the Scene View is open.");
            Bitmap img;
            try
            {
                img = view.GenerateImage(overlay ? ImageGenerationStyle.ScenePlusOverlay : ImageGenerationStyle.Scene, width, height, true);
            }
            catch (Exception ex)
            {
                throw new RpcException("CAPTURE_FAILED", "Navisworks could not render the image: " + ex.Message,
                    "Make sure the 3D view is visible (not minimised) and try a smaller size.");
            }
            if (img == null) throw new RpcException("CAPTURE_FAILED", "GenerateImage returned no image.", "Make sure the 3D view is visible.");
            return Encode(img, format, quality, out mime);
        }

        internal static string Encode(Image img, string format, int quality, out string mime)
        {
            using (img)
            using (var ms = new MemoryStream())
            {
                if (format == "png")
                {
                    img.Save(ms, ImageFormat.Png);
                    mime = "image/png";
                }
                else
                {
                    var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                        img.Save(ms, codec, ep);
                    }
                    mime = "image/jpeg";
                }
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        // ------------------------------------------------------------------ get_item_bounding_box

        public static object GetItemBoundingBox(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            int maxItems = p.Int("max_items", 100, 1, 1000);
            bool includeGrid = p.Bool("include_grid", true);
            var notFound = new List<string>();
            Dictionary<string, object> resolution;
            var targets = Nw.ResolveTargets(doc, index, p, notFound, p.Int("max_targets", 200000, 1, 5000000), out resolution);
            var grid = includeGrid ? new GridLocator(doc) : null;

            var items = new List<object>();
            foreach (var item in targets.Take(maxItems))
            {
                var d = Nw.Summary(item, index, p.Bool("include_paths", false));
                var box = Nw.BoxOf(item);
                if (box == null)
                {
                    d["bounding_box"] = null;
                    d["note"] = "no geometry";
                }
                else
                {
                    d["bounding_box"] = Nw.BoxDict(box);
                    if (grid != null)
                    {
                        var loc = grid.Locate(Nw.CenterOf(box));
                        d["grid_location"] = loc != null ? loc.ToDict() : null;
                    }
                }
                items.Add(d);
            }

            var union = Nw.BoxOf(targets);
            var result = new Dictionary<string, object>
            {
                { "units", doc.Units.ToString() },
                { "resolution", resolution },
                { "combined_bounding_box", union != null ? Nw.BoxDict(union) : null },
                { "returned", items.Count },
                { "items_truncated", targets.Count > maxItems },
                { "items", items }
            };
            if (grid != null && !grid.Available) result["grid_note"] = "No grid API or no grids in this document; grid_location omitted.";
            if (grid != null && union != null)
            {
                var loc = grid.Locate(Nw.CenterOf(union));
                if (loc != null) result["combined_grid_location"] = loc.ToDict();
            }
            return result;
        }

        // ------------------------------------------------------------------ zoom_to_items

        public static object ZoomToItems(Params p)
        {
            var doc = Nw.RequireDocument();
            var index = new ItemIndex(doc);
            var notFound = new List<string>();
            Dictionary<string, object> resolution;
            var targets = Nw.ResolveTargets(doc, index, p, notFound, p.Int("max_targets", 200000, 1, 5000000), out resolution);
            var box = Nw.BoxOf(targets);
            if (box == null)
                throw new RpcException("NO_GEOMETRY", "None of the targets has geometry to zoom to.", "Pick items with has_geometry=true.");

            double padPct = p.Dbl("padding_percent") ?? 10;
            if (padPct < 0 || padPct > 500)
                throw new RpcException("INVALID_PARAMS", "padding_percent must be between 0 and 500.");
            box = Nw.Pad(box, padPct);
            ZoomTo(doc, box);

            if (p.Bool("select", false))
            {
                var col = Nw.ToCollection(targets);
                doc.CurrentSelection.CopyFrom(col);
            }
            return new Dictionary<string, object>
            {
                { "resolution", resolution }, { "zoom_box", Nw.BoxDict(box) }, { "units", doc.Units.ToString() },
                { "selected", p.Bool("select", false) }
            };
        }

        internal static void ZoomTo(Document doc, BoundingBox3D box)
        {
            var vp = doc.CurrentViewpoint.CreateCopy();
            vp.ZoomBox(box);
            doc.CurrentViewpoint.CopyFrom(vp);
        }

        // ------------------------------------------------------------------ set_section_box

        public static object SetSectionBox(Params p)
        {
            var doc = Nw.RequireDocument();
            var action = (p.Str("action", "around_items") ?? "").ToLowerInvariant();
            var view = doc.ActiveView;
            if (view == null) throw new RpcException("NO_VIEW", "Navisworks has no active 3D view.", "Open the Scene View.");

            var result = new Dictionary<string, object> { { "action", action }, { "units", doc.Units.ToString() } };
            string json;
            BoundingBox3D zoomBox = null;
            switch (action)
            {
                case "get":
                    result["clipping_json"] = view.GetClippingPlanes();
                    return result;

                case "clear":
                {
                    var current = view.GetClippingPlanes();
                    json = !string.IsNullOrEmpty(current) && current.IndexOf("\"Enabled\"", StringComparison.Ordinal) >= 0
                        ? Regex.Replace(current, "\"Enabled\"\\s*:\\s*true", "\"Enabled\":false")
                        : ClippingOffJson;
                    break;
                }

                case "around_items":
                {
                    var index = new ItemIndex(doc);
                    var notFound = new List<string>();
                    Dictionary<string, object> resolution;
                    var targets = Nw.ResolveTargets(doc, index, p, notFound, p.Int("max_targets", 200000, 1, 5000000), out resolution);
                    var box = Nw.BoxOf(targets);
                    if (box == null) throw new RpcException("NO_GEOMETRY", "None of the targets has geometry.", "Pick items with has_geometry=true.");
                    double padPct = p.Dbl("padding_percent") ?? 10;
                    double minPad = p.Dbl("min_padding") ?? 0;
                    if (padPct < 0 || padPct > 500) throw new RpcException("INVALID_PARAMS", "padding_percent must be between 0 and 500.");
                    if (minPad < 0) throw new RpcException("INVALID_PARAMS", "min_padding must be >= 0.");
                    box = Nw.Pad(box, padPct, minPad);
                    result["resolution"] = resolution;
                    result["box"] = Nw.BoxDict(box);
                    json = BoxJson(box);
                    if (p.Bool("zoom", true)) zoomBox = Nw.Pad(box, 15);
                    break;
                }

                case "box":
                {
                    var min = p.Obj("min");
                    var max = p.Obj("max");
                    if (min == null || max == null) throw new RpcException("INVALID_PARAMS", "action 'box' needs min {x,y,z} and max {x,y,z}.");
                    var box = new BoundingBox3D(
                        new Point3D(min.Dbl("x") ?? 0, min.Dbl("y") ?? 0, min.Dbl("z") ?? 0),
                        new Point3D(max.Dbl("x") ?? 0, max.Dbl("y") ?? 0, max.Dbl("z") ?? 0));
                    if (!Nw.IsValid(box)) throw new RpcException("INVALID_PARAMS", "min must be below max on every axis.");
                    result["box"] = Nw.BoxDict(box);
                    json = BoxJson(box);
                    break;
                }

                case "raw":
                    json = p.RequireStr("clip_json");
                    break;

                default:
                    throw new RpcException("INVALID_PARAMS", "action must be around_items, box, clear, get or raw.");
            }

            bool ok;
            try { ok = view.TrySetClippingPlanes(json); }
            catch (Exception ex) { throw new RpcException("SECTION_FAILED", "Navisworks rejected the clipping definition: " + ex.Message, null); }
            if (!ok)
                throw new RpcException("SECTION_FAILED", "Navisworks rejected the clipping definition.",
                    "Set a section box by hand, call set_section_box action='get' to see this release's JSON, then use action='raw'.");
            // Zoom only AFTER clipping succeeds so a failed section box never leaves the camera moved.
            if (zoomBox != null) ZoomTo(doc, zoomBox);
            result["applied_json"] = json;
            try { result["clipping_json"] = view.GetClippingPlanes(); } catch { }
            return result;
        }

        internal const string ClippingOffJson = "{\"Type\":\"ClipPlaneSet\",\"Version\":1,\"Enabled\":false}";

        internal static string BoxJson(BoundingBox3D b)
        {
            Func<double, string> f = v => v.ToString("R", CultureInfo.InvariantCulture);
            return "{\"Type\":\"ClipPlaneSet\",\"Version\":1,\"OrientedBox\":{\"Type\":\"OrientedBox3D\",\"Version\":1,\"Box\":[[" +
                   f(b.Min.X) + "," + f(b.Min.Y) + "," + f(b.Min.Z) + "],[" + f(b.Max.X) + "," + f(b.Max.Y) + "," + f(b.Max.Z) +
                   "]],\"Rotation\":[0,0,0]},\"Enabled\":true,\"Mode\":\"Box\"}";
        }

        // ------------------------------------------------------------------ save_viewpoint

        public static object SaveViewpoint(Params p)
        {
            var doc = Nw.RequireDocument();
            var name = p.RequireStr("name");
            var folder = p.Str("folder");
            var part = doc.SavedViewpoints;

            GroupItem parent = folder != null ? SavedItemOps.EnsureFolder(part, folder, p.Bool("create_folder", true)) : null;
            var siblings = parent == null ? SavedItemOps.Top(part) : parent.Children;
            if (!p.Bool("allow_duplicate", false))
                foreach (SavedItem s in siblings)
                    if (string.Equals(s.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                        throw new RpcException("ALREADY_EXISTS", "A viewpoint named '" + name + "' already exists there.",
                            "Choose another name or pass allow_duplicate=true.");

            var copy = doc.CurrentViewpoint.CreateCopy();
            var sv = new SavedViewpoint(copy) { DisplayName = name };
            SavedItemOps.Insert(part, parent, sv);

            var path = NamePath.Join(folder == null ? null : NamePath.Normalize(folder), name);
            var created = ViewpointHandlers.Flatten(SavedItemOps.Top(part))
                .LastOrDefault(e => e.Item is SavedViewpoint && NamePath.Same(e.Path, path));
            return new Dictionary<string, object>
            {
                { "saved", true },
                { "path", created != null ? created.Path : path },
                { "guid", created != null ? created.Item.Guid.ToString() : null },
                { "note", "Hidden items and colour overrides are stored only if 'Hide/Required' and 'Override Material' are enabled for viewpoints in Navisworks Options > Interface > Viewpoint Defaults." }
            };
        }
    }
}
