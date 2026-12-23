using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using MelonLoader;

namespace BALocalSkirmish
{
    // Diagnostic: dumps economy / spawn related types and members from the game's Il2Cpp assemblies.
    // Writes UserData\ba-dump4.txt. Run once, send the file back.
    internal static class EconDump
    {
        // Types whose full member list is dumped.
        static readonly string[] FullTypes =
        {
            "PlayerInfo", "GameSessionContext", "SpawnMultipleUnitsData", "EntitiesHelper",
            "SpawnService", "SpawnUtils", "GameMarketService"
        };

        // Any type or member whose name matches this is listed.
        static readonly Regex Key = new Regex(
            "income|money|credit|economy|balance|supply|wallet|funds|payout|points?Per|reinforc|requisition|ShopService|DeckShop|PlayerResource|ForGroup",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static bool Noise(string n) =>
            n.StartsWith("NativeFieldInfoPtr") || n.StartsWith("NativeMethodInfoPtr") || n.StartsWith("NativeClassPtr")
            || n.Contains("<") || n.Contains("__c") || n.Contains("_d__") || n.EndsWith("GeneratedInjector");

        public static void Run(string path)
        {
            var sb = new StringBuilder();
            const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                | BindingFlags.Static | BindingFlags.DeclaredOnly;
            int hits = 0;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string an = asm.GetName().Name;
                if (!an.StartsWith("Il2CppBrokenArrow") && !an.StartsWith("Il2CppNetworkCommon") && !an.StartsWith("Il2CppShared")) continue;
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                catch { continue; }
                foreach (var t in types)
                {
                    string full = t.FullName ?? t.Name;
                    if (Noise(full)) continue;
                    bool fullDump = FullTypes.Any(f => t.Name == f);
                    bool nameHit = Key.IsMatch(t.Name);
                    var lines = new StringBuilder();
                    try
                    {
                        foreach (var m in t.GetMembers(All))
                        {
                            if (Noise(m.Name) || m.MemberType == MemberTypes.Constructor) continue;
                            if (!fullDump && !nameHit && !Key.IsMatch(m.Name)) continue;
                            string desc = m.Name;
                            try
                            {
                                if (m is MethodInfo mi)
                                    desc = (mi.IsStatic ? "static " : "") + mi.ReturnType.Name + " " + mi.Name + "("
                                        + string.Join(", ", mi.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")";
                                else if (m is PropertyInfo pi) desc = "prop " + pi.PropertyType.Name + " " + pi.Name;
                                else if (m is FieldInfo fi) desc = "field " + fi.FieldType.Name + " " + fi.Name;
                            }
                            catch { }
                            lines.AppendLine("    " + desc);
                        }
                    }
                    catch { }
                    if (lines.Length == 0 && !nameHit) continue;
                    hits++;
                    sb.AppendLine("## " + full + "  base=" + (t.BaseType?.Name ?? "?"));
                    sb.Append(lines);
                    sb.AppendLine();
                }
            }
            File.WriteAllText(path, $"# {hits} matching types\n\n" + sb);
            MelonLogger.Msg($"[LocalSkirmish] Economy dump written: {path} ({hits} types).");
        }
    }
}
