using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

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
            try
            {
                var pi = target.GetType().GetProperty(property, Inst);
                return pi != null ? pi.GetValue(target, null) : null;
            }
            catch
            {
                return null;
            }
        }

        public static bool Has(object target, string method, int argCount)
        {
            return target != null && target.GetType().GetMethods(Inst).Any(m => m.Name == method && m.GetParameters().Length == argCount);
        }

        public static void Set(object target, string property, object value)
        {
            var pi = target.GetType().GetProperty(property, Inst);
            if (pi == null || !pi.CanWrite)
                throw Unsupported(target.GetType(), property);
            pi.SetValue(target, Coerce(value, pi.PropertyType), null);
        }

        /// <summary>Calls the first public overload whose parameter count and types accept the arguments.</summary>
        public static object Call(object target, string method, params object[] args)
        {
            object result;
            if (TryCall(target, method, out result, args)) return result;
            throw Unsupported(target.GetType(), method + "(" + args.Length + " args)");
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
                    if (tie.InnerException != null) throw tie.InnerException;
                    throw;
                }
            }
            return false;
        }

        public static object New(Type type, params object[] args)
        {
            foreach (var c in type.GetConstructors())
            {
                var ps = c.GetParameters();
                if (ps.Length != args.Length) continue;
                bool ok = true;
                for (int i = 0; i < ps.Length && ok; i++)
                    ok = args[i] == null ? !ps[i].ParameterType.IsValueType : ps[i].ParameterType.IsInstanceOfType(args[i]);
                if (ok) return c.Invoke(args);
            }
            return null;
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

        public static string[] EnumNames(Type enumType)
        {
            return Enum.GetNames(enumType);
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

        public static IEnumerable<object> Enumerate(object collection)
        {
            var e = collection as System.Collections.IEnumerable;
            if (e == null) yield break;
            foreach (var x in e) yield return x;
        }
    }
}
