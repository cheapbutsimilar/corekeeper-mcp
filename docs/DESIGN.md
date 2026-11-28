# Design

## Shape

```
MCP client (Claude Code, Claude Desktop, ...)
        │  MCP over stdio
        ▼
server/        TypeScript MCP server: tool schemas, validation, text rendering
        │  one JSON object per line over TCP, 127.0.0.1:8765
        ▼
mod/CoreKeeperMCP/Bridge/   C#, no game references: sockets, JSON, command queue
mod/CoreKeeperMCP/Game/     C#, game API: runs commands on the main thread in IMod.Update()
        │
        ▼
Core Keeper (Unity, ECS + NetCode)
```

Two processes, one small protocol between them.

## Why this split

**The MCP server lives outside the game.** MCP clients launch servers as child processes on
stdio, which a running game cannot be. Keeping MCP out of the mod also means the MCP SDK, schema
validation and anything text-shaped can use the normal Node toolchain and be tested here, while
the mod stays small. The protocol between the two is deliberately boring (newline-delimited
JSON) so the in-game half needs no dependencies.

**The mod is itself split into `Bridge/` and `Game/`.** `Bridge/` has no Unity or game
references, so it is compiled and tested with plain `dotnet`. `Game/` is the only code that
cannot be fully verified without the game, and it is kept as thin as possible.

**Commands run on the main thread.** The SDK examples note that game API calls must happen on
Unity's main thread. Socket threads only parse and enqueue; `IMod.Update()` drains the queue
(`BridgeServer.Pump`). Responses are queued too and written by a per-client background thread
with a bounded buffer, so a client that stops reading is disconnected instead of blocking a frame. Long actions (walking, holding a button) are "deferred": the handler
returns a poll function that is called once per frame until it produces a result, so nothing
ever blocks a frame.

**Direct calls only where the SDK shows the API.** The game's assemblies are not available
outside a real install, so the mod calls directly only what the official SDK examples use
(`Manager.main.player`, `QueueInputAction` teleport, `GetTileLayerLookup().GetTopTile()`,
`ObjectDataCD.objectID`, `ClientInputData`/`ClientInput`, ...). Everything else (health,
inventory buffer, input buttons) is looked up *by name at runtime* through reflection, with the
names collected in `Game/GameNames.cs`. A wrong guess therefore costs one feature and produces an
error that lists what the game really has, instead of a compile error that stops the whole mod
from loading. `inspect_entity`, `get_input_schema` and `raw_input` expose the same reflection so
the remaining names can be discovered from inside a running game.

**Actions go through player input, not world edits.** Core Keeper is server-authoritative with
client prediction. Movement and actions are injected into the local player's `ClientInput` (the
same thing the SDK's `InvertPlayerMovementSystem` example modifies), so the game applies its own
rules for reach, cooldowns, tools and multiplayer. The mod never writes tiles or inventories
directly.

## Bridge protocol (version 1)

UTF-8, one JSON object per line.

```
→ {"hello":"corekeeper-mcp","protocol":1,"token":"optional"}      first line, required
← {"event":"hello","protocol":1,"mod":"0.1.0"}
→ {"id":1,"method":"player.get","params":{}}
← {"id":1,"ok":true,"result":{...}}
← {"id":1,"ok":false,"error":{"code":"not_in_world","message":"..."}}
```

| Method | MCP tool | Notes |
|---|---|---|
| `status` | `get_status` | works outside a world |
| `player.get` | `get_player` | position, tile, health |
| `player.inventory` | `get_inventory` | non-empty slots |
| `world.tiles` | `scan_tiles` | top tile per position, radius ≤ 24 |
| `world.entities` | `scan_entities` | objects with `ObjectDataCD`, radius ≤ 64 |
| `entity.inspect` | `inspect_entity` | component list / component data by name |
| `player.move` | `move` | deferred |
| `player.moveTo` | `move_to` | deferred; straight line, reports `arrived` / `stuck` / `timeout` / `interrupted` |
| `player.stop` | `stop` | clears all injected input |
| `player.teleport` | `teleport` | the game's own teleport input action |
| `player.act` | `mine_tile`, `place_item`, `interact` | deferred; experimental |
| `input.schema` | `get_input_schema` | reflection dump of `ClientInput`, with live values |
| `input.raw` | `raw_input` | deferred; set fields / call methods on `ClientInput` |

Error codes: `not_connected`, `not_in_world`, `invalid_params`, `not_found`, `unsupported`,
`unreadable`, `unknown_method`, `unauthorized`, `protocol_mismatch`, `timeout`, `internal_error`.

## Security

- The bridge binds to `127.0.0.1` only.
- A connection whose first line is not the handshake is closed without a reply. This stops a
  web page from smuggling commands to the port inside an HTTP request body.
- Optional shared secret: set `CKMCP_TOKEN` for both the game and the MCP server.
- The mod needs the SDK's "Skip Safety Checks" and "Accesses Extra Assemblies" flags because it uses sockets, threads and
  reflection. It is meant for local installs from source.

## Alternatives considered

- **Implement MCP inside the mod (HTTP transport).** One process fewer, but it would put an HTTP
  server and the MCP protocol into code that cannot be unit-tested without the game, tie the mod
  to MCP spec revisions, and still not work for clients that only launch stdio servers.
- **BepInEx / Harmony plugin instead of the official SDK.** More freedom, but it is not the
  supported path, and the official loader already allows what is needed.
- **File-based IPC (JSON files polled each frame).** Needs the same elevated access as sockets,
  with worse latency and no natural request/response pairing.
- **Screen capture + synthetic keyboard/mouse.** Works without a mod but gives the model pixels
  instead of state, and is slow and fragile.
- **Server-side world edits for mining/placing.** Simpler than input injection, but bypasses game
  rules, only works for the host, and is effectively a cheat API.
- **Typed access to every component.** Nicer code, but each unverified name would be a potential
  compile error; reflection by name was chosen until the names are confirmed in-game.

## Not in the MVP

Pathfinding, crafting/chest UI, combat helpers, tile tileset/biome detail, events pushed from the
game (damage taken, item picked up), dedicated-server support, packaging on mod.io or npm.
