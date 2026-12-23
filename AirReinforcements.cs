using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Il2CppBrokenArrow.Client.Ecs.Controllers;
using Il2CppBrokenArrow.Client.Ecs.Decks.Models;
using Il2CppBrokenArrow.Client.Ecs.Spawn;
using Il2CppBrokenArrow.Client.Ecs.Utils;
using Il2CppBrokenArrow.MissionEditor.Data.ObjectiveZone;
using Il2CppBrokenArrow.ScriptEngine.Nodes.Spawn;
using Il2CppBrokenArrow.Shared.Ecs.MissionEditor;
using Il2CppDefaultEcs;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppNetworkCommon.Enums.Common;
using MelonLoader;
using UnityEngine;

namespace BALocalSkirmish
{
    // AI air support for Local Skirmish (v2.9.1).
    //
    // The scenario scripts only release aircraft through ground-wave nodes that this mod rewrites, so
    // the mod also dispatches air units itself, from the bot's own deck, on a timer.
    //
    // ---- Why v2.9.0 never produced an aircraft ----
    // v2.9.0 posted a SpawnMultipleUnitsData to EcsEventBus.Gameplay.SpawnMultiUnits and discarded the
    // returned UniTask. That request is the *mission-script* spawn channel: it expects a mission spawn
    // point (SpawnPointUID / TargetTagUID were left at 0) and any failure inside the asynchronous
    // handler is swallowed together with the discarded task. The only confirmation the code waited for
    // was the SpawnService.InvokeUnitSpawned Harmony hook, which logged "0 unit spawn events" even
    // while ground units were being spawned, i.e. the hook never fires in this IL2CPP build (the call is
    // inlined or goes through a different path) and says nothing about whether the request worked.
    //
    // ---- v2.9.1 pipeline (the one the game itself uses for deck units) ----
    //   DataBaseService.UnitsLoader.GetNewUnit(unitId)          fresh Units blueprint (never the shared one)
    //   UnitsInfoService.ApplyMods(optionIds, units)            loadout, audio preset, thumbnail ...
    //   new SpawnData { UnitToSpawn, UnitIDToSpawn, OwnerInfo, SpawnerPosition, RotationY, IsCostFree,
    //                   SkinId, AmmoPercent, OptionIds, Groups }
    //   SpawnService.SpawnUnit(sd, spawnService._unitLoadScope)  (INSTANCE method in 1.5.1; static in 1.2.0)
    //   SpawnService.InitialCommandFromSpawn(target, ...)       order to the target once the unit exists
    // Completion is detected by three independent paths: the UnitBuilder.InitUnitData postfix matched by
    // the Units object pointer, the completion/fault of the SpawnUnit task, and the mission group.
    // The old event-bus request is kept only as a fallback, and now reports task faults too.
    internal sealed class AirReinforcements
    {
        const string Tag = "[LocalSkirmish][AIR]";
        const float Interval = 180f;
        const float RequestTimeout = 90f;   // real seconds; aircraft models are loaded asynchronously

        readonly Dictionary<int, float> nextCheck = new Dictionary<int, float>();
        readonly Dictionary<(int, UnitCategoryType), Entity> deployed = new Dictionary<(int, UnitCategoryType), Entity>();
        readonly Dictionary<int, UnitCategoryType> lastType = new Dictionary<int, UnitCategoryType>();
        readonly Dictionary<(int, UnitCategoryType), float> nativeAir = new Dictionary<(int, UnitCategoryType), float>();
        readonly Dictionary<int, List<DeckSlotModel>> slotsByUid = new Dictionary<int, List<DeckSlotModel>>();
        readonly System.Random random = new System.Random();
        readonly Dictionary<int, AirRequest> pending = new Dictionary<int, AirRequest>();

        // Entities reported by hooks; drained on the main thread in Update().
        readonly ConcurrentQueue<(string group, Entity entity)> spawnedQueue = new ConcurrentQueue<(string, Entity)>();
        static readonly ConcurrentQueue<(IntPtr units, Entity entity)> builtQueue = new ConcurrentQueue<(IntPtr, Entity)>();
        static readonly ConcurrentDictionary<IntPtr, int> expectedUnits = new ConcurrentDictionary<IntPtr, int>();
        internal static int BuildsSeen;
        internal static object CapturedService;   // SpawnService.Initialize postfix (fallback lookup)

        GameController game;
        EntitiesHelper helper;
        AirPipeline pipeline;
        bool armed;
        int generation;
        int requestNumber;
        int spawnEvents, describedEvents;
        float nextPoll;
        bool hooksInstalled, apiDumped, pipelineReported;
        int frames;
        // statistics, logged by Reset()
        int statRequested, statNative, statLegacy, statSpawned, statFaulted, statTimeout;

        sealed class AirRequest
        {
            public int Id, Uid, UnitId;
            public string Group, Team;
            public Vector3 Target;
            public UnitCategoryType Category;
            public float Expires;
            public bool Native, TriedLegacy;
            public object Awaiter;          // boxed UniTask.Awaiter of the spawn task
            public bool AwaiterDone, Faulted;
            public IntPtr UnitsPtr;
            public bool HaveBuilt;
            public Entity Built;
            public float BuiltAt;
            public bool GroupMissLogged, SilentHookLogged;
            public DeckSlotModel Slot;
            public Vector3 SpawnPos;
        }

        // The controller may not exist yet when the deck load begins, so it is picked up lazily while armed.
        GameController Game
        {
            get
            {
                if (game == null && armed && GameController.IsInstanceAlive) game = GameController.Instance;
                return game;
            }
        }

        public void Bind(GameController controller) { armed = true; game = controller; helper = null; pipeline = null; pipelineReported = false; }

        public void Reset()
        {
            if (statRequested > 0)
                MelonLogger.Msg($"{Tag} battle summary: {statRequested} requests ({statNative} native, {statLegacy} legacy), "
                    + $"{statSpawned} commanded, {statFaulted} faulted, {statTimeout} timed out; "
                    + $"{BuildsSeen} unit builds seen by the InitUnitData hook.");
            generation++;
            armed = false;
            game = null;
            helper = null;
            pipeline = null;
            pipelineReported = false;
            nextCheck.Clear();
            deployed.Clear();
            pending.Clear();
            slotsByUid.Clear();
            nextPoll = 0;
            lastType.Clear();
            nativeAir.Clear();
            while (spawnedQueue.TryDequeue(out _)) { }
            while (builtQueue.TryDequeue(out _)) { }
            expectedUnits.Clear();
            spawnEvents = 0;
            describedEvents = 0;
            BuildsSeen = 0;
            statRequested = statNative = statLegacy = statSpawned = statFaulted = statTimeout = 0;
        }

        // ------------------------------------------------------------------------------------------
        // Wave observation (called from the NodeSpawnMultiUnits prefix, once per scripted AI wave)
        // ------------------------------------------------------------------------------------------

        public void ObserveWave(int uid, List<DeckSlotModel> slots, List<UnitModData> wave)
        {
            var g = Game;
            if (g == null) return;
            try
            {
                float now = g.GameTime;
                slotsByUid[uid] = slots;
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
                var slot = Pick(uid, slots, category, now, false) ?? Pick(uid, slots, other, now, false);
                if (slot != null) Dispatch(g, uid, slot);
            }
            catch (Exception e) { MelonLogger.Warning($"{Tag} Air reinforcement for UID {uid}: {e.Message}"); }
        }

        DeckSlotModel Pick(int uid, List<DeckSlotModel> slots, UnitCategoryType category, float now, bool force)
        {
            if (!force)
            {
                if (nativeAir.TryGetValue((uid, category), out var due) && now < due) return null;
                if (deployed.TryGetValue((uid, category), out var active) && active.IsAlive) return null;
            }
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

        // ------------------------------------------------------------------------------------------
        // Dispatch: choose target + spawner, then spawn natively (fallback: the old event-bus request)
        // ------------------------------------------------------------------------------------------

        void Dispatch(GameController g, int uid, DeckSlotModel slot)
        {
            if (pending.ContainsKey(uid)) return;
            var owner = g.GameSession.GetPlayer(uid);
            if (owner == null) { MelonLogger.Warning($"{Tag} UID {uid}: no player object."); return; }
            var zones = UnityEngine.Object.FindObjectsOfType<ObjectiveZoneScript>();
            var targets = new List<Vector3>();
            foreach (var zone in zones)
                if (zone.isActiveAndEnabled && (zone.CapturedBy == null || zone.CapturedBy.TeamSide != owner.TeamSide))
                    targets.Add(zone.transform.position);
            if (targets.Count == 0)
            {
                MelonLogger.Warning($"{Tag} UID {uid}: no capturable/enemy zone to send aircraft to.");
                return;
            }
            Vector3 target = targets[random.Next(targets.Count)];
            if (!g.SpawnUtils.TryGetNearestSpawner(ref target, slot.GetUnitData().Type, owner.TeamUid, out var entry))
            {
                MelonLogger.Warning($"{Tag} UID {uid}: no air spawner for team {owner.TeamUid} (unit {slot.UnitID}).");
                return;
            }
            Vector3 spawnPos = entry.Position;

            var req = new AirRequest
            {
                Id = ++requestNumber,
                Uid = uid,
                UnitId = slot.UnitID,
                Category = slot.Category,
                Target = target,
                SpawnPos = spawnPos,
                Slot = slot,
                Team = owner.TeamSide.ToString(),
                Group = $"LocalSkirmishAir_{generation}_{requestNumber}",
                Expires = UnityEngine.Time.realtimeSinceStartup + RequestTimeout
            };
            statRequested++;

            string why = null;
            bool started = false;
            try { started = StartNative(g, req, owner, out why); }
            catch (Exception e) { why = AirReflect.Unwrap(e).Message; }

            if (started)
            {
                statNative++;
            }
            else
            {
                MelonLogger.Warning($"{Tag} native spawn pipeline unavailable for UID {uid}: {why} -> falling back to the event-bus request.");
                req.Native = false;
                if (!StartLegacy(g, req)) return;
                statLegacy++;
            }
            pending[uid] = req;
            lastType[uid] = slot.Category;
        }

        // ---- native: SpawnData -> SpawnService.SpawnUnit ----

        bool StartNative(GameController g, AirRequest req, object owner, out string why)
        {
            var p = pipeline ?? (pipeline = AirPipeline.Build(g));
            if (!pipelineReported) { pipelineReported = true; MelonLogger.Msg($"{Tag} pipeline: {p.Report()}"); }
            if (!p.Ready) { why = "not ready (" + string.Join("; ", p.Problems) + ")"; return false; }

            var slot = req.Slot;
            var ids = new List<int>();
            if (slot.ModList != null)
                foreach (var mod in slot.ModList)
                    if (mod != null) ids.Add(Convert.ToInt32((object)mod.OptionID));

            object units = p.CreateUnits(slot.UnitID, ids, out why);
            if (units == null) return false;

            var sd = new SpawnData();
            var missing = new List<string>();
            void Put(string name, object value, bool required)
            {
                if (!AirReflect.Set(sd, name, value)) missing.Add(required ? name + "(REQUIRED)" : name);
            }
            float yaw = 0f;
            var d = req.Target - req.SpawnPos;
            if (d.x * d.x + d.z * d.z > 1f) yaw = UnityEngine.Mathf.Atan2(d.x, d.z) * UnityEngine.Mathf.Rad2Deg;

            Put("UnitToSpawn", units, true);
            Put("UnitIDToSpawn", slot.UnitID, false);
            Put("OwnerInfo", owner, true);
            Put("SpawnerPosition", req.SpawnPos, true);
            Put("RotationY", yaw, false);
            Put("IsCostFree", true, false);
            Put("SkinId", slot.UnitSkinId, false);
            Put("AmmoPercent", 100, false);
            Put("Groups", req.Group, false);
            var optType = AirReflect.MemberType(typeof(SpawnData), "OptionIds");
            if (optType != null) Put("OptionIds", AirReflect.MakeIdCollection(optType, ids), false);
            else missing.Add("OptionIds");
            if (missing.Exists(m => m.EndsWith("(REQUIRED)", StringComparison.Ordinal)))
            {
                why = "SpawnData members missing: " + string.Join(", ", missing)
                    + " (run the API dump: UserData\\ba-air-api.txt)";
                return false;
            }

            req.UnitsPtr = ((Il2CppObjectBase)units).Pointer;
            expectedUnits[req.UnitsPtr] = req.Id;
            req.Native = true;
            object task;
            try { task = p.SpawnUnit.Invoke(p.Service, new object[] { sd, p.Scope }); }
            catch (Exception e)
            {
                expectedUnits.TryRemove(req.UnitsPtr, out _);
                why = "SpawnUnit threw: " + AirReflect.Unwrap(e).Message;
                return false;
            }
            req.Awaiter = GetAwaiter(task);

            MelonLogger.Msg($"{Tag} NATIVE spawn #{req.Id}: UID {req.Uid} ({req.Team}), {req.Category}, unit {slot.UnitID}, "
                + $"skin {slot.UnitSkinId}, options [{string.Join(",", ids)}], from {Fmt(req.SpawnPos)} yaw {yaw:F0} -> target {Fmt(req.Target)}, "
                + $"group {req.Group}, awaiter={(req.Awaiter == null ? "none" : "ok")}"
                + (missing.Count > 0 ? ", unset SpawnData members: " + string.Join(",", missing) : "") + ".");
            why = null;
            return true;
        }

        // ---- legacy: the v2.9.0 event-bus request (kept as a fallback, now observable) ----

        bool StartLegacy(GameController g, AirRequest req)
        {
            var spawn = g.GetEcsEventBus?.Gameplay?.SpawnMultiUnits;
            if (spawn == null)
            {
                MelonLogger.Warning($"{Tag} AI air support unavailable: EcsEventBus.Gameplay.SpawnMultiUnits is not set.");
                return false;
            }
            var slot = req.Slot;
            var unit = Core.MakeSpawnUnit(slot.UnitID, slot.Category, slot.UnitSkinId, slot.ModList);
            var units = new Il2CppSystem.Collections.Generic.List<UnitModData>();
            units.Add(unit);
            var request = new SpawnMultipleUnitsData
            {
                UnitsToSpawn = units,
                OwnerPlayerUID = req.Uid, TargetPos = req.SpawnPos, IsPartOfDeck = false,
                UnitGroup = req.Group, CargoUnitGroup = ""
            };
            req.Native = false;
            object result = null;
            string handlers = AirPipeline.DescribeDelegate(spawn);
            try
            {
                // Invoked by reflection so the returned UniTask (if any) can be observed instead of discarded.
                var invoke = spawn.GetType().GetMethod("Invoke");
                result = invoke.Invoke(spawn, new object[] { request });
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"{Tag} legacy SpawnMultiUnits threw: {AirReflect.Unwrap(e).Message}");
                return false;
            }
            req.Awaiter = GetAwaiter(result);
            MelonLogger.Msg($"{Tag} LEGACY request #{req.Id}: UID {req.Uid} ({req.Team}), {slot.Category}, unit {slot.UnitID} "
                + $"(group {req.Group}); SpawnMultiUnits delegate: {handlers}.");
            return true;
        }

        static object GetAwaiter(object task)
        {
            if (task == null) return null;
            try { return task.GetType().GetMethod("GetAwaiter", AirReflect.All)?.Invoke(task, null); }
            catch { return null; }
        }

        static string Fmt(Vector3 v) => $"({v.x:F0},{v.y:F0},{v.z:F0})";

        // ------------------------------------------------------------------------------------------
        // Hooks: unit builder + SpawnService lifetime + the (unreliable) InvokeUnitSpawned event
        // ------------------------------------------------------------------------------------------

        // UnitBuilder.InitUnitData postfix: the entity built from OUR Units object.
        internal static void OnUnitBuilt(Entity entity, object[] args)
        {
            Interlocked.Increment(ref BuildsSeen);
            if (args == null || expectedUnits.IsEmpty) return;
            foreach (var a in args)
                if (a is Il2CppObjectBase b && expectedUnits.ContainsKey(b.Pointer))
                {
                    builtQueue.Enqueue((b.Pointer, entity));
                    return;
                }
        }

        void InstallHooks()
        {
            hooksInstalled = true;
            var harmony = Core.Instance?.HarmonyInstance;
            if (harmony == null) { MelonLogger.Warning($"{Tag} Harmony instance unavailable; hooks not installed."); return; }

            int patched = 0;
            var post = new HarmonyMethod(typeof(AirHooks).GetMethod(nameof(AirHooks.InitUnitDataPostfix), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public));
            foreach (string typeName in new[] { "UnitBuilder", "UnitEcsBuilder" })
                foreach (var t in AirReflect.FindTypes(typeName))
                    foreach (var m in t.GetMethods(AirReflect.All | BindingFlags.DeclaredOnly))
                    {
                        // InitUnitData in 1.2.0; in 1.5.1 the builder is UnitEcsBuilder, so any builder method that
                        // returns the new Entity and receives the Units blueprint is hooked too.
                        bool takesUnits = Array.Exists(m.GetParameters(), pr => pr.ParameterType.Name == "Units");
                        if (m.Name != "InitUnitData" && !takesUnits) continue;
                        if (m.ReturnType != typeof(Entity))
                        {
                            if (m.Name == "InitUnitData")
                                MelonLogger.Msg($"{Tag} hook skipped: {t.Name}.InitUnitData returns {m.ReturnType.Name}, not Entity.");
                            continue;
                        }
                        try { harmony.Patch(m, postfix: post); patched++; MelonLogger.Msg($"{Tag} hooked {t.FullName}.{m.Name}."); }
                        catch (Exception e) { MelonLogger.Warning($"{Tag} hook {t.Name}.InitUnitData failed: {e.Message}"); }
                    }
            if (patched == 0) MelonLogger.Warning($"{Tag} no InitUnitData hook installed; completion relies on the task result and the mission group.");

            try
            {
                var init = AccessTools.Method(typeof(SpawnService), "Initialize");
                if (init != null)
                {
                    harmony.Patch(init, postfix: new HarmonyMethod(typeof(AirHooks).GetMethod(nameof(AirHooks.ServiceInitPostfix), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)));
                    MelonLogger.Msg($"{Tag} hooked SpawnService.Initialize (instance capture).");
                }
            }
            catch (Exception e) { MelonLogger.Warning($"{Tag} hook SpawnService.Initialize failed: {e.Message}"); }
        }

        // Describes a SpawnData by reflection (its members are not known at compile time): every
        // simple property is printed, and the string ones are collected for matching.
        static string Describe(SpawnData data, List<string> strings)
        {
            if (data == null) return "(null)";
            var sb = new StringBuilder(data.GetType().Name);
            foreach (var p in data.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length > 0 || p.Name == "Pointer" || p.Name == "ObjectClass" || p.Name == "WasCollected") continue;
                var t = p.PropertyType;
                if (!(t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(Vector3))) continue;
                try
                {
                    var v = p.GetValue(data);
                    if (v is string s) strings.Add(s);
                    sb.Append(' ').Append(p.Name).Append('=').Append(v);
                }
                catch { }
            }
            return sb.ToString();
        }

        // Called from the InvokeUnitSpawned hook for every unit the game spawns (never fired in v2.9.0 logs).
        public void OnUnitSpawned(Entity entity, SpawnData data)
        {
            if (!armed) return;
            spawnEvents++;
            try
            {
                var strings = new List<string>();
                string desc = Describe(data, strings);
                if (describedEvents < 40)
                {
                    describedEvents++;
                    var g = Game;
                    MelonLogger.Msg($"{Tag} Unit spawned #{spawnEvents} (t={(g != null ? g.GameTime : -1f):F1}s): {desc}");
                }
                foreach (var kv in pending)
                    if (strings.Contains(kv.Value.Group)) { spawnedQueue.Enqueue((kv.Value.Group, entity)); break; }
            }
            catch (Exception e) { MelonLogger.Warning($"{Tag} OnUnitSpawned: " + e.Message); }
        }

        // ------------------------------------------------------------------------------------------
        // Completion: order the new unit to the target
        // ------------------------------------------------------------------------------------------

        bool Complete(AirRequest req, Entity entity, string via)
        {
            if (!entity.IsAlive) return false;
            if (!pending.TryGetValue(req.Uid, out var current) || current != req) return false;
            pending.Remove(req.Uid);
            if (req.UnitsPtr != IntPtr.Zero) expectedUnits.TryRemove(req.UnitsPtr, out _);
            deployed[(req.Uid, req.Category)] = entity;
            var e = entity;
            try
            {
                SpawnService.InitialCommandFromSpawn(new Il2CppSystem.Nullable<Vector3>(req.Target),
                    new Il2CppSystem.Nullable<Quaternion>(), ref e);
            }
            catch (Exception ex) { MelonLogger.Warning($"{Tag} InitialCommandFromSpawn failed for #{req.Id}: {ex.Message}"); }
            statSpawned++;
            MelonLogger.Msg($"{Tag} AI air unit spawned ({via}): #{req.Id} UID {req.Uid} ({req.Team}), {req.Category}, unit {req.UnitId}, "
                + $"ordered to {Fmt(req.Target)}.");
            return true;
        }

        // ------------------------------------------------------------------------------------------
        // Per-frame work
        // ------------------------------------------------------------------------------------------

        public void Update()
        {
            frames++;
            if (!hooksInstalled && frames > 5) { try { InstallHooks(); } catch (Exception e) { MelonLogger.Warning($"{Tag} hooks: {e.Message}"); } }
            if (!apiDumped && frames > 900)
            {
                apiDumped = true;
                try { AirDiagnostics.DumpApi(System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "ba-air-api.txt")); }
                catch (Exception e) { MelonLogger.Warning($"{Tag} API dump failed: {e.Message}"); }
            }
            Hotkeys();

            var g = Game;
            if (g == null) return;

            while (builtQueue.TryDequeue(out var built))
            {
                foreach (var r in pending.Values)
                    if (r.UnitsPtr == built.units)
                    {
                        r.HaveBuilt = true; r.Built = built.entity; r.BuiltAt = UnityEngine.Time.realtimeSinceStartup;
                        MelonLogger.Msg($"{Tag} #{r.Id}: UnitBuilder.InitUnitData built our unit (UID {r.Uid}, unit {r.UnitId}).");
                        break;
                    }
            }
            while (spawnedQueue.TryDequeue(out var spawned))
            {
                try
                {
                    foreach (var r in new List<AirRequest>(pending.Values))
                        if (r.Group == spawned.group) { Complete(r, spawned.entity, "spawn event"); break; }
                }
                catch (Exception e) { MelonLogger.Warning($"{Tag} Air spawn handling: " + e.Message); }
            }

            if (pending.Count == 0 || UnityEngine.Time.realtimeSinceStartup < nextPoll) return;
            nextPoll = UnityEngine.Time.realtimeSinceStartup + 0.5f;
            if (helper == null) helper = GameServices.Get<EntitiesHelper>();
            float now = UnityEngine.Time.realtimeSinceStartup;

            foreach (var req in new List<AirRequest>(pending.Values))
            {
                try { Poll(req, now); }
                catch (Exception e)
                {
                    pending.Remove(req.Uid);
                    MelonLogger.Warning($"{Tag} Air support order #{req.Id} for UID {req.Uid}: {e.Message}");
                }
            }
        }

        void Poll(AirRequest req, float now)
        {
            // 1. the spawn task
            if (req.Awaiter != null && !req.AwaiterDone)
            {
                try
                {
                    var t = req.Awaiter.GetType();
                    bool done = (bool)t.GetProperty("IsCompleted", AirReflect.All).GetValue(req.Awaiter);
                    if (done)
                    {
                        req.AwaiterDone = true;
                        try { t.GetMethod("GetResult", AirReflect.All).Invoke(req.Awaiter, null); }
                        catch (Exception e)
                        {
                            req.Faulted = true;
                            MelonLogger.Warning($"{Tag} #{req.Id} ({(req.Native ? "native" : "legacy")}) spawn task FAULTED: {AirReflect.Unwrap(e).Message}");
                        }
                    }
                }
                catch (Exception e)
                {
                    req.Awaiter = null;   // not observable on this build
                    MelonLogger.Msg($"{Tag} #{req.Id}: spawn task not observable ({AirReflect.Unwrap(e).Message}).");
                }
            }

            if (req.Faulted)
            {
                pending.Remove(req.Uid);
                if (req.UnitsPtr != IntPtr.Zero) expectedUnits.TryRemove(req.UnitsPtr, out _);
                statFaulted++;
                // A faulted native spawn created nothing, so the older request path may still be tried once.
                var g = Game;
                if (req.Native && !req.TriedLegacy && g != null)
                {
                    req.TriedLegacy = true;
                    req.Native = false;
                    req.Awaiter = null; req.AwaiterDone = false; req.Faulted = false; req.HaveBuilt = false;
                    req.Expires = now + RequestTimeout;
                    MelonLogger.Warning($"{Tag} #{req.Id}: retrying once through the event-bus request.");
                    if (StartLegacy(g, req)) { statLegacy++; pending[req.Uid] = req; }
                }
                return;
            }

            // 2. the entity
            if (req.Native && req.HaveBuilt && (req.AwaiterDone || req.Awaiter == null || now - req.BuiltAt > 8f))
            {
                if (Complete(req, req.Built, "InitUnitData hook")) return;
                if (req.AwaiterDone && now - req.BuiltAt > 2f && !req.GroupMissLogged)
                {
                    req.GroupMissLogged = true;
                    MelonLogger.Warning($"{Tag} #{req.Id}: the unit was built but is not alive after the task finished. "
                        + "The game destroys units whose blueprint is incomplete; see GameLogs\\Gamelog__*.log for the error.");
                }
            }
            else if (req.Native && req.AwaiterDone && !req.HaveBuilt && !req.SilentHookLogged)
            {
                req.SilentHookLogged = true;
                MelonLogger.Msg($"{Tag} #{req.Id}: spawn task completed without the builder hook firing; looking the unit up by group {req.Group}.");
            }
            if (helper != null && (!req.Native || req.AwaiterDone || req.Awaiter == null))
            {
                // group lookup: works for both paths (SpawnData.Groups / UnitGroup)
                Action<Entity> found = entity => Complete(req, entity, "group lookup");
                helper.ForGroupSafe(req.Group, true, found);
                if (!pending.TryGetValue(req.Uid, out var still) || still != req) return;
            }

            // 3. timeout
            if (now >= req.Expires && pending.Remove(req.Uid))
            {
                if (req.UnitsPtr != IntPtr.Zero) expectedUnits.TryRemove(req.UnitsPtr, out _);
                statTimeout++;
                MelonLogger.Warning($"{Tag} No spawned air unit confirmed for #{req.Id} (UID {req.Uid}, unit {req.UnitId}, {(req.Native ? "native" : "legacy")}): "
                    + $"task={(req.Awaiter == null ? "unobservable" : req.AwaiterDone ? "completed" : "pending")}, "
                    + $"builderHook={(req.HaveBuilt ? "built" : "silent")}, builds seen={BuildsSeen}, spawn events={spawnEvents}"
                    + (helper == null ? ", EntitiesHelper could not be resolved." : "."));
            }
        }

        // ------------------------------------------------------------------------------------------
        // Diagnostics (hold Ctrl): F8 = pipeline probe, F9 = send aircraft for every known AI right now
        // ------------------------------------------------------------------------------------------

        void Hotkeys()
        {
            try
            {
                if (!(UnityEngine.Input.GetKey(UnityEngine.KeyCode.LeftControl) || UnityEngine.Input.GetKey(UnityEngine.KeyCode.RightControl))) return;
                if (UnityEngine.Input.GetKeyDown(UnityEngine.KeyCode.F8)) Probe();
                else if (UnityEngine.Input.GetKeyDown(UnityEngine.KeyCode.F9)) ForceAll();
            }
            catch { /* legacy input unavailable */ }
        }

        void Probe()
        {
            var g = Game ?? (GameController.IsInstanceAlive ? GameController.Instance : null);
            if (g == null) { MelonLogger.Msg($"{Tag} probe: not in a battle."); return; }
            var p = AirPipeline.Build(g);
            MelonLogger.Msg($"{Tag} probe: {p.Report()}");
            MelonLogger.Msg($"{Tag} probe: SpawnMultiUnits delegate: {AirPipeline.DescribeDelegate(g.GetEcsEventBus?.Gameplay?.SpawnMultiUnits)}; "
                + $"builds seen={BuildsSeen}; pending={pending.Count}; known AI decks={slotsByUid.Count}; hooks={(hooksInstalled ? "installed" : "pending")}.");
        }

        void ForceAll()
        {
            var g = Game;
            if (g == null) { MelonLogger.Msg($"{Tag} force: not in a battle with AI decks."); return; }
            if (slotsByUid.Count == 0) { MelonLogger.Msg($"{Tag} force: no AI wave seen yet (decks are learned from the first scripted wave)."); return; }
            MelonLogger.Msg($"{Tag} force: dispatching aircraft for {slotsByUid.Count} AI player(s).");
            foreach (var kv in new List<KeyValuePair<int, List<DeckSlotModel>>>(slotsByUid))
            {
                var slot = Pick(kv.Key, kv.Value, UnitCategoryType.Aircrafts, g.GameTime, true)
                           ?? Pick(kv.Key, kv.Value, UnitCategoryType.Helicopters, g.GameTime, true);
                if (slot == null) { MelonLogger.Msg($"{Tag} force: UID {kv.Key} has no aircraft or helicopter card."); continue; }
                try { Dispatch(g, kv.Key, slot); }
                catch (Exception e) { MelonLogger.Warning($"{Tag} force UID {kv.Key}: {e.Message}"); }
            }
        }

        // ------------------------------------------------------------------------------------------
        // Pipeline resolution (everything unverified for 1.5.1 is found by name and reported)
        // ------------------------------------------------------------------------------------------

        sealed class AirPipeline
        {
            public object Service, Scope, Db, GetNewUnitTarget, ModsTarget;
            public MethodInfo SpawnUnit, GetNewUnit, ApplyMods;
            public readonly List<string> Notes = new List<string>();
            public readonly List<string> Problems = new List<string>();

            public bool Ready => Scope != null && SpawnUnit != null && GetNewUnit != null && (SpawnUnit.IsStatic || Service != null);

            public string Report()
            {
                var sb = new StringBuilder(Ready ? "READY" : "NOT READY");
                sb.Append(" | service=").Append(Service == null ? "missing" : "ok")
                  .Append(" scope=").Append(Scope == null ? "missing" : "ok")
                  .Append(" SpawnUnit=").Append(SpawnUnit == null ? "missing" : "ok")
                  .Append(" GetNewUnit=").Append(GetNewUnit == null ? "missing" : "ok")
                  .Append(" ApplyMods=").Append(ApplyMods == null ? "missing(units are used without loadout)" : "ok");
                if (Notes.Count > 0) sb.Append(" | ").Append(string.Join("; ", Notes));
                if (Problems.Count > 0) sb.Append(" | PROBLEMS: ").Append(string.Join("; ", Problems));
                var names = new List<string>();
                foreach (var pr in typeof(SpawnData).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (pr.Name == "Pointer" || pr.Name == "ObjectClass" || pr.Name == "WasCollected") continue;
                    names.Add(pr.Name);
                }
                sb.Append(" | SpawnData members: ").Append(string.Join(",", names));
                return sb.ToString();
            }

            public static AirPipeline Build(GameController g)
            {
                var p = new AirPipeline();
                try
                {
                    // 1. SpawnService instance (an INSTANCE service in 1.5.1)
                    object svc = null;
                    try { svc = GameServices.Get<SpawnService>(); if (svc != null) p.Notes.Add("service from container"); } catch { }
                    if (svc == null && CapturedService != null && !(AirReflect.Get(CapturedService, "_disposed") is bool dead && dead))
                    { svc = CapturedService; p.Notes.Add("service from Initialize hook"); }
                    if (svc == null) svc = Scan(g, typeof(SpawnService), p);
                    p.Service = svc;
                    if (svc == null) p.Problems.Add("no SpawnService instance");

                    // 2. unit load scope: the service's own
                    object scope = AirReflect.Get(svc, "_unitLoadScope");
                    if (scope == null) scope = AirReflect.Get(g, "UnitLoadScope") ?? AirReflect.Get(g, "_unitLoadScope");
                    p.Scope = scope;
                    if (scope == null) p.Problems.Add("no IUnitLoadScope");

                    // 3. SpawnUnit(SpawnData, IUnitLoadScope)
                    p.SpawnUnit = AirReflect.FindMethod(typeof(SpawnService), "SpawnUnit", 2);
                    if (p.SpawnUnit == null) p.Problems.Add("SpawnService.SpawnUnit not found");
                    else if (p.SpawnUnit.IsStatic) p.Notes.Add("SpawnUnit is static");

                    // 4. blueprint factory: DataBaseService.UnitsLoader.GetNewUnit (1.2.0 layout) or a direct method
                    object db = ResolveService("DataBaseService") ?? AirReflect.GetStatic(AirReflect.FindType("DataBaseService"), "_instance");
                    p.Db = db;
                    if (db == null) p.Problems.Add("no DataBaseService");
                    else
                    {
                        var m = AirReflect.FindMethod(db.GetType(), "GetNewUnit", 1, false);
                        if (m != null) { p.GetNewUnit = m; p.GetNewUnitTarget = db; p.Notes.Add("GetNewUnit on DataBaseService"); }
                        else
                        {
                            object loader = AirReflect.Get(db, "UnitsLoader");
                            if (loader != null)
                            {
                                m = AirReflect.FindMethod(loader.GetType(), "GetNewUnit", 1, false);
                                if (m != null) { p.GetNewUnit = m; p.GetNewUnitTarget = loader; p.Notes.Add("GetNewUnit on UnitsLoader"); }
                            }
                            if (p.GetNewUnit == null)
                            {
                                foreach (var pr in db.GetType().GetProperties(AirReflect.All))
                                {
                                    if (pr.GetIndexParameters().Length > 0) continue;
                                    object val = null; try { val = pr.GetValue(db); } catch { }
                                    if (val == null) continue;
                                    m = AirReflect.FindMethod(val.GetType(), "GetNewUnit", 1, false);
                                    if (m != null) { p.GetNewUnit = m; p.GetNewUnitTarget = val; p.Notes.Add("GetNewUnit on DataBaseService." + pr.Name); break; }
                                }
                            }
                            if (p.GetNewUnit == null) p.Problems.Add("GetNewUnit not found on DataBaseService or any of its members");
                        }
                    }

                    // 5. loadout application
                    var mods = AirReflect.FindType("UnitsInfoService");
                    p.ApplyMods = AirReflect.FindMethod(mods, "ApplyMods", 2);
                    if (p.ApplyMods == null) p.Notes.Add("UnitsInfoService.ApplyMods not found");
                    else if (!p.ApplyMods.IsStatic)
                    {
                        p.ModsTarget = ResolveService("UnitsInfoService");
                        if (p.ModsTarget == null) { p.Problems.Add("ApplyMods is an instance method and the service is not registered"); p.ApplyMods = null; }
                    }
                }
                catch (Exception e) { p.Problems.Add("resolution error: " + AirReflect.Unwrap(e).Message); }
                return p;
            }

            static object ResolveService(string simpleName)
            {
                var t = AirReflect.FindType(simpleName);
                if (t == null) return null;
                try
                {
                    var m = typeof(GameServices).GetMethod(nameof(GameServices.Get)).MakeGenericMethod(t);
                    return m.Invoke(null, null);
                }
                catch { return null; }
            }

            // Last-resort search: any member of the controller (or of the objects it exposes) of the wanted type.
            static object Scan(GameController g, Type wanted, AirPipeline p)
            {
                try
                {
                    foreach (var pr in g.GetType().GetProperties(AirReflect.All))
                    {
                        if (pr.GetIndexParameters().Length > 0) continue;
                        if (!wanted.IsAssignableFrom(pr.PropertyType)) continue;
                        var v = pr.GetValue(g);
                        if (v != null) { p.Notes.Add("service from GameController." + pr.Name); return v; }
                    }
                }
                catch { }
                return null;
            }

            // A fresh Units blueprint with the card's loadout applied.
            public object CreateUnits(int unitId, List<int> optionIds, out string why)
            {
                why = null;
                object units;
                try
                {
                    var ps = GetNewUnit.GetParameters();
                    var args = new object[ps.Length];
                    bool idSet = false;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        if (!idSet && ps[i].ParameterType == typeof(int)) { args[i] = unitId; idSet = true; }
                        else args[i] = AirReflect.Default(ps[i].ParameterType);
                    }
                    units = GetNewUnit.Invoke(GetNewUnitTarget, args);
                }
                catch (Exception e) { why = "GetNewUnit threw: " + AirReflect.Unwrap(e).Message; return null; }
                if (units == null) { why = $"GetNewUnit returned null for unit {unitId}"; return null; }

                if (ApplyMods != null)
                {
                    try
                    {
                        var ps = ApplyMods.GetParameters();
                        var args = new object[ps.Length];
                        bool unitsSet = false, optsSet = false;
                        for (int i = 0; i < ps.Length; i++)
                        {
                            var pt = ps[i].ParameterType;
                            if (!unitsSet && pt.IsInstanceOfType(units) && !AirReflect.LooksLikeIntCollection(pt)) { args[i] = units; unitsSet = true; }
                            else if (!optsSet && AirReflect.LooksLikeIntCollection(pt)) { args[i] = AirReflect.MakeIdCollection(pt, optionIds); optsSet = true; }
                            else args[i] = AirReflect.Default(pt);
                        }
                        if (!unitsSet || !optsSet) { why = "ApplyMods signature not understood: " + AirReflect.Sig(ApplyMods); return null; }
                        ApplyMods.Invoke(ModsTarget, args);
                    }
                    catch (Exception e) { why = "ApplyMods threw: " + AirReflect.Unwrap(e).Message; return null; }
                }
                // ApplyMods fills these; a null here is an asset address the game cannot load, after which
                // it destroys the unit while the spawn task still completes "successfully".
                Fill(units, "CurrentAudioPreset", "AudioPreset");
                Fill(units, "CurrentThumbnail", "ThumbnailFileName");
                Fill(units, "CurrentPortrait", "PortraitFileName");
                return units;
            }

            static void Fill(object units, string current, string baseName)
            {
                try
                {
                    if (AirReflect.Get(units, current) != null) return;
                    var b = AirReflect.Get(units, baseName);
                    if (b != null) AirReflect.Set(units, current, b);
                }
                catch { }
            }

            public static string DescribeDelegate(object d)
            {
                if (d == null) return "null";
                var sb = new StringBuilder(d.GetType().Name);
                try
                {
                    var m = d.GetType().GetMethod("GetInvocationList", AirReflect.All);
                    int n = 0;
                    if (m != null && m.Invoke(d, null) is System.Collections.IEnumerable list) foreach (var _ in list) n++;
                    sb.Append(" handlers=").Append(m == null ? "?" : n.ToString());
                }
                catch (Exception e) { sb.Append(" handlers=? (").Append(AirReflect.Unwrap(e).GetType().Name).Append(')'); }
                return sb.ToString();
            }
        }
    }

    // Hook bodies. Kept in a separate static class so Harmony can resolve them by name.
    static class AirHooks
    {
        // UnitBuilder.InitUnitData: Entity InitUnitData(..., Units unitData, ...). The Units argument is
        // identified by pointer inside OnUnitBuilt, so the exact parameter list does not matter.
        public static void InitUnitDataPostfix(Entity __result, object[] __args)
        {
            try { AirReinforcements.OnUnitBuilt(__result, __args); } catch { }
        }

        public static void ServiceInitPostfix(object __instance)
        {
            try { AirReinforcements.CapturedService = __instance; } catch { }
        }
    }

    // Hook on the game's "unit spawned" event. Entity is declared by value although the game passes it by ref.
    // (v2.9.0 never saw this event fire; it is kept as one more completion path and for the log.)
    [HarmonyPatch(typeof(SpawnService), "InvokeUnitSpawned")]
    static class AirSpawnedPatch
    {
        static void Postfix(Entity newUnit, SpawnData spawnData)
        { Core.Instance?.Air.OnUnitSpawned(newUnit, spawnData); }
    }
}
