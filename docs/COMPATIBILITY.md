# Broken Arrow 1.3.0.1 compatibility

`2.8.0-unofficial` targets the Windows x64 Steam build **27085931** of Broken Arrow **1.3.0.1**. Testing used MelonLoader **0.7.3**, Unity **6000.3.24f1**, IL2CPP metadata **39**, and a `net6.0` mod build.

## Changes in the game API

The update broke three parts of the 2.7.2 mod. Harmony could no longer resolve the lobby hook, the air-support update threw `MissingMethodException` every frame, and waves that used the old `Session` type hit `TypeLoadException`.

| Previous integration | Integration in 1.3.0.1 |
| --- | --- |
| `NetworkLobbyService.CreateLobby` | The matching method is now on `NetworkLobbyLauncher`. The mod hooks `PlayTabSkirmishButton.OnClick()` and opens its panel only when the game reports offline mode and both the lobby and room sessions are empty. |
| `Session.TryGetService<T>()` and the two-argument deck query | The panel uses the services bound to the hangar and its VContainer resolver. `DeckService.GetAvailableDecksForScenario` now takes the scenario database from `IDataBaseResolver`. Scripted waves use `DataBaseService` for unit classification. |
| `ISceneTransition.ChangeScene` and `ISceneLoadManager.ScenarioPublicOptions` | `IMapLoaderService.LoadMap` opens the scenario. `MapRuntimeContext.BeginTransition(MapLoadRequest)` applies options only to the selected local gameplay scenario. |
| `MissionLoader._game` and the legacy restart flag | `MissionLoader._gameSession` provides the players, and `ScenarioDataHandler.LoadSource` identifies the scenario. The active scenario's reload can rebind the plan even if `IsMissionRestart` stays false. |
| `IGameController.GetEntitiesHelper` and `SpawnService.SpawnMultipleUnits` | The battle scope provides `EntitiesHelper` and the instance method `ScenarioSpawnService.SpawnMultipleUnits`. The mod checks the spawned group before issuing the initial order. It gives asset loads real time to finish even at higher game speeds. A binding or dispatch failure disables supplemental air support for that battle and logs the cause. |

The six verified Harmony targets are the Skirmish button, map transition, `MissionLoader.LoadPlayersDeck(ScenarioDataHandler)`, the static `SharedPlayerDeck.SetDeck(int, IDeckDataModel, out IDeckDataModel)`, `GameController.Dispose()`, and `NodeSpawnMultiUnits.OnActivated()`. `Assembly-CSharp` and `Il2CppVContainer` are resolved from each developer's generated IL2CPP assemblies.

## Offline validation

The gameplay runs used Steam Offline Mode and the game's **Anti-Cheat Disabled** launch option. The 1v1 and 2v1 runs used intermediate builds during the port. The 5v5 run used the final compatibility build, and the contribution checkout was rebuilt and checked with the existing automated suites.

| Run | Observed in the game or its local mod log |
| --- | --- |
| **Airbase 1v1** | The panel listed 60 scenarios. A saved player deck and one active enemy bound to the match. All eight closed AI slots had their waves suppressed. The map received the selected income and difficulty, the enemy captured objectives, and the match reached the draw screen. One helicopter request expired in this intermediate build. |
| **Airport 2v1** | A saved player deck and two distinct bot decks produced different unit batches. Seven bot slots stayed closed. The map loaded at night with the small layout and a 33-minute clock. The panel blocked a 2v0 launch. Restarting reapplied the options and rebound the same deck choices. Supplemental air support stopped for that run after an ECS accessor failed. Ground waves continued. |
| **Airbase 5v5** | All six patches registered. All nine bots generated ground waves. The mod tracked **nine planes and nine helicopters** to spawned entities and issued initial orders. The mod log showed no expired air requests or runtime errors during this run. |

Closed bot slots can still appear on the game's scoreboard. Their scripted spawn waves are what the mod suppresses.

The Release build produced zero warnings and errors. `Test-DeckSelection.ps1` passed 445 managed checks, including 1v1 through 5v5 presets, per-bot decks, wave replacement, map options, and restart behavior. The Harmony registration, TextMeshPro font, and diagnostic collector tests also passed. Installer checks covered a fresh install, an upgrade with a byte-for-byte backup, a repeated install, a missing input DLL, and refusal while the game is open.

### Still to verify in the game

- Dedicated 2v2, 3v3, and 4v4 matches, other uneven lineups, and the rest of the map catalog.
- Campaign, PvE, Workshop maps, and other DLC combinations.
- Aircraft-only decks, the full range of aircraft and transport cards, and edge cases around cooldowns and concurrent air units.
- Other victory outcomes, how each difficulty affects the AI, and game versions other than 1.3.0.1.

See the [build and review instructions](MODDING.md) for local reproduction. The [Steam announcements](https://steamcommunity.com/app/1604270/announcements/) list the 1.3.0.1 hotfix.
