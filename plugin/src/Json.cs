using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace NavisworksMcp
{
    /// <summary>Structured error returned to the MCP client as { ok:false, code, error, hint }.</summary>
    public sealed class RpcException : Exception
    {
        public string Code { get; private set; }
        public string Hint { get; private set; }

        public RpcException(string code, string message, string hint = null) : base(message)
        {
            Code = code;
            Hint = hint;
        }
    }

    /// <summary>JSON via System.Web.Extensions (ships with .NET Framework) - no third-party DLL conflicts inside Navisworks.</summary>
    internal static class Json
    {
        private static JavaScriptSerializer Create()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 512 };
        }

        public static string Serialize(object value)
        {
            return Create().Serialize(value);
        }

        public static object DeserializeAny(string text)
        {
            return Create().DeserializeObject(text);
        }

        public static Dictionary<string, object> ParseObject(string text)
        {
            object o;
            try
            {
                o = Create().DeserializeObject(text);
            }
            catch (Exception ex)
            {
                throw new RpcException("BAD_JSON", "Request body is not valid JSON: " + ex.Message);
            }
            var d = o as Dictionary<string, object>;
            if (d == null) throw new RpcException("BAD_JSON", "Request body must be a JSON object.");
            return d;
        }
    }

    /// <summary>Typed, validated access to JSON-RPC params (case-insensitive keys).</summary>
    internal sealed class Params
    {
        private readonly Dictionary<string, object> _d;

        public Params(IDictionary<string, object> d)
        {
            _d = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (d != null)
                foreach (var kv in d) _d[kv.Key] = kv.Value;
        }

        public bool Has(string key)
        {
            object v;
            return _d.TryGetValue(key, out v) && v != null;
        }

        public object Raw(string key)
        {
            object v;
            return _d.TryGetValue(key, out v) ? v : null;
        }

        public string Str(string key, string def = null)
        {
            var v = Raw(key);
            if (v == null) return def;
            var s = Convert.ToString(v, CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(s) ? def : s.Trim();
        }

        public string RequireStr(string key)
        {
            var s = Str(key);
            if (s == null) throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' is required.");
            return s;
        }

        public int Int(string key, int def, int min, int max)
        {
            var v = Raw(key);
            if (v == null) return def;
            if (v is bool)
                throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be an integer.");
            int i;
            try
            {
                if (v is double || v is float || v is decimal)
                {
                    var d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                    if (double.IsNaN(d) || double.IsInfinity(d) || Math.Truncate(d) != d || d < int.MinValue || d > int.MaxValue)
                        throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be an integer.");
                    i = (int)d;
                }
                else
                {
                    i = Convert.ToInt32(v, CultureInfo.InvariantCulture);
                }
            }
            catch (RpcException)
            {
                throw;
            }
            catch
            {
                throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be an integer.");
            }
            if (i < min || i > max)
                throw new RpcException("INVALID_PARAMS",
                    "Parameter '" + key + "' must be between " + min + " and " + max + " (got " + i + ").");
            return i;
        }

        public double? Dbl(string key)
        {
            var v = Raw(key);
            if (v == null) return null;
            if (v is bool)
                throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be a number.");
            double d;
            try
            {
                d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch
            {
                throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be a number.");
            }
            if (double.IsNaN(d) || double.IsInfinity(d))
                throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be a finite number.");
            return d;
        }

        public bool Bool(string key, bool def)
        {
            var v = Raw(key);
            if (v == null) return def;
            if (v is bool) return (bool)v;
            var s = Convert.ToString(v, CultureInfo.InvariantCulture).Trim().ToLowerInvariant();
            if (s == "true" || s == "1" || s == "yes") return true;
            if (s == "false" || s == "0" || s == "no") return false;
            throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be true or false.");
        }

        public List<string> StrList(string key)
        {
            var v = Raw(key);
            var list = new List<string>();
            if (v == null) return list;
            var s = v as string;
            if (s != null)
            {
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
                return list;
            }
            var e = v as IEnumerable;
            if (e == null) throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be an array of strings.");
            foreach (var x in e)
            {
                if (x == null) continue;
                var t = Convert.ToString(x, CultureInfo.InvariantCulture).Trim();
                if (t.Length > 0) list.Add(t);
            }
            return list;
        }

        public Params Obj(string key)
        {
            var v = Raw(key);
            if (v == null) return null;
            var d = v as IDictionary<string, object>;
            if (d == null) throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be an object.");
            return new Params(d);
        }

        /// <summary>Array of arrays of objects, e.g. condition_groups = [[{..},{..}],[{..}]].</summary>
        public List<List<Params>> GroupList(string key)
        {
            var outer = new List<List<Params>>();
            var v = Raw(key);
            if (v == null) return outer;
            var e = v as IEnumerable;
            if (e == null || v is string || v is IDictionary<string, object>)
                throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be an array of condition arrays.");
            foreach (var g in e)
            {
                var inner = g as IEnumerable;
                if (inner == null || g is string || g is IDictionary<string, object>)
                    throw new RpcException("INVALID_PARAMS", "Every entry of '" + key + "' must be an array of conditions.");
                var list = new List<Params>();
                foreach (var x in inner)
                {
                    var d = x as IDictionary<string, object>;
                    if (d == null) throw new RpcException("INVALID_PARAMS", "Conditions in '" + key + "' must be objects.");
                    list.Add(new Params(d));
                }
                if (list.Count > 0) outer.Add(list);
            }
            return outer;
        }

        public List<Params> ObjList(string key)
        {
            var list = new List<Params>();
            var v = Raw(key);
            if (v == null) return list;
            var e = v as IEnumerable;
            if (e == null || v is string || v is IDictionary<string, object>)
                throw new RpcException("INVALID_PARAMS", "Parameter '" + key + "' must be an array of objects.");
            foreach (var x in e)
            {
                var d = x as IDictionary<string, object>;
                if (d == null) throw new RpcException("INVALID_PARAMS", "Every entry of '" + key + "' must be an object.");
                list.Add(new Params(d));
            }
            return list;
        }
    }
}
