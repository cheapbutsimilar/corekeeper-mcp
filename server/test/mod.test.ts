import assert from "node:assert/strict";
import { spawn, type ChildProcess } from "node:child_process";
import { existsSync } from "node:fs";
import path from "node:path";
import { after, before, test } from "node:test";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { BridgeClient } from "../src/bridgeClient.js";
import { METHODS } from "../src/mockGame.js";
import { createServer } from "../src/tools.js";

// MCP client <-> MCP server <-> TCP <-> the REAL mod code (mod/CoreKeeperMCP), running in the
// dotnet harness against stub Unity/game APIs (mod/stubs) and a toy main loop.
// Proves the mod's logic and its agreement with the MCP server. It does NOT prove that the
// stubs match the real game: that part can only be checked in Core Keeper itself.

const here = path.dirname(fileURLToPath(import.meta.url));
const harnessDll = path.resolve(here, "../../../mod/harness/bin/Release/net8.0/BridgeHarness.dll");
const skip = existsSync(harnessDll) ? false : `harness not built (${harnessDll})`;

let child: ChildProcess;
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
  if (skip) return;
  const port = await new Promise<number>((resolve, reject) => {
    child = spawn("dotnet", [harnessDll, "--serve-game"], { stdio: ["ignore", "ignore", "pipe"] });
    let log = "";
    child.stderr!.on("data", (chunk: Buffer) => {
      log += chunk.toString();
      const match = /bridge listening on 127\.0\.0\.1:(\d+)/.exec(log);
      if (match) resolve(Number(match[1]));
    });
    child.on("error", reject);
    child.on("exit", (code) => reject(new Error(`harness exited early with code ${code}: ${log}`)));
  });
  bridge = new BridgeClient({ port });
  const server = createServer(bridge);
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  client = new Client({ name: "mod-test", version: "0" });
  await Promise.all([server.connect(serverTransport), client.connect(clientTransport)]);
});

after(async () => {
  await client?.close();
  bridge?.close();
  child?.kill();
});

test("status: the mod and the mock implement the same bridge methods", { skip }, async () => {
  const status = await json("get_status");
  assert.equal(status.connected, true);
  assert.equal(status.inWorld, true);
  assert.equal(status.isHost, false);
  assert.equal(status.modVersion, "0.1.0");
  assert.deepEqual([...status.methods].sort(), [...METHODS].sort());
});

test("get_player reads position and, by component name, health", { skip }, async () => {
  const player = await json("get_player");
  assert.deepEqual(player.tile, { x: 0, z: 0 });
  assert.equal(player.health, 87);
  assert.equal(player.maxHealth, 100);
  assert.match(player.entity, /^\d+:\d+$/);
  assert.equal(player.notes, undefined);
});

test("get_inventory reads the item buffer and skips empty slots", { skip }, async () => {
  const inventory = await json("get_inventory");
  assert.equal(inventory.size, 4);
  assert.deepEqual(
    inventory.slots.map((s: { slot: number; name: string; amount: number }) => [s.slot, s.name, s.amount]),
    [[0, "WoodPickaxe", 1], [1, "Torch", 20], [3, "WallDirtBlock", 50]],
  );
  assert.equal(inventory.slots[0].objectId, 300);
});

test("scan_tiles renders the real tile lookup", { skip }, async () => {
  const { text, isError } = await tool("scan_tiles", { radius: 6 });
  assert.equal(isError, false, text);
  const row = text.split("\n").find((line) => line.startsWith("z= 0 |"));
  assert.equal(row, "z= 0 |......@....*.|");
  const above = text.split("\n").find((line) => line.startsWith("z= 1 |"));
  assert.equal(above, "z= 1 |...........#.|");
  const raw = await json("scan_tiles", { radius: 2, center: { x: 12, z: 0 }, format: "json" });
  assert.deepEqual(raw.origin, { x: 10, z: -2 });
  assert.deepEqual(raw.types, ["ground", "wall", "none"]);
  assert.deepEqual(raw.grid.slice(0, 5), [0, 0, 1, 2, 2]);
});

test("scan_entities finds ghosts in the client world with tags, health and faction", { skip }, async () => {
  const all = await json("scan_entities");
  assert.deepEqual(all.entities.map((e: { name: string }) => e.name), ["Cow", "SlimeBlob"]);
  const cow = all.entities[0];
  assert.deepEqual(cow.tags, ["cattle"]);
  assert.equal(cow.health, 40);
  assert.equal(cow.objectId, 100);
  assert.deepEqual(cow.position, { x: 3, y: 0, z: 2 });
  assert.equal(all.entities[1].faction, "Enemy");

  const far = await json("scan_entities", { radius: 64, nameContains: "torch" });
  assert.equal(far.entities.length, 1);
  assert.equal(far.entities[0].amount, 3);
});

test("inspect_entity lists components and reads structs, buffers and tags by name", { skip }, async () => {
  const listing = await json("inspect_entity", { id: "player" });
  for (const name of ["ClientInputData", "ContainedObjectsBuffer", "GhostOwnerIsLocal", "HealthCD", "LocalTransform"]) {
    assert.ok(listing.components.includes(name), name);
  }
  const health = await json("inspect_entity", { component: "HealthCD" });
  assert.deepEqual({ kind: health.kind, data: health.data }, { kind: "component", data: { health: 87, maxHealth: 100 } });
  const buffer = await json("inspect_entity", { component: "ContainedObjectsBuffer" });
  assert.equal(buffer.kind, "buffer");
  assert.deepEqual(buffer.data[1], { objectData: { objectID: "Torch", amount: 20, variation: 0 } });
  assert.equal((await json("inspect_entity", { component: "GhostOwnerIsLocal" })).kind, "tag");

  const cowId = (await json("scan_entities", { nameContains: "cow" })).entities[0].id;
  const transform = await json("inspect_entity", { id: cowId, component: "LocalTransform" });
  assert.deepEqual(transform.data.Position, { x: 3, y: 0, z: 2 });

  assert.match((await tool("inspect_entity", { component: "NoSuchCD" })).text, /\[not_found\]/);
  assert.match((await tool("inspect_entity", { id: "9999:1" })).text, /\[not_found\]/);
  assert.match((await tool("inspect_entity", { id: "bogus" })).text, /\[invalid_params\]/);
});

test("move_to steers through injected input: arrives, then gets stuck on a wall", { skip }, async () => {
  const arrived = await json("move_to", { x: 2, z: 1 });
  assert.equal(arrived.reason, "arrived");
  assert.ok(arrived.distanceRemaining <= 0.3);

  const stuck = await json("move_to", { x: 8, z: 1, timeoutMs: 8000 });
  assert.equal(stuck.reason, "stuck");
  assert.ok(stuck.position.x < 5 && stuck.position.x > 3.5, JSON.stringify(stuck));

  // Input must be released afterwards: the player stays put.
  const before = await json("get_player");
  await new Promise((resolve) => setTimeout(resolve, 150));
  assert.deepEqual((await json("get_player")).position, before.position);
});

test("teleport, move and stop", { skip }, async () => {
  await json("teleport", { x: 0, z: 0 });
  await new Promise((resolve) => setTimeout(resolve, 50));
  assert.deepEqual((await json("get_player")).tile, { x: 0, z: 0 });

  const moved = await json("move", { dx: 0, dz: -1, durationMs: 250 });
  assert.ok(moved.moved > 0.8 && moved.position.z < -0.8, JSON.stringify(moved));

  // A long walk is cut short by stop; the pending call reports that it was interrupted.
  const walking = json("move", { dx: 1, dz: 0, durationMs: 5000 });
  await new Promise((resolve) => setTimeout(resolve, 100));
  await json("stop");
  assert.equal((await walking).interrupted, true);
  const before = await json("get_player");
  await new Promise((resolve) => setTimeout(resolve, 150));
  assert.deepEqual((await json("get_player")).position, before.position);
});

test("a newer move_to takes over from an older one", { skip }, async () => {
  await json("teleport", { x: 0, z: 0 });
  const first = json("move_to", { x: -4, z: 0 });
  await new Promise((resolve) => setTimeout(resolve, 100));
  const second = await json("move_to", { x: 0, z: 3 });
  assert.equal((await first).reason, "interrupted");
  assert.equal(second.reason, "arrived");
});

test("mine_tile / place_item / interact resolve button bindings by name and reach the input struct", { skip }, async () => {
  await json("teleport", { x: 0, z: 0 });
  await new Promise((resolve) => setTimeout(resolve, 50));

  const mined = await json("mine_tile", { target: { x: 5, z: 0 }, slot: 2, durationMs: 100 });
  assert.deepEqual(mined.warnings, []);
  assert.deepEqual(mined.applied, [
    'SetButtonState("Interact_Pressed",true) (first frame)',
    'SetButtonState("Interact_HeldDown",true)',
    'aimDirection = {"x":1,"y":0}',
    "equippedSlotIndex = 2",
  ]);
  let seen = (await json("inspect_entity", { component: "SimDebugCD" })).data;
  assert.equal(seen.buttonsSeen, 0b00011);
  assert.deepEqual([seen.aimX, seen.aimY, seen.slot], [1, 0, 2]);

  await json("place_item", { target: { x: 0, z: -3 }, slot: 3, durationMs: 100 });
  await json("interact", { durationMs: 100 });
  seen = (await json("inspect_entity", { component: "SimDebugCD" })).data;
  assert.equal(seen.buttonsSeen, 0b11111);
  assert.deepEqual([seen.aimX, seen.aimY, seen.slot], [0, -1, 3]);
});

test("overlapping actions: the older request does not clear the newer one's held input", { skip }, async () => {
  const live = async () => {
    const schema = await json("get_input_schema");
    const value = (name: string) => schema.fields.find((f: { name: string }) => f.name === name).value;
    return { slot: value("equippedSlotIndex"), buttons: value("buttons") };
  };

  // player.act: A would finish at 150 ms; B starts at 50 ms and must stay held until 800 ms.
  const first = json("mine_tile", { target: { x: 5, z: 0 }, slot: 4, durationMs: 150 });
  await new Promise((resolve) => setTimeout(resolve, 50));
  const second = json("place_item", { target: { x: 5, z: 0 }, slot: 5, durationMs: 750 });
  assert.equal((await first).interrupted, true);
  await new Promise((resolve) => setTimeout(resolve, 300));
  const during = await live();
  assert.equal(during.slot, 5);
  assert.equal(during.buttons & 0b01000, 0b01000, "SecondInteract_HeldDown should still be held");
  assert.equal((await second).interrupted, undefined);
  assert.equal((await live()).slot, 0, "input is released when the newer action ends");

  // input.raw has the same ownership rule.
  const rawFirst = json("raw_input", { ops: [{ field: "equippedSlotIndex", value: 8 }], durationMs: 150 });
  await new Promise((resolve) => setTimeout(resolve, 50));
  const rawSecond = json("raw_input", { ops: [{ field: "equippedSlotIndex", value: 9 }], durationMs: 750 });
  assert.equal((await rawFirst).interrupted, true);
  await new Promise((resolve) => setTimeout(resolve, 300));
  assert.equal((await live()).slot, 9);
  assert.equal((await rawSecond).interrupted, undefined);
  assert.equal((await live()).slot, 0);

  // stop releases held input and tells the pending request.
  const held = json("mine_tile", { target: { x: 5, z: 0 }, durationMs: 3000 });
  await new Promise((resolve) => setTimeout(resolve, 100));
  await json("stop");
  assert.equal((await held).interrupted, true);
  assert.equal((await live()).buttons, 0);
});

test("get_input_schema shows live fields, methods and enum values; raw_input sets them", { skip }, async () => {
  const schema = await json("get_input_schema");
  assert.equal(schema.type, "ClientInput");
  assert.equal(schema.valuesAreLive, true);
  assert.deepEqual(schema.fields.map((f: { name: string }) => f.name), ["movementDirection", "aimDirection", "equippedSlotIndex", "buttons"]);
  const setter = schema.methods.find((m: { name: string }) => m.name === "SetButtonState");
  assert.ok(setter.params[0].enumValues.includes("SecondInteract_HeldDown"));

  const raw = await json("raw_input", {
    ops: [{ field: "equippedSlotIndex", value: 7 }, { call: "SetButtonState", args: ["interact_helddown", true] }],
    durationMs: 100,
  });
  assert.deepEqual(raw.applied, ["equippedSlotIndex = 7", 'SetButtonState("interact_helddown",true)']);
  assert.equal((await json("inspect_entity", { component: "SimDebugCD" })).data.slot, 7);

  const unknown = await tool("raw_input", { ops: [{ field: "noSuchField", value: 1 }] });
  assert.match(unknown.text, /\[unsupported\].*Fields: movementDirection, aimDirection/s);
  const badEnum = await tool("raw_input", { ops: [{ call: "SetButtonState", args: ["Jump", true] }] });
  assert.match(badEnum.text, /\[invalid_params\].*Valid: Interact_Pressed/s);
  const badType = await tool("raw_input", { ops: [{ field: "equippedSlotIndex", value: "two" }] });
  assert.match(badType.text, /\[invalid_params\]/);
});
