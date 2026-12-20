using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;

namespace BALocalSkirmish
{
    // Reflection helpers for the air-spawn pipeline.
    //
    // The 1.5.1 spawn API cannot be fully verified offline: the shipped dumps (ba-dump3/ba-dump4) were
    // filtered by keyword and list only a few members of SpawnData, nothing of UnitsLoader,
    // UnitsInfoService or the unit builder. Every member that is not verified is therefore resolved by
    // NAME AT RUNTIME and reported in the log, so a renamed member produces a precise message instead of
    // a compile error or a silent failure.
    internal static class AirReflect
    {
        public const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic |
                                        BindingFlags.Instance | BindingFlags.Static;
        const BindingFlags Declared = All | BindingFlags.DeclaredOnly;

        static List<Type> allTypes;
        static readonly Dictionary<string, Type> typeCache = new Dictionary<string, Type>();

        public static List<Type> AllTypes()
        {
            if (allTypes != null) return allTypes;
            var list = new List<Type>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string an = asm.GetName().Name;
                if (!an.StartsWith("Il2Cpp", StringComparison.Ordinal)) continue;
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = Array.FindAll(e.Types, t => t != null); }
                catch { continue; }
                list.AddRange(types);
            }
            allTypes = list;
            return list;
        }

        public static List<Type> FindTypes(string simpleName)
        {
            var result = new List<Type>();
            foreach (var t in AllTypes())
                if (t.Name == simpleName) result.Add(t);
            return result;
        }

        // First type with this simple name; Il2CppBrokenArrow wins over the other interop assemblies.
        public static Type FindType(string simpleName)
        {
            if (typeCache.TryGetValue(simpleName, out var cached)) return cached;
            Type best = null;
            foreach (var t in FindTypes(simpleName))
            {
                if (best == null) best = t;
                if (t.Assembly.GetName().Name == "Il2CppBrokenArrow") { best = t; break; }
            }
            typeCache[simpleName] = best;
            return best;
        }

        public static object Get(object o, string name)
        {
            if (o == null) return null;
            try
            {
                for (var c = o.GetType(); c != null; c = c.BaseType)
                {
                    var p = c.GetProperty(name, Declared);
                    if (p != null && p.GetIndexParameters().Length == 0 && p.CanRead) return p.GetValue(o);
                    var f = c.GetField(name, Declared);
                    if (f != null) return f.GetValue(o);
                }
            }
            catch { }
            return null;
        }

        public static object GetStatic(Type t, string name)
        {
            if (t == null) return null;
            try
            {
                for (var c = t; c != null; c = c.BaseType)
                {
                    var p = c.GetProperty(name, Declared);
                    if (p != null && p.GetMethod != null && p.GetMethod.IsStatic) return p.GetValue(null);
                    var f = c.GetField(name, Declared);
                    if (f != null && f.IsStatic) return f.GetValue(null);
                }
            }
            catch { }
            return null;
        }

        public static Type MemberType(Type t, string name)
        {
            for (var c = t; c != null; c = c.BaseType)
            {
                var p = c.GetProperty(name, Declared);
                if (p != null) return p.PropertyType;
                var f = c.GetField(name, Declared);
                if (f != null) return f.FieldType;
            }
            return null;
        }

        public static bool Set(object o, string name, object value)
        {
            if (o == null) return false;
            try
            {
                for (var c = o.GetType(); c != null; c = c.BaseType)
                {
                    var p = c.GetProperty(name, Declared);
                    if (p != null && p.CanWrite && p.GetIndexParameters().Length == 0)
                    {
                        p.SetValue(o, Coerce(value, p.PropertyType));
                        return true;
                    }
                    var f = c.GetField(name, Declared);
                    if (f != null && !f.IsInitOnly)
                    {
                        f.SetValue(o, Coerce(value, f.FieldType));
                        return true;
                    }
                }
            }
            catch (Exception e) { MelonLogger.Warning($"[LocalSkirmish][AIR] set {name} failed: {Unwrap(e).Message}"); }
            return false;
        }

        public static object Coerce(object v, Type target)
        {
            if (v == null || target == null || target.IsInstanceOfType(v)) return v;
            if (target.IsEnum) return Enum.ToObject(target, Convert.ToInt64(v));
            if (v is IConvertible && typeof(IConvertible).IsAssignableFrom(target)) return Convert.ChangeType(v, target);
            return v;
        }

        // An int collection in whatever shape the target member wants.
        public static object MakeIdCollection(Type target, List<int> ids)
        {
            var list = new Il2CppSystem.Collections.Generic.List<int>();
            foreach (int id in ids) list.Add(id);
            if (target == typeof(Il2CppSystem.Collections.Generic.ICollection<int>))
                return list.Cast<Il2CppSystem.Collections.Generic.ICollection<int>>();
            if (target == typeof(Il2CppSystem.Collections.Generic.IEnumerable<int>))
                return list.Cast<Il2CppSystem.Collections.Generic.IEnumerable<int>>();
            if (target == typeof(Il2CppSystem.Collections.Generic.IList<int>))
                return list.Cast<Il2CppSystem.Collections.Generic.IList<int>>();
            if (target == typeof(int[])) return ids.ToArray();
            if (target == typeof(Il2CppStructArray<int>)) return new Il2CppStructArray<int>(ids.ToArray());
            return list;
        }

        public static bool LooksLikeIntCollection(Type t)
        {
            if (t == null) return false;
            if (t == typeof(int[]) || t == typeof(Il2CppStructArray<int>)) return true;
            string n = t.Name;
            return t.Namespace != null && t.Namespace.StartsWith("Il2CppSystem.Collections.Generic", StringComparison.Ordinal)
                   && (n.StartsWith("ICollection", StringComparison.Ordinal) || n.StartsWith("IEnumerable", StringComparison.Ordinal)
                       || n.StartsWith("IList", StringComparison.Ordinal) || n.StartsWith("List", StringComparison.Ordinal));
        }

        public static MethodInfo FindMethod(Type t, string name, int minParams = 0, bool? isStatic = null)
        {
            if (t == null) return null;
            MethodInfo best = null;
            for (var c = t; c != null; c = c.BaseType)
                foreach (var m in c.GetMethods(Declared))
                {
                    if (m.Name != name || m.GetParameters().Length < minParams) continue;
                    if (isStatic.HasValue && m.IsStatic != isStatic.Value) continue;
                    if (best == null || m.GetParameters().Length < best.GetParameters().Length) best = m;
                }
            return best;
        }

        public static object Default(Type t)
        {
            if (t == null || !t.IsValueType) return null;
            try { return Activator.CreateInstance(t); } catch { return null; }
        }

        public static Exception Unwrap(Exception e)
        {
            while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
            return e;
        }

        public static string Sig(Type t)
        {
            if (t == null) return "?";
            return t.FullName ?? t.Name;
        }

        public static string Sig(MethodBase m)
        {
            var ps = new List<string>();
            foreach (var p in m.GetParameters()) ps.Add(Sig(p.ParameterType) + " " + p.Name);
            string ret = m is MethodInfo mi ? Sig(mi.ReturnType) : "ctor";
            return (m.IsStatic ? "static " : "") + ret + " " + m.Name + "(" + string.Join(", ", ps) + ")";
        }
    }

    // One-shot API dump for the types the aircraft pipeline depends on. Run automatically a few seconds
    // after start-up (UserData\ba-air-api.txt) and on demand. Unlike ba-dump3/ba-dump4 it is NOT keyword
    // filtered: every member of every listed type is written, including constructors and non-public ones.
    internal static class AirDiagnostics
    {
        static readonly string[] Wanted =
        {
            "SpawnService", "SpawnData", "SpawnUtils", "SpawnerLocation", "SpawnerLocationResponse",
            "UnitEcsBuilder", "UnitBuilder", "UnitsInfoService", "UnitsLoader", "DataBaseService",
            "Units", "UnitModData", "ModDataItem", "CargoData", "MultiUnits", "SpawnMultipleUnitsData",
            "NodeSpawnMultiUnits", "EcsEventBus", "GameplayBus", "GameController", "EntitiesHelper",
            "DeckSlotModel", "DeckModData", "IUnitLoadScope", "UnitLoadScope", "PlayerInfo", "IPlayerInfo",
            "DeployService", "UnitInitData", "SpawnMainUnitData", "SpawnCommandWorker"
        };

        public static void DumpApi(string path)
        {
            var sb = new StringBuilder();
            var written = new HashSet<Type>();
            int count = 0;
            sb.Append("# Broken Arrow air-spawn API dump  ").Append(DateTime.Now.ToString("s")).Append('\n');
            sb.Append("# Every member of each type below (declared only, public and non-public).\n\n");
            foreach (string name in Wanted)
            {
                var found = AirReflect.FindTypes(name);
                if (found.Count == 0) { sb.Append("## ").Append(name).Append("  -> NOT FOUND in any Il2Cpp assembly\n\n"); continue; }
                foreach (var t in found) if (written.Add(t)) { WriteType(sb, t); count++; }
            }
            // Everything in a ".Spawn" namespace of the main assembly (spawn pipeline helpers).
            foreach (var t in AirReflect.AllTypes())
            {
                if (count > 220) break;
                string ns = t.Namespace ?? "";
                if (t.Assembly.GetName().Name != "Il2CppBrokenArrow") continue;
                if (!(ns.EndsWith(".Spawn", StringComparison.Ordinal) || ns.Contains(".Spawn."))) continue;
                if (t.Name.Contains("GeneratedInjector") || !written.Add(t)) continue;
                WriteType(sb, t); count++;
            }
            File.WriteAllText(path, sb.ToString());
            MelonLogger.Msg($"[LocalSkirmish][AIR] API dump written: {path} ({count} types).");
        }

        static void WriteType(StringBuilder sb, Type t)
        {
            sb.Append("## ").Append(t.FullName).Append("  (").Append(t.Assembly.GetName().Name).Append(")  base=")
              .Append(t.BaseType?.FullName ?? "-").Append('\n');
            const BindingFlags decl = AirReflect.All | BindingFlags.DeclaredOnly;
            try
            {
                foreach (var c in t.GetConstructors(decl)) sb.Append("  ctor   ").Append(AirReflect.Sig(c)).Append('\n');
                foreach (var f in t.GetFields(decl))
                {
                    if (f.Name.StartsWith("NativeFieldInfoPtr_", StringComparison.Ordinal) ||
                        f.Name.StartsWith("NativeMethodInfoPtr_", StringComparison.Ordinal) ||
                        f.Name.StartsWith("NativeClassPtr", StringComparison.Ordinal)) continue;
                    sb.Append("  field  ").Append(f.IsStatic ? "static " : "").Append(AirReflect.Sig(f.FieldType)).Append(' ').Append(f.Name).Append('\n');
                }
                foreach (var p in t.GetProperties(decl))
                    sb.Append("  prop   ").Append(AirReflect.Sig(p.PropertyType)).Append(' ').Append(p.Name)
                      .Append(p.CanRead ? " get" : "").Append(p.CanWrite ? " set" : "").Append('\n');
                foreach (var m in t.GetMethods(decl))
                {
                    if (m.IsSpecialName) continue;
                    sb.Append("  method ").Append(AirReflect.Sig(m)).Append('\n');
                }
            }
            catch (Exception e) { sb.Append("  (members unreadable: ").Append(e.Message).Append(")\n"); }
            sb.Append('\n');
        }
    }
}
