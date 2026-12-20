using System;
using HarmonyLib;
using MelonLoader;
using Il2CppBrokenArrow.Client.Ecs.Controllers;
using Il2CppBrokenArrow.Client.Ecs.Economy;
using Il2CppBrokenArrow.Client.Ecs.Economy.Systems;
using Il2CppBrokenArrow.ScriptEngine.Nodes.Economy;

namespace BALocalSkirmish
{
    // Diagnostics for "income is 300 for one second, then 0". Logs every call that sets or
    // changes money/income during a local battle, plus a money/income sample every 5s.
    // Look for lines tagged [ECON] in Latest.log.
    internal static class EconWatch
    {
        // Human-only bonus: your own income is set to HumanIncome; starting cash, AI and enemy are untouched.
        internal const bool HumanCheat = true;
        internal const float HumanIncome = 1000f;

        internal static bool IsHuman(int uid)
        {
            try { return GameController.IsInstanceAlive && GameController.Instance.GameSession.CurrentPlayer.UID == uid; }
            catch { return false; }
        }

        static float nextSample;
        static int logged, addMoneyLogged;
        static bool sampleError;

        internal static bool Active => Core.Instance != null && Core.Instance.OverridesActive;

        internal static float Now()
        { try { return GameController.IsInstanceAlive ? GameController.Instance.GameTime : -1f; } catch { return -1f; } }

        internal static void Log(string what)
        {
            if (!Active || ++logged > 400) return;
            MelonLogger.Msg($"[LocalSkirmish][ECON] t={Now():F1}s {what}");
        }

        internal static void LogAddMoney(int uid, float value)
        {
            if (!Active || ++addMoneyLogged > 15) return;   // AddMoney ticks constantly; first few only
            Log($"AddMoney uid={uid} value={value}");
        }

        public static void Reset() { nextSample = 0; logged = 0; addMoneyLogged = 0; }

        public static void Sample()
        {
            try
            {
                if (!Active || !GameController.IsInstanceAlive) return;
                var g = GameController.Instance;
                float t = g.GameTime;
                if (t < nextSample || t > 180f) return;
                nextSample = t + 5f;
                var bus = g.GetEcsEventBus?.Gameplay;
                if (bus == null || bus.GetMoney == null || bus.GetIncome == null) return;
                int human = g.GameSession.CurrentPlayer.UID;
                var sb = new System.Text.StringBuilder();
                foreach (int uid in new[] { human, 3, 5 })
                    sb.Append($" [uid {uid}: money={bus.GetMoney.Invoke(uid):F0} income={bus.GetIncome.Invoke(uid):F2}]");
                MelonLogger.Msg($"[LocalSkirmish][ECON] t={t:F1}s sample{sb}");
            }
            catch (Exception e)
            {
                if (sampleError) return;
                sampleError = true;
                MelonLogger.Warning("[LocalSkirmish][ECON] sample failed: " + e.Message);
            }
        }
    }

    [HarmonyPatch(typeof(MissionEconomySystem), "OnSetMoney")]
    static class EconSetMoneyPatch
    { static void Prefix(int targetPlayerUID, ref float value)
        {
            EconWatch.Log($"SetMoney uid={targetPlayerUID} value={value}");
        }
    }

    // The scenario script calls SetIncome(0) for every player 1.4s after the battle starts, which wipes the
    // Income option. A zero (or negative) income is replaced with the Income value chosen in the setup panel.
    [HarmonyPatch(typeof(MissionEconomySystem), "OnSetIncome")]
    static class EconSetIncomePatch
    {
        static void Prefix(int targetPlayerUID, ref float value)
        {
            float old = value;
            if (EconWatch.HumanCheat && EconWatch.Active && EconWatch.IsHuman(targetPlayerUID))
            {
                value = EconWatch.HumanIncome;
                EconWatch.Log($"SetIncome uid={targetPlayerUID} value={old} -> {value} (human income)");
                return;
            }
            int want = Core.Instance != null ? Core.Instance.BattleIncome : -1;
            if (EconWatch.Active && old <= 0f && want > 0)
            {
                value = want;
                EconWatch.Log($"SetIncome uid={targetPlayerUID} value={old} -> {want} (your Income option; the script zeroes it)");
            }
            else EconWatch.Log($"SetIncome uid={targetPlayerUID} value={old}");
        }
    }

    [HarmonyPatch(typeof(MissionEconomySystem), "OnAddIncome")]
    static class EconAddIncomePatch
    { static void Prefix(int targetPlayerUID, float value) { EconWatch.Log($"AddIncome uid={targetPlayerUID} value={value}"); } }

    [HarmonyPatch(typeof(MissionEconomySystem), "OnAddMoney")]
    static class EconAddMoneyPatch
    { static void Prefix(int targetPlayerUID, float value) { EconWatch.LogAddMoney(targetPlayerUID, value); } }

    [HarmonyPatch(typeof(MissionEconomySystem), "OnSetMaxMoney")]
    static class EconSetMaxMoneyPatch
    { static void Prefix(ref float value)
        {
            EconWatch.Log($"SetMaxMoney value={value}");
        }
    }

    [HarmonyPatch(typeof(MissionEconomySystem), "IsEnabled", MethodType.Setter)]
    static class EconEnabledPatch
    { static void Prefix(bool value) { EconWatch.Log($"MissionEconomySystem.IsEnabled = {value}"); } }

    [HarmonyPatch(typeof(PlayerEconomyService), "SetupIncomeForTeams")]
    static class EconSetupIncomePatch
    { static void Prefix() { EconWatch.Log("PlayerEconomyService.SetupIncomeForTeams"); } }

    [HarmonyPatch(typeof(PlayerEconomyService), "OnPlayersPrepared")]
    static class EconPlayersPreparedPatch
    { static void Prefix() { EconWatch.Log("PlayerEconomyService.OnPlayersPrepared"); } }

    [HarmonyPatch(typeof(PlayerEconomyService), "UseIncomeCurve", MethodType.Setter)]
    static class EconIncomeCurvePatch
    { static void Prefix(bool value) { EconWatch.Log($"PlayerEconomyService.UseIncomeCurve = {value}"); } }

    // Scenario script nodes that touch the economy.
    [HarmonyPatch(typeof(NodeSetMoney), "OnActivated")]
    static class EconNodeSetMoneyPatch
    {
        static void Prefix(NodeSetMoney __instance)
        { try { EconWatch.Log($"NODE SetMoney amount={__instance.Amount}"); } catch { } }
    }

    [HarmonyPatch(typeof(NodeSetIncome), "OnActivated")]
    static class EconNodeSetIncomePatch
    {
        static void Prefix(NodeSetIncome __instance)
        { try { EconWatch.Log($"NODE SetIncome amount={__instance.Amount}"); } catch { } }
    }

    [HarmonyPatch(typeof(NodeSetIncomeCurveState), "OnActivated")]
    static class EconNodeCurvePatch
    {
        static void Prefix(NodeSetIncomeCurveState __instance)
        { try { EconWatch.Log($"NODE SetIncomeCurveState enabled={__instance.Enabled}"); } catch { } }
    }

    [HarmonyPatch(typeof(NodeSetMaxMoney), "OnActivated")]
    static class EconNodeMaxMoneyPatch
    {
        static void Prefix(NodeSetMaxMoney __instance)
        { try { EconWatch.Log($"NODE SetMaxMoney value={__instance.Value}"); } catch { } }
    }
}
