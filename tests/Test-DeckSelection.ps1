param([string]$ExportHarness)
# Runs the production selection methods with managed stand-ins for game objects.
# This checks selection, lifecycle, and scripted spawn conversion without starting Unity/IL2CPP.
$ErrorActionPreference = 'Stop'
$source = Get-Content (Join-Path $PSScriptRoot '../src/LocalSkirmish.cs') -Raw

function Get-MethodSource([string]$signature) {
    $start = $source.IndexOf($signature, [StringComparison]::Ordinal)
    if ($start -lt 0) { throw "Missing production method: $signature" }
    $open = $source.IndexOf('{', $start)
    $depth = 0
    for ($i = $open; $i -lt $source.Length; $i++) {
        if ($source[$i] -eq '{') { $depth++ }
        if ($source[$i] -eq '}') { $depth-- }
        if ($depth -eq 0) { return $source.Substring($start, $i - $start + 1) }
    }
    throw "Unclosed production method: $signature"
}

$methods = @(
    'static ScenarioType TypeOf('
    'void RefreshDecks('
    'bool IsSkirmishMap('
    'string AiDeckText('
    'void RefreshAiSlots('
    'void ClearBattleAiDecks('
    'void PrepareDecks('
    'bool MatchesBattleScenario('
    'static bool SameScenario('
    'internal void ApplyMapOptions('
    'internal void StopDeckOverrides('
    'internal void BeginDeckLoad('
    'internal void OverrideDeckAssignment('
    'internal void OverrideAiSpawn('
    'static void ReplaceSpawnUnit('
    'static DeckSlotModel PickSpawnSlot('
    'internal static UnitModData MakeSpawnUnit('
    'void CycleAiDeck('
    'void CycleAiPlayer('
    'string TeamSizeText('
    'void CycleTeamSize('
    'void ToggleAiSlot('
) | ForEach-Object { Get-MethodSource $_ }

$prefix = @'
using System;
using System.Collections.Generic;
namespace Il2CppSystem.Collections.Generic { class List<T> : System.Collections.Generic.List<T> {} }
namespace DeckSelectionRegression {
enum ScenarioType { Singleplayer, MultiplayerPVE, MultiplayerPVP, Skirmish }
interface IDeckDataModel { string Name { get; } Dictionary<UnitCategoryType, DeckSlotModel[]> GetSlots { get; } }
class Deck : IDeckDataModel {
    public string Name { get; set; }
    public bool Fail;
    public Dictionary<UnitCategoryType, DeckSlotModel[]> Slots = new Dictionary<UnitCategoryType, DeckSlotModel[]>();
    public Dictionary<UnitCategoryType, DeckSlotModel[]> GetSlots { get { if (Fail) throw new Exception("Unreadable deck"); return Slots; } }
}
enum UnitCategoryType { Recon, Infantry, Vehicles, Support, Logistic, Helicopters, Aircrafts }
class UnitData { public int Type, Role; public UnitCategoryType CategoryType; }
class DeckModData { public int ModID, OptionID; }
struct ModDataItem { public int ModID, OptionID; public ModDataItem(int m, int o) { ModID=m; OptionID=o; } }
class DeckSlotModel {
    public int UnitID, UnitSkinId, Count=1, TransportID, TransportSkinId, TransportCount=1;
    public UnitCategoryType Category;
    public bool IsValid { get { return UnitID>0; } }
    public bool IsValidTransport { get { return TransportID>0; } }
    public Il2CppSystem.Collections.Generic.List<DeckModData> ModList, TransportModList;
    public UnitData Data = new UnitData(), TransportData = new UnitData();
    public UnitData GetUnitData() { return Data; }
    public UnitData GetTransportUnitData() { return TransportData; }
}
class CargoData { public Il2CppSystem.Collections.Generic.List<UnitModData> Slots; }
class UnitModData {
    public int UnitID, SkinId;
    public UnitCategoryType Category;
    public Il2CppSystem.Collections.Generic.List<ModDataItem> Items;
    public CargoData Cargo;
}
class Il2CppReferenceArray<T> : List<T> {
    public Il2CppReferenceArray(T[] values) : base(values) {}
    public Il2CppReferenceArray(int count) { for(int i=0;i<count;i++) Add(default(T)); }
    public int Length { get { return Count; } }
}
class MultiUnits {
    public Il2CppReferenceArray<UnitModData> Units;
    public int TotalUnitsCount { get { int n=Units.Count; foreach(var u in Units) n+=u.Cargo.Slots.Count; return n; } }
}
class UnitObject { public int Count; public UnitObject(int count) { Count=count; } }
class PlayerLink { public int DataUID; }
class NodeSpawnMultiUnits {
    public PlayerLink PlayerOwner;
    public MultiUnits UnitInfo, NativeRequest;
    public UnitObject Units;
    public int ExpectedCallbacks;
    public bool Completed;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public void OnActivated() {
        Completed=false;
        if(UnitInfo.Units.Length==0) { Completed=true; return; }
        ExpectedCallbacks=UnitInfo.TotalUnitsCount;
        Units=new UnitObject(ExpectedCallbacks);
        NativeRequest=UnitInfo;
    }
    public void FinishAsync() { Completed=NativeRequest.TotalUnitsCount==ExpectedCallbacks; }
}
class DataBaseService {
    public static DataBaseService _instance = new DataBaseService();
    public Dictionary<int, UnitData> Units = new Dictionary<int, UnitData>();
    public UnitData GetUnitById(int id, bool copy) { return Units.TryGetValue(id,out var u)?u:null; }
}
class GameCompatibility {
    public static bool IsOffline = true;
    public static DeckService DeckCatalog;
    public DeckService Decks => DeckCatalog;
    public DatabaseResolver Databases = new DatabaseResolver();
}
class Meta { public ScenarioType Type; public List<Team> Teams = new List<Team>(); }
class Team { public int TeamSide; public string TeamName; public List<Slot> Slots = new List<Slot>(); }
class Slot { public bool IsBot = true; public int BotId; public string PlayerName; }
class ScenarioSource { public Meta MetaFile; public string Folder, Name; }
class ScenariosService { public static ScenarioSource ActiveScenario; }
enum MapRuntimeMode { None, Gameplay, MissionEditor }
class MapLoadRequest { public ScenarioSource Scenario; public MapRuntimeMode Mode; }
class MapRuntimeContext {
    public readonly Dictionary<int,int> Options = new Dictionary<int,int>();
    public void SetScenarioPublicOption(int key, int value) { Options[key] = value; }
}
class DatabaseResolver {
    public DataBaseService GetScenarioDataBase(ScenarioSource scenario) { return DataBaseService._instance; }
}
class ScenarioDataHandler { public ScenarioSource LoadSource; }
class DeckService {
    public List<IDeckDataModel> Available;
    public bool Fail;
    public IDeckDataModel[] GetAvailableDecksForScenario(ScenarioSource s, DataBaseService database, int slot) {
        if (Fail) throw new Exception("Simulated deck load failure");
        return Available.ToArray();
    }
}
static class PreloadSharedPlayerDeck {
    public static bool IsMissionRestart;
    public static IDeckDataModel ScenarioStartDeck, Alpha, Bravo;
}
static class SharedPlayerDeck {
    public static readonly Dictionary<int, IDeckDataModel> Assigned = new Dictionary<int, IDeckDataModel>();
    public static void SetDeck(int uid, IDeckDataModel input, out IDeckDataModel output) {
        // Simulate the native hook dispatch; the actual selection method is compiled below.
        Checks.Active.OverrideDeckAssignment(uid, ref input);
        output = new Deck { Name = input.Name }; // game creates a per-player clone
        Assigned[uid] = output;
    }
}
enum LobbySlotStatus { Occupied=10, Locked=20, OccupiedByBot=40 }
class Player { public LobbySlotStatus SlotStatus = LobbySlotStatus.OccupiedByBot; public int UID; public bool IsBot = true; public string PlayerName = "AI"; }
class GameSessionContext {
    public Player CurrentPlayer;
    public readonly Dictionary<int, Player> Players = new Dictionary<int, Player>();
    public Player GetPlayer(int uid) { return Players.TryGetValue(uid, out var p) ? p : null; }
}
class Game { public float GameTime = 0; }
class MissionLoader {
    public GameSessionContext _gameSession = new GameSessionContext();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public void LoadPlayersDeck(ScenarioDataHandler scenarioHandler) {}
}
static class MelonLogger { public static void Warning(string message) {} public static void Error(string message) {} public static void Msg(string message) {} }
'@
$prefix += Get-MethodSource 'class AiSlot'
$prefix += (Get-MethodSource 'static class AiSpawnPatch').Replace('static void Prefix(', 'public static void Prefix(').Replace('static void Postfix(', 'public static void Postfix(').Replace('Core.Instance', 'Checks.Active')
$prefix += @'
public class Checks {
    readonly List<ScenarioSource> _maps = new List<ScenarioSource>();
    readonly List<IDeckDataModel> _decks = new List<IDeckDataModel>();
    readonly List<string> _deckNames = new List<string>();
    readonly List<AiSlot> _aiSlots = new List<AiSlot>();
    readonly Dictionary<int, IDeckDataModel> _battleAiDecks = new Dictionary<int, IDeckDataModel>();
    // The fixture replaces native gameplay binding and asynchronous spawn dispatch.
    #pragma warning disable CS0414
    struct Vector3 {}
    class Entity { public bool IsAlive {get;set;} }
    static class UnitRole { public const int TransportPlane=2000, HeavyTransportHelicopter=2001; }
'@
$airSource = Get-Content (Join-Path $PSScriptRoot '../src/AirReinforcements.cs') -Raw
$airStart = $airSource.IndexOf('internal sealed class AirReinforcements')
$airEnd = $airSource.IndexOf('        void Dispatch(', $airStart)
$prefix += $airSource.Substring($airStart, $airEnd - $airStart).Replace('GameController', 'Game').Replace('ScenarioSpawnService', 'object').Replace('EntitiesHelper', 'object')
$prefix += @'
        public Game Clock = new Game();
        bool EnsureServices() { game = Clock; return true; }
        internal void Disable(Exception error) { disabled = true; }
        public readonly List<int> ids = new List<int>();
        void Dispatch(int uid, DeckSlotModel slot) { requestNumber++; ids.Add(slot.UnitID); lastType[uid] = slot.Category; }
    }
    readonly AirReinforcements Air = new AirReinforcements();
    readonly HashSet<int> _battleDisabledAi = new HashSet<int>();
    readonly Dictionary<int, int> _aiWaveCounts = new Dictionary<int, int>();
    readonly HashSet<int> _reportedWaveErrors = new HashSet<int>();
    readonly Dictionary<int,int> _pendingOptions = new Dictionary<int,int>();
    ScenarioSource _optionScenario, _loadedScenario;
    static readonly Random _rng = new Random(123);
    internal static Checks Active;
    ScenarioSource _battleScenario;
    IDeckDataModel _battlePlayerDeck;
    GameSessionContext _deckSession;
    internal bool _deckOverridesActive;
    bool _aiLoadPending, _aiRestartAllowed;
    int _mapIdx, _deckIdx, _aiSlotIdx;
    readonly GameCompatibility _services = new GameCompatibility();
    static DeckService service { get => GameCompatibility.DeckCatalog; set => GameCompatibility.DeckCatalog = value; }
    void UpdateLabels() {}
'@
$suffix = @'
    static int passed;
    static void Check(bool condition, string message) {
        if (!condition) throw new Exception(message);
        passed++;
    }
    static void CheckHuman(IDeckDataModel human) {
        Check(ReferenceEquals(PreloadSharedPlayerDeck.ScenarioStartDeck, human), "Human preload changed");
        Check(ReferenceEquals(PreloadSharedPlayerDeck.Alpha, human), "Alpha default changed");
        Check(ReferenceEquals(PreloadSharedPlayerDeck.Bravo, human), "Bravo default changed");
    }
    static UnitModData Request(int id, UnitCategoryType category) {
        return MakeSpawnUnit(id, category, 0, null);
    }
    static NodeSpawnMultiUnits Wave(int uid, params UnitModData[] units) {
        return new NodeSpawnMultiUnits { PlayerOwner = new PlayerLink { DataUID=uid }, UnitInfo=new MultiUnits { Units=new Il2CppReferenceArray<UnitModData>(units) } };
    }
    static MultiUnits Activate(NodeSpawnMultiUnits node) {
        var original=node.UnitInfo;
        MultiUnits saved;
        AiSpawnPatch.Prefix(node, out saved);
        var replacement=node.UnitInfo;
        node.OnActivated();
        AiSpawnPatch.Postfix(node,saved);
        Check(ReferenceEquals(node.UnitInfo,original), "Hook did not restore shared node input");
        if(replacement.Units.Count>0) node.FinishAsync();
        Check(node.Completed, "Changed unit count left a wave waiting for callbacks");
        return replacement;
    }
    static void SpawnChecks(Checks c, MissionLoader loader, ScenarioSource scenario, Deck human, Deck armor, Deck air) {
        var ground = new DeckSlotModel { UnitID=101, Category=UnitCategoryType.Vehicles, UnitSkinId=7,
            Data=new UnitData { Type=4, Role=11 }, ModList=new Il2CppSystem.Collections.Generic.List<DeckModData> { new DeckModData {ModID=1,OptionID=2} } };
        var infantry = new DeckSlotModel { UnitID=102, Category=UnitCategoryType.Infantry, UnitSkinId=8,
            TransportID=103, TransportSkinId=9, Data=new UnitData { Type=2, Role=30 },
            TransportData=new UnitData { Type=4, CategoryType=UnitCategoryType.Vehicles },
            ModList=new Il2CppSystem.Collections.Generic.List<DeckModData> { new DeckModData {ModID=3,OptionID=4} },
            TransportModList=new Il2CppSystem.Collections.Generic.List<DeckModData> { new DeckModData {ModID=5,OptionID=6} } };
        var other = new DeckSlotModel { UnitID=201, Category=UnitCategoryType.Vehicles };
        var own = new DeckSlotModel { UnitID=301, Category=UnitCategoryType.Vehicles };
        armor.Slots[UnitCategoryType.Vehicles]=new[] {ground};
        armor.Slots[UnitCategoryType.Infantry]=new[] {infantry};
        air.Slots[UnitCategoryType.Vehicles]=new[] {other};
        human.Slots[UnitCategoryType.Vehicles]=new[] {own};
        var stock=Request(901,UnitCategoryType.Vehicles);
        var source=Wave(3,stock);
        Check(ReferenceEquals(Activate(source),source.UnitInfo), "Inactive hook modified a wave");
        c.PrepareDecks(scenario,human); c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        var a=Activate(source);
        Check(a.Units.Count==1 && a.Units[0].UnitID==101, "Scripted wave bypassed selected AI deck");
        Check(a.Units[0].SkinId==7 && a.Units[0].Items[0].OptionID==2, "Selected skin/upgrades lost");
        Check(Activate(Wave(5,stock)).Units[0].UnitID==201, "Second AI inherited first AI roster");
        Check(Activate(Wave(10,stock)).Units[0].UnitID==301, "Same-as-player AI ignored player deck");
        var playerWave=Wave(2,stock);
        Check(ReferenceEquals(Activate(playerWave),playerWave.UnitInfo), "Human scripted unit changed");
        var unknownWave=Wave(999,stock);
        Check(ReferenceEquals(Activate(unknownWave),unknownWave.UnitInfo), "Unknown owner changed");
        loader._gameSession.Players[5].IsBot=false;
        var nonbot=Wave(5,stock);
        Check(ReferenceEquals(Activate(nonbot),nonbot.UnitInfo), "Non-bot wave changed");
        loader._gameSession.Players[5].IsBot=true;
        var loaded=Request(902,UnitCategoryType.Vehicles);
        loaded.Cargo.Slots.Add(Request(903,UnitCategoryType.Infantry));
        loaded.Cargo.Slots.Add(Request(904,UnitCategoryType.Infantry));
        var transportWave=Wave(3,loaded);
        var b=Activate(transportWave);
        Check(b.Units.Count==2 && b.TotalUnitsCount==4 && transportWave.ExpectedCallbacks==4, "Transport count mismatch");
        Check(b.Units.TrueForAll(u=>u.UnitID==103 && u.Cargo.Slots[0].UnitID==102), "Stock transport/cargo survived");
        Check(b.Units[0].SkinId==9 && b.Units[0].Items[0].OptionID==6, "Transport loadout lost");
        Check(b.Units[0].Cargo.Slots[0].SkinId==8 && b.Units[0].Cargo.Slots[0].Items[0].OptionID==4, "Passenger loadout lost");
        Check(!ReferenceEquals(b.Units[0],b.Units[1]) && !ReferenceEquals(b.Units[0].Cargo.Slots[0],b.Units[1].Cargo.Slots[0]), "Spawn copies share mutable objects");
        b.Units[0].Items.Clear(); b.Units[0].Cargo.Slots.Clear();
        Check(b.Units[1].Items.Count==1 && b.Units[1].Cargo.Slots.Count==1, "Mutation crossed spawn copies");
        Check(loaded.UnitID==902 && loaded.Cargo.Slots.Count==2 && infantry.ModList[0].OptionID==4, "Source pool or saved deck was mutated");
        infantry.TransportCount=0;
        var foot=Activate(Wave(3,loaded));
        Check(foot.Units.Count==2 && foot.Units.TrueForAll(u=>u.UnitID==102 && u.Cargo.Slots.Count==0), "Zero-count transport was spawned");
        infantry.TransportCount=1;
        var missing=Wave(3,Request(905,UnitCategoryType.Aircrafts)); missing.Units=new UnitObject(8);
        Check(Activate(missing).Units.Count==0 && missing.Units.Count==0, "Missing category fell back to stock or stale output");
        var mixed=Activate(Wave(3,stock,Request(905,UnitCategoryType.Aircrafts)));
        Check(mixed.Units.Count==1 && mixed.Units[0].UnitID==101, "Partial wave did not filter absent category");
        ground.Count=0;
        Check(Activate(Wave(3,stock)).Units.Count==0, "Zero-count card included");
        ground.Count=1;
        armor.Fail=true;
        Check(Activate(Wave(3,stock)).Units.Count==0, "Unreadable custom deck spawned stock roster");
        armor.Fail=false;
        var wrongRole=new DeckSlotModel { UnitID=104, Category=UnitCategoryType.Vehicles, Data=new UnitData {Type=4,Role=12} };
        var wrongType=new DeckSlotModel { UnitID=105, Category=UnitCategoryType.Vehicles, Data=new UnitData {Type=2,Role=11} };
        armor.Slots[UnitCategoryType.Vehicles]=new[] {wrongRole,wrongType,ground};
        DataBaseService._instance.Units[901]=new UnitData {Type=4,Role=11};
        for(int i=0;i<60;i++) Check(Activate(Wave(3,stock)).Units[0].UnitID==101, "Role/type preference or later wave enforcement failed");
        c.StopDeckOverrides();
        Check(c._aiWaveCounts.Count==0 && ReferenceEquals(Activate(source),source.UnitInfo), "Dispose retained spawn override");
        PreloadSharedPlayerDeck.IsMissionRestart=true; c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        Check(Activate(source).Units[0].UnitID==101, "Restart lost spawn roster");
        PreloadSharedPlayerDeck.IsMissionRestart=false;
        ScenariosService.ActiveScenario=new ScenarioSource { Folder="elsewhere",Name="Other",MetaFile=scenario.MetaFile };
        c.ApplyMapOptions(new MapRuntimeContext(), new MapLoadRequest { Scenario = ScenariosService.ActiveScenario });
        Check(ReferenceEquals(Activate(source),source.UnitInfo) && !c._deckOverridesActive, "Other map inherited spawn override");
        ScenariosService.ActiveScenario=scenario;
        c.ClearBattleAiDecks();
    }
    static void TeamSizeChecks(Checks c, MissionLoader loader, ScenarioSource scenario, Deck human) {
        c.RefreshAiSlots();
        Check(c.TeamSizeText()=="5v5", "Default setup must retain full teams");
        Check(c._aiSlots.FindAll(s=>s.TeamSide==0).Count==4 && c._aiSlots.FindAll(s=>s.TeamSide==1).Count==5, "Slot teams not recorded");
        c._aiSlots[0].DeckIndex=1;
        for(int size=1;size<=5;size++) {
            c.CycleTeamSize(1);
            Check(c.TeamSizeText()==size+"v"+size, "Balanced preset/wrap incorrect");
            c.PrepareDecks(scenario,human);
            Check(c._battleAiDecks.Count==size*2-1 && c._battleDisabledAi.Count==10-size*2, "Preset snapshot does not match team size");
        }
        c.CycleTeamSize(-1);
        Check(c.TeamSizeText()=="4v4", "Backward preset cycle incorrect");
        c.CycleTeamSize(-3);
        Check(c.TeamSizeText()=="1v1" && c._aiSlots[0].DeckIndex==1, "Preset reset a saved AI deck");
        c._aiSlotIdx=0; c.ToggleAiSlot();
        Check(c.TeamSizeText()=="2v1 (Custom)", "Per-slot switch did not make custom teams");
        c.ToggleAiSlot();
        Check(c.TeamSizeText()=="1v1" && c._aiSlots[0].DeckIndex==1, "Toggle did not retain disabled deck choice");
        c._aiSlotIdx=4; c.ToggleAiSlot();
        Check(c.TeamSizeText()=="1v0 (Custom)", "Last opponent did not toggle");
        bool rejected=false;
        try { c.PrepareDecks(scenario,human); } catch(InvalidOperationException) { rejected=true; }
        Check(rejected && c._battleAiDecks.Count==0 && c._battleDisabledAi.Count==0, "No-opponent battle was accepted or retained stale choices");
        c.CycleTeamSize(1);
        Check(c.TeamSizeText()=="1v1", "Custom-to-preset cycle incorrect");
        var session=loader._gameSession;
        foreach(var p in session.Players.Values) p.SlotStatus=LobbySlotStatus.OccupiedByBot;
        session.CurrentPlayer.SlotStatus=LobbySlotStatus.Occupied;
        c.PrepareDecks(scenario,human); c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        Check(c._battleAiDecks.Count==1 && c._battleAiDecks.ContainsKey(5), "1v1 must keep only first Bravo AI");
        Check(session.CurrentPlayer.SlotStatus==LobbySlotStatus.Occupied && session.Players[5].SlotStatus==LobbySlotStatus.OccupiedByBot, "Human or active enemy was locked");
        var stock=Request(901,UnitCategoryType.Vehicles);
        foreach(int id in new[] {3,10,11,12,6,13,14,15}) {
            Check(session.Players[id].SlotStatus==LobbySlotStatus.Locked, "Disabled slot was not closed");
            var wave=Wave(id,stock); wave.Units=new UnitObject(99);
            for(int i=0;i<3;i++) {
                var result=Activate(wave);
                Check(result.Units.Count==0 && wave.Units.Count==0 && wave.Completed, "Disabled AI spawned units or retained stale output");
            }
        }
        Check(Activate(Wave(5,stock)).Units.Count==1, "Enabled opponent lost its wave");
        var humanWave=Wave(2,stock);
        Check(ReferenceEquals(Activate(humanWave),humanWave.UnitInfo), "Human spawn was suppressed");
        c._aiSlotIdx=0; c.ToggleAiSlot();
        Check(Activate(Wave(3,stock)).Units.Count==0, "Live battle changed with setup state instead of snapshot");
        c.StopDeckOverrides();
        var inactive=Wave(3,stock);
        Check(ReferenceEquals(Activate(inactive),inactive.UnitInfo), "Disposal left disabled-slot suppression active");
        PreloadSharedPlayerDeck.IsMissionRestart=true; c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        Check(Activate(Wave(3,stock)).Units.Count==0, "Restart lost disabled slot snapshot");
        PreloadSharedPlayerDeck.IsMissionRestart=false;
        ScenariosService.ActiveScenario=new ScenarioSource {Folder="other",Name=scenario.Name,MetaFile=scenario.MetaFile};
        c.ApplyMapOptions(new MapRuntimeContext(), new MapLoadRequest { Scenario = ScenariosService.ActiveScenario });
        Check(ReferenceEquals(Activate(inactive),inactive.UnitInfo) && c._battleDisabledAi.Count==0, "Another map inherited disabled slots");
        ScenariosService.ActiveScenario=scenario;
        c.RefreshAiSlots();
        Check(c.TeamSizeText()=="5v5" && c._aiSlots.TrueForAll(s=>s.Enabled), "New setup/map did not restore full teams");
        c.ClearBattleAiDecks();
    }
    public static string Run() {
        passed = 0;
        var schedule = new AirReinforcements();
        var clock = schedule.Clock;
        schedule.Bind(new GameSessionContext());
        var plane = new DeckSlotModel {UnitID=8,Category=UnitCategoryType.Aircrafts};
        var gunship = new DeckSlotModel {UnitID=9,Category=UnitCategoryType.Helicopters};
        var both = new List<DeckSlotModel>{plane,gunship};
        var groundWave = new List<UnitModData>();
        schedule.ObserveWave(3,new List<DeckSlotModel>{plane},groundWave);
        schedule.ObserveWave(3,both,groundWave);
        Check(schedule.ids.Count==1 && schedule.ids[0]==8,"Planes-only deck lost its air support or duplicated a sortie");
        schedule.ObserveWave(5,both,new List<UnitModData>{Request(19,UnitCategoryType.Aircrafts)});
        Check(schedule.ids.Count==2 && schedule.ids[1]==9,"Native plane request suppressed a gunship");
        clock.GameTime=180;
        schedule.ObserveWave(3,both,groundWave);
        Check(schedule.ids.Count==3 && schedule.ids[2]==9,"Mixed deck did not rotate air categories");

        var human = new Deck { Name = "Player custom deck" };
        var armor = new Deck { Name = "Armor" };
        var air = new Deck { Name = "Airborne" };
        var c = new Checks(); Active = c;
        var scenario = new ScenarioSource { Folder = "maps/test", Name = "Test", MetaFile = new Meta { Type = ScenarioType.Skirmish } };
        var alpha = new Team { TeamSide = 0, TeamName = "Alpha" };
        var bravo = new Team { TeamSide = 1, TeamName = "Bravo" };
        foreach (int id in new[] {2,3,10,11,12}) alpha.Slots.Add(new Slot { BotId = id, PlayerName = "Alpha " + id });
        foreach (int id in new[] {5,6,13,14,15}) bravo.Slots.Add(new Slot { BotId = id, PlayerName = "Bravo " + id });
        scenario.MetaFile.Teams.Add(alpha); scenario.MetaFile.Teams.Add(bravo);
        c._maps.Add(scenario);
        var runtime = new MapRuntimeContext();
        var request = new MapLoadRequest { Scenario = scenario, Mode = MapRuntimeMode.Gameplay };
        c._optionScenario = scenario;
        c._pendingOptions[11] = 30;
        c.ApplyMapOptions(runtime, request);
        Check(runtime.Options[11] == 30, "Matching local launch did not receive the chosen map option");
        GameCompatibility.IsOffline = false;
        runtime.Options.Clear();
        c.ApplyMapOptions(runtime, request);
        Check(runtime.Options.Count == 0 && c._pendingOptions.Count == 0, "Online transition received local map options");
        GameCompatibility.IsOffline = true;
        c._optionScenario = scenario;
        c._pendingOptions[11] = 15;
        c.ApplyMapOptions(runtime, new MapLoadRequest { Scenario = scenario, Mode = MapRuntimeMode.MissionEditor });
        Check(runtime.Options.Count == 0, "Map options leaked into the mission editor");
        service = new DeckService { Available = new List<IDeckDataModel> { human, null, armor, air } };
        c.RefreshDecks();
        Check(c._aiSlots.Count == 9, "Expected nine AI slots, excluding first Alpha human");
        Check(c._aiSlots[0].PlayerUid == 3 && c._aiSlots[4].PlayerUid == 5, "IDs or order incorrect");
        Check(c._decks.Count == 3 && c._deckNames.Count == 3, "Null decks must be skipped");
        Check(c._aiSlots.TrueForAll(s => s.DeckIndex == -1), "Slots must default to same as player");
        c.CycleAiDeck(-1);
        Check(c._aiSlots[0].DeckIndex == 2 && c.AiDeckText() == "3/3  Airborne", "Backward wrap incorrect");
        c.CycleAiDeck(1);
        Check(c.AiDeckText() == "Same as player", "Forward wrap must include default");
        c.CycleAiDeck(1); c.CycleAiDeck(1);
        Check(c._aiSlots[0].DeckIndex == 1, "First AI armor selection failed");
        c.CycleAiPlayer(4); c.CycleAiDeck(-1);
        Check(c._aiSlots[4].DeckIndex == 2 && c._aiSlots[0].DeckIndex == 1, "Second AI overwrote first");
        c.CycleAiPlayer(-4);
        Check(c.AiDeckText() == "2/3  Armor", "AI choice was not retained when cycling players");
        c.CycleAiPlayer(-1);
        Check(c._aiSlotIdx == 8 && c.AiDeckText() == "Same as player", "AI player backward wrap failed");
        c.CycleAiPlayer(1);
        Check(c._aiSlotIdx == 0 && c._deckIdx == 0, "Player deck changed when cycling AI");
        c._deckIdx = 2;
        Check(c._aiSlots[0].DeckIndex == 1 && c._aiSlots[4].DeckIndex == 2, "Changing human selection changed AI selections");

        c.PrepareDecks(scenario, human);
        CheckHuman(human);
        Check(c._battleAiDecks.Count == 9 && c._aiLoadPending, "Snapshot must include same-as-player bots");
        Check(ReferenceEquals(c._battleAiDecks[3], armor) && ReferenceEquals(c._battleAiDecks[5], air), "Decks assigned by index instead of UID");
        Check(ReferenceEquals(c._battleAiDecks[10], human), "Default bot must follow chosen player deck");
        Check(!PreloadSharedPlayerDeck.IsMissionRestart, "Restart flag not reset");
        var loader = new MissionLoader();
        var session = loader._gameSession;
        session.CurrentPlayer = new Player { UID = 2 };
        foreach (int id in new[] {2,3,10,11,12,5,6,13,14,15}) session.Players[id] = new Player { UID = id };
        ScenariosService.ActiveScenario = scenario;
        IDeckDataModel requested = new Deck { Name = "RU default" };
        c.OverrideDeckAssignment(3, ref requested);
        Check(requested.Name == "RU default", "Plan must not apply before the correct load binds it");
        c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        Check(c._deckOverridesActive && !c._aiLoadPending && c._aiRestartAllowed, "Load did not bind choices");
        var economy = new Dictionary<int, IDeckDataModel>();
        var shop = new Dictionary<int, IDeckDataModel>();
        // Exercise repeated deck API calls. Stock skirmish AI actually uses the separate spawn path.
        for (int pass = 0; pass < 3; pass++) {
            foreach (int id in new[] {2,3,5,10}) {
                var defaultDeck = new Deck { Name = id == 5 ? "USA default" : "RU default" };
                IDeckDataModel result;
                SharedPlayerDeck.SetDeck(id, defaultDeck, out result);
                // ChangePlayerDeck sends SetDeck's returned clone to economy and shop.
                economy[id] = result; shop[id] = result;
                string expected = id == 3 ? "Armor" : id == 5 ? "Airborne" : human.Name;
                Check(result.Name == expected, "Late default reset defeated selected deck for UID " + id);
                Check(economy[id].Name == expected && shop[id].Name == expected, "Economy/shop received stale default");
                Check(!ReferenceEquals(result, defaultDeck), "Game should retain its normal clone path");
            }
        }
        CheckHuman(human);
        c._battleAiDecks[2] = air;
        requested = air;
        c.OverrideDeckAssignment(2, ref requested);
        Check(ReferenceEquals(requested, human), "Human must use own selection even if present in AI map");
        c._battleAiDecks[999] = air;
        requested = human;
        c.OverrideDeckAssignment(999, ref requested);
        Check(ReferenceEquals(requested, human), "Unknown player was overridden");
        session.Players[5].IsBot = false;
        c.OverrideDeckAssignment(5, ref requested);
        Check(ReferenceEquals(requested, human), "Non-bot player was overridden");
        session.Players[5].IsBot = true;

        c.ApplyMapOptions(runtime, request);
        c.StopDeckOverrides();
        Check(!PreloadSharedPlayerDeck.IsMissionRestart, "Fixture for unflagged native restart had a restart flag");
        c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = scenario });
        Check(c._deckOverridesActive && c._battleAiDecks[3] == armor, "Reload through the current map transition lost the selected roster");

        c.StopDeckOverrides();
        requested = human;
        c.OverrideDeckAssignment(3, ref requested);
        Check(ReferenceEquals(requested, human) && !c._deckOverridesActive, "Battle disposal left enforcement active");
        PreloadSharedPlayerDeck.IsMissionRestart = true;
        c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        c.OverrideDeckAssignment(3, ref requested);
        Check(ReferenceEquals(requested, armor), "Restart did not restore choices");
        PreloadSharedPlayerDeck.IsMissionRestart = false;
        c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        requested = human;
        c.OverrideDeckAssignment(3, ref requested);
        Check(ReferenceEquals(requested, human) && c._battleAiDecks.Count == 0, "Unrelated launch inherited choices");

        c.PrepareDecks(scenario, human); c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        ScenariosService.ActiveScenario = new ScenarioSource { Folder = "other", Name = scenario.Name, MetaFile = scenario.MetaFile };
        c.ApplyMapOptions(new MapRuntimeContext(), new MapLoadRequest { Scenario = ScenariosService.ActiveScenario });
        requested = human;
        c.OverrideDeckAssignment(3, ref requested);
        Check(ReferenceEquals(requested, human) && !c._deckOverridesActive, "Different scenario inherited live hook");
        c.PrepareDecks(scenario, human); c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        Check(c._battleAiDecks.Count == 0, "Different scenario accepted pending plan");
        ScenariosService.ActiveScenario = scenario;
        c.PrepareDecks(scenario, human);
        session.CurrentPlayer = null;
        c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        Check(c._battleAiDecks.Count == 0 && !c._deckOverridesActive, "Missing human must fail closed");
        session.CurrentPlayer = session.Players[2];
        c.PrepareDecks(scenario, human); c.BeginDeckLoad(loader, new ScenarioDataHandler { LoadSource = ScenariosService.ActiveScenario });
        session.CurrentPlayer = null;
        requested = air;
        c.OverrideDeckAssignment(3, ref requested);
        Check(ReferenceEquals(requested, air) && !c._deckOverridesActive, "Lost session did not disable hook");
        session.CurrentPlayer = session.Players[2];

        SpawnChecks(c,loader,scenario,human,armor,air);
        TeamSizeChecks(c,loader,scenario,human);
        c.PrepareDecks(scenario, human);
        scenario.MetaFile.Type = ScenarioType.MultiplayerPVE;
        c.PrepareDecks(scenario, human);
        CheckHuman(human);
        Check(c._battleAiDecks.Count == 0 && !c._aiLoadPending, "PvE launch retained overrides");
        c.RefreshDecks(); c.CycleAiDeck(1); c.CycleAiPlayer(1);
        Check(c._aiSlots.Count == 0, "Non-skirmish must not offer AI choices");
        scenario.MetaFile.Type = ScenarioType.Skirmish;
        c.RefreshDecks();
        Check(c._aiSlotIdx == 0 && c._aiSlots.TrueForAll(s => s.DeckIndex == -1), "Map refresh retained selections");
        service.Available.Clear();
        c.RefreshDecks(); c.CycleAiDeck(1); c.CycleAiDeck(-1);
        Check(c._aiSlots[0].DeckIndex == -1, "Empty catalog must retain default");
        service.Fail = true;
        c.RefreshDecks();
        Check(c._decks.Count == 0 && c._aiSlots.TrueForAll(s => s.DeckIndex == -1), "Failed catalog retained selections");
        service = null;
        c.RefreshDecks();
        Check(c._decks.Count == 0, "Missing service retained decks");
        c._mapIdx = -1;
        c.RefreshDecks();
        Check(c._aiSlots.Count == 0 && !c.IsSkirmishMap(), "Invalid map index accepted");
        c._mapIdx = 0;
        alpha.Slots.Add(new Slot { BotId = 3 });
        bravo.Slots.Add(new Slot { BotId = -1 });
        bravo.Slots.Add(new Slot { BotId = 99, IsBot = false });
        bravo.Slots.Add(null);
        scenario.MetaFile.Teams.Add(null);
        c.RefreshAiSlots();
        Check(c._aiSlots.Count == 9, "Invalid/non-bot/duplicate slots were not excluded");
        scenario.MetaFile.Teams = null;
        c.RefreshAiSlots();
        Check(c._aiSlots.Count == 0, "Missing teams retained slots");
        return "PASS: " + passed + " team sizes, disabled AI waves, deck selection, loadouts, callback counts, input restoration, map options, and lifecycle checks.";
    }
}}
'@
if ($ExportHarness) {
    $registrationFixture = @'
    public static bool RegisteredLoadSurvives() {
        var c = new Checks(); Active = c;
        var scenario = new ScenarioSource { Folder="map", Name="registration", MetaFile=new Meta {Type=ScenarioType.Skirmish} };
        ScenariosService.ActiveScenario = scenario;
        var human = new Deck {Name="Human"};
        var custom = new Deck {Name="AI custom"};
        custom.Slots[UnitCategoryType.Vehicles] = new[] { new DeckSlotModel {UnitID=123, Category=UnitCategoryType.Vehicles} };
        c._decks.Add(custom);
        c._aiSlots.Add(new AiSlot {PlayerUid=3, Name="AI", DeckIndex=0, TeamSide=1});
        c._aiSlots.Add(new AiSlot {PlayerUid=4, Name="Disabled", TeamSide=0, Enabled=false});
        var loader = new MissionLoader();
        loader._gameSession.Players[4] = new Player {UID=4};
        loader._gameSession.CurrentPlayer = new Player {UID=2};
        loader._gameSession.Players[3] = new Player {UID=3};
        c.PrepareDecks(scenario,human);
        // Real Harmony dispatches the production prefix here, possibly twice.
        loader.LoadPlayersDeck(new ScenarioDataHandler { LoadSource = scenario });
        var node = Wave(3, Request(901,UnitCategoryType.Vehicles));
        var sharedInput = node.UnitInfo;
        node.OnActivated();
        var closed = Wave(4, Request(901,UnitCategoryType.Vehicles));
        var closedInput = closed.UnitInfo;
        closed.OnActivated();
        return c._deckOverridesActive && c._battleAiDecks.Count==1
            && loader._gameSession.Players[4].SlotStatus==LobbySlotStatus.Locked
            && closed.Completed && closed.Units.Count==0 && closed.NativeRequest==null
            && ReferenceEquals(closed.UnitInfo,closedInput)
            && node.NativeRequest.Units[0].UnitID==123
            && ReferenceEquals(node.UnitInfo,sharedInput);
    }
'@
    $prefix = "using HarmonyLib;`n" + $prefix
    $prefix = $prefix.Replace('static class AiSpawnPatch', '[HarmonyPatch(typeof(NodeSpawnMultiUnits), nameof(NodeSpawnMultiUnits.OnActivated))] static class AiSpawnPatch')
    $suffix = $suffix.Replace('    public static string Run() {', $registrationFixture + "`n    public static string Run() {")
    $loadPatch = (Get-MethodSource 'static class AiPlayerDeckPatch').Replace('Core.Instance', 'Checks.Active')
    $harness = $prefix + ($methods -join "`n") + $suffix + "`nnamespace DeckSelectionRegression { [HarmonyPatch(typeof(MissionLoader), nameof(MissionLoader.LoadPlayersDeck))] " + $loadPatch + ' }'
    Set-Content -LiteralPath $ExportHarness -Value $harness
    return
}
Add-Type -TypeDefinition ($prefix + ($methods -join "`n") + $suffix)
[DeckSelectionRegression.Checks]::Run()
