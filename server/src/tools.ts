import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import type { CallToolResult } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { BridgeClient, BridgeError } from "./bridgeClient.js";
import { renderTileMap, type TileScan } from "./render.js";

export const SERVER_NAME = "corekeeper-mcp";
export const SERVER_VERSION = "0.1.0";

const COORDS =
  "Coordinates: x grows east, z grows north, one unit is one tile; a tile's integer coordinates are the rounded world position.";

const HINTS: Record<string, string> = {
  not_connected: "Start Core Keeper with the CoreKeeperMCP mod enabled (or run `corekeeper-mcp mock`), then try again.",
  not_in_world: "The game is running but no world is loaded. Ask the user to load a world.",
  unauthorized: "Set the same CKMCP_TOKEN for the game and for this MCP server.",
  protocol_mismatch: "Update the mod and the MCP server to the same release.",
  unsupported: "This build of the mod could not find the game API it needs. Use get_input_schema / inspect_entity to investigate.",
};

function ok(value: unknown): CallToolResult {
  return { content: [{ type: "text", text: typeof value === "string" ? value : JSON.stringify(value, null, 2) }] };
}

function fail(error: unknown): CallToolResult {
  if (error instanceof BridgeError) {
    const hint = HINTS[error.code];
    return { isError: true, content: [{ type: "text", text: `[${error.code}] ${error.message}${hint ? `\n${hint}` : ""}` }] };
  }
  return { isError: true, content: [{ type: "text", text: `Unexpected error: ${(error as Error).message}` }] };
}

const tilePoint = z.object({ x: z.number(), z: z.number() });

/** Registers every tool on `server`. Each one is a thin, validated wrapper around one bridge method. */
export function registerTools(server: McpServer, bridge: BridgeClient): void {
  const call = async (
    method: string,
    params: Record<string, unknown> = {},
    timeoutMs?: number,
    format: (result: unknown) => unknown = (result) => result,
  ): Promise<CallToolResult> => {
    try {
      return ok(format(await bridge.request(method, params, timeoutMs)));
    } catch (error) {
      return fail(error);
    }
  };

  const readOnly = { readOnlyHint: true, openWorldHint: false };
  const acting = { readOnlyHint: false, destructiveHint: false, openWorldHint: false };

  // ---- Reading -------------------------------------------------------------------------------

  server.registerTool(
    "get_status",
    {
      title: "Game connection status",
      description:
        "Check whether the game is reachable and a world is loaded. Call this first; other tools fail with not_connected or not_in_world otherwise.",
      annotations: readOnly,
    },
    async () => {
      try {
        const status = (await bridge.request("status")) as Record<string, unknown>;
        return ok({ connected: true, bridge: bridge.address, ...status });
      } catch (error) {
        if (error instanceof BridgeError && error.code === "not_connected") {
          return ok({ connected: false, bridge: bridge.address, reason: error.message, hint: HINTS.not_connected });
        }
        return fail(error);
      }
    },
  );

  server.registerTool(
    "get_player",
    {
      title: "Player state",
      description: `Position, current tile and health of the local player. ${COORDS}`,
      annotations: readOnly,
    },
    () => call("player.get"),
  );

  server.registerTool(
    "get_inventory",
    {
      title: "Player inventory",
      description: "Non-empty inventory slots of the local player (slot index, item name, object id, amount).",
      annotations: readOnly,
    },
    () => call("player.inventory"),
  );

  server.registerTool(
    "scan_tiles",
    {
      title: "Scan surrounding tiles",
      description:
        `Top tile of every position in a square around the player (or around 'center'). Returns an ASCII map with north (+z) at the top and a legend, or raw data with format="json". ${COORDS}`,
      inputSchema: {
        radius: z.number().int().min(1).max(24).default(8).describe("Half the side length of the square, in tiles."),
        center: tilePoint.optional().describe("Scan around this tile instead of the player."),
        format: z.enum(["map", "json"]).default("map"),
      },
      annotations: readOnly,
    },
    async ({ radius, center, format }) => {
      try {
        const scan = (await bridge.request("world.tiles", { radius, center })) as TileScan;
        if (format === "json") return ok(scan);
        // The player marker is a convenience; the scan is still useful if this second call fails.
        const player = (await bridge.request("player.get").catch(() => undefined)) as { tile?: { x: number; z: number } } | undefined;
        return ok(renderTileMap(scan, player?.tile));
      } catch (error) {
        return fail(error);
      }
    },
  );

  server.registerTool(
    "scan_entities",
    {
      title: "Scan nearby objects and creatures",
      description:
        "Entities near the player, nearest first: creatures, livestock, enemies, dropped items, placed objects. Each has an id usable with inspect_entity, a name, position, distance and tags.",
      inputSchema: {
        radius: z.number().min(1).max(64).default(16).describe("Search radius in tiles."),
        limit: z.number().int().min(1).max(200).default(50),
        nameContains: z.string().optional().describe("Case-insensitive filter on the object name, e.g. \"cow\" or \"slime\"."),
        center: tilePoint.optional().describe("Search around this position instead of the player."),
      },
      annotations: readOnly,
    },
    (args) => call("world.entities", args),
  );

  server.registerTool(
    "inspect_entity",
    {
      title: "Inspect an entity's components",
      description:
        "Low-level view of one entity. Without 'component' it lists the entity's ECS component type names; with 'component' it returns that component's fields. Use id \"player\" for the local player. Useful to find data that the other tools do not expose yet.",
      inputSchema: {
        id: z.string().default("player").describe("\"player\" or an entity id from scan_entities (\"index:version\")."),
        component: z.string().optional().describe("Component type name, e.g. \"HealthCD\"."),
      },
      annotations: readOnly,
    },
    (args) => call("entity.inspect", args),
  );

  // ---- Acting --------------------------------------------------------------------------------

  server.registerTool(
    "move",
    {
      title: "Walk in a direction",
      description: `Hold a movement direction for a short time, then stop. Returns the new position and distance covered. ${COORDS}`,
      inputSchema: {
        dx: z.number().min(-1).max(1).describe("East (+) / west (-) component of the direction."),
        dz: z.number().min(-1).max(1).describe("North (+) / south (-) component of the direction."),
        durationMs: z.number().int().min(50).max(5000).default(500),
      },
      annotations: acting,
    },
    ({ dx, dz, durationMs }) => call("player.move", { dx, dz, durationMs }, durationMs + 5000),
  );

  server.registerTool(
    "move_to",
    {
      title: "Walk to a position",
      description:
        `Walk in a straight line to (x, z). There is no pathfinding: the result says whether the player arrived, got stuck on an obstacle, or timed out. Use scan_tiles to plan around walls. ${COORDS}`,
      inputSchema: {
        x: z.number(),
        z: z.number(),
        tolerance: z.number().min(0.05).max(5).default(0.3).describe("How close counts as arrived, in tiles."),
        timeoutMs: z.number().int().min(100).max(30_000).default(10_000),
      },
      annotations: acting,
    },
    ({ x, z: targetZ, tolerance, timeoutMs }) => call("player.moveTo", { x, z: targetZ, tolerance, timeoutMs }, timeoutMs + 5000),
  );

  server.registerTool(
    "stop",
    {
      title: "Stop moving",
      description: "Cancel any movement or held input started by this server.",
      annotations: { ...acting, idempotentHint: true },
    },
    () => call("player.stop"),
  );

  server.registerTool(
    "teleport",
    {
      title: "Teleport the player",
      description: `Instantly move the player to (x, z) using the game's own teleport action. This is a cheat-like action; prefer move_to for normal play. ${COORDS}`,
      inputSchema: { x: z.number(), z: z.number() },
      annotations: acting,
    },
    (args) => call("player.teleport", args),
  );

  const actionNote =
    "EXPERIMENTAL: drives the player's input like a held button, so the outcome depends on reach, the equipped item and the game's own rules. Verify the effect with scan_tiles / get_inventory afterwards.";

  server.registerTool(
    "mine_tile",
    {
      title: "Mine / dig / attack toward a tile",
      description: `Use the equipped item (primary action) while aiming at a tile, e.g. swing a pickaxe at a wall. Stand next to the tile first. ${actionNote}`,
      inputSchema: {
        target: tilePoint.describe("Tile to aim at."),
        slot: z.number().int().min(0).optional().describe("Hotbar slot to equip first."),
        durationMs: z.number().int().min(50).max(5000).default(600).describe("How long to hold the action."),
      },
      annotations: { ...acting, destructiveHint: true },
    },
    ({ target, slot, durationMs }) => call("player.act", { action: "mine", target, slot, durationMs }, durationMs + 5000),
  );

  server.registerTool(
    "place_item",
    {
      title: "Place the item from a hotbar slot",
      description: `Equip a hotbar slot and use its place action (secondary action) on a tile, e.g. place a wall block or a torch. ${actionNote}`,
      inputSchema: {
        target: tilePoint.describe("Tile to place on."),
        slot: z.number().int().min(0).describe("Hotbar slot holding the item to place (see get_inventory)."),
        durationMs: z.number().int().min(50).max(5000).default(150),
      },
      annotations: acting,
    },
    ({ target, slot, durationMs }) => call("player.act", { action: "place", target, slot, durationMs }, durationMs + 5000),
  );

  server.registerTool(
    "interact",
    {
      title: "Interact with what is in front of the player",
      description: `Press the interact button, optionally aiming at a tile first (open a chest, use a workbench, talk to a merchant). ${actionNote}`,
      inputSchema: {
        target: tilePoint.optional().describe("Tile to aim at before interacting."),
        durationMs: z.number().int().min(50).max(5000).default(150),
      },
      annotations: acting,
    },
    ({ target, durationMs }) => call("player.act", { action: "interact", target, durationMs }, durationMs + 5000),
  );

  // ---- Debugging the input layer -------------------------------------------------------------

  server.registerTool(
    "get_input_schema",
    {
      title: "Describe the game's input struct",
      description:
        "Fields, methods and enum values of the game's per-tick player input, read by reflection. Use this when mine_tile / place_item / interact report that an input binding could not be resolved.",
      annotations: readOnly,
    },
    () => call("input.schema"),
  );

  server.registerTool(
    "raw_input",
    {
      title: "Hold raw input fields",
      description:
        "Escape hatch: apply raw operations to the game's input struct every tick for a duration. Each op is either {\"field\": name, \"value\": v} or {\"call\": methodName, \"args\": [...]}. Names come from get_input_schema.",
      inputSchema: {
        ops: z
          .array(
            z.union([
              z.object({ field: z.string(), value: z.unknown() }),
              z.object({ call: z.string(), args: z.array(z.unknown()).default([]) }),
            ]),
          )
          .min(1)
          .max(16),
        durationMs: z.number().int().min(50).max(5000).default(200),
      },
      annotations: acting,
    },
    ({ ops, durationMs }) => call("input.raw", { ops, durationMs }, durationMs + 5000),
  );
}

export function createServer(bridge: BridgeClient): McpServer {
  const server = new McpServer(
    { name: SERVER_NAME, version: SERVER_VERSION },
    {
      instructions:
        "Tools for a running Core Keeper game. Start with get_status. Read state with get_player, get_inventory, scan_tiles and scan_entities; " +
        "act with move, move_to, mine_tile, place_item and interact, then re-read state to confirm what actually happened. " +
        COORDS,
    },
  );
  registerTools(server, bridge);
  return server;
}
