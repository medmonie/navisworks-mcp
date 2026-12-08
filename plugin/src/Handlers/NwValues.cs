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
    /// <summary>Property values: display text, numbers, numeric equality.</summary>
    internal static partial class Nw
    {
        // ---------------------------------------------------------------- property values

        private static string Num(double d)
        {
            return Math.Round(d, 6).ToString("0.######", CultureInfo.InvariantCulture);
        }

        /// <summary>Human-readable value, as close to the Properties panel as the API allows.</summary>
        public static string Display(VariantData v)
        {
            if (v == null) return null;
            try
            {
                switch (v.DataType)
                {
                    case VariantDataType.None: return "";
                    case VariantDataType.DisplayString: return v.ToDisplayString();
                    case VariantDataType.IdentifierString: return v.ToIdentifierString();
                    case VariantDataType.Boolean: return v.ToBoolean() ? "Yes" : "No";
                    case VariantDataType.Int32: return v.ToInt32().ToString(CultureInfo.InvariantCulture);
#if !NAVISWORKS2024   // 64-bit and unsigned property values exist from 2025/2027 (not in the 2024 API)
                    case VariantDataType.Int64: return v.ToInt64().ToString(CultureInfo.InvariantCulture);
                    case VariantDataType.Nat32: return v.ToNat32().ToString(CultureInfo.InvariantCulture);
                    case VariantDataType.Nat64: return v.ToNat64().ToString(CultureInfo.InvariantCulture);
#endif
                    case VariantDataType.Double: return Num(v.ToDouble());
                    case VariantDataType.DoubleLength: return Num(v.ToDoubleLength()) + Suffix("");
                    case VariantDataType.DoubleArea: return Num(v.ToDoubleArea()) + Suffix("²");
                    case VariantDataType.DoubleVolume: return Num(v.ToDoubleVolume()) + Suffix("³");
                    case VariantDataType.DoubleAngle: return Num(v.ToDoubleAngle() * 180.0 / Math.PI) + "°";
                    case VariantDataType.DateTime: return v.ToDateTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    case VariantDataType.NamedConstant:
                    {
                        var nc = v.ToNamedConstant();
                        return nc == null ? "" : (string.IsNullOrEmpty(nc.DisplayName) ? nc.Name : nc.DisplayName);
                    }
                    case VariantDataType.Point3D:
                    {
                        var pt = v.ToPoint3D();
                        return Num(pt.X) + ", " + Num(pt.Y) + ", " + Num(pt.Z);
                    }
                    case VariantDataType.Point2D:
                    {
                        var pt = v.ToPoint2D();
                        return Num(pt.X) + ", " + Num(pt.Y);
                    }
                }
            }
            catch { }
            try
            {
                var t = v.ToString();
                int c = t.IndexOf(':');
                return c > 0 && c < 20 ? t.Substring(c + 1) : t;
            }
            catch
            {
                return null;
            }
        }

        private static string Suffix(string power)
        {
            // Read from the active document each time (audit L16: was a static set as a side effect of RequireDocument).
            string label;
            try
            {
                var doc = Autodesk.Navisworks.Api.Application.ActiveDocument;
                label = doc == null ? "" : UnitAbbreviation(doc.Units);
            }
            catch { label = ""; }
            return string.IsNullOrEmpty(label) ? "" : " " + label + power;
        }

        private static readonly Regex FirstNumber =
            new Regex(@"[-+]?(?:\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:[.,]\d+)?)(?:[eE][-+]?\d+)?", RegexOptions.Compiled);
        private static readonly Regex Thousands = new Regex(@"^[-+]?\d{1,3}(?:,\d{3})+(?:\.\d+)?", RegexOptions.Compiled);

        /// <summary>Number for numeric property types only (no number is read out of text values).</summary>
        public static double? NumericTyped(VariantData v)
        {
            if (v == null) return null;
            try
            {
                if (v.DataType == VariantDataType.DoubleAngle) return v.ToDoubleAngle() * 180.0 / Math.PI;
                if (v.IsAnyDouble) return v.ToAnyDouble();
                if (v.DataType == VariantDataType.Int32) return v.ToInt32();
#if !NAVISWORKS2024
                if (v.DataType == VariantDataType.Int64) return v.ToInt64();
                if (v.DataType == VariantDataType.Nat32) return v.ToNat32();
                if (v.DataType == VariantDataType.Nat64) return v.ToNat64();
#endif
            }
            catch { }
            return null;
        }

        private static readonly Regex LeadingNumber =
            new Regex(@"^\s*([-+]?(?:\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:[.,]\d+)?)(?:[eE][-+]?\d+)?)\s*(.*?)\s*$", RegexOptions.Compiled);

        /// <summary>
        /// equals on numbers (audit M10): "300" matches a length shown as "300 mm"; "300 mm" matches only when the unit
        /// text is the same as the property's. Compared against the stored number and against the rounded number the
        /// Properties panel shows, with a relative tolerance of 1e-6. Text properties are never compared as numbers.
        /// </summary>
        public static bool NumericEquals(string userValue, VariantData v)
        {
            var stored = NumericTyped(v);
            if (stored == null || userValue == null) return false;
            var um = LeadingNumber.Match(userValue);
            if (!um.Success) return false;
            var u = ParseNumber(um.Groups[1].Value);
            if (u == null) return false;
            var shown = Display(v) ?? "";
            var dm = LeadingNumber.Match(shown);
            var unit = um.Groups[2].Value;
            if (unit.Length > 0 && !(dm.Success && string.Equals(unit, dm.Groups[2].Value, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (Close(u.Value, stored.Value)) return true;
            var d = dm.Success ? ParseNumber(dm.Groups[1].Value) : null;
            return d.HasValue && Close(u.Value, d.Value);
        }

        private static bool Close(double a, double b)
        {
            return Math.Abs(a - b) <= Math.Max(1e-9, 1e-6 * Math.Max(Math.Abs(a), Math.Abs(b)));
        }

        /// <summary>
        /// Numeric comparison value: the raw number for numeric types (lengths, areas and volumes in document
        /// units, angles in degrees), else the first number in the display text.
        /// </summary>
        public static double? Numeric(VariantData v)
        {
            return NumericTyped(v) ?? ParseNumber(Display(v));
        }

        /// <summary>Enum.TryParse that accepts names only: "7" or "-1" would otherwise give undefined values (audit L11).</summary>
        public static bool TryParseEnumName<T>(string s, out T value) where T : struct
        {
            value = default(T);
            if (string.IsNullOrWhiteSpace(s)) return false;
            var t = s.Trim();
            if (char.IsDigit(t[0]) || t[0] == '-' || t[0] == '+') return false;
            return Enum.TryParse(t, true, out value);
        }

        public static double? ParseNumber(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var m = FirstNumber.Match(s);
            if (!m.Success) return null;
            var t = m.Value;
            // "1,200" / "12,500.5": comma followed by groups of exactly three digits is a thousands separator
            // (audit M10); otherwise a single comma is a decimal comma ("0,25").
            if (Thousands.IsMatch(t)) t = t.Replace(",", "");
            else if (t.IndexOf('.') < 0) t = t.Replace(',', '.');
            double d;
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : (double?)null;
        }

        public static DataProperty FindProperty(ModelItem item, string category, string property, bool internalNames)
        {
            try
            {
                return internalNames
                    ? item.PropertyCategories.FindPropertyByName(category, property)
                    : item.PropertyCategories.FindPropertyByDisplayName(category, property);
            }
            catch
            {
                return null;
            }
        }
    }
}
