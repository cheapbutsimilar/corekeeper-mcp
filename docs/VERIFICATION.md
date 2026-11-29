# What is verified, and what is not

This project was written in an environment with **no Core Keeper install, no Unity editor and no
game assemblies**. This page separates what was actually run from what still has to be checked on
a PC with the game and the Mod SDK.

**Bottom line: the in-game mod has never been compiled by Unity or loaded by Core Keeper.**
Until the checklist at the bottom has been worked through, treat the mod as untested.

## Verified by automated tests (`npm test` in `server/`, 35 tests, run in CI)

| What | How |
|---|---|
| MCP server: 15 tools listed with schemas, argument validation, error reporting, ASCII map rendering | MCP client ↔ server in memory ↔ TCP ↔ mock game (`test/mcp.test.ts`) |
| The CLI works as a stdio MCP server | spawned as a child process by the MCP SDK's stdio client (`test/stdio.test.ts`) |
| Reconnect after the game restarts; token check; "game not running" handling | `test/mcp.test.ts` |
| C# bridge core (`mod/CoreKeeperMCP/Bridge`): JSON, handshake, token, deferred commands, cancel on disconnect, bad input | compiled with .NET 8 and driven by the real TypeScript client (`test/harness.test.ts`), plus `BridgeHarness --selftest` |
| A non-handshake first line (e.g. an HTTP POST from a web page) is dropped and its JSON body is not executed | `test/harness.test.ts` |
| A client that stops reading responses does not stall the main loop and is disconnected | `test/harness.test.ts` |
| The mod's own logic (`mod/CoreKeeperMCP/Game`): every bridge method, reflection-based component/buffer reading, name-based input bindings, move/stop/interrupt behaviour, overlapping actions | the real mod sources compiled against **stubs** and run in a toy main loop (`test/mod.test.ts`) |
| The mock game and the mod expose the same bridge methods | `test/mod.test.ts` |

## The limit of the stub-based tests

`mod/stubs/` contains hand-written stand-ins for Unity and for the game API. They let the mod
sources compile and run under `dotnet`, which catches syntax errors, type errors and logic bugs in
the mod. They say **nothing** about whether the real game matches them.

- Unity signatures (`EntityManager`, `EntityQuery`, `ComponentType`, `World`, NetCode's
  `IsClient`, `GhostOwnerIsLocal`) were copied from the Unity package sources that ship inside
  the official Mod SDK repository. Read, not executed.
- Game API marked `[SDK]` in `mod/stubs/GameApiAssumptions.cs` is used the same way in the SDK's
  example mods (`Assets/Examples.zip`). Read, not executed. The examples were not compiled here
  either.
- Game API marked `[GUESS]` (health, faction, inventory buffer, every `ClientInput` member except
  `movementDirection`, the button enum) is **from memory and unconfirmed**. The mod only looks
  these up by name at runtime, so wrong guesses should degrade single features, not break the build.

## Not verified at all (needs Core Keeper + Mod SDK)

1. The mod compiles in the Mod SDK's Unity project.
2. The game's runtime loader accepts the built mod with "Skip Safety Checks" and "Accesses Extra
   Assemblies" ticked (the official docs' ["Scripting Restrictions"](https://github.com/Pugstorm/CoreKeeperModDocs/blob/main/modding-documentation/creating-mods/creating-a-mod/creating-mods-via-scripts-and-prefabs.md)
   section says both lift the default restrictions, which cover the `System.Net`,
   `System.Reflection`, `System.AppDomain` and `System.Diagnostics` APIs this mod uses), and what
   a player has to do, if anything, to allow a mod with elevated access.
3. The game's Mono runtime allows `TcpListener`, background threads and reflection inside a mod.
4. `IMod.Update()` is called every frame, including in the main menu.
5. `McpInputInjectionSystem` is created in the client world and its writes to `ClientInputData`
   actually move the player (ordering relative to the game's own input systems).
6. Every `[GUESS]` name.
7. Behaviour in multiplayer as a non-host client, and on a dedicated server (the mod is intended
   to be client-side only).
8. Performance of `scan_entities` and of the one-time reflection index in a real, populated world.
9. Windows: only Linux was used here. The server and bridge use nothing platform-specific, but it
   was not run on Windows.

## Real-game checklist

Work top to bottom; later items depend on earlier ones. If something fails, the tool named in
"If it fails" shows what the game really has.

| # | Check | Expected | If it fails |
|---|---|---|---|
| 1 | Build the mod in the SDK ("Build and Install Mod") | No compile errors | The error names a file and line. Only `GameAccess.cs`, `InputOverride.cs` (system attributes, `ClientInput` types) and the entity scan in `Handlers.Read.cs` touch game API directly |
| 2 | Start the game, look at `Player.log` | `[CoreKeeperMCP] bridge listening on 127.0.0.1:8765` | "Skip Safety Checks" and "Accesses Extra Assemblies" are not both ticked on the mod's settings asset, or the port is taken (`CKMCP_PORT`) |
| 3 | `get_status` in the main menu, then in a world | `inWorld` false, then true | `Manager.main.player` assumption |
| 4 | `get_player` while walking around | Position follows the character; +x east, +z north | `player.WorldPosition` |
| 5 | `get_player` health | Matches the health bar | `inspect_entity {id:"player"}` → find the health component → `GameNames.HealthComponent` / `HealthFields` |
| 6 | `scan_tiles` next to a wall and water | Map matches the screen, north up | `GameAccess.ReadTopTiles` |
| 7 | `scan_entities` near livestock, enemies, dropped items | Names and positions match; cattle tagged | Entities missing: they may lack `ObjectDataCD`/`LocalTransform` in the client world. Tags: fix `GameNames.TagComponents` |
| 8 | `get_inventory` | Matches the inventory UI, slot order included | `inspect_entity {id:"player"}` → find the item buffer → `GameNames.InventoryBuffer` etc. |
| 9 | `move {dx:1,dz:0,durationMs:500}` | Character walks east about as far as holding the key | System ordering or the `movementDirection` type; see `get_input_schema` |
| 10 | `move_to` across open ground, then into a wall | `arrived`, then `stuck` | Tune `StuckProgress` / `StuckAfterMs` in `Handlers.Act.cs` |
| 11 | `teleport` to a nearby free tile | Character jumps there | `QueueInputAction` / `UIInputAction.Teleport` |
| 12 | `get_input_schema` while holding left mouse, right mouse, then E | The members that change tell you the real button names | — this is the discovery step for 13–15 |
| 13 | `mine_tile` on an adjacent wall with a pickaxe equipped | Wall takes damage / breaks | `unsupported` error lists real members → `GameNames.Primary*`, `AimFields` |
| 14 | `place_item` with a wall block or torch in the slot | Item is placed on the target tile | `GameNames.Secondary*`, `SlotFields` |
| 15 | `interact` facing a chest or workbench | Its UI opens | `GameNames.UseObject*` |
| 16 | Close the MCP client mid-`move_to` | Character stops | cancel path in `BridgeServer.Pump` |
| 17 | Join someone else's world as a client | Read tools work; movement works | client-world assumptions |
