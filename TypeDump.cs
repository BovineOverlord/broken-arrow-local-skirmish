using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using MelonLoader;

namespace BALocalSkirmish
{
    // One-off diagnostic: writes every Il2Cpp type whose name contains a keyword, with its members,
    // to UserData/ba-dump3.txt. Used to find which game type decides a battle's result.
    internal static class TypeDump
    {
        static readonly string[] Keywords =
        {
            "Victory", "Defeat", "Draw", "GameResult", "EndGame", "WinCondition", "BattleEnd", "GameMode",
            "Surrender", "MatchResult", "Outcome", "GameOver", "FightResult", "BattleResult", "Capitulat"
        };

        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                 BindingFlags.Static | BindingFlags.DeclaredOnly;

        public static void Run(string path)
        {
            var sb = new StringBuilder();
            int typeCount = 0;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string an = asm.GetName().Name;
                if (!an.StartsWith("Il2Cpp", StringComparison.Ordinal)) continue;
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = Array.FindAll(e.Types, t => t != null); }
                catch { continue; }
                foreach (var t in types)
                {
                    string name = t.FullName ?? t.Name;
                    if (!Matches(name)) continue;
                    if (++typeCount > 250) break;
                    sb.Append("## ").Append(name).Append("  (").Append(an).Append(")  base=")
                      .Append(t.BaseType?.FullName ?? "-").Append('\n');
                    Members(sb, t);
                    sb.Append('\n');
                }
            }
            File.WriteAllText(path, $"# {typeCount} types\n\n" + sb);
            MelonLogger.Msg($"[LocalSkirmish] Type dump written: {path} ({typeCount} types).");
        }

        static bool Matches(string name)
        {
            foreach (var k in Keywords)
                if (name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        static void Members(StringBuilder sb, Type t)
        {
            try
            {
                foreach (var f in t.GetFields(All)) sb.Append("  field  ").Append(Sig(f.FieldType)).Append(' ').Append(f.Name).Append('\n');
                foreach (var p in t.GetProperties(All)) sb.Append("  prop   ").Append(Sig(p.PropertyType)).Append(' ').Append(p.Name).Append('\n');
                foreach (var m in t.GetMethods(All))
                {
                    if (m.IsSpecialName) continue;
                    var ps = new List<string>();
                    foreach (var p in m.GetParameters()) ps.Add(Sig(p.ParameterType) + " " + p.Name);
                    sb.Append("  method ").Append(m.IsStatic ? "static " : "").Append(Sig(m.ReturnType)).Append(' ')
                      .Append(m.Name).Append('(').Append(string.Join(", ", ps)).Append(")\n");
                }
            }
            catch (Exception e) { sb.Append("  (members unreadable: ").Append(e.Message).Append(")\n"); }
        }

        static string Sig(Type t) => t == null ? "?" : (t.FullName ?? t.Name);
    }
}
