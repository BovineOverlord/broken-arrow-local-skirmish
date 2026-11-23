using System;
using System.Collections.Generic;
using Il2CppBrokenArrow.Client.Ecs.Controllers;
using Il2CppBrokenArrow.Client.Ecs.Decks.Models;
using Il2CppBrokenArrow.Client.Ecs.Spawn;
using Il2CppBrokenArrow.MissionEditor.Data.ObjectiveZone;
using Il2CppBrokenArrow.ScriptEngine.Editor.Properties;
using Il2CppBrokenArrow.ScriptEngine.Nodes.Spawn;
using Il2CppBrokenArrow.Shared.Ecs.MissionEditor;
using Il2CppDefaultEcs;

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
        IGameController game;
        int generation;
        readonly Dictionary<int, (string group, Vector3 target, UnitCategoryType category, int id, float expires)> pending =
            new Dictionary<int, (string, Vector3, UnitCategoryType, int, float)>();
        int requestNumber;
        float nextPoll;

        public void Bind(IGameController controller) { game = controller; }
        public void Reset()
        {
            generation++;
            game = null;
            nextCheck.Clear();
            deployed.Clear();
            pending.Clear();
            nextPoll = 0;
            lastType.Clear();
            nativeAir.Clear();
        }

        public void ObserveWave(int uid, List<DeckSlotModel> slots, List<UnitModData> wave)
        {
            if (game == null) return;
            try
            {
                float now = game.GameTime;
                foreach (var unit in wave)
                {
                    if (unit.Category != UnitCategoryType.Aircrafts && unit.Category != UnitCategoryType.Helicopters) continue;
                    if (unit.Cargo?.Slots?.Count > 0) continue;
                    nativeAir[(uid, unit.Category)] = now + Interval;
                }
                if (nextCheck.TryGetValue(uid, out var due) && now < due) return;
                nextCheck[uid] = now + Interval;
                var category = lastType.TryGetValue(uid, out var last) && last == UnitCategoryType.Aircrafts
                    ? UnitCategoryType.Helicopters : UnitCategoryType.Aircrafts;
                var other = category == UnitCategoryType.Aircrafts ? UnitCategoryType.Helicopters : UnitCategoryType.Aircrafts;
                var slot = Pick(uid, slots, category, now) ?? Pick(uid, slots, other, now);
                if (slot != null) Dispatch(uid, slot);
            }
            catch (Exception e) { MelonLogger.Warning($"[LocalSkirmish] Air reinforcement for UID {uid}: {e.Message}"); }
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
            var owner = game.GameSession.GetPlayer(uid);
            var zones = UnityEngine.Object.FindObjectsOfType<ObjectiveZoneScript>();
            var targets = new List<Vector3>();
            foreach (var zone in zones)
                if (zone.isActiveAndEnabled && (zone.CapturedBy == null || zone.CapturedBy.TeamSide != owner.TeamSide))
                    targets.Add(zone.transform.position);
            if (targets.Count == 0) return;
            Vector3 target = targets[random.Next(targets.Count)];
            if (!game.SpawnUtils.TryGetNearestSpawner(ref target, slot.GetUnitData().Type, owner.TeamUid, out var entry)) return;
            var unit = Core.MakeSpawnUnit(slot.UnitID, slot.Category, slot.UnitSkinId, slot.ModList);
            string group = $"LocalSkirmishAir_{generation}_{++requestNumber}";
            pending[uid] = (group, target, unit.Category, unit.UnitID, game.GameTime + 60f);
            var request = new SpawnMultipleUnitsData {
                UnitInfo = new MultiUnits { Units = new Il2CppReferenceArray<UnitModData>(new[] { unit }) },
                OwnerPlayerUID = uid, TargetPos = entry.Position, IsPartOfDeck = false,
                UnitGroup = group, CargoUnitGroup = ""
            };
            MelonLogger.Msg($"[LocalSkirmish] AI air support requested: UID {uid}, {slot.Category}, unit {slot.UnitID}.");
            SpawnService.SpawnMultipleUnits(request);
            lastType[uid] = slot.Category;
        }

        public void Update()
        {
            if (pending.Count == 0 || game == null || game.GameTime < nextPoll) return;
            nextPoll = game.GameTime + 1f;
            foreach (var uid in new List<int>(pending.Keys))
            {
                var action = pending[uid];
                try
                {
                    // The mission group is populated after the native asynchronous spawn.
                    game.GetEntitiesHelper.ForGroupSafe(action.group, true, (Action<Entity>)(entity =>
                    {
                        if (!entity.IsAlive) return;
                        pending.Remove(uid);
                        deployed[(uid, action.category)] = entity;
                        SpawnService.InitialCommandFromSpawn(new Il2CppSystem.Nullable<Vector3>(action.target),
                            new Il2CppSystem.Nullable<Quaternion>(), ref entity);
                        MelonLogger.Msg($"[LocalSkirmish] AI air unit spawned: UID {uid}, {action.category}, unit {action.id}.");
                    }));
                    if (game.GameTime >= action.expires && pending.Remove(uid))
                        MelonLogger.Warning($"[LocalSkirmish] No spawned air unit found for UID {uid}, unit {action.id}.");
                }
                catch (Exception e)
                {
                    pending.Remove(uid);
                    MelonLogger.Warning($"[LocalSkirmish] Air support order for UID {uid}: {e.Message}");
                }
            }
        }
    }
}
