using System;
using System.Collections.Generic;
using Autodesk.Navisworks.Api;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Closest grid intersection + level for a point: Document.Grids.ActiveSystem.ClosestIntersection(Point3D)
    /// (Navisworks 2027 API), falling back to the first grid system when none is active.
    /// </summary>
    internal sealed class GridLocator
    {
        private readonly GridSystem _system;

        public bool Available { get { return _system != null; } }

        public GridLocator(Document doc)
        {
            try
            {
                var grids = doc.Grids;
                _system = grids.ActiveSystem;
                if (_system == null)
                    foreach (GridSystem s in grids.Systems) { _system = s; break; }
            }
            catch
            {
                _system = null;
            }
        }

        public sealed class Location
        {
            public string Grid;
            public string Level;
            public double? LevelElevation;

            public string Label
            {
                get
                {
                    if (string.IsNullOrEmpty(Grid)) return Level;
                    return string.IsNullOrEmpty(Level) ? Grid : Grid + " : " + Level;
                }
            }

            public Dictionary<string, object> ToDict()
            {
                return new Dictionary<string, object>
                {
                    { "grid", Grid }, { "level", Level }, { "level_elevation", LevelElevation }, { "label", Label }
                };
            }
        }

        public Location Locate(Point3D point)
        {
            if (_system == null || point == null) return null;
            try
            {
                var inter = _system.ClosestIntersection(point);
                if (inter == null) return null;
                var loc = new Location { Grid = GridName(inter) };
                if (inter.Level != null)
                {
                    loc.Level = inter.Level.DisplayName;
                    loc.LevelElevation = Math.Round(inter.Level.Elevation, 4);
                    // The intersection's DisplayName already ends with the level ("C-3 : Level 2"); keep the grid part only.
                    var suffix = " : " + loc.Level;
                    if (loc.Grid != null && loc.Grid.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        loc.Grid = loc.Grid.Substring(0, loc.Grid.Length - suffix.Length).TrimEnd();
                }
                if (string.IsNullOrEmpty(loc.Grid) && string.IsNullOrEmpty(loc.Level)) return null;
                return loc;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>"C-3" from the two grid lines when available, else the intersection's display name.</summary>
        private static string GridName(GridIntersection inter)
        {
            try
            {
                if (inter.Line1 != null && inter.Line2 != null &&
                    !string.IsNullOrEmpty(inter.Line1.DisplayName) && !string.IsNullOrEmpty(inter.Line2.DisplayName))
                    return inter.Line1.DisplayName + "-" + inter.Line2.DisplayName;
            }
            catch { }
            return inter.DisplayName;
        }

        public string Describe(Point3D point)
        {
            var l = Locate(point);
            return l == null ? null : l.Label;
        }
    }
}
