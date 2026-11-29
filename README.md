# corekeeper-mcp

In-game [MCP](https://modelcontextprotocol.io) server for [Core Keeper](https://store.steampowered.com/app/1621690/Core_Keeper/):
let AI agents such as Claude Code or Claude Desktop read the world around your character and
act inside the game.

한국어 안내: [README.ko.md](README.ko.md)

> **Status: MVP, not yet run in the real game.**
> The MCP server, the bridge protocol and the mod's logic are covered by automated tests, but the
> in-game mod was written without access to Core Keeper or Unity and **has never been compiled or
> loaded by the game**. Expect to fix a few names on first contact.
> [docs/VERIFICATION.md](docs/VERIFICATION.md) lists exactly what was tested and what was not,
> with a checklist for the first real run. You can try everything except the real game today
> using the built-in mock (see [Try it without the game](#try-it-without-the-game)).

## What it does

```
Claude Code / Claude Desktop ── MCP (stdio) ──> server/  ── TCP 127.0.0.1:8765 ──> CoreKeeperMCP mod ──> Core Keeper
```

| Tool | What it does |
|---|---|
| `get_status` | Is the game reachable, is a world loaded |
| `get_player` | Position, tile, health |
| `get_inventory` | Items in the player's inventory |
| `scan_tiles` | ASCII map of the tiles around the player (walls, ground, water, ...) |
| `scan_entities` | Nearby creatures, livestock, enemies, dropped items, placed objects |
| `inspect_entity` | Raw ECS components of the player or any scanned entity |
| `move`, `move_to`, `stop` | Walk in a direction / to a position (straight line, no pathfinding) |
| `teleport` | The game's own teleport action |
| `mine_tile`, `place_item`, `interact` | Use the equipped item, place an item, press interact. **Experimental** |
| `get_input_schema`, `raw_input` | Inspect and drive the game's input struct directly (for debugging) |

Coordinates: `x` grows east, `z` grows north, one unit is one tile.

## Requirements

- Node.js 20 or newer (for the MCP server)
- For the real game: Core Keeper on Steam, plus the official
  [Core Keeper Mod SDK](https://github.com/Pugstorm/CoreKeeperModSDK) and the Unity version its
  README asks for
- For running the full test suite: .NET SDK 8

## Install

### 1. Build the MCP server

```bash
git clone https://github.com/cheapbutsimilar/corekeeper-mcp.git
```

```bash
cd corekeeper-mcp/server
```

```bash
npm install
```

```bash
npm run build
```

### 2. Register it with your MCP client

Use the absolute path to `server/dist/src/index.js`.

**Claude Code**

```bash
claude mcp add corekeeper -- node /absolute/path/to/corekeeper-mcp/server/dist/src/index.js
```

**Claude Desktop**: add this to `claude_desktop_config.json` (Settings → Developer → Edit Config)
and restart the app.

```json
{
  "mcpServers": {
    "corekeeper": {
      "command": "node",
      "args": ["/absolute/path/to/corekeeper-mcp/server/dist/src/index.js"]
    }
  }
}
```

On Windows, write the path as `C:\\path\\to\\corekeeper-mcp\\server\\dist\\src\\index.js`.

The server can be started before the game; it connects on the first tool call and reconnects
after the game restarts.

### 3. Build and install the in-game mod

This is the part that has not been run yet. Steps follow the SDK's own workflow.

1. Set up the [Core Keeper Mod SDK](https://github.com/Pugstorm/CoreKeeperModSDK) as its README
   describes and open it in Unity.
2. Open **PugMod → Open Mod SDK Window**. In **Update SDK**, select your Core Keeper install
   folder and press **Update Game Files**.
3. In **Mod Management**, create a mod named `CoreKeeperMCP`. The SDK creates
   `Assets/CoreKeeperMCP/` with a settings asset and an assembly definition.
4. Copy the two folders `mod/CoreKeeperMCP/Bridge` and `mod/CoreKeeperMCP/Game` from this
   repository into `Assets/CoreKeeperMCP/`. Do **not** copy `mod/stubs` or `mod/harness`; they are
   test-only and would clash with the real Unity and game types.
5. Select the mod's settings asset (`Assets/CoreKeeperMCP/CoreKeeperMCP.asset`) and tick both
   **Skip Safety Checks** and **Accesses Extra Assemblies**. The mod needs them because it uses
   `System.Net` (the local socket), `System.Reflection`, `System.AppDomain` and
   `System.Diagnostics`, which script mods may not use by default. The official modding docs
   list these under ["Scripting Restrictions"](https://github.com/Pugstorm/CoreKeeperModDocs/blob/main/modding-documentation/creating-mods/creating-a-mod/creating-mods-via-scripts-and-prefabs.md)
   and say that ticking those two options lifts the restrictions; the built mod is then tagged
   as having skipped safety checks.
6. Press **Build and Install Mod**, then start Core Keeper and load a world.
7. Check the game log for `[CoreKeeperMCP] bridge listening on 127.0.0.1:8765`. Unity normally
   writes it to `%USERPROFILE%\AppData\LocalLow\Pugstorm\Core Keeper\Player.log` on Windows.

Then ask your agent to call `get_status`, and work through the checklist in
[docs/VERIFICATION.md](docs/VERIFICATION.md).

If the build fails or a tool reports `unsupported`, that is the expected kind of first-run
problem: the error names the file, or lists what the game really has. Guessed names live in one
file, [`mod/CoreKeeperMCP/Game/GameNames.cs`](mod/CoreKeeperMCP/Game/GameNames.cs).

## Try it without the game

The server ships with a mock game that speaks the same protocol and simulates a small cave.

```bash
cd corekeeper-mcp/server
```

```bash
npm run mock
```

Leave it running, then use your MCP client as configured above and ask, for example:
"Check the Core Keeper status, show me the map around the player, then walk to the cow."

The mock is for trying the tools and developing against; its world and rules are made up.

## Configuration

| Variable | Default | Meaning |
|---|---|---|
| `CKMCP_PORT` | `8765` | Bridge port. Set it for both the game and the MCP server |
| `CKMCP_HOST` | `127.0.0.1` | Where the MCP server looks for the game |
| `CKMCP_TOKEN` | unset | Optional shared secret. If the game was started with it, the MCP server must send the same value |

The bridge only listens on `127.0.0.1`. Anything that can connect to that port on your machine
can control your character, so set `CKMCP_TOKEN` if other users share the machine.

## Development

```bash
dotnet build -c Release mod/harness
```

```bash
cd server && npm test
```

`npm test` builds the server and runs all tests. The tests that need the .NET harness are skipped
with a message if it has not been built.

- `server/` — TypeScript MCP server, mock game, tests
- `mod/CoreKeeperMCP/Bridge/` — C# TCP/JSON bridge with no game references
- `mod/CoreKeeperMCP/Game/` — C# code that talks to the game
- `mod/stubs/`, `mod/harness/` — test-only stand-ins for Unity and the game, and a host that runs
  the mod sources outside the game
- [docs/DESIGN.md](docs/DESIGN.md) — architecture, protocol, decisions and rejected alternatives
- [docs/VERIFICATION.md](docs/VERIFICATION.md) — what is tested, what is not, real-game checklist

## License

MIT. Not affiliated with Pugstorm or Fireshine Games. Core Keeper is a trademark of its owners.
