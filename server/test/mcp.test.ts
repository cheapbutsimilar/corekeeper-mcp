import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { BridgeClient } from "../src/bridgeClient.js";
import { MockGame } from "../src/mockGame.js";
import { assignSymbols, renderTileMap } from "../src/render.js";
import { createServer } from "../src/tools.js";

// MCP client <-> MCP server (in memory) <-> BridgeClient <-> TCP <-> MockGame.
// This covers everything on the MCP side; it says nothing about the real game.

let mock: MockGame;
let bridge: BridgeClient;
let client: Client;

async function tool(name: string, args: Record<string, unknown> = {}) {
  const result = await client.callTool({ name, arguments: args });
  const text = (result.content as { type: string; text: string }[])[0]?.text ?? "";
  return { isError: result.isError === true, text };
}

async function json(name: string, args: Record<string, unknown> = {}) {
  const result = await tool(name, args);
  assert.equal(result.isError, false, result.text);
  return JSON.parse(result.text);
}

before(async () => {
  mock = new MockGame();
  const port = await mock.listen();
  bridge = new BridgeClient({ port });
  const server = createServer(bridge);
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  client = new Client({ name: "test", version: "0" });
  await Promise.all([server.connect(serverTransport), client.connect(clientTransport)]);
});

after(async () => {
  await client.close();
  bridge.close();
  await mock.close();
});

test("lists the expected tools with input schemas", async () => {
  const { tools } = await client.listTools();
  assert.deepEqual(
    tools.map((t) => t.name).sort(),
    [
      "get_input_schema", "get_inventory", "get_player", "get_status", "inspect_entity", "interact", "mine_tile",
      "move", "move_to", "place_item", "raw_input", "scan_entities", "scan_tiles", "stop", "teleport",
    ],
  );
  for (const t of tools) {
    assert.equal(t.inputSchema.type, "object", t.name);
    assert.ok(t.description && t.description.length > 20, t.name);
  }
  const mine = tools.find((t) => t.name === "mine_tile");
  assert.deepEqual(mine?.inputSchema.required, ["target"]);
});

test("get_status reports the connection and world state", async () => {
  const status = await json("get_status");
  assert.equal(status.connected, true);
  assert.equal(status.inWorld, true);
  assert.equal(status.modVersion, "mock");
});

test("reads player and inventory", async () => {
  const player = await json("get_player");
  assert.deepEqual(player.tile, { x: 0, z: 0 });
  assert.equal(player.health, 100);
  const inventory = await json("get_inventory");
  assert.equal(inventory.slots[0].name, "WoodPickaxe");
});

test("scan_tiles draws a map with the player and north at the top", async () => {
  const { text, isError } = await tool("scan_tiles", { radius: 6 });
  assert.equal(isError, false, text);
  const lines = text.split("\n");
  assert.equal(lines.length, 1 + 13 + 1);
  assert.match(lines[1]!, /^z= 6 \|/);
  const playerRow = lines.find((line) => line.startsWith("z= 0 |"))!;
  // Column 6 is x=0 (the player); the ore tile at x=5 is 5 columns to the right.
  assert.equal(playerRow, "z= 0 |......@....*.|");
  assert.match(text, /Legend: '@' player/);

  const raw = await json("scan_tiles", { radius: 1, format: "json" });
  assert.equal(raw.grid.length, 9);
  assert.deepEqual(raw.origin, { x: -1, z: -1 });
});

test("scan_entities sorts by distance and filters by name", async () => {
  const all = await json("scan_entities");
  assert.equal(all.total, 4);
  assert.equal(all.entities[0].name, "InventoryChest");
  const cows = await json("scan_entities", { nameContains: "COW" });
  assert.deepEqual(cows.entities.map((e: { name: string }) => e.name), ["Cow"]);
  assert.ok(cows.entities[0].tags.includes("cattle"));

  // 'center' moves the search area and the reported distances; the player stays at the origin.
  const atCow = await json("scan_entities", { center: { x: 3, z: 2 }, radius: 1 });
  assert.deepEqual(atCow.entities.map((e: { name: string; distance: number }) => [e.name, e.distance]), [["Cow", 0]]);
  const nearSlime = await json("scan_entities", { center: { x: -4, z: 4 }, radius: 20 });
  assert.equal(nearSlime.entities[0].name, "SlimeBlob");
  assert.equal(nearSlime.entities[0].distance, 1);
});

test("inspect_entity lists and reads components", async () => {
  const listing = await json("inspect_entity", {});
  assert.ok(listing.components.includes("HealthCD"));
  const health = await json("inspect_entity", { id: "102:1", component: "HealthCD" });
  assert.deepEqual(health.data, { health: 30, maxHealth: 30 });
  const missing = await tool("inspect_entity", { id: "999:1" });
  assert.equal(missing.isError, true);
  assert.match(missing.text, /\[not_found\]/);
});

test("move_to arrives, and reports being stuck on a wall", async () => {
  const arrived = await json("move_to", { x: 2, z: 1 });
  assert.equal(arrived.arrived, true);
  assert.ok(arrived.distanceRemaining <= 0.3);

  // The wall column at x=5 blocks a straight walk east along z=1.
  const stuck = await json("move_to", { x: 8, z: 1, timeoutMs: 5000 });
  assert.equal(stuck.arrived, false);
  assert.equal(stuck.reason, "stuck");
  assert.ok(stuck.position.x < 5);
});

test("move walks for a duration and teleport relocates", async () => {
  await json("teleport", { x: 0, z: 0 });
  const moved = await json("move", { dx: 0, dz: 1, durationMs: 200 });
  assert.ok(moved.moved > 0.5 && moved.position.z > 0.5, JSON.stringify(moved));
  const blocked = await tool("teleport", { x: 5, z: 1 });
  assert.equal(blocked.isError, true);
});

test("mine_tile, place_item and interact change the mock world", async () => {
  await json("teleport", { x: 4, z: 0 });
  const tooFar = await tool("mine_tile", { target: { x: 10, z: 10 } });
  assert.match(tooFar.text, /\[out_of_reach\]/);

  await json("mine_tile", { target: { x: 5, z: 0 }, durationMs: 50 });
  assert.equal(mock.tileAt(5, 0), "ground");
  const afterMining = await json("get_inventory");
  assert.ok(afterMining.slots.some((slot: { name: string }) => slot.name === "CopperOre"));

  await json("place_item", { target: { x: 5, z: 0 }, slot: 2, durationMs: 50 });
  assert.equal(mock.tileAt(5, 0), "wall");
  const afterPlacing = await json("get_inventory");
  assert.equal(afterPlacing.slots.find((slot: { slot: number }) => slot.slot === 2).amount, 49);

  await json("teleport", { x: 1, z: 0 });
  const interaction = await json("interact", { durationMs: 50 });
  assert.equal(interaction.interactedWith, "InventoryChest");
});

test("invalid arguments are rejected before reaching the game", async () => {
  const result = await tool("scan_tiles", { radius: 500 });
  assert.equal(result.isError, true);
  const missing = await tool("move_to", { x: 1 });
  assert.equal(missing.isError, true);
});

test("not_in_world is reported with a hint", async () => {
  mock.inWorld = false;
  try {
    const result = await tool("get_player");
    assert.equal(result.isError, true);
    assert.match(result.text, /\[not_in_world\]/);
    assert.match(result.text, /load a world/i);
    assert.equal((await json("get_status")).inWorld, false);
  } finally {
    mock.inWorld = true;
  }
});

test("get_status explains a missing game instead of failing, and reconnects later", async () => {
  const lonely = new BridgeClient({ port: 1, connectTimeoutMs: 500 });
  const server = createServer(lonely);
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  const other = new Client({ name: "test2", version: "0" });
  await Promise.all([server.connect(serverTransport), other.connect(clientTransport)]);
  const status = await other.callTool({ name: "get_status", arguments: {} });
  assert.notEqual(status.isError, true);
  assert.equal(JSON.parse((status.content as { text: string }[])[0]!.text).connected, false);
  const player = await other.callTool({ name: "get_player", arguments: {} });
  assert.equal(player.isError, true);
  await other.close();

  // Game restarted on the same port: the next request reconnects without restarting the MCP server.
  const second = new MockGame();
  const port = await second.listen();
  const reconnecting = new BridgeClient({ port });
  assert.equal(((await reconnecting.request("status")) as { inWorld: boolean }).inWorld, true);
  await second.close();
  await assert.rejects(reconnecting.request("status"), /not reach|lost|closed/i);
  const third = new MockGame();
  await third.listen(port);
  assert.equal(((await reconnecting.request("status")) as { inWorld: boolean }).inWorld, true);
  reconnecting.close();
  await third.close();
});

test("a wrong token is refused", async () => {
  const guarded = new MockGame("secret");
  const port = await guarded.listen();
  const wrong = new BridgeClient({ port, token: "nope" });
  await assert.rejects(wrong.request("status"), /token/i);
  const right = new BridgeClient({ port, token: "secret" });
  await right.request("status");
  right.close();
  await guarded.close();
});

test("tile symbols stay unique", () => {
  const symbols = assignSymbols(["ground", "wall", "Ground", "lava", "none"]);
  assert.equal(new Set(symbols).size, symbols.length);
  assert.deepEqual(symbols.slice(0, 2), [".", "#"]);
  const map = renderTileMap({ origin: { x: -1, z: 10 }, width: 2, height: 2, types: ["ground", "wall"], grid: [0, 1, 1, 0] });
  assert.deepEqual(map.split("\n").slice(1, 3), ["z=11 |#.|", "z=10 |.#|"]);
});
