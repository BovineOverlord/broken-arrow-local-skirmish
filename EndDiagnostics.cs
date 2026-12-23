using System;
using HarmonyLib;
using Il2CppBrokenArrow.Client.Ecs.Controllers;
using Il2CppBrokenArrow.Client.Ecs.GameMode;
using Il2CppNetworkCommon.Enums;
using MelonLoader;

namespace BALocalSkirmish
{
    // Diagnostics only: logs every call that can end or decide a battle, so the log shows why the game
    // declared a DRAW. These hooks never change behaviour.
    static class EndLog
    {
        static int _stopCount;
        public static string Dump(object o)
        {
            if (o == null) return "null";
            var sb = new System.Text.StringBuilder();
            try
            {
                foreach (var p in o.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                {
                    try
                    {
                        if (p.GetIndexParameters().Length > 0) continue;
                        sb.Append(p.Name).Append('=').Append(p.GetValue(o)?.ToString() ?? "null").Append("; ");
                    }
                    catch { }
                }
            }
            catch { }
            return sb.ToString();
        }

        public static void Write(string what, object[] args, string extra = null)
        {
            // StopGameMode can be called every frame once blocked; do not flood the log.
            if (what == "GameModeService.StopGameMode" && ++_stopCount > 5 && _stopCount % 500 != 0) return;
            float t = -1f;
            try { if (GameController.IsInstanceAlive) t = GameController.Instance.GameTime; } catch { }
            string a = args == null ? "" : string.Join(", ", Array.ConvertAll(args, x => x?.ToString() ?? "null"));
            MelonLogger.Msg($"[LocalSkirmish][END] t={t:F1}s {what}({a}){(extra != null ? " " + extra : "")}");
        }

        public static string ModeInfo(GameModeService svc)
        {
            try { return $"mode={svc.GameModeType}"; } catch { return null; }
        }
    }

    [HarmonyPatch(typeof(GameModeService), "OnWinnerFound")]
    static class EndLogWinnerFound
    { static void Prefix(GameModeService __instance, object[] __args) { EndLog.Write("GameModeService.OnWinnerFound", __args, EndLog.ModeInfo(__instance)); } }

    [HarmonyPatch(typeof(GameModeService), "StopGameMode")]
    static class EndLogStopGameMode
    { static void Prefix(GameModeService __instance, object[] __args) { EndLog.Write("GameModeService.StopGameMode", __args, EndLog.ModeInfo(__instance)); } }

    [HarmonyPatch(typeof(GameModeService), "StopGameModeStartCheck")]
    static class EndLogStartCheck
    { static void Prefix(GameModeService __instance, object[] __args) { EndLog.Write("GameModeService.StopGameModeStartCheck", __args, EndLog.ModeInfo(__instance)); } }

    [HarmonyPatch(typeof(GameModeService), "SetDestructionGameMode")]
    static class EndLogSetDestruction
    { static void Prefix(object[] __args) { EndLog.Write("GameModeService.SetDestructionGameMode(timeLimitMin, score)", __args); } }

    [HarmonyPatch(typeof(GameModeService), "SetConquestGameMode")]
    static class EndLogSetConquest
    { static void Prefix(object[] __args) { EndLog.Write("GameModeService.SetConquestGameMode", __args, (__args != null && __args.Length > 0) ? "DATA: " + EndLog.Dump(__args[0]) : null); } }

    [HarmonyPatch(typeof(GameModeService), "SetWarGoalsMode")]
    static class EndLogSetWarGoals
    { static void Prefix(object[] __args) { EndLog.Write("GameModeService.SetWarGoalsMode", __args); } }

    [HarmonyPatch(typeof(DestructionMode), "GetWinner")]
    static class EndLogDestructionWinner
    { static void Postfix(TeamSide __result, object[] __args) { EndLog.Write("DestructionMode.GetWinner", __args, "-> " + __result); } }

    [HarmonyPatch(typeof(ConquestMode), "GetWinner")]
    static class EndLogConquestWinner
    { static void Postfix(TeamSide __result, object[] __args) { EndLog.Write("ConquestMode.GetWinner", __args, "-> " + __result); } }

    [HarmonyPatch(typeof(WarGoalsMode), "GetWinner")]
    static class EndLogWarGoalsWinner
    { static void Postfix(TeamSide __result, object[] __args) { EndLog.Write("WarGoalsMode.GetWinner", __args, "-> " + __result); } }

    [HarmonyPatch(typeof(Il2CppBrokenArrow.ScriptEngine.Nodes.Gameplay.NodeStopGameMode), "OnActivated")]
    static class EndLogNodeStop
    { static void Prefix(object[] __args) { EndLog.Write("NodeStopGameMode.OnActivated (scenario script)", __args); } }

    [HarmonyPatch(typeof(DestructionMode), "OnClientDeserting")]
    static class EndLogDeserting
    { static void Prefix(object[] __args) { EndLog.Write("DestructionMode.OnClientDeserting", __args); } }

    [HarmonyPatch(typeof(DestructionMode), "OnOutgoingClient")]
    static class EndLogOutgoing
    { static void Prefix(object[] __args) { EndLog.Write("DestructionMode.OnOutgoingClient", __args); } }
}
