using System;
using System.Reflection;
using HarmonyLib;
using Il2CppBrokenArrow.BrokenArrow.Client.Ecs.UI.Menu;
using Il2CppBrokenArrow.Client.Ecs.Campaign;
using Il2CppBrokenArrow.Client.Ecs.Configs.Management;
using Il2CppBrokenArrow.Client.Ecs.Controllers;
using Il2CppBrokenArrow.Client.Ecs.Decks;
using Il2CppBrokenArrow.Client.Ecs.Decks.Models;
using Il2CppBrokenArrow.Client.Ecs.Decks_v2;
using Il2CppBrokenArrow.Client.Ecs.GNetwork.RestApi;
using Il2CppBrokenArrow.Client.Ecs.GNetwork.Services.Lobby;
using Il2CppBrokenArrow.MapLoadingServices;
using Il2CppBrokenArrow.MissionEditor;
using Il2CppBrokenArrow.MissionEditor.MissionResolver;
using Il2CppBrokenArrow.MissionEditor.Storage;
using Il2CppBrokenArrow.ScriptEngine.Nodes.Spawn;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppMapLoadingServices.MapLoader;
using Il2CppVContainer;
using MelonLoader;

namespace BALocalSkirmish
{
    internal sealed class GameCompatibility
    {
        internal const string Version = "2.8.0-unofficial";

        readonly NetworkLobbyLauncher launcher;
        internal readonly ScenariosService Scenarios;
        internal readonly DeckService Decks;
        internal readonly IDataBaseResolver Databases;
        internal readonly CampaignService Campaign;
        internal IMapLoaderService MapLoader => launcher._mapLoaderService;

        GameCompatibility(PlayTabSkirmishButton button)
        {
            launcher = button._lobbyLauncher;
            Scenarios = button._scenariosService;
            Decks = launcher._authorizationService?._deckService;
            var resolver = launcher._uiService?._resolver;
            Databases = Resolve<IDataBaseResolver>(resolver);
            Campaign = Resolve<CampaignService>(resolver);
            if (Scenarios == null || Decks == null || MapLoader == null || Databases == null)
                throw new InvalidOperationException("The hangar has not provided its scenario, deck, database or map loading service.");
        }

        internal static bool IsOffline => RestApiConnector.OfflineMode;

        static bool IsLocalMenu(NetworkLobbyLauncher candidate)
        {
            return IsOffline && candidate != null && candidate._lobbySession != null
                && candidate._lobbySession.Current == null && candidate._roomSession != null
                && candidate._roomSession.Current == null;
        }

        internal bool CanLaunch => IsLocalMenu(launcher);

        internal static GameCompatibility FromOfflineMenu(PlayTabSkirmishButton button)
        {
            return IsLocalMenu(button._lobbyLauncher) ? new GameCompatibility(button) : null;
        }

        internal static T Resolve<T>(IObjectResolver resolver) where T : Il2CppObjectBase
        {
            return resolver != null && resolver.TryResolve(Il2CppType.Of<T>(), out var service)
                ? service?.TryCast<T>() : null;
        }

        internal bool CanPlayScenario(ScenarioSource scenario)
        {
            var required = scenario.MetaFile?.ContainedDLC;
            if (required == null || required.Count == 0) return true;
            var owned = Scenarios._gameMarketService?.OwnedInternalDLC;
            if (owned == null) return false;
            foreach (var dlc in required)
            {
                bool found = false;
                foreach (var id in owned)
                    if (id == dlc) { found = true; break; }
                if (!found) return false;
            }
            return true;
        }

        internal static bool Register(Core mod, out bool optionsReady)
        {
            bool deckLoad = Patch(mod, typeof(MissionLoader), nameof(MissionLoader.LoadPlayersDeck),
                typeof(AiPlayerDeckPatch), new[] { typeof(ScenarioDataHandler) });
            bool deckAssignment = Patch(mod, typeof(SharedPlayerDeck), nameof(SharedPlayerDeck.SetDeck),
                typeof(DeckAssignmentPatch), new[] { typeof(int), typeof(IDeckDataModel), typeof(IDeckDataModel).MakeByRefType() },
                isStatic: true);
            bool dispose = Patch(mod, typeof(GameController), nameof(GameController.Dispose), typeof(EndBattleDeckPatch));
            bool waves = Patch(mod, typeof(NodeSpawnMultiUnits), nameof(NodeSpawnMultiUnits.OnActivated),
                typeof(AiSpawnPatch));
            optionsReady = Patch(mod, typeof(MapRuntimeContext), nameof(MapRuntimeContext.BeginTransition),
                typeof(MapOptionsPatch), new[] { typeof(MapLoadRequest) });
            bool menu = Patch(mod, typeof(PlayTabSkirmishButton), nameof(PlayTabSkirmishButton.OnClick),
                typeof(SkirmishMenuPatch));
            if (!menu) mod.LoggerInstance.Error("Local skirmish setup unavailable for this game build.");
            return deckLoad && deckAssignment && dispose && waves;
        }

        static bool Patch(Core mod, Type targetType, string name, Type patch,
            Type[] parameters = null, bool isStatic = false)
        {
            try
            {
                // Resolve signatures before asking Harmony to detour the IL2CPP wrappers.
                var target = AccessTools.DeclaredMethod(targetType, name, parameters ?? Type.EmptyTypes);
                if (target == null || target.IsStatic != isStatic || target.ReturnType != typeof(void))
                    throw new MissingMethodException(targetType.FullName, name);

                const BindingFlags hook = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                var prefix = patch.GetMethod("Prefix", hook);
                var postfix = patch.GetMethod("Postfix", hook);
                mod.HarmonyInstance.Patch(target,
                    prefix == null ? null : new HarmonyMethod(prefix),
                    postfix == null ? null : new HarmonyMethod(postfix));
                mod.LoggerInstance.Msg("Patched " + patch.Name + " -> " + target.DeclaringType.Name + "." + target);
                return true;
            }
            catch (Exception e)
            {
                mod.LoggerInstance.Error("Patch failed for " + patch.Name + ": " + e);
                return false;
            }
        }
    }

    static class SkirmishMenuPatch
    {
        static bool Prefix(PlayTabSkirmishButton __instance)
        {
            try
            {
                var services = GameCompatibility.FromOfflineMenu(__instance);
                return services == null || Core.Instance == null || !Core.Instance.OpenSetup(services);
            }
            catch (Exception e)
            {
                MelonLogger.Error("[LocalSkirmish] Skirmish menu integration failed: " + e);
                return true;
            }
        }
    }

    static class MapOptionsPatch
    {
        static void Postfix(MapRuntimeContext __instance, MapLoadRequest __0)
        {
            Core.Instance?.ApplyMapOptions(__instance, __0);
        }
    }
}
