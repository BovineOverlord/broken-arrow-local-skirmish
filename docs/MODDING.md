# Modding guide: BA Local Skirmish

There is no config file. Install the mod and click Skirmish. This guide only covers building the mod from
source, in case you want to compile your own copy.

## Building from source

Prerequisites:

- Windows, with the game installed.
- .NET SDK 6.0 or newer (`dotnet --version` to check): https://dotnet.microsoft.com/download
- MelonLoader installed in the game folder, and the game launched once modded. Running `install.bat` from
  the repo root installs MelonLoader for you, and the first modded launch produces the assemblies the
  project builds against.

Build:

```powershell
dotnet build -c Release src\BALocalSkirmish.csproj -p:GameDir="D:\Games\Broken Arrow"
```

Point `-p:GameDir` at your own install, or edit the default `<GameDir>` line in `src\BALocalSkirmish.csproj`.
The output `BALocalSkirmish.dll` lands in `src\bin\Release\`. Copy it into the game's `Mods\` folder, or
overwrite `dist\BALocalSkirmish.dll` and re-run `install.bat`.

## Skirmish map regression checks

`BuildMapList` must include `ScenarioType.Skirmish`, `MultiplayerPVE`, and `Singleplayer`, in that order.
`MultiplayerPVP` must stay excluded: it is distinct from the dedicated skirmish type. Use metadata types,
not filename suffixes, so Workshop skirmish scenarios can appear too.

The game installation inspected for v2.4.1 contains 22 skirmish, 16 PvE, 20 single-player, and 22 PvP
scenarios in `BrokenArrow_Data\StreamingAssets\SharedMissions`. With all of those registered and no
additional scenarios, the selector should contain 58 entries instead of 36. Other versions may differ.

After installing a build, verify in the game:

1. Open Skirmish and cycle through the maps. Dedicated skirmish entries come first and have a
   `(skirmish)` label; PvE scenarios and `(mission)` entries are still available.
2. Select `Airbase_Skirmish`, choose a valid deck, and check difficulty, size, daytime, timer, and income.
3. Start a battle and verify player control, AI activity, and the selected game options.
4. Return to the menu and launch a PvE scenario and a campaign mission to check existing behavior.

A successful build and map-catalog check do not replace these in-game launch checks.

## Individual AI deck selection (v2.6.3)

The selector uses the same available-deck catalog as the player selector, including saved custom decks.
`RefreshAiSlots` reads `ScenarioMetaFile.Teams` and each bot slot's `BotId` and name. The inspected offline
loader chooses the first Alpha player as the human, so that slot is excluded even though built-in
skirmish metadata marks it as a bot. All 22 installed skirmish maps have nine remaining AI slots.
Selections, including `Same as player`, are resolved independently by player UID when launching.

### Why the earlier AI deck assignments did not work

The installed skirmish scenarios use `getSpMultUnData` pools and `spawnMultiUnits` nodes. The native
`NodeSpawnMultiUnits` explicitly spawns units without consulting decks or money. All 22 installed
skirmish maps use this spawn node. In the inspected Airbase graph, there are no `changePlayerDeck`
nodes. The earlier explanation that late RU/USA deck resets caused the problem was incorrect.

The human's working preload path is retained. The `SharedPlayerDeck.SetDeck` prefix still supplies the
selected model when the deck API is used, but it cannot control the scripted AI waves on its own.

### Register hooks once

The mod manually calls `HarmonyInstance.CreateClassProcessor(...).Patch()` so it can check failures
before allowing launch. MelonLoader 0.7.3 also runs `MelonBase.HarmonyInit`, registering every annotated
patch class automatically unless the assembly has `[assembly: HarmonyDontPatchAll]`.

v2.6.2 lacked that attribute. The user log shows a duplicate lobby prefix and a successful battle bind
with no AI spawn replacement logs. Reproducing both registration passes with the installed Harmony
library invokes `BeginDeckLoad` twice. The first call consumes the pending plan; the second clears it
because it is neither a pending launch nor a flagged restart. AI spawn overrides then remain inactive.

v2.6.3 adds the assembly opt-out while retaining explicit patch installation and failure checks. It also
logs when a bound session is detached or a load discards the plan. This fixes the registration problem
without weakening the protections against carrying AI selections into unrelated battles.

### Spawn replacement

A prefix on `MissionLoader.LoadPlayersDeck` binds the pending choices to the local game session. A
prefix on `NodeSpawnMultiUnits.OnActivated` resolves `PlayerOwner.DataUID`, checks that it is a known bot
in the selected local skirmish, and creates a fresh `MultiUnits` input from that bot's selected deck.
Human players, unknown owners, non-bots, and unrelated scenarios are excluded.

For each scripted unit, selection stays within its deck category, preferring its physical type and
role. Positive card counts weight selection among equally suitable cards. Missing categories are
omitted. Loaded scripted transports are replaced by the passengers' selected cards and their chosen
transports, so the original stock vehicle and cargo do not leak through. Unit/transport upgrades and
skins are copied into new objects. Saved decks and shared scenario pools are never modified.

The prefix runs before native code computes `TotalUnitsCount`, so the node waits for the new number of
spawn callbacks, including cargo. The spawn request holds the replacement object while it runs
asynchronously. A postfix restores the node's original input for reuse. If filtering removes a whole
wave, its previous `Units` output is cleared and native empty-input completion advances the graph.
Conversion errors log an error and suppress that wave rather than silently spawning the stock roster.

The map still controls orders, wave timing, and reinforcements. This adapts its scripted rosters; it does
not replace its AI strategy or enforce deck inventory limits. A very specialized deck may omit many
waves, and different transport choices can affect the map's intended tactics. Workshop scenarios that
use other spawning mechanisms are not covered by this spawn hook.

`GameController.Dispose` disables both deck and spawn overrides. A flagged restart of the same scenario
can rebind the plan. An unrelated load, lost session, new setup, or new launch clears it. A failed
required Harmony patch blocks skirmish launching. No game scenario files are edited or distributed.

### Validation

Run the managed regression checks with PowerShell 7:

```powershell
pwsh -NoProfile -File tests\Test-DeckSelection.ps1
```

The checks compile the production selection, conversion, and spawn-hook methods with managed game
stand-ins. They cover independent AI choices, player protection, actual scripted-input substitution,
upgrades/skins, multiple transported passengers, deep-copy isolation, role/type preference, missing
categories, unreadable decks, zero-count cards, native completion-count behavior, input restoration,
repeated waves, restart, disposal, and unrelated launches. The deck API tests also exercise repeated
assignment and propagation to simulated shop/economy consumers. These checks do not execute native
IL2CPP methods or verify Harmony dispatch in a running game.

The registration regression uses the installed Harmony library in a standalone .NET 6 process:

```powershell
# Build the mod first. Requires the .NET 6 runtime as well as the SDK and PowerShell 7.
pwsh -NoProfile -File tests\Test-PatchRegistration.ps1
```

Override `-GameDir` if needed. By default this checks the DLL in `src/bin/Release`; use `-ModDll` to check
an alternate build. The test exports the same production-method fixture used by the managed checks,
reproduces the old double-registration failure through actual Harmony dispatch, inspects the compiled
mod for its assembly opt-out, and verifies one load prefix and one spawn prefix/postfix. It then loads
a simulated battle and confirms the chosen AI unit reaches the spawn request while the shared node
input is restored. This tests managed hook dispatch, not the game's native IL2CPP detour backend.

In-game acceptance checks:

1. On Airbase, assign clearly different saved decks to an Alpha ally and a Bravo opponent. Leave a
   third AI on **Same as player**, using a distinct player deck. Confirm choices survive cycling.
2. Start the battle and inspect each AI's actual units across multiple waves, including upgrades and
   transports. Confirm your own roster is unchanged. The MelonLoader log must identify v2.6.3 with `manual patch registration only`, show a single setup
   callback per click, and show `Patched AiSpawnPatch`
   and `AI spawn UID ..., deck '...', wave ...` with replacement unit IDs. Deck-assignment messages
   alone are not evidence that the AI spawn override ran. Spawn logs cover the first three waves per
   bot and then every fiftieth wave.
3. Test a deck missing aircraft or another category. Confirm the omitted wave completes and later
   waves continue, without stock fallback units. Check for `AI spawn UID` error messages.
4. Restart and verify the choices again. Return to setup, change maps, and confirm selections reset.
   Launch a PvE scenario or campaign mission and confirm that spawn overrides do not carry across.
5. Check long player/deck names and both selector directions. Confirm the human slot is absent from
   the AI list.

A successful build and managed test run do not replace these in-game checks.


## Team sizes and disabled AI slots (v2.7.0)

`AiSlot` retains its metadata `TeamSide` and an `Enabled` flag alongside its deck selection. The panel
shows balanced presets up to the smaller of the available Alpha and Bravo capacities. The human is
included in the Alpha count, so 1v1 enables no Alpha bots and only the first Bravo bot. Individual slot
toggles support uneven teams and keep saved deck indices. New setup/map selection restores all slots.
A launch with no enabled Bravo opponent is rejected before a pending battle plan is created.

`PrepareDecks` snapshots enabled deck choices and disabled UIDs separately. `BeginDeckLoad` closes
those runtime AI slots using `LobbySlotStatus.Locked`, while retaining their player objects because
scenario nodes refer to those UIDs. The human and non-bot runtime players are never closed. The existing
spawn prefix checks the disabled snapshot before converting a deck, supplies an empty wave, and clears
the node's previous `Units` output. Native empty-wave completion continues the graph without waiting
for callbacks. The postfix restores the original shared wave input. Suppression persists on later
waves and flagged restarts; disposal and unrelated launches retain the existing lifecycle protections.

The installed 22 skirmish maps were checked for spawn-node coverage and preplaced units. All use only
`spawnMultiUnits` for unit spawns and contain no preplaced `MEObjectTypeEnum.Unit` objects. This is not
a universal Workshop guarantee. The change does not rewrite network-player counts, scenario economy,
or objectives; map-size and income settings remain separate from team-size controls.

Run both test scripts described above. The managed checks cover 1v1 through 5v5, custom teams,
zero-enemy rejection, UID-based locking, repeated suppressed waves, stale output clearing, deck choice
retention, snapshots, restarts, and map resets. The real-Harmony fixture checks an enabled AI's custom
spawn and a disabled AI's empty-wave completion through the registered production hooks.

Before publishing, test in game:

1. Select Airbase, Team size 1v1, and a distinctive enemy deck. Check that the human and one Bravo AI
   fight, while the four allied and four other enemy AIs produce no units across several wave cycles.
   The log should identify eight disabled UIDs and report suppression when their waves are requested.
2. Restart and verify the same 1v1 setup. Return to setup and confirm the full default teams are restored.
3. Check 2v2 and 5v5. Then toggle individual slots for 1v3 and confirm deck choices survive toggling.
4. Disable the last enemy and verify Start Battle displays an error without loading a battle.
5. Check controls fit the screen, including maps with six options. Launch a PvE scenario and confirm it
   has no slot controls or inherited suppression.

The build, managed fixtures, and map inspection do not replace in-game acceptance testing.

## Panel font fallback (v2.7.1)

`EnsureUiFont` runs before any panel objects are created. It validates the cached font on each rebuild,
then tries built-in `LegacyRuntime.ttf`, built-in `Arial.ttf`, Windows Arial, Windows Segoe UI, and loaded
fonts. Candidates must provide representative label glyphs, a material with a texture, and a nonempty
generated glyph. Missing resources, exceptions, and unusable fonts are logged. Complete failure leaves
setup closed and allows a later click to retry, instead of creating unlabeled interactive controls.

Run `pwsh -NoProfile -File tests/Test-UiFonts.ps1`. It extracts the production font methods and checks
fallback selection, null resources, thrown exceptions, absent glyphs, empty glyph geometry, missing
materials/textures, stale cached fonts, retries, and the panel creation guard. It uses managed stand-ins,
so it cannot establish that Unity renders correctly on the reporting player's system.

In game, open setup, cycle maps, close and reopen it, then return from a battle and reopen it again.
Check all labels and button captions and verify the log identifies the chosen font. The reported
machine should repeat this check before treating the original rendering report as resolved.
