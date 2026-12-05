using System;
using System.Collections.Generic;
using Il2CppBrokenArrow.Client.Ecs.Configs;
using Il2CppBrokenArrow.Client.Ecs.Controllers;
using Il2CppBrokenArrow.Client.Ecs.Decks.Models;
using Il2CppBrokenArrow.Client.Ecs.Spawn;
using Il2CppBrokenArrow.Client.Ecs.Utils;
using Il2CppBrokenArrow.MissionEditor.Data.ObjectiveZone;
using Il2CppBrokenArrow.MissionEditor.Data.SpawnPoint;
using Il2CppBrokenArrow.ScriptEngine.Editor.Properties;
using Il2CppBrokenArrow.ScriptEngine.Nodes.Spawn;
using Il2CppBrokenArrow.Shared.Ecs.MissionEditor;
using Il2CppDefaultEcs;
using Il2CppCysharp.Threading.Tasks;

using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppNetworkCommon.Enums.Common;
using MelonLoader;
using UnityEngine;

namespace BALocalSkirmish
{
    // Some scenarios run many ground waves before releasing an air order. Dispatch
    // from the bot's own air entrance independently of the ground node's callbacks.
    internal sealed class AirReinforcements
    {
        const float Interval = 180f;
        readonly Dictionary<int, float> nextCheck = new Dictionary<int, float>();
        readonly Dictionary<(int, UnitCategoryType), Entity> deployed = new Dictionary<(int, UnitCategoryType), Entity>();
        readonly Dictionary<int, UnitCategoryType> lastType = new Dictionary<int, UnitCategoryType>();
        readonly Dictionary<(int, UnitCategoryType), float> nativeAir = new Dictionary<(int, UnitCategoryType), float>();
        readonly System.Random random = new System.Random();
        GameSessionContext session;
        GameController game;
        ScenarioSpawnService spawner;
        EntitiesHelper entities;
        bool disabled;
        internal bool IsDisabled => disabled;
        int generation;
        readonly Dictionary<int, (string group, Vector3 target, UnitCategoryType category, int id, float expires, float realDeadline)> pending =
            new Dictionary<int, (string, Vector3, UnitCategoryType, int, float, float)>();
        int requestNumber;
        float nextPoll;

        public void Bind(GameSessionContext context) { session = context; }
        public void Reset()
        {
            generation++;
            session = null;
            game = null;
            spawner = null;
            entities = null;
            disabled = false;
            nextCheck.Clear();
            deployed.Clear();
            pending.Clear();
            nextPoll = 0;
            lastType.Clear();
            nativeAir.Clear();
        }

        public void ObserveWave(int uid, List<DeckSlotModel> slots, List<UnitModData> wave)
        {
            if (session == null || disabled) return;
            try
            {
                if (!EnsureServices()) return;
                float now = game.GameTime;
                foreach (var unit in wave)
                {
                    if (unit.Category != UnitCategoryType.Aircrafts && unit.Category != UnitCategoryType.Helicopters) continue;
                    if (unit.Cargo?.Slots?.Count > 0) continue;
                    nativeAir[(uid, unit.Category)] = now + Interval;
                }
                if (pending.ContainsKey(uid)) return;
                if (nextCheck.TryGetValue(uid, out var due) && now < due) return;
                nextCheck[uid] = now + Interval;
                var category = lastType.TryGetValue(uid, out var last) && last == UnitCategoryType.Aircrafts
                    ? UnitCategoryType.Helicopters : UnitCategoryType.Aircrafts;
                var other = category == UnitCategoryType.Aircrafts ? UnitCategoryType.Helicopters : UnitCategoryType.Aircrafts;
                var slot = Pick(uid, slots, category, now) ?? Pick(uid, slots, other, now);
                if (slot != null) Dispatch(uid, slot);
            }
            catch (Exception e) { Disable(e); }
        }

        DeckSlotModel Pick(int uid, List<DeckSlotModel> slots, UnitCategoryType category, float now)
        {
            if (nativeAir.TryGetValue((uid, category), out var due) && now < due) return null;
            if (deployed.TryGetValue((uid, category), out var active) && active.IsAlive) return null;
            var eligible = new List<DeckSlotModel>();
            foreach (var slot in slots)
            {
                if (slot.Category != category) continue;
                var data = slot.GetUnitData();
                if (data == null || data.Role == UnitRole.TransportPlane || data.Role == UnitRole.HeavyTransportHelicopter) continue;
                eligible.Add(slot);
            }
            return eligible.Count == 0 ? null : eligible[random.Next(eligible.Count)];
        }

        void Dispatch(int uid, DeckSlotModel slot)
        {
            var owner = session.GetPlayer(uid);
            if (owner == null) return;
            var spawnUtils = game.SpawnUtils;
            if (spawnUtils == null) return;
            var zones = UnityEngine.Object.FindObjectsOfType<ObjectiveZoneScript>();
            var targets = new List<Vector3>();
            foreach (var zone in zones)
                if (zone != null && zone.isActiveAndEnabled && (zone.CapturedBy == null || zone.CapturedBy.TeamSide != owner.TeamSide))
                    targets.Add(zone.transform.position);
            if (targets.Count == 0) return;
            Vector3 target = targets[random.Next(targets.Count)];
            if (!spawnUtils.TryGetNearestSpawner(ref target, slot.GetUnitData().Type, owner.TeamUid, out var entry)) return;
            var unit = Core.MakeSpawnUnit(slot.UnitID, slot.Category, slot.UnitSkinId, slot.ModList);
            int spawnPoint = FindSpawnPoint(entry.Position, owner.TeamSide);
            string group = $"LocalSkirmishAir_{generation}_{++requestNumber}";
            pending[uid] = (group, target, unit.Category, unit.UnitID, game.GameTime + 60f, Time.unscaledTime + 60f);
            var request = new SpawnMultipleUnitsData {
                UnitInfo = new MultiUnits { Units = new Il2CppReferenceArray<UnitModData>(new[] { unit }) },
                OwnerPlayerUID = uid, TargetPos = entry.Position, IsPartOfDeck = false,
                SpawnPointUID = spawnPoint, TargetTagUID = -1,
                UnitGroup = group, CargoUnitGroup = ""
            };
            MelonLogger.Msg($"[LocalSkirmish] AI air support requested: UID {uid}, {slot.Category}, unit {slot.UnitID}, entrance {spawnPoint}.");
            int battle = generation;
            Action<Il2CppSystem.Exception> onError = error =>
            {
                if (battle == generation) Disable(new InvalidOperationException(error?.Message ?? "Native spawn failed."));
            };
            UniTaskExtensions.Forget(spawner.SpawnMultipleUnits(request), onError, true);
            lastType[uid] = slot.Category;
        }

        static int FindSpawnPoint(Vector3 position, Il2CppNetworkCommon.Enums.TeamSide team)
        {
            // The generated ref-return accessor for SpawnerComponent exposes an
            // unboxed ECS value as an object. Use the scene's managed wrapper instead.
            foreach (var point in UnityEngine.Object.FindObjectsOfType<SpawnPointScript>())
            {
                if (point == null || !point.isActiveAndEnabled || point.SpawnPointTeamSide != team) continue;
                var delta = point.transform.position - position;
                if (delta.x * delta.x + delta.z * delta.z < 1f && point.BaseData != null)
                    return point.BaseData.UID;
            }
            return -1;
        }

        public void Update()
        {
            if (disabled || pending.Count == 0 || Time.unscaledTime < nextPoll) return;
            nextPoll = Time.unscaledTime + 1f;
            try
            {
                if (game == null || entities == null || game._disposed
                    || game.GameSession?.Pointer != session?.Pointer || !GameCompatibility.IsOffline)
                {
                    Reset();
                    return;
                }

                foreach (var uid in new List<int>(pending.Keys))
                {
                    var action = pending[uid];
                    // The mission group is populated after the native asynchronous spawn.
                    entities.ForGroupSafe(action.group, true, (Action<Entity>)(entity =>
                    {
                        try
                        {
                            if (!entity.IsAlive || !pending.Remove(uid)) return;
                            deployed[(uid, action.category)] = entity;
                            SpawnService.InitialCommandFromSpawn(new Il2CppSystem.Nullable<Vector3>(action.target),
                                new Il2CppSystem.Nullable<Quaternion>(), ref entity);
                            MelonLogger.Msg($"[LocalSkirmish] AI air unit spawned: UID {uid}, {action.category}, unit {action.id}.");
                        }
                        catch (Exception e) { Disable(e); }
                    }));
                    if (disabled) break;
                    // Asset loading still uses wall time when the game is accelerated.
                    if (game.GameTime >= action.expires && Time.unscaledTime >= action.realDeadline && pending.Remove(uid))
                        MelonLogger.Warning($"[LocalSkirmish] No spawned air unit found for UID {uid}, unit {action.id}.");
                }
            }
            catch (Exception e) { Disable(e); }
        }

        bool EnsureServices()
        {
            if (game != null) return true;
            var controller = GameController.Instance;
            if (controller == null || controller.GameSession?.Pointer != session.Pointer) return false;

            spawner = GameCompatibility.Resolve<ScenarioSpawnService>(controller._resolver);
            entities = GameCompatibility.Resolve<EntitiesHelper>(controller._resolver);
            if (spawner == null || entities == null)
                throw new InvalidOperationException("ScenarioSpawnService or EntitiesHelper unavailable in the active gameplay scope.");

            game = controller;
            MelonLogger.Msg("[LocalSkirmish] Air support bound to the local gameplay scope.");
            return true;
        }

        internal void Disable(Exception error)
        {
            if (disabled) return;
            disabled = true;
            pending.Clear();
            MelonLogger.Warning("[LocalSkirmish] Supplemental air support disabled for this battle: " + error);
        }
    }
}
