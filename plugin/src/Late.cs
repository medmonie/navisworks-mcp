using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace NavisworksMcp
{
    /// <summary>
    /// Late binding for Navisworks API members whose name or signature varies between releases
    /// (or that could not be verified against the 2027 SDK). A missing member becomes a precise
    /// UNSUPPORTED error naming Type.Member instead of a plugin that fails to load.
    /// probe_api (ProbeHandlers) reports which of these members exist in the installed release.
    /// </summary>
    internal static class Late
    {
        private const BindingFlags Inst = BindingFlags.Public | BindingFlags.Instance;

        public static object Get(object target, string property)
        {
            if (target == null) return null;
            PropertyInfo pi;
            try { pi = target.GetType().GetProperty(property, Inst); }
            catch (AmbiguousMatchException) { return null; }
            if (pi == null || pi.GetIndexParameters().Length > 0) return null;
            try { return pi.GetValue(target, null); }
            catch (TargetInvocationException tie)
            {
                // The member exists but failed (e.g. no document part yet): "not available", like a missing member.
                Log.Write("Late.Get " + target.GetType().Name + "." + property + ": " + (tie.InnerException ?? tie).Message);
                return null;
            }
        }

        public static bool TryCall(object target, string method, out object result, params object[] args)
        {
            result = null;
            if (target == null) return false;
            foreach (var m in target.GetType().GetMethods(Inst).Where(x => x.Name == method))
            {
                var ps = m.GetParameters();
                if (ps.Length != args.Length) continue;
                var converted = new object[args.Length];
                bool ok = true;
                for (int i = 0; i < ps.Length && ok; i++)
                {
                    var pt = ps[i].ParameterType;
                    var a = args[i];
                    if (a == null) { ok = !pt.IsValueType; converted[i] = null; continue; }
                    if (pt.IsInstanceOfType(a)) { converted[i] = a; continue; }
                    try { converted[i] = Coerce(a, pt); }
                    catch { ok = false; }
                }
                if (!ok) continue;
                try
                {
                    result = m.Invoke(target, converted);
                    return true;
                }
                catch (TargetInvocationException tie)
                {
                    // Rethrow the API's own exception with its original stack trace (audit L9).
                    if (tie.InnerException != null) ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                    throw;
                }
            }
            return false;
        }

        public static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t;
                try { t = asm.GetType(fullName, false); } catch { continue; }
                if (t != null) return t;
            }
            return null;
        }

        /// <summary>Enum value by name, ignoring case, spaces and underscores ("hard_conservative" → HardConservative).</summary>
        public static object EnumValue(Type enumType, string name)
        {
            var wanted = Normalize(name);
            foreach (var n in Enum.GetNames(enumType))
                if (Normalize(n) == wanted) return Enum.Parse(enumType, n);
            throw new RpcException("INVALID_PARAMS", "'" + name + "' is not a valid " + enumType.Name + ".",
                "Use one of: " + string.Join(", ", Enum.GetNames(enumType)));
        }

        private static string Normalize(string s)
        {
            return new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        }

        private static object Coerce(object value, Type type)
        {
            if (value == null) return null;
            if (type.IsInstanceOfType(value)) return value;
            if (type.IsEnum)
            {
                var s = value as string;
                return s != null ? EnumValue(type, s) : Enum.ToObject(type, value);
            }
            var underlying = Nullable.GetUnderlyingType(type);
            if (underlying != null) return Coerce(value, underlying);
            if (value is IConvertible && typeof(IConvertible).IsAssignableFrom(type))
                return Convert.ChangeType(value, type, System.Globalization.CultureInfo.InvariantCulture);
            throw new InvalidCastException();
        }

        public static RpcException Unsupported(Type type, string member)
        {
            return new RpcException("UNSUPPORTED",
                "This Navisworks release does not expose " + type.Name + "." + member + ".",
                "Run probe_api to see which API members this installation supports, and report it so the plugin can be adapted.");
        }
    }
}
