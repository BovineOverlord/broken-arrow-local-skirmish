using System;
using System.IO;
using System.Collections.Generic;
using MelonLoader;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using Il2CppTMPro;
using Text = Il2CppTMPro.TextMeshProUGUI;
using UnityEngine.Events;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppBrokenArrow.Client.Ecs.GNetwork.Services.Lobby;               // NetworkLobbyService
using Il2CppBrokenArrow.MapLoadingServices;                              // IMapLoaderService, IMapRuntimeContext
using Il2CppBrokenArrow.Client.Ecs.Configs.Management;                  // IDataBaseResolver
using Il2CppBrokenArrow.DataBase;                                       // DataBaseSourceData
using Il2CppBrokenArrow.MissionEditor.MissionResolver;                    // ScenarioSource, ScenariosService, ScenarioType
using Il2CppBrokenArrow.MissionEditor.Storage;                           // ScenarioMetaFile, ScenarioPublicOption
using Il2CppBrokenArrow.Shared.Ecs.Services;                             // Session
using Il2CppBrokenArrow.Client.Ecs.Decks;                                // DeckService
using Il2CppBrokenArrow.Client.Ecs.Decks.Models;                         // IDeckDataModel
using Il2CppBrokenArrow.Client.Ecs.Decks_v2;                             // PreloadSharedPlayerDeck
using Il2CppBrokenArrow.Client.Ecs.Campaign;                             // CampaignService
using Il2CppBrokenArrow.Shared.Ecs.Enums;                                // DifficultyLevel
using Il2CppNetworkCommon.Enums;                                          // LobbyType
using Il2CppBrokenArrow.MissionEditor;                                  // MissionLoader
using Il2CppBrokenArrow.Client.Ecs.Configs;                             // GameSessionContext
using Il2CppBrokenArrow.Client.Ecs.Controllers;                         // GameController
using Il2CppBrokenArrow.ScriptEngine.Nodes.Spawn;
using Il2CppBrokenArrow.ScriptEngine.Editor.Properties;
using Il2CppBrokenArrow.Shared.Ecs.MissionEditor;
using Il2CppBrokenArrow.MissionEditor.Inspector;
using Il2CppBrokenArrow.Shared.Ecs;
using Il2CppNetworkCommon.Enums.Common;

[assembly: MelonInfo(typeof(BALocalSkirmish.Core), "BA Local Skirmish", "2.10.1", "BovineOverlord")]
[assembly: MelonGame(null, null)]
// Hooks are installed explicitly below so failures can block launching. Without this
// opt-out, MelonLoader installs them again and the second load prefix clears the plan.
[assembly: HarmonyDontPatchAll]

namespace BALocalSkirmish
{
    class AiSlot
    {
        public int PlayerUid;
        public string Name;
        public int TeamSide;
        public bool Enabled = true;
        public int DeckIndex = -1; // Same as player
    }

    // One configurable game option (map size, day/night, time limit, starting income, etc.),
    // read from the scenario's own public-option definitions.
    class OptDef
    {
        public int Uid;
        public string Label;
        public bool IsEnum;
        public List<int> EnumVals = new List<int>();
        public List<string> EnumLabels = new List<string>();
        public int Min, Max, Step, Default;
    }

    // v2.2: Skirmish setup panel with map + deck + the scenario's own game options (income, time
    // limit, day/night, map size, ...). Options are pushed into the map runtime context
    // at load time so the local battle honours them.
    public class Core : MelonMod
    {
        public static Core Instance;
        static readonly System.Random _rng = new System.Random();

        // Options the user chose for the pending launch (uid -> value).
        public static readonly Dictionary<int, int> PendingOptions = new Dictionary<int, int>();
        int _applyFrames;
        bool _appliedLogged;

        // scenario/deck/option state
        readonly List<ScenarioSource> _maps = new List<ScenarioSource>();
        readonly List<string> _mapNames = new List<string>();
        int _mapIdx;
        readonly List<IDeckDataModel> _decks = new List<IDeckDataModel>();
        readonly List<string> _deckNames = new List<string>();
        int _deckIdx;
        readonly List<AiSlot> _aiSlots = new List<AiSlot>();
        int _aiSlotIdx;
        readonly Dictionary<int, IDeckDataModel> _battleAiDecks = new Dictionary<int, IDeckDataModel>();
        readonly HashSet<int> _battleDisabledAi = new HashSet<int>();
        readonly Dictionary<int, int> _aiWaveCounts = new Dictionary<int, int>();
        ScenarioSource _battleScenario;
        IDeckDataModel _battlePlayerDeck;
        GameSessionContext _deckSession;
        internal readonly AirReinforcements Air = new AirReinforcements();
        bool _deckOverridesActive;
        bool _aiLoadPending, _aiRestartAllowed, _aiDeckPatchReady;
        readonly List<OptDef> _opts = new List<OptDef>();
        readonly Dictionary<int, int> _optVals = new Dictionary<int, int>();
        int _diff = 2;          // 1=Easy, 2=Medium, 3=Hard (DifficultyLevel values)
        bool _hasDiff = true;
        static readonly string[] _diffNames = { "None", "Easy", "Medium", "Hard" };

        // UI
        GameObject _root;
        Text _mapLabel, _deckLabel, _aiPlayerLabel, _aiDeckLabel, _statusLabel, _diffLabel, _previewCaption;
        Text _teamSizeLabel, _aiStateLabel;
        Image _previewImg;
        readonly List<Text> _optLabels = new List<Text>();
        TMP_FontAsset _font;
        readonly SelectionPicker _picker = new SelectionPicker();

        // palette
        static readonly Color CDim = new Color(0f, 0f, 0f, 0.6f);
        static readonly Color CFrame = new Color(0.30f, 0.45f, 0.62f, 1f);
        static readonly Color CPanel = new Color(0.10f, 0.12f, 0.16f, 0.99f);
        static readonly Color CHeader = new Color(0.15f, 0.28f, 0.42f, 1f);
        static readonly Color CRow = new Color(1f, 1f, 1f, 0.04f);
        static readonly Color CRowHover = new Color(1f, 1f, 1f, 0.11f);
        static readonly Color CRowPress = new Color(1f, 1f, 1f, 0.18f);
        static readonly Color CLabel = new Color(0.62f, 0.78f, 0.98f);
        static readonly Color CVal = new Color(0.95f, 0.96f, 0.98f);
        static readonly Color CBtn = new Color(0.20f, 0.24f, 0.32f, 1f);
        static readonly Color CStart = new Color(0.20f, 0.50f, 0.30f, 1f);
        static readonly Color CCancel = new Color(0.48f, 0.24f, 0.26f, 1f);

        public override void OnInitializeMelon()
        {
            Instance = this;
            LoggerInstance.Msg("BA Local Skirmish v2.10.1 initializing (manual patch registration only)...");
            Patch(typeof(CreateLobbyPatch));
            // Diagnostics only (log why a battle ends); a failure here never blocks launching.
            foreach (var t in new[] { typeof(EndLogWinnerFound), typeof(EndLogStopGameMode), typeof(EndLogStartCheck),
                typeof(EndLogSetDestruction), typeof(EndLogSetConquest), typeof(EndLogSetWarGoals),
                typeof(EndLogDestructionWinner), typeof(EndLogConquestWinner), typeof(EndLogWarGoalsWinner),
                typeof(EndLogNodeStop), typeof(EndLogDeserting), typeof(EndLogOutgoing),
                typeof(NoEarlyEndPatch), typeof(FixConquestTimePatch) })
                Patch(t);
            // Economy diagnostics (log who sets/resets money and income); never blocks launching.
            foreach (var t in new[] { typeof(EconSetMoneyPatch), typeof(EconSetIncomePatch), typeof(EconAddIncomePatch),
                typeof(EconAddMoneyPatch), typeof(EconSetMaxMoneyPatch), typeof(EconEnabledPatch),
                typeof(EconSetupIncomePatch), typeof(EconPlayersPreparedPatch), typeof(EconIncomeCurvePatch),
                typeof(EconNodeSetMoneyPatch), typeof(EconNodeSetIncomePatch), typeof(EconNodeCurvePatch),
                typeof(EconNodeMaxMoneyPatch), typeof(AirSpawnedPatch) })
                Patch(t);
            _aiDeckPatchReady = Patch(typeof(AiPlayerDeckPatch))
                & Patch(typeof(DeckAssignmentPatch)) & Patch(typeof(EndBattleDeckPatch))
                & Patch(typeof(AiSpawnPatch));
        }

        // Push the chosen game options into the live map runtime context (1.5.1: IMapRuntimeContext
        // replaced SceneLoadManager.ScenarioPublicOptions).
        static bool ApplyOptionsOnce()
        {
            try
            {
                var ctx = GameServices.Get<IMapRuntimeContext>();
                if (ctx == null || !ctx.IsActive) return false;
                foreach (var kv in PendingOptions) { try { ctx.SetScenarioPublicOption(kv.Key, kv.Value); } catch { } }
                return true;
            }
            catch { return false; }
        }

        // Called from the deck-load hook (runs while the map is loading, before the scenario's
        // game mode node starts). Guarantees options are in place before the win condition is set up.
        internal void ApplyOptionsEarly(string where)
        {
            if (PendingOptions.Count == 0) return;
            bool ok = ApplyOptionsOnce();
            MelonLogger.Msg($"[LocalSkirmish] Applying {PendingOptions.Count} option(s) at {where}: {(ok ? "OK" : "context not active yet")}.");
            if (ok) _appliedLogged = true;
        }

        // Safety net: a battle must not be able to end in the first seconds (before any unit exists).
        int _battleTimerSec = 1800;
        // Starting income chosen in the setup panel; the scenario script resets income to 0 right after
        // the battle starts, so EconSetIncomePatch puts this value back. -1 = no Income option on this map.
        internal int BattleIncome = -1;
        // The scenario builds ConquestModeData with TimeLimitInSec=0 in local battles, which the game
        // treats as "time is up" -> instant DRAW. Fill it in from the chosen Timer option (minutes).
        internal void FixConquestData(object data)
        {
            if (data == null || !_deckOverridesActive) return;
            try
            {
                var prop = data.GetType().GetProperty("TimeLimitInSec");
                if (prop == null || !prop.CanWrite) { MelonLogger.Warning("[LocalSkirmish] TimeLimitInSec not writable."); return; }
                int cur = Convert.ToInt32(prop.GetValue(data));
                if (cur > 0) return;
                prop.SetValue(data, _battleTimerSec);
                MelonLogger.Msg($"[LocalSkirmish] Conquest TimeLimitInSec was 0 -> set to {_battleTimerSec}s.");
            }
            catch (Exception e) { MelonLogger.Warning("[LocalSkirmish] FixConquestData: " + e.Message); }
        }

        int _blockCount;
        internal bool BlockEarlyEnd(string modeName)
        {
            try
            {
                if (!_deckOverridesActive || modeName == "None" || !GameController.IsInstanceAlive) return false;
                float t = GameController.Instance.GameTime;
                if (t < 60f)
                {
                    if (++_blockCount > 3 && _blockCount % 500 != 0) return true;
                    MelonLogger.Warning($"[LocalSkirmish] Blocked premature end of '{modeName}' at t={t:F1}s (would have been a DRAW).");
                    return true;
                }
            }
            catch { }
            return false;
        }

        int _dumpFrames;
        bool _dumpDone;
        internal bool OverridesActive => _deckOverridesActive;

        public override void OnUpdate()
        {
            try { _picker.Tick(); } catch (Exception e) { MelonLogger.Warning("[LocalSkirmish] picker: " + e.Message); _picker.Close(); }
            Air.Update();
            EconWatch.Sample();
            if (!_dumpDone && ++_dumpFrames > 600)
            {
                _dumpDone = true;
                try { TypeDump.Run(System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "ba-dump3.txt")); }
                catch (Exception e) { MelonLogger.Warning("[LocalSkirmish] Type dump failed: " + e.Message); }
                try { EconDump.Run(System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "ba-dump4.txt")); }
                catch (Exception e) { MelonLogger.Warning("[LocalSkirmish] Economy dump failed: " + e.Message); }
            }
            if (_applyFrames <= 0) return;
            _applyFrames--;
            if (PendingOptions.Count == 0) { _applyFrames = 0; return; }
            if (ApplyOptionsOnce() && !_appliedLogged)
            {
                _appliedLogged = true;
                MelonLogger.Msg($"[LocalSkirmish] Applied {PendingOptions.Count} game option(s) to the load.");
            }
            // Map loading can take far longer than a few hundred frames; keep going until the battle is live.
            try { if (_appliedLogged && GameController.IsInstanceAlive) _applyFrames = 0; } catch { }
        }
        bool Patch(Type t)
        {
            try { HarmonyInstance.CreateClassProcessor(t).Patch(); LoggerInstance.Msg("Patched " + t.Name); return true; }
            catch (Exception e) { LoggerInstance.Error("Patch failed for " + t.Name + ": " + e); return false; }
        }

        // ---------- data ----------
        static ScenarioType TypeOf(ScenarioSource s)
        { try { var m = s.MetaFile; if (m != null) return m.Type; } catch { } return ScenarioType.MultiplayerPVP; }
        static string NameOf(ScenarioSource s)
        { try { return s.MetaFile != null ? s.MetaFile.ScenarioName : "?"; } catch { return "?"; } }
        static ScenariosService ScenariosSvc()
        { try { return GameServices.Get<ScenariosService>(); } catch { return null; } }
        static DeckService DecksSvc()
        { try { return GameServices.Get<DeckService>(); } catch { return null; } }

        // Make a loc-key readable: "ui_lobby_Income_title" -> "Income"
        static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            string r = s;
            foreach (var p in new[] { "ui_lobby_", "ui_set_hangar_", "ui_lobby_random_", "ui_", })
                if (r.StartsWith(p, StringComparison.OrdinalIgnoreCase)) { r = r.Substring(p.Length); break; }
            foreach (var suf in new[] { "_title", "_Title", "_desc", "_Description", "_Desc" })
                if (r.EndsWith(suf, StringComparison.OrdinalIgnoreCase)) { r = r.Substring(0, r.Length - suf.Length); break; }
            r = r.Replace('_', ' ').Trim();
            if (r.Length > 0) r = char.ToUpper(r[0]) + r.Substring(1);
            return r.Length == 0 ? s : r;
        }

        void BuildMapList()
        {
            _maps.Clear(); _mapNames.Clear();
            var svc = ScenariosSvc();
            if (svc == null) return;
            var skirmish = new List<ScenarioSource>();
            var pve = new List<ScenarioSource>(); var solo = new List<ScenarioSource>();
            try
            {
                var list = svc._scenarios; int n = list != null ? list.Count : 0;
                for (int i = 0; i < n; i++)
                {
                    ScenarioSource s = null; try { s = list[i]; } catch { continue; }
                    if (s == null) continue;
                    var t = TypeOf(s);
                    // Dedicated skirmish scenarios have their own type and bot slots.
                    // Do not confuse them with MultiplayerPVP (*_network) scenarios.
                    if (t == ScenarioType.Skirmish) skirmish.Add(s);
                    else if (t == ScenarioType.MultiplayerPVE) pve.Add(s);
                    else if (t == ScenarioType.Singleplayer) solo.Add(s);
                }
            }
            catch (Exception e) { MelonLogger.Error("[LocalSkirmish] BuildMapList: " + e.Message); }
            foreach (var s in skirmish) { _maps.Add(s); _mapNames.Add(NameOf(s) + "  (skirmish)"); }
            foreach (var s in pve) { _maps.Add(s); _mapNames.Add(NameOf(s)); }
            foreach (var s in solo) { _maps.Add(s); _mapNames.Add(NameOf(s) + "  (mission)"); }
        }

        void RefreshDecks()
        {
            _decks.Clear(); _deckNames.Clear(); _deckIdx = 0;
            RefreshAiSlots();
            if (_mapIdx < 0 || _mapIdx >= _maps.Count) return;
            var ds = DecksSvc(); if (ds == null) return;
            try
            {
                var scenario = _maps[_mapIdx];
                DataBaseSourceData scenarioDb = null;
                try
                {
                    var resolver = GameServices.Get<IDataBaseResolver>();
                    if (resolver != null) scenarioDb = resolver.GetScenarioDataBase(scenario);
                    else
                    {
                        var profile = GameServices.Get<ProfileDataBaseResolver>();
                        if (profile != null) scenarioDb = profile.GetScenarioDataBase(scenario);
                    }
                }
                catch (Exception e) { MelonLogger.Warning("[LocalSkirmish] Scenario database lookup: " + e.Message); }
                var arr = ds.GetAvailableDecksForScenario(scenario, scenarioDb, 0);
                int n = arr != null ? arr.Count : 0;
                for (int i = 0; i < n; i++)
                {
                    IDeckDataModel d = null; try { d = arr[i]; } catch { continue; }
                    if (d == null) continue;
                    string nm = "?"; try { nm = d.Name; } catch { }
                    _decks.Add(d); _deckNames.Add(nm);
                }
            }
            catch (Exception e) { MelonLogger.Error("[LocalSkirmish] RefreshDecks: " + e.Message); }
        }

        bool IsSkirmishMap()
        {
            return _mapIdx >= 0 && _mapIdx < _maps.Count
                && TypeOf(_maps[_mapIdx]) == ScenarioType.Skirmish;
        }

        string AiDeckText()
        {
            int idx = _aiSlotIdx >= 0 && _aiSlotIdx < _aiSlots.Count ? _aiSlots[_aiSlotIdx].DeckIndex : -1;
            return idx >= 0 && idx < _deckNames.Count
                ? $"{idx + 1}/{_deckNames.Count}  {_deckNames[idx]}"
                : "Same as player";
        }

        void RefreshAiSlots()
        {
            _aiSlots.Clear(); _aiSlotIdx = 0;
            if (!IsSkirmishMap()) return;
            try
            {
                var teams = _maps[_mapIdx].MetaFile.Teams;
                if (teams == null) return;
                bool skippedHuman = false;
                var seen = new HashSet<int>();
                foreach (var team in teams)
                {
                    if (team == null || team.Slots == null) continue;
                    for (int i = 0; i < team.Slots.Count; i++)
                    {
                        var slot = team.Slots[i];
                        if (slot == null) continue;
                        // The offline loader chooses the first Alpha player as the human.
                        // Built-in skirmish metadata marks even that slot as a bot.
                        if ((int)team.TeamSide == 0 && !skippedHuman)
                        { skippedHuman = true; seen.Add(slot.BotId); continue; }
                        if (!slot.IsBot || slot.BotId < 0 || !seen.Add(slot.BotId)) continue;
                        string name = string.IsNullOrEmpty(slot.PlayerName)
                            ? $"{team.TeamName} player {i + 1}" : slot.PlayerName;
                        _aiSlots.Add(new AiSlot { PlayerUid = slot.BotId, Name = name, TeamSide = (int)team.TeamSide });
                    }
                }
            }
            catch (Exception e)
            {
                _aiSlots.Clear();
                MelonLogger.Error("[LocalSkirmish] Read AI players: " + e.Message);
            }
        }

        void ClearBattleAiDecks()
        {
            _battleDisabledAi.Clear();
            _battleAiDecks.Clear(); _battleScenario = null;
            _battlePlayerDeck = null;
            StopDeckOverrides();
            _aiLoadPending = false; _aiRestartAllowed = false;
        }

        internal void StopDeckOverrides()
        {
            if (_deckOverridesActive)
            {
                float t = -1f;
                try { if (GameController.IsInstanceAlive) t = GameController.Instance.GameTime; } catch { }
                MelonLogger.Msg($"[LocalSkirmish] Deck and AI spawn overrides detached from the local battle (game time {t:F1}s, {_spawnLogCount} spawn node activations).");
            }
            _deckOverridesActive = false; _deckSession = null;
            _aiWaveCounts.Clear();
            Air.Reset();
        }

        bool MatchesBattleScenario()
        {
            var active = ScenariosService.ActiveScenario;
            return active != null && _battleScenario != null
                && TypeOf(active) == ScenarioType.Skirmish
                && string.Equals(active.Folder, _battleScenario.Folder, StringComparison.OrdinalIgnoreCase)
                && string.Equals(active.Name, _battleScenario.Name, StringComparison.Ordinal);
        }

        void PrepareDecks(ScenarioSource scenario, IDeckDataModel playerDeck)
        {
            ClearBattleAiDecks();
            if (TypeOf(scenario) == ScenarioType.Skirmish && !_aiSlots.Exists(s => s.TeamSide == 1 && s.Enabled))
                throw new InvalidOperationException("Enable at least one enemy AI before starting.");
            // Keep the working human preload path. Scripted AI waves need their own
            // override because NodeSpawnMultiUnits deliberately bypasses player decks.
            PreloadSharedPlayerDeck.IsMissionRestart = false;
            PreloadSharedPlayerDeck.ScenarioStartDeck = playerDeck;
            PreloadSharedPlayerDeck.Alpha = playerDeck;
            PreloadSharedPlayerDeck.Bravo = playerDeck;
            if (TypeOf(scenario) != ScenarioType.Skirmish) return;
            foreach (var slot in _aiSlots)
            {
                if (!slot.Enabled) { _battleDisabledAi.Add(slot.PlayerUid); continue; }
                if (slot.DeckIndex >= _decks.Count)
                    throw new InvalidOperationException("Choose an available deck for " + slot.Name + ".");
                _battleAiDecks.Add(slot.PlayerUid, slot.DeckIndex < 0 ? playerDeck : _decks[slot.DeckIndex]);
            }
            _battleScenario = scenario;
            _battlePlayerDeck = playerDeck;
            _aiLoadPending = true;
        }

        int _spawnLogCount;
        // Diagnostic: shows whether scripted spawn nodes run at all, and for which player.
        internal void LogSpawnCall(NodeSpawnMultiUnits node)
        {
            if (!_deckOverridesActive || _spawnLogCount >= 25) return;
            _spawnLogCount++;
            try
            {
                int uid = node?.PlayerOwner != null ? node.PlayerOwner.DataUID : -1;
                int n = node?.UnitInfo?.Units != null ? node.UnitInfo.Units.Length : -1;
                MelonLogger.Msg($"[LocalSkirmish] Spawn node activated #{_spawnLogCount}: owner UID {uid}, {n} unit entries, "
                    + $"known AI={_battleAiDecks.ContainsKey(uid)}, disabled={_battleDisabledAi.Contains(uid)}.");
            }
            catch (Exception e) { MelonLogger.Warning("[LocalSkirmish] LogSpawnCall: " + e.Message); }
        }

        internal void BeginDeckLoad(MissionLoader loader)
        {
            _spawnLogCount = 0;
            EconWatch.Reset();
            StopDeckOverrides();
            ApplyOptionsEarly("deck load");
            if (_battlePlayerDeck == null) return;
            try
            {
                if (!MatchesBattleScenario() || (!_aiLoadPending && !(_aiRestartAllowed && PreloadSharedPlayerDeck.IsMissionRestart)))
                {
                    MelonLogger.Msg($"[LocalSkirmish] Deck plan discarded: matching scenario={MatchesBattleScenario()}, "
                        + $"pending={_aiLoadPending}, restart={PreloadSharedPlayerDeck.IsMissionRestart}.");
                    ClearBattleAiDecks(); return;
                }

                var session = loader._gameSession;
                var human = session.CurrentPlayer;
                if (human == null) throw new InvalidOperationException("Local player is unavailable; deck overrides skipped.");
                _deckSession = session;
                Air.Bind(GameController.IsInstanceAlive ? GameController.Instance : null);
                // Keep player objects for script references, but close disabled slots.
                // Scripted spawns bypass slot status, so OverrideAiSpawn also suppresses them.
                foreach (int uid in _battleDisabledAi)
                {
                    var player = session.GetPlayer(uid);
                    if (uid == human.UID || player == null || !player.IsBot) continue;
                    player.SlotStatus = LobbySlotStatus.Locked;
                    MelonLogger.Msg($"[LocalSkirmish] AI slot disabled: UID {uid} ({player.PlayerName}).");
                }
                _deckOverridesActive = true;
                _aiLoadPending = false;
                _aiRestartAllowed = true;
                MelonLogger.Msg($"[LocalSkirmish] Individual deck choices bound to the local battle: human UID {human.UID}, {_battleAiDecks.Count} AI choices.");
            }
            catch (Exception e)
            {
                ClearBattleAiDecks();
                MelonLogger.Error("[LocalSkirmish] Bind deck choices: " + e);
            }
        }

        internal void OverrideDeckAssignment(int playerUid, ref IDeckDataModel inputDeck)
        {
            if (!_deckOverridesActive) return;
            try
            {
                if (!MatchesBattleScenario()) { ClearBattleAiDecks(); return; }
                var human = _deckSession.CurrentPlayer;
                if (human == null) { ClearBattleAiDecks(); return; }
                IDeckDataModel chosen;
                if (playerUid == human.UID) chosen = _battlePlayerDeck;
                else
                {
                    var player = _deckSession.GetPlayer(playerUid);
                    if (player == null || !player.IsBot || !_battleAiDecks.TryGetValue(playerUid, out chosen)) return;
                }
                if (chosen == null) return;
                string originalName = inputDeck == null ? "(none)" : inputDeck.Name;
                inputDeck = chosen;
                MelonLogger.Msg($"[LocalSkirmish] Player ID {playerUid}: deck request '{originalName}' -> selected '{chosen.Name}'.");
                // Let SetDeck run normally. Its returned clone is then used by the game's
                // economy/shop updates, including UnitGroupAndNameSystem.ChangePlayerDeck.
            }
            catch (Exception e)
            {
                ClearBattleAiDecks();
                MelonLogger.Error("[LocalSkirmish] Override deck assignment: " + e);
            }
        }

        // Replace the node input BEFORE native OnActivated calculates its completion count.
        // The request retains this new object during async spawning; the node's original
        // shared input is restored by the postfix, without changing any scenario pool.
        internal void OverrideAiSpawn(NodeSpawnMultiUnits node)
        {
            if (!_deckOverridesActive || node == null || node.PlayerOwner == null) return;
            int uid = node.PlayerOwner.DataUID;
            IDeckDataModel deck = null;
            try
            {
                if (!MatchesBattleScenario()) { ClearBattleAiDecks(); return; }
                var human = _deckSession.CurrentPlayer;
                if (human == null) { ClearBattleAiDecks(); return; }
                if (uid == human.UID) return;
                var player = _deckSession.GetPlayer(uid);
                if (player == null || !player.IsBot) return;
                if (_battleDisabledAi.Contains(uid))
                {
                    node.UnitInfo = new MultiUnits { Units = new Il2CppReferenceArray<UnitModData>(0) };
                    node.Units = new UnitObject(0);
                    if (!_aiWaveCounts.ContainsKey(uid))
                    {
                        _aiWaveCounts[uid] = 1;
                        MelonLogger.Msg($"[LocalSkirmish] Suppressing scripted waves for disabled AI UID {uid}.");
                    }
                    return; // Native empty-wave completion keeps the scenario graph moving.
                }
                if (!_battleAiDecks.TryGetValue(uid, out deck)) return;
                var original = node.UnitInfo;
                if (original == null || original.Units == null || original.Units.Length == 0) return;

                var slots = new List<DeckSlotModel>();
                if (deck?.GetSlots != null)
                    foreach (var pair in deck.GetSlots)
                        if (pair.Value != null)
                            foreach (var slot in pair.Value)
                                if (slot != null && slot.IsValid && slot.Count > 0) slots.Add(slot);

                DataBaseService database = GameServices.Get<DataBaseService>() ?? DataBaseService._instance;
                var replacements = new List<UnitModData>();
                foreach (var requested in original.Units)
                    ReplaceSpawnUnit(requested, slots, database, replacements);
                node.UnitInfo = new MultiUnits { Units = new Il2CppReferenceArray<UnitModData>(replacements.ToArray()) };
                Air.ObserveWave(uid, slots, replacements);
                // Native empty-input handling completes the node immediately. Clear the
                // previous activation's output so it cannot send old units down the graph.
                if (replacements.Count == 0) node.Units = new UnitObject(0);

                _aiWaveCounts.TryGetValue(uid, out int wave);
                _aiWaveCounts[uid] = ++wave;
                if (wave <= 3 || wave % 50 == 0)
                {
                    var ids = new List<string>();
                    foreach (var unit in replacements)
                    {
                        ids.Add(unit.UnitID.ToString());
                        foreach (var cargo in unit.Cargo.Slots) ids.Add("cargo:" + cargo.UnitID);
                    }
                    MelonLogger.Msg($"[LocalSkirmish] AI spawn UID {uid}, deck '{deck?.Name}', wave {wave}: "
                        + $"{original.TotalUnitsCount} -> {node.UnitInfo.TotalUnitsCount} units [{string.Join(",", ids)}].");
                }
            }
            catch (Exception e)
            {
                // Once this bot's deck is selected, a conversion error must not silently
                // spawn the stock roster. An empty wave follows the native completion path.
                if (deck != null)
                {
                    node.UnitInfo = new MultiUnits { Units = new Il2CppReferenceArray<UnitModData>(0) };
                    node.Units = new UnitObject(0);
                }
                MelonLogger.Error($"[LocalSkirmish] AI spawn UID {uid}: {e}");
            }
        }

        static void ReplaceSpawnUnit(UnitModData requested, List<DeckSlotModel> slots,
            DataBaseService database, List<UnitModData> output)
        {
            if (requested == null) return;
            // A scripted loaded transport represents its passengers' deck cards. Build
            // each passenger with the transport actually selected on that card, instead
            // of retaining a stock vehicle or putting unrelated cargo in it.
            var passengers = requested.Cargo?.Slots;
            if (passengers != null && passengers.Count > 0)
            {
                foreach (var passenger in passengers) ReplaceSpawnUnit(passenger, slots, database, output);
                return;
            }
            var selected = PickSpawnSlot(requested, slots, database);
            if (selected == null) return; // Missing categories never fall back to default units.
            var unit = MakeSpawnUnit(selected.UnitID, selected.Category, selected.UnitSkinId, selected.ModList);
            if (selected.IsValidTransport && selected.TransportCount > 0)
            {
                var transportData = selected.GetTransportUnitData();
                if (transportData != null)
                {
                    var transport = MakeSpawnUnit(selected.TransportID, transportData.CategoryType,
                        selected.TransportSkinId, selected.TransportModList);
                    transport.Cargo.Slots.Add(unit);
                    output.Add(transport);
                    return;
                }
            }
            output.Add(unit);
        }

        static DeckSlotModel PickSpawnSlot(UnitModData requested, List<DeckSlotModel> slots, DataBaseService database)
        {
            var original = database?.GetUnitById(requested.UnitID, false);
            DeckSlotModel selected = null;
            int bestScore = -1, weight = 0;
            foreach (var slot in slots)
            {
                if (slot.Category != requested.Category) continue;
                var data = slot.GetUnitData();
                if (data == null) continue;
                // Prefer the same physical type and role, such as AA versus artillery.
                // Card counts weight variety, but the scenario still controls wave timing.
                int score = original == null ? 0
                    : (data.Type == original.Type ? 4 : 0) + (data.Role == original.Role ? 2 : 0);
                if (score < bestScore) continue;
                if (score > bestScore) { bestScore = score; weight = 0; }
                weight += slot.Count;
                if (_rng.Next(weight) < slot.Count) selected = slot;
            }
            return selected;
        }

        internal static UnitModData MakeSpawnUnit(int id, UnitCategoryType category, int skin,
            Il2CppSystem.Collections.Generic.List<DeckModData> mods)
        {
            var unit = new UnitModData
            {
                UnitID = id, Category = category, SkinId = skin,
                Items = new Il2CppSystem.Collections.Generic.List<ModDataItem>(),
                Cargo = new CargoData { Slots = new Il2CppSystem.Collections.Generic.List<UnitModData>() }
            };
            if (mods != null)
                foreach (var mod in mods)
                    if (mod != null) unit.Items.Add(new ModDataItem(mod.ModID, mod.OptionID));
            return unit;
        }

        void RefreshOptions()
        {
            _opts.Clear(); _optVals.Clear();
            if (_mapIdx < 0 || _mapIdx >= _maps.Count) return;
            try
            {
                var meta0 = _maps[_mapIdx].MetaFile;
                _hasDiff = meta0 != null && meta0.HasDifficulty;
                int d = 2; try { d = (int)meta0.MEStartDifficulty; } catch { }
                _diff = (d >= 1 && d <= 3) ? d : 2;
            }
            catch { _hasDiff = true; _diff = 2; }
            try
            {
                var meta = _maps[_mapIdx].MetaFile;
                var pos = meta != null ? meta.PublicOptions : null;
                int n = pos != null ? pos.Count : 0;
                for (int i = 0; i < n; i++)
                {
                    ScenarioPublicOption po = null; try { po = pos[i]; } catch { continue; }
                    if (po == null) continue;
                    var od = new OptDef();
                    try { od.Uid = po.Uid; } catch { }
                    try { od.Label = Clean(po.Name); } catch { od.Label = "Opt " + od.Uid; }
                    try { od.Default = po.DefaultValue; } catch { }
                    try { od.Min = po.MinValue; od.Max = po.MaxValue; od.Step = po.StepValue > 0 ? po.StepValue : 1; } catch { }
                    try
                    {
                        var dd = po.DropdownValues;
                        if (dd != null && dd.Count > 0)
                        {
                            od.IsEnum = true;
                            foreach (var kv in dd) { od.EnumVals.Add(kv.Key); od.EnumLabels.Add(Clean(kv.Value)); }
                        }
                    }
                    catch { }
                    _opts.Add(od);
                    _optVals[od.Uid] = od.Default;
                }
            }
            catch (Exception e) { MelonLogger.Error("[LocalSkirmish] RefreshOptions: " + e.Message); }
        }

        string OptValueText(OptDef od)
        {
            int v = _optVals.TryGetValue(od.Uid, out var x) ? x : od.Default;
            if (od.IsEnum)
            {
                int idx = od.EnumVals.IndexOf(v);
                if (idx >= 0 && idx < od.EnumLabels.Count) return od.EnumLabels[idx];
                return v.ToString();
            }
            return v.ToString();
        }

        void SetOpt(OptDef od, int v)
        {
            _optVals[od.Uid] = v;
            UpdateLabels();
        }

        const int MaxChoices = 2000;

        // Every value the old arrows could reach: the dropdown entries for enum options, otherwise Min..Max by Step.
        void BuildChoices(OptDef od, int cur, out List<int> vals, out List<string> labels)
        {
            vals = new List<int>(); labels = new List<string>();
            if (od.IsEnum && od.EnumVals.Count > 0)
            {
                for (int i = 0; i < od.EnumVals.Count; i++)
                {
                    vals.Add(od.EnumVals[i]);
                    labels.Add(i < od.EnumLabels.Count ? od.EnumLabels[i] : od.EnumVals[i].ToString());
                }
                return;
            }
            int step = od.Step > 0 ? od.Step : 1;
            long lo, hi;
            if (od.Max > od.Min) { lo = od.Min; hi = od.Max; }
            else { lo = Math.Max(0, Math.Min(cur, od.Default) - 10 * step); hi = Math.Max(cur, od.Default) + 20L * step; }
            if ((hi - lo) / step + 1 > MaxChoices)
            {
                MelonLogger.Warning($"[LocalSkirmish] Option '{od.Label}' has more than {MaxChoices} values; list truncated.");
                hi = lo + (long)(MaxChoices - 1) * step;
            }
            for (long v = lo; v <= hi; v += step) vals.Add((int)v);
            if (!vals.Contains(cur)) { vals.Add(cur); vals.Sort(); }
            foreach (int v in vals) labels.Add(v.ToString());
        }

        // ---------- UI ----------
        // Reuse the native menu font, including its existing atlas and fallbacks.
        TMP_FontAsset MenuFont()
        {
            if (_font != null) return _font;
            foreach (var label in Resources.FindObjectsOfTypeAll<Text>())
                if (label.isActiveAndEnabled && label.font != null && label.textInfo != null
                    && label.textInfo.characterCount > 0) return label.font;
            return TMP_Settings.defaultFontAsset;
        }

        RectTransform RT(GameObject go) => go.GetComponent<RectTransform>();
        void Place(GameObject go, Transform parent, float x, float y, float w, float h)
        {
            go.transform.SetParent(parent, false);
            var rt = RT(go);
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(w, h);
            rt.anchoredPosition = new Vector2(x, y);
        }
        Text MakeLabel(Transform p, float x, float y, float w, float h, string s, int size, TextAnchor a, Color? c = null)
        {
            var go = new GameObject("L"); var t = go.AddComponent<Text>(); Place(go, p, x, y, w, h);
            if (_font != null) t.font = _font;
            t.fontSize = size;
            t.alignment = a == TextAnchor.MiddleLeft ? TextAlignmentOptions.MidlineLeft : TextAlignmentOptions.Center;
            t.color = c ?? Color.white;
            t.richText = false;
            t.raycastTarget = false;
            t.text = s;
            t.enableWordWrapping = false;
            t.overflowMode = TextOverflowModes.Overflow;
            return t;
        }
        Image MakeImage(Transform p, float x, float y, float w, float h, Color col)
        {
            var go = new GameObject("I"); var img = go.AddComponent<Image>(); Place(go, p, x, y, w, h); img.color = col; return img;
        }
        void MakeButton(Transform p, float x, float y, float w, float h, string label, Action onClick, Color? col = null, int fontSize = 15)
        {
            var go = new GameObject("B"); var img = go.AddComponent<Image>(); Place(go, p, x, y, w, h);
            img.color = col ?? CBtn;
            var btn = go.AddComponent<Button>();
            btn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)onClick));
            MakeLabel(go.transform, 0f, 0f, w, h, label, fontSize, TextAnchor.MiddleCenter);
        }

        // Load a scenario's preview.png into a Sprite (best-effort).
        Sprite LoadPreview(ScenarioSource s)
        {
            try
            {
                string path = null;
                try { path = s.PreviewPath; } catch { }
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    string folder = null; try { folder = s.Folder; } catch { }
                    if (!string.IsNullOrEmpty(folder)) path = Path.Combine(folder, "preview.png");
                }
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                byte[] bytes = File.ReadAllBytes(path);
                var tex = new Texture2D(2, 2);
                ImageConversion.LoadImage(tex, (Il2CppStructArray<byte>)bytes);
                return Sprite.Create(tex, new Rect(0f, 0f, tex.width, tex.height), new Vector2(0.5f, 0.5f));
            }
            catch (Exception e) { MelonLogger.Warning("[LocalSkirmish] preview load: " + e.Message); return null; }
        }

        void SetPreview()
        {
            if (_previewImg == null) return;
            Sprite sp = (_mapIdx >= 0 && _mapIdx < _maps.Count) ? LoadPreview(_maps[_mapIdx]) : null;
            _previewImg.sprite = sp;
            _previewImg.preserveAspect = true;
            _previewImg.color = sp != null ? Color.white : new Color(0.06f, 0.07f, 0.09f, 1f);
        }

        void BuildUI()
        {
            DestroyUI();
            _font = MenuFont();
            _optLabels.Clear();

            _root = new GameObject("BASkirmishSetup");
            UnityEngine.Object.DontDestroyOnLoad(_root);
            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 30000;
            _root.AddComponent<GraphicRaycaster>();
            MakeImage(_root.transform, 0f, 0f, 5000f, 3000f, CDim); // dim backdrop

            const float W = 860f;
            const float rowH = 34f;
            const float headH = 52f;
            int optRows = Math.Min(_opts.Count, 6);
            int rows = 2 + (_aiSlots.Count > 0 ? 4 : 0) + (_hasDiff ? 1 : 0) + optRows;
            float bodyH = rows * rowH;
            float h = headH + 24f + bodyH + 64f + 30f;   // header + pad + rows + buttons + status
            if (h < 380f) h = 380f;                       // room for preview

            // frame + panel
            MakeImage(_root.transform, 0f, 0f, W + 4f, h + 4f, CFrame);
            var panel = MakeImage(_root.transform, 0f, 0f, W, h, CPanel);
            var pt = panel.transform;
            float top = h / 2f;

            // header bar
            MakeImage(pt, 0f, top - headH / 2f, W, headH, CHeader);
            MakeLabel(pt, 0f, top - headH / 2f, W - 40f, 34f, "Local AI Skirmish", 24, TextAnchor.MiddleCenter);

            // layout: controls on the left column, preview on the right
            float colX = -W / 2f + 30f;      // left edge of controls
            float labX = colX + 90f;         // label center
            float y = top - headH - 22f;

            // One row = one big button (name + current value). Clicking anywhere on it opens the selection panel.
            void Row(string name, Color nameCol, string val, Action<float> pick, Action<Text> keep)
            {
                float ry = y;
                var bg = MakeImage(pt, colX + 250f, ry, 500f, rowH - 4f, Color.white);
                var btn = bg.gameObject.AddComponent<Button>();
                btn.targetGraphic = bg;
                var cb = btn.colors;
                cb.normalColor = CRow; cb.highlightedColor = CRowHover; cb.pressedColor = CRowPress;
                cb.selectedColor = CRow; cb.disabledColor = CRow; cb.colorMultiplier = 1f; cb.fadeDuration = 0.05f;
                btn.colors = cb;
                btn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() => pick(ry))));
                MakeLabel(pt, labX, ry, 170f, 26f, name, 15, TextAnchor.MiddleLeft, nameCol);
                var vl = MakeLabel(pt, colX + 190f + 135f, ry, 270f, 26f, val, 15, TextAnchor.MiddleLeft, CVal);
                vl.enableWordWrapping = true;
                vl.enableAutoSizing = true; vl.fontSizeMin = 10; vl.fontSizeMax = 15;
                var chev = MakeLabel(pt, colX + 478f, ry, 20f, 26f, ">", 15, TextAnchor.MiddleCenter, CLabel);
                chev.transform.localRotation = Quaternion.Euler(0f, 0f, -90f);   // ">" turned into a "v"
                keep?.Invoke(vl);
                y -= rowH;
            }

            Row("Map", CLabel, "-", PickMap, t => _mapLabel = t);
            Row("Player deck", CLabel, "-", PickDeck, t => _deckLabel = t);
            if (_aiSlots.Count > 0)
            {
                Row("Team size", CLabel, TeamSizeText(), PickTeamSize, t => _teamSizeLabel = t);
                Row("AI player", CLabel, "-", PickAiPlayer, t => _aiPlayerLabel = t);
                Row("AI slot", CLabel, "-", PickAiSlot, t => _aiStateLabel = t);
                Row("AI deck", CLabel, AiDeckText(), PickAiDeck, t => _aiDeckLabel = t);
            }
            if (_hasDiff)
                Row("Difficulty", new Color(1f, 0.82f, 0.55f), _diffNames[_diff], PickDiff, t => _diffLabel = t);
            for (int i = 0; i < optRows; i++)
            {
                var od = _opts[i];
                Row(od.Label, new Color(0.85f, 0.85f, 0.7f), OptValueText(od), ry => PickOpt(od, ry), t => _optLabels.Add(t));
            }

            // preview (right side)
            float pvW = 300f, pvH = 170f;
            float pvX = W / 2f - pvW / 2f - 28f;
            float pvY = top - headH - 22f - pvH / 2f + 13f;
            MakeImage(pt, pvX, pvY, pvW + 4f, pvH + 4f, CFrame);
            _previewImg = MakeImage(pt, pvX, pvY, pvW, pvH, new Color(0.06f, 0.07f, 0.09f, 1f));
            _previewCaption = MakeLabel(pt, pvX, pvY - pvH / 2f - 16f, pvW + 20f, 22f, "", 13, TextAnchor.MiddleCenter, new Color(0.8f, 0.85f, 0.95f));

            // buttons
            float by = -top + 74f;
            MakeButton(pt, colX + 110f, by, 200f, 40f, "Start Battle", StartBattle, CStart, 17);
            MakeButton(pt, colX + 330f, by, 150f, 40f, "Random", RandomMap, CBtn, 15);
            MakeButton(pt, W / 2f - 90f, by, 120f, 40f, "Cancel", CloseSetup, CCancel, 15);

            _statusLabel = MakeLabel(pt, 0f, -top + 26f, W - 40f, 24f, "", 12, TextAnchor.MiddleCenter, new Color(0.72f, 0.75f, 0.8f));

            SetPreview();
            UpdateLabels();
        }

        void DestroyUI()
        {
            _picker.Close();
            if (_root != null) { try { UnityEngine.Object.Destroy(_root); } catch { } _root = null; }
            _mapLabel = _deckLabel = _aiPlayerLabel = _aiDeckLabel = _statusLabel = _diffLabel = _previewCaption = null; _previewImg = null; _optLabels.Clear();
            _teamSizeLabel = _aiStateLabel = null;
        }

        void UpdateLabels()
        {
            if (_mapLabel != null) _mapLabel.text = _maps.Count > 0 ? $"{_mapIdx + 1}/{_maps.Count}  {_mapNames[_mapIdx]}" : "(none)";
            if (_previewCaption != null) _previewCaption.text = _maps.Count > 0 ? _mapNames[_mapIdx] : "";
            if (_deckLabel != null) _deckLabel.text = _decks.Count > 0 ? $"{_deckIdx + 1}/{_decks.Count}  {_deckNames[_deckIdx]}" : "(no valid decks)";
            if (_aiPlayerLabel != null) _aiPlayerLabel.text = _aiSlots.Count > 0
                ? $"{_aiSlotIdx + 1}/{_aiSlots.Count}  {(_aiSlots[_aiSlotIdx].TeamSide == 0 ? "Ally" : "Enemy")}: {_aiSlots[_aiSlotIdx].Name}" : "(no AI players)";
            if (_teamSizeLabel != null) _teamSizeLabel.text = TeamSizeText();
            if (_aiStateLabel != null) _aiStateLabel.text = _aiSlots.Count > 0 && _aiSlots[_aiSlotIdx].Enabled ? "Enabled" : "Disabled";
            if (_aiDeckLabel != null) _aiDeckLabel.text = AiDeckText();
            if (_diffLabel != null) _diffLabel.text = _diffNames[Math.Max(0, Math.Min(3, _diff))];
            for (int i = 0; i < _optLabels.Count && i < _opts.Count; i++)
                if (_optLabels[i] != null) _optLabels[i].text = OptValueText(_opts[i]);
            if (_statusLabel != null)
            {
                string extra = _opts.Count > 0 ? $"{_opts.Count} map option(s)." : "This map has no extra options.";
                string hint = IsSkirmishMap() ? $"{TeamSizeText()}. Team size includes you. AI slot toggles individual players." : "Set difficulty & deck, then Start.";
                _statusLabel.text = $"Map {_mapIdx + 1}/{_maps.Count}.  {extra}  {hint}";
            }
        }

        // ---------- actions ----------
        public void OpenSetup()
        {
            if (_root != null) return;
            ClearBattleAiDecks();
            BuildMapList(); _mapIdx = 0; RefreshDecks(); RefreshOptions(); BuildUI();
            if (_root != null) MelonLogger.Msg($"[LocalSkirmish] Setup opened ({_maps.Count} maps).");
        }
        void CloseSetup() { DestroyUI(); }

        // ---- setters (what the old arrows did, but jumping straight to a chosen entry) ----
        void SetMap(int i)
        {
            if (i < 0 || i >= _maps.Count) return;
            _mapIdx = i;
            RefreshDecks(); RefreshOptions(); BuildUI();
        }
        void SetDeck(int i)
        { if (i < 0 || i >= _decks.Count) return; _deckIdx = i; UpdateLabels(); }
        void SetAiPlayer(int i)
        { if (i < 0 || i >= _aiSlots.Count) return; _aiSlotIdx = i; UpdateLabels(); }
        string TeamSizeText()
        {
            int allies = CountAllies(), enemies = CountEnemies();
            return $"{allies}v{enemies}" + (allies == enemies ? "" : " (Custom)");
        }
        int CountAllies() { return 1 + _aiSlots.FindAll(s => s.TeamSide == 0 && s.Enabled).Count; }
        int CountEnemies() { return _aiSlots.FindAll(s => s.TeamSide == 1 && s.Enabled).Count; }
        int MaxTeamSize()
        {
            return Math.Min(1 + _aiSlots.FindAll(s => s.TeamSide == 0).Count,
                _aiSlots.FindAll(s => s.TeamSide == 1).Count);
        }
        void SetTeamSize(int size)
        {
            if (!IsSkirmishMap() || size < 1 || size > MaxTeamSize()) return;
            int alpha = 1, bravo = 0; // Human occupies the first Alpha slot.
            foreach (var slot in _aiSlots)
            {
                if (slot.TeamSide == 0) slot.Enabled = ++alpha <= size;
                else if (slot.TeamSide == 1) slot.Enabled = ++bravo <= size;
            }
            UpdateLabels();
        }

        // ---- selection panels ----
        // Panel geometry: the rows' value column starts at colX + 190 where colX = -W/2 + 30 (W = 860).
        const float PickerLeft = -430f + 30f + 180f;
        void OpenPicker(string title, IList<string> items, int selected, Action<int> onPick, float rowY)
        {
            if (_root == null) return;
            if (items == null || items.Count == 0)
            { if (_statusLabel != null) _statusLabel.text = "Nothing to choose from for '" + title + "'."; return; }
            _picker.Open(_root.transform, _font, title, items, selected, onPick, PickerLeft, rowY + 15f, rowY - 15f);
        }

        void PickMap(float y) { OpenPicker("Map", _mapNames, _mapIdx, SetMap, y); }
        void PickDeck(float y) { OpenPicker("Player deck", _deckNames, _deckIdx, SetDeck, y); }
        void PickAiPlayer(float y)
        {
            var items = new List<string>();
            foreach (var s in _aiSlots)
                items.Add((s.TeamSide == 0 ? "Ally: " : "Enemy: ") + s.Name + (s.Enabled ? "" : "  (disabled)"));
            OpenPicker("AI player", items, _aiSlotIdx, SetAiPlayer, y);
        }
        void PickAiSlot(float y)
        {
            if (_aiSlotIdx < 0 || _aiSlotIdx >= _aiSlots.Count) return;
            var slot = _aiSlots[_aiSlotIdx];
            OpenPicker("AI slot", new List<string> { "Enabled", "Disabled" }, slot.Enabled ? 0 : 1,
                i => { slot.Enabled = i == 0; UpdateLabels(); }, y);
        }
        void PickAiDeck(float y)
        {
            if (_aiSlotIdx < 0 || _aiSlotIdx >= _aiSlots.Count) return;
            var slot = _aiSlots[_aiSlotIdx];
            var items = new List<string> { "Same as player" };
            items.AddRange(_deckNames);
            OpenPicker("AI deck", items, slot.DeckIndex + 1, i => { slot.DeckIndex = i - 1; UpdateLabels(); }, y);
        }
        void PickTeamSize(float y)
        {
            int max = MaxTeamSize();
            if (!IsSkirmishMap() || max < 1) return;
            var items = new List<string>();
            for (int n = 1; n <= max; n++) items.Add($"{n}v{n}");
            int allies = CountAllies();
            int sel = allies == CountEnemies() && allies <= max ? allies - 1 : -1;   // -1 = custom mix
            OpenPicker("Team size", items, sel, i => SetTeamSize(i + 1), y);
        }
        void PickDiff(float y)
        {
            OpenPicker("Difficulty", new List<string> { _diffNames[1], _diffNames[2], _diffNames[3] }, _diff - 1,
                i => { _diff = i + 1; UpdateLabels(); }, y);
        }
        void PickOpt(OptDef od, float y)
        {
            int cur = _optVals.TryGetValue(od.Uid, out var x) ? x : od.Default;
            BuildChoices(od, cur, out var vals, out var labels);
            OpenPicker(od.Label, labels, vals.IndexOf(cur), i => SetOpt(od, vals[i]), y);
        }

        void RandomMap()
        {
            if (_maps.Count == 0) return; _mapIdx = _rng.Next(_maps.Count);
            RefreshDecks(); RefreshOptions(); BuildUI();
        }

        // 1.5.1: ISceneTransition.ChangeScene(scenario) is gone. IMapLoaderService.LoadMap is the entry point
        // that performs the scene change with the loading screen.
        // Il2CppInterop rejects null for by-value struct parameters (the NullReferenceException in
        // Il2CppObjectBaseToPtrNotNull), so the nullable campaign argument is an empty Nullable, not default.
        // The two option objects are first tried as null and then as freshly constructed empty objects.
        static T Fresh<T>() { try { return (T)Activator.CreateInstance(typeof(T)); } catch { return default; } }

        static bool LaunchScenario(IMapLoaderService loader, ScenarioSource scenario)
        {
            string scene = null;
            try { scene = scenario.MetaFile?.SceneName; } catch { }
            var noMission = new Il2CppSystem.Nullable<CampaignMissionLaunch>();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var options = attempt == 0 ? default(ChangeSceneExtraOptions) : Fresh<ChangeSceneExtraOptions>();
                    var hint = attempt == 0 ? default(Il2CppBrokenArrow.Client.Ecs.UI.LoadingScreenDecorConfig.Hint)
                                            : Fresh<Il2CppBrokenArrow.Client.Ecs.UI.LoadingScreenDecorConfig.Hint>();
                    bool ok = loader.LoadMap(scenario, scene, false, default, default, hint, options, noMission, true);
                    MelonLogger.Msg($"[LocalSkirmish] LoadMap('{NameOf(scenario)}', scene '{scene}', attempt {attempt + 1}) -> {ok}.");
                    return ok;
                }
                catch (NullReferenceException e)
                {
                    MelonLogger.Warning($"[LocalSkirmish] LoadMap attempt {attempt + 1} failed: {e.Message}");
                    if (attempt == 1) throw;
                }
            }
            return false;
        }

        void StartBattle()
        {
            try
            {
                if (_mapIdx < 0 || _mapIdx >= _maps.Count) { if (_statusLabel != null) _statusLabel.text = "Pick a map."; return; }
                if (_deckIdx < 0 || _deckIdx >= _decks.Count) { if (_statusLabel != null) _statusLabel.text = "This map has no valid deck for you."; return; }
                var scenario = _maps[_mapIdx];
                var deck = _decks[_deckIdx];
                if (IsSkirmishMap() && !_aiDeckPatchReady)
                {
                    if (_statusLabel != null) _statusLabel.text = "Skirmish deck support could not load. Check the MelonLoader log.";
                    return;
                }
                var mapLoader = GameServices.Get<IMapLoaderService>();
                if (mapLoader == null) { if (_statusLabel != null) _statusLabel.text = "Map loader unavailable."; return; }
                PrepareDecks(scenario, deck);

                // difficulty (scenario scripts read CampaignService.Difficulty)
                if (_hasDiff)
                {
                    try
                    {
                        var cs = GameServices.Get<CampaignService>();
                        if (cs != null) { cs.Difficulty = (DifficultyLevel)_diff; MelonLogger.Msg($"[LocalSkirmish] Difficulty = {_diffNames[_diff]}."); }
                        else MelonLogger.Warning("[LocalSkirmish] CampaignService not available; difficulty not set.");
                    }
                    catch (Exception e) { MelonLogger.Error("[LocalSkirmish] set difficulty: " + e.Message); }
                }

                // hand our option choices to the applier (runs after ChangeScene sets up the load)
                PendingOptions.Clear();
                foreach (var kv in _optVals) PendingOptions[kv.Key] = kv.Value;
                _blockCount = 0;
                _battleTimerSec = 1800;
                foreach (var od in _opts)
                    if (string.Equals(od.Label, "Timer", StringComparison.OrdinalIgnoreCase) && _optVals.TryGetValue(od.Uid, out var tv) && tv > 0)
                        _battleTimerSec = tv * 60;
                BattleIncome = -1;
                foreach (var od in _opts)
                    if (string.Equals(od.Label, "Income", StringComparison.OrdinalIgnoreCase) && _optVals.TryGetValue(od.Uid, out var iv) && iv > 0)
                        BattleIncome = iv;
                foreach (var od in _opts)
                    MelonLogger.Msg($"[LocalSkirmish] Option uid={od.Uid} '{od.Label}' value={(_optVals.TryGetValue(od.Uid, out var ov) ? ov : od.Default)} default={od.Default} min={od.Min} max={od.Max} step={od.Step} enum={od.IsEnum}");

                MelonLogger.Msg($"[LocalSkirmish] Launching '{_mapNames[_mapIdx]}' player deck '{_deckNames[_deckIdx]}', {_battleAiDecks.Count} active AI, {_battleDisabledAi.Count} disabled AI with {PendingOptions.Count} option(s).");
                DestroyUI();
                if (!LaunchScenario(mapLoader, scenario))
                    throw new InvalidOperationException("The game refused to load the scenario (see the MelonLoader log).");
                _appliedLogged = false;
                _applyFrames = 36000;    // keep pushing options in until the battle is live (loading can take a while)
                ApplyOptionsOnce();      // and try immediately
            }
            catch (Exception e)
            {
                ClearBattleAiDecks();
                if (_statusLabel != null) _statusLabel.text = e.Message;
                MelonLogger.Error("[LocalSkirmish] StartBattle: " + e);
            }
        }
    }

    [HarmonyPatch(typeof(MissionLoader), nameof(MissionLoader.LoadPlayersDeck))]
    static class AiPlayerDeckPatch
    {
        static void Prefix(MissionLoader __instance) { Core.Instance?.BeginDeckLoad(__instance); }
    }

    [HarmonyPatch(typeof(SharedPlayerDeck), nameof(SharedPlayerDeck.SetDeck))]
    static class DeckAssignmentPatch
    {
        static void Prefix(int playerUID, ref IDeckDataModel inputDeck)
        { Core.Instance?.OverrideDeckAssignment(playerUID, ref inputDeck); }
    }

    [HarmonyPatch(typeof(Il2CppBrokenArrow.Client.Ecs.GameMode.GameModeService), "SetConquestGameMode")]
    static class FixConquestTimePatch
    {
        static void Prefix(object[] __args)
        { if (__args != null && __args.Length > 0) Core.Instance?.FixConquestData(__args[0]); }
    }

    // Stops the game mode from being shut down in the first seconds of a local battle.
    [HarmonyPatch(typeof(Il2CppBrokenArrow.Client.Ecs.GameMode.GameModeService), "StopGameMode")]
    static class NoEarlyEndPatch
    {
        static bool Prefix(Il2CppBrokenArrow.Client.Ecs.GameMode.GameModeService __instance)
        {
            string mode = "None";
            try { mode = __instance.GameModeType.ToString(); } catch { }
            return !(Core.Instance?.BlockEarlyEnd(mode) ?? false);
        }
    }

    [HarmonyPatch(typeof(GameController), nameof(GameController.Dispose))]
    static class EndBattleDeckPatch
    {
        static void Prefix() { Core.Instance?.StopDeckOverrides(); }
    }

    [HarmonyPatch(typeof(NodeSpawnMultiUnits), nameof(NodeSpawnMultiUnits.OnActivated))]
    static class AiSpawnPatch
    {
        static void Prefix(NodeSpawnMultiUnits __instance, out MultiUnits __state)
        {
            __state = __instance.UnitInfo;
            Core.Instance?.LogSpawnCall(__instance);
            Core.Instance?.OverrideAiSpawn(__instance);
        }

        static void Postfix(NodeSpawnMultiUnits __instance, MultiUnits __state)
        { __instance.UnitInfo = __state; }
    }

    // Game 1.5.1 moved CreateLobby(LobbyType, ScenarioSource, bool) from NetworkLobbyService to NetworkLobbyLauncher.
    // The target is still found by signature: the lobby-creating method that takes a LobbyType.
    [HarmonyPatch]
    static class CreateLobbyPatch
    {
        static System.Reflection.MethodBase TargetMethod()
        {
            const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
            System.Reflection.MethodInfo best = null; int bestScore = 0;
            var seen = new List<string>();
            foreach (var m in typeof(NetworkLobbyLauncher).GetMethods(all))
            {
                var ps = m.GetParameters();
                seen.Add(m.Name + "(" + string.Join(", ", Array.ConvertAll(ps, p => p.ParameterType.Name + " " + p.Name)) + ")");
                if (Array.FindIndex(ps, p => p.ParameterType == typeof(LobbyType)) < 0) continue;
                int score = 1;
                if (m.Name == "CreateLobby") score += 100;
                else if (m.Name.IndexOf("Create", StringComparison.OrdinalIgnoreCase) >= 0) score += 10;
                if (Array.Exists(ps, p => p.ParameterType == typeof(ScenarioSource))) score += 5;
                if (score > bestScore) { best = m; bestScore = score; }
            }
            if (best != null)
                MelonLogger.Msg("[LocalSkirmish] Lobby hook target: NetworkLobbyLauncher." + best.Name);
            else
                MelonLogger.Error("[LocalSkirmish] No NetworkLobbyLauncher method takes a LobbyType. Methods: " + string.Join("; ", seen));
            return best;
        }

        static bool Prefix(object[] __args)
        {
            try
            {
                foreach (var arg in __args)
                {
                    if (arg is LobbyType lobbyType && lobbyType == LobbyType.Skirmish)
                    {
                        MelonLogger.Msg("[LocalSkirmish] Skirmish clicked -> opening setup panel.");
                        Core.Instance?.OpenSetup();
                        return false;
                    }
                }
            }
            catch (Exception e) { MelonLogger.Error("[LocalSkirmish] Prefix error: " + e); }
            return true;
        }
    }
}
