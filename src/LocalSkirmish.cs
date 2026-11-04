using System;
using System.IO;
using System.Collections.Generic;
using MelonLoader;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppBrokenArrow.Client.Ecs.GNetwork.Services.Lobby;               // NetworkLobbyService
using Il2CppBrokenArrow.Client.Ecs.UI;                                    // ISceneTransition
using Il2CppBrokenArrow.Client.Ecs.Utils;                                // SceneLoadManager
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

[assembly: MelonInfo(typeof(BALocalSkirmish.Core), "BA Local Skirmish", "2.7.1", "BovineOverlord")]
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
    // limit, day/night, map size, ...). Options are injected into SceneLoadManager.ScenarioPublicOptions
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
        Font _font;

        // palette
        static readonly Color CDim = new Color(0f, 0f, 0f, 0.6f);
        static readonly Color CFrame = new Color(0.30f, 0.45f, 0.62f, 1f);
        static readonly Color CPanel = new Color(0.10f, 0.12f, 0.16f, 0.99f);
        static readonly Color CHeader = new Color(0.15f, 0.28f, 0.42f, 1f);
        static readonly Color CRow = new Color(1f, 1f, 1f, 0.04f);
        static readonly Color CLabel = new Color(0.62f, 0.78f, 0.98f);
        static readonly Color CVal = new Color(0.95f, 0.96f, 0.98f);
        static readonly Color CBtn = new Color(0.20f, 0.24f, 0.32f, 1f);
        static readonly Color CStart = new Color(0.20f, 0.50f, 0.30f, 1f);
        static readonly Color CCancel = new Color(0.48f, 0.24f, 0.26f, 1f);

        public override void OnInitializeMelon()
        {
            Instance = this;
            LoggerInstance.Msg("BA Local Skirmish v2.7.1 initializing (manual patch registration only)...");
            Patch(typeof(CreateLobbyPatch));
            _aiDeckPatchReady = Patch(typeof(AiPlayerDeckPatch))
                & Patch(typeof(DeckAssignmentPatch)) & Patch(typeof(EndBattleDeckPatch))
                & Patch(typeof(AiSpawnPatch));
        }

        // Push the chosen game options into the live SceneLoadManager options dict.
        static bool ApplyOptionsOnce()
        {
            try
            {
                var slm = ISceneLoadManager.Instance;
                if (slm == null) return false;
                var dict = slm.ScenarioPublicOptions;
                if (dict == null) return false;
                foreach (var kv in PendingOptions) { try { dict[kv.Key] = kv.Value; } catch { } }
                return true;
            }
            catch { return false; }
        }

        public override void OnUpdate()
        {
            if (_applyFrames <= 0) return;
            _applyFrames--;
            if (PendingOptions.Count == 0) { _applyFrames = 0; return; }
            if (ApplyOptionsOnce() && !_appliedLogged)
            {
                _appliedLogged = true;
                MelonLogger.Msg($"[LocalSkirmish] Applied {PendingOptions.Count} game option(s) to the load.");
            }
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
        { try { ScenariosService s = null; Session.TryGetService<ScenariosService>(out s, false); return s; } catch { return null; } }
        static DeckService DecksSvc()
        { try { DeckService s = null; Session.TryGetService<DeckService>(out s, false); return s; } catch { return null; } }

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
                var arr = ds.GetAvailableDecksForScenario(_maps[_mapIdx], 0);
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
                MelonLogger.Msg("[LocalSkirmish] Deck and AI spawn overrides detached from the local battle.");
            _deckOverridesActive = false; _deckSession = null;
            _aiWaveCounts.Clear();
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

        internal void BeginDeckLoad(MissionLoader loader)
        {
            StopDeckOverrides();
            if (_battlePlayerDeck == null) return;
            try
            {
                if (!MatchesBattleScenario() || (!_aiLoadPending && !(_aiRestartAllowed && PreloadSharedPlayerDeck.IsMissionRestart)))
                {
                    MelonLogger.Msg($"[LocalSkirmish] Deck plan discarded: matching scenario={MatchesBattleScenario()}, "
                        + $"pending={_aiLoadPending}, restart={PreloadSharedPlayerDeck.IsMissionRestart}.");
                    ClearBattleAiDecks(); return;
                }

                var session = loader._game.GameSession;
                var human = session.CurrentPlayer;
                if (human == null) throw new InvalidOperationException("Local player is unavailable; deck overrides skipped.");
                _deckSession = session;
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

                DataBaseService database = null;
                Session.TryGetService<DataBaseService>(out database, false);
                var replacements = new List<UnitModData>();
                foreach (var requested in original.Units)
                    ReplaceSpawnUnit(requested, slots, database, replacements);
                node.UnitInfo = new MultiUnits { Units = new Il2CppReferenceArray<UnitModData>(replacements.ToArray()) };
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

        static UnitModData MakeSpawnUnit(int id, UnitCategoryType category, int skin,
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

        void CycleOpt(OptDef od, int dir)
        {
            int v = _optVals.TryGetValue(od.Uid, out var x) ? x : od.Default;
            if (od.IsEnum && od.EnumVals.Count > 0)
            {
                int idx = od.EnumVals.IndexOf(v); if (idx < 0) idx = 0;
                idx = (idx + dir + od.EnumVals.Count) % od.EnumVals.Count;
                v = od.EnumVals[idx];
            }
            else
            {
                v += dir * (od.Step > 0 ? od.Step : 1);
                if (od.Max > od.Min) { if (v < od.Min) v = od.Min; if (v > od.Max) v = od.Max; }
            }
            _optVals[od.Uid] = v;
            UpdateLabels();
        }

        // ---------- UI ----------
        // A non-null dynamic font can still have no usable glyphs or texture.
        // Validate before creating any controls so a failed font cannot leave an
        // unlabeled Start button on screen. Recheck cached fonts after scene loads.
        static bool IsUiFontUsable(Font font)
        {
            if (font == null) return false;
            const string probe = "Aa0?<>";
            foreach (char c in probe) if (!font.HasCharacter(c)) return false;
            font.RequestCharactersInTexture(probe, 16, FontStyle.Normal);
            if (font.material == null || font.material.mainTexture == null) return false;
            return font.GetCharacterInfo('A', out var glyph, 16, FontStyle.Normal)
                && glyph.maxX > glyph.minX && glyph.maxY > glyph.minY;
        }

        bool TryUiFont(string source, Func<Font> load)
        {
            try
            {
                var candidate = load();
                if (IsUiFontUsable(candidate))
                {
                    _font = candidate;
                    MelonLogger.Msg("[LocalSkirmish] UI font: " + source);
                    return true;
                }
                MelonLogger.Warning("[LocalSkirmish] UI font unavailable or missing glyphs: " + source);
            }
            catch (Exception e) { MelonLogger.Warning("[LocalSkirmish] UI font " + source + ": " + e.Message); }
            return false;
        }

        bool EnsureUiFont()
        {
            try { if (IsUiFontUsable(_font)) return true; } catch { }
            _font = null;
            // Unity's bundled fonts do not depend on Windows font installation.
            if (TryUiFont("built-in LegacyRuntime.ttf", () => Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"))) return true;
            if (TryUiFont("built-in Arial.ttf", () => Resources.GetBuiltinResource<Font>("Arial.ttf"))) return true;
            if (TryUiFont("Windows Arial", () => Font.CreateDynamicFontFromOSFont("Arial", 16))) return true;
            if (TryUiFont("Windows Segoe UI", () => Font.CreateDynamicFontFromOSFont("Segoe UI", 16))) return true;
            // Some builds strip built-in fonts but already have a usable UI font loaded.
            try
            {
                foreach (var font in Resources.FindObjectsOfTypeAll<Font>())
                    if (font != null && TryUiFont("loaded font " + font.name, () => font)) return true;
            }
            catch (Exception e) { MelonLogger.Warning("[LocalSkirmish] Loaded UI fonts: " + e.Message); }
            MelonLogger.Error("[LocalSkirmish] Setup could not open: no usable UI font. See the UI font messages above in MelonLoader/Latest.log. Select Skirmish again to retry.");
            return false;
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
            t.font = _font; t.fontSize = size; t.alignment = a; t.color = c ?? Color.white; t.text = s;
            t.horizontalOverflow = HorizontalWrapMode.Overflow; t.verticalOverflow = VerticalWrapMode.Overflow;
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
            if (!EnsureUiFont()) return;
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
            float ltX = colX + 175f;         // "<" center
            float valX = colX + 210f;        // value left
            float rtX = colX + 470f;         // ">" center
            float y = top - headH - 22f;

            void Row(string name, Color nameCol, string val, Action dec, Action inc, Action<Text> keep)
            {
                MakeImage(pt, colX + 250f, y, 500f, rowH - 4f, CRow);
                MakeLabel(pt, labX, y, 170f, 26f, name, 15, TextAnchor.MiddleLeft, nameCol);
                MakeButton(pt, ltX, y, 30f, 26f, "<", dec);
                var vl = MakeLabel(pt, valX + 117.5f, y, 235f, 26f, val, 15, TextAnchor.MiddleLeft, CVal);
                vl.horizontalOverflow = HorizontalWrapMode.Wrap;
                vl.resizeTextForBestFit = true; vl.resizeTextMinSize = 10; vl.resizeTextMaxSize = 15;
                MakeButton(pt, rtX, y, 30f, 26f, ">", inc);
                keep?.Invoke(vl);
                y -= rowH;
            }

            Row("Map", CLabel, "-", () => CycleMap(-1), () => CycleMap(1), t => _mapLabel = t);
            Row("Player deck", CLabel, "-", () => CycleDeck(-1), () => CycleDeck(1), t => _deckLabel = t);
            if (_aiSlots.Count > 0)
            {
                Row("Team size", CLabel, TeamSizeText(), () => CycleTeamSize(-1), () => CycleTeamSize(1), t => _teamSizeLabel = t);
                Row("AI player", CLabel, "-", () => CycleAiPlayer(-1), () => CycleAiPlayer(1), t => _aiPlayerLabel = t);
                Row("AI slot", CLabel, "-", ToggleAiSlot, ToggleAiSlot, t => _aiStateLabel = t);
                Row("AI deck", CLabel, AiDeckText(), () => CycleAiDeck(-1), () => CycleAiDeck(1), t => _aiDeckLabel = t);
            }
            if (_hasDiff)
                Row("Difficulty", new Color(1f, 0.82f, 0.55f), _diffNames[_diff], () => CycleDiff(-1), () => CycleDiff(1), t => _diffLabel = t);
            for (int i = 0; i < optRows; i++)
            {
                var od = _opts[i];
                Row(od.Label, new Color(0.85f, 0.85f, 0.7f), OptValueText(od), () => CycleOpt(od, -1), () => CycleOpt(od, 1), t => _optLabels.Add(t));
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
        void CycleMap(int dir)
        {
            if (_maps.Count == 0) return;
            _mapIdx = (_mapIdx + dir + _maps.Count) % _maps.Count;
            RefreshDecks(); RefreshOptions(); BuildUI();
        }
        void CycleDeck(int dir)
        { if (_decks.Count == 0) return; _deckIdx = (_deckIdx + dir + _decks.Count) % _decks.Count; UpdateLabels(); }
        void CycleAiDeck(int dir)
        {
            if (!IsSkirmishMap() || _aiSlotIdx < 0 || _aiSlotIdx >= _aiSlots.Count) return;
            // Include the default entry when wrapping in either direction.
            int count = _decks.Count + 1;
            var slot = _aiSlots[_aiSlotIdx];
            slot.DeckIndex = ((slot.DeckIndex + 1 + dir) % count + count) % count - 1;
            UpdateLabels();
        }
        void CycleAiPlayer(int dir)
        {
            if (_aiSlots.Count == 0) return;
            int count = _aiSlots.Count;
            _aiSlotIdx = ((_aiSlotIdx + dir) % count + count) % count;
            UpdateLabels();
        }
        string TeamSizeText()
        {
            int allies = 1 + _aiSlots.FindAll(s => s.TeamSide == 0 && s.Enabled).Count;
            int enemies = _aiSlots.FindAll(s => s.TeamSide == 1 && s.Enabled).Count;
            return $"{allies}v{enemies}" + (allies == enemies ? "" : " (Custom)");
        }
        void CycleTeamSize(int dir)
        {
            if (!IsSkirmishMap()) return;
            int max = Math.Min(1 + _aiSlots.FindAll(s => s.TeamSide == 0).Count,
                _aiSlots.FindAll(s => s.TeamSide == 1).Count);
            if (max < 1) return;
            int allies = 1 + _aiSlots.FindAll(s => s.TeamSide == 0 && s.Enabled).Count;
            int enemies = _aiSlots.FindAll(s => s.TeamSide == 1 && s.Enabled).Count;
            int size = allies == enemies ? ((allies - 1 + dir) % max + max) % max + 1 : (dir < 0 ? max : 1);
            int alpha = 1, bravo = 0; // Human occupies the first Alpha slot.
            foreach (var slot in _aiSlots)
            {
                if (slot.TeamSide == 0) slot.Enabled = ++alpha <= size;
                else if (slot.TeamSide == 1) slot.Enabled = ++bravo <= size;
            }
            UpdateLabels();
        }
        void ToggleAiSlot()
        {
            if (!IsSkirmishMap() || _aiSlotIdx < 0 || _aiSlotIdx >= _aiSlots.Count) return;
            _aiSlots[_aiSlotIdx].Enabled = !_aiSlots[_aiSlotIdx].Enabled;
            UpdateLabels();
        }
        void CycleDiff(int dir)
        { _diff += dir; if (_diff < 1) _diff = 3; if (_diff > 3) _diff = 1; UpdateLabels(); }
        void RandomMap()
        {
            if (_maps.Count == 0) return; _mapIdx = _rng.Next(_maps.Count);
            RefreshDecks(); RefreshOptions(); BuildUI();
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
                var st = ISceneTransition.Instance;
                if (st == null) { if (_statusLabel != null) _statusLabel.text = "Scene transition unavailable."; return; }
                PrepareDecks(scenario, deck);

                // difficulty (scenario scripts read CampaignService.Difficulty)
                if (_hasDiff)
                {
                    try
                    {
                        CampaignService cs = null; Session.TryGetService<CampaignService>(out cs, false);
                        if (cs != null) { cs.Difficulty = (DifficultyLevel)_diff; MelonLogger.Msg($"[LocalSkirmish] Difficulty = {_diffNames[_diff]}."); }
                        else MelonLogger.Warning("[LocalSkirmish] CampaignService not available; difficulty not set.");
                    }
                    catch (Exception e) { MelonLogger.Error("[LocalSkirmish] set difficulty: " + e.Message); }
                }

                // hand our option choices to the applier (runs after ChangeScene sets up the load)
                PendingOptions.Clear();
                foreach (var kv in _optVals) PendingOptions[kv.Key] = kv.Value;

                MelonLogger.Msg($"[LocalSkirmish] Launching '{_mapNames[_mapIdx]}' player deck '{_deckNames[_deckIdx]}', {_battleAiDecks.Count} active AI, {_battleDisabledAi.Count} disabled AI with {PendingOptions.Count} option(s).");
                DestroyUI();
                st.ChangeScene(scenario);
                _appliedLogged = false;
                _applyFrames = 300;      // keep pushing options in until the battle load consumes them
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
            Core.Instance?.OverrideAiSpawn(__instance);
        }

        static void Postfix(NodeSpawnMultiUnits __instance, MultiUnits __state)
        { __instance.UnitInfo = __state; }
    }

    [HarmonyPatch(typeof(NetworkLobbyService), nameof(NetworkLobbyService.CreateLobby))]
    static class CreateLobbyPatch
    {
        static bool Prefix(LobbyType lobbyType, ScenarioSource initScenario, bool isPrivateLobby)
        {
            try
            {
                if (lobbyType == LobbyType.Skirmish)
                {
                    MelonLogger.Msg("[LocalSkirmish] Skirmish clicked -> opening setup panel.");
                    Core.Instance?.OpenSetup();
                    return false;
                }
            }
            catch (Exception e) { MelonLogger.Error("[LocalSkirmish] Prefix error: " + e); }
            return true;
        }
    }
}
