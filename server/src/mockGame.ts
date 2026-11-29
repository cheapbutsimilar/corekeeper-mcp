import net from "node:net";
import { HELLO_MAGIC, PROTOCOL_VERSION } from "./bridgeClient.js";

/**
 * A stand-in for the in-game mod: speaks the same bridge protocol and simulates a tiny cave.
 * It exists so the MCP server can be developed, demoed and tested without Core Keeper.
 * It is NOT a model of real game rules; names and numbers here are made up.
 */

interface Vec2 {
  x: number;
  z: number;
}

interface MockEntity {
  id: string;
  objectId: number;
  name: string;
  position: Vec2;
  tags: string[];
  health?: number;
  maxHealth?: number;
  amount?: number;
}

interface Slot {
  objectId: number;
  name: string;
  amount: number;
  variation: number;
}

class MockError extends Error {
  constructor(
    readonly code: string,
    message: string,
  ) {
    super(message);
  }
}

type Params = Record<string, unknown>;
type Reply = (result: unknown) => void;

const WORLD_RADIUS = 20;
const WALK_SPEED = 6; // tiles per second
const REACH = 2.5;
const BLOCKING = new Set(["wall", "ore", "water", "none"]);

export const METHODS = [
  "status",
  "player.get",
  "player.inventory",
  "player.move",
  "player.moveTo",
  "player.stop",
  "player.teleport",
  "player.act",
  "world.tiles",
  "world.entities",
  "entity.inspect",
  "input.schema",
  "input.raw",
];

function num(params: Params, key: string, fallback?: number): number {
  const value = params[key];
  if (typeof value === "number" && Number.isFinite(value)) return value;
  if (value === undefined && fallback !== undefined) return fallback;
  throw new MockError("invalid_params", `'${key}' must be a number`);
}

function point(params: Params, key: string): Vec2 | undefined {
  const value = params[key];
  if (value === undefined || value === null) return undefined;
  if (typeof value !== "object") throw new MockError("invalid_params", `'${key}' must be an object with x and z`);
  return { x: num(value as Params, "x"), z: num(value as Params, "z") };
}

export class MockGame {
  /** Flip to false to simulate sitting in the main menu. */
  inWorld = true;

  private readonly server = net.createServer((socket) => this.accept(socket));
  private readonly sockets = new Set<net.Socket>();
  private readonly tiles = new Map<string, string>();
  private readonly player = { x: 0, z: 0, health: 100, maxHealth: 100 };
  private readonly inventory: (Slot | undefined)[] = [
    { objectId: 1, name: "WoodPickaxe", amount: 1, variation: 0 },
    { objectId: 2, name: "Torch", amount: 20, variation: 0 },
    { objectId: 3, name: "WallDirtBlock", amount: 50, variation: 0 },
  ];
  private readonly entities: MockEntity[] = [
    { id: "101:1", objectId: 900, name: "Cow", position: { x: 3, z: 2 }, tags: ["cattle"], health: 40, maxHealth: 40 },
    { id: "102:1", objectId: 901, name: "SlimeBlob", position: { x: -4, z: 5 }, tags: ["enemy"], health: 30, maxHealth: 30 },
    { id: "103:1", objectId: 902, name: "InventoryChest", position: { x: 1, z: -1 }, tags: ["interactable"] },
    { id: "104:1", objectId: 903, name: "CopperOre", position: { x: -2, z: -3 }, tags: ["dropped"], amount: 3 },
  ];
  private cancelMotion: (() => void) | undefined;

  constructor(private readonly token?: string) {
    for (let x = -WORLD_RADIUS; x <= WORLD_RADIUS; x++) {
      for (let z = -WORLD_RADIUS; z <= WORLD_RADIUS; z++) {
        const edge = Math.max(Math.abs(x), Math.abs(z)) === WORLD_RADIUS;
        this.tiles.set(`${x},${z}`, edge ? "wall" : "ground");
      }
    }
    for (let z = -2; z <= 2; z++) this.tiles.set(`5,${z}`, "wall"); // a wall east of spawn
    this.tiles.set("5,0", "ore");
    for (let x = -8; x <= -6; x++) for (let z = -8; z <= -6; z++) this.tiles.set(`${x},${z}`, "water");
  }

  listen(port = 0, host = "127.0.0.1"): Promise<number> {
    return new Promise((resolve, reject) => {
      this.server.once("error", reject);
      this.server.listen(port, host, () => resolve((this.server.address() as net.AddressInfo).port));
    });
  }

  close(): Promise<void> {
    this.cancelMotion?.();
    for (const socket of this.sockets) socket.destroy();
    return new Promise((resolve) => this.server.close(() => resolve()));
  }

  tileAt(x: number, z: number): string {
    return this.tiles.get(`${Math.round(x)},${Math.round(z)}`) ?? "none";
  }

  private accept(socket: net.Socket): void {
    this.sockets.add(socket);
    socket.setEncoding("utf8");
    socket.setNoDelay(true);
    let buffered = "";
    let greeted = false;
    const send = (message: unknown) => {
      if (!socket.destroyed) socket.write(JSON.stringify(message) + "\n");
    };

    socket.on("data", (chunk: string) => {
      buffered += chunk;
      let newline: number;
      while ((newline = buffered.indexOf("\n")) >= 0) {
        const line = buffered.slice(0, newline).trim();
        buffered = buffered.slice(newline + 1);
        if (line.length === 0) continue;

        let message: Params;
        try {
          message = JSON.parse(line) as Params;
        } catch {
          if (!greeted) return void socket.destroy();
          send({ id: null, ok: false, error: { code: "parse_error", message: "Invalid JSON" } });
          continue;
        }

        if (!greeted) {
          if (message.hello !== HELLO_MAGIC) return void socket.destroy();
          if (message.protocol !== PROTOCOL_VERSION) {
            send({ event: "error", code: "protocol_mismatch", message: `Mock speaks protocol ${PROTOCOL_VERSION}.` });
            return void socket.destroy();
          }
          if (this.token !== undefined && message.token !== this.token) {
            send({ event: "error", code: "unauthorized", message: "Missing or wrong token (CKMCP_TOKEN)." });
            return void socket.destroy();
          }
          greeted = true;
          send({ event: "hello", protocol: PROTOCOL_VERSION, mod: "mock" });
          continue;
        }

        const id = message.id;
        try {
          this.handle(String(message.method), (message.params ?? {}) as Params, (result) => send({ id, ok: true, result }), socket);
        } catch (error) {
          const code = error instanceof MockError ? error.code : "internal_error";
          send({ id, ok: false, error: { code, message: (error as Error).message } });
        }
      }
    });
    socket.on("error", () => socket.destroy());
    socket.on("close", () => this.sockets.delete(socket));
  }

  private handle(method: string, params: Params, reply: Reply, socket: net.Socket): void {
    if (method === "status") {
      return reply({ inWorld: this.inWorld, modVersion: "mock", protocol: PROTOCOL_VERSION, methods: METHODS, mock: true });
    }
    if (!METHODS.includes(method)) throw new MockError("unknown_method", `Unknown method '${method}'`);
    if (method === "input.schema") {
      return reply({
        type: "ClientInput",
        fields: [{ name: "movementDirection", type: "float2", value: { x: 0, y: 0 } }],
        methods: [],
        note: "Mock schema. The real one is read from the game by reflection.",
      });
    }
    if (!this.inWorld) throw new MockError("not_in_world", "No world is loaded. Load a world in Core Keeper first.");

    switch (method) {
      case "player.get":
        return reply(this.playerState());
      case "player.inventory":
        return reply({
          size: 30,
          equippedSlot: 0,
          slots: this.inventory.flatMap((slot, index) => (slot && slot.amount > 0 ? [{ slot: index, ...slot }] : [])),
        });
      case "player.stop":
        this.cancelMotion?.();
        return reply({ stopped: true });
      case "player.teleport": {
        const x = num(params, "x");
        const z = num(params, "z");
        if (BLOCKING.has(this.tileAt(x, z))) throw new MockError("blocked", `Tile (${x}, ${z}) is not walkable.`);
        this.cancelMotion?.();
        this.player.x = x;
        this.player.z = z;
        return reply({ queued: true, target: { x, z } });
      }
      case "player.move": {
        const dx = num(params, "dx");
        const dz = num(params, "dz");
        const length = Math.hypot(dx, dz);
        if (length < 1e-6) throw new MockError("invalid_params", "Direction must not be zero");
        const start = { x: this.player.x, z: this.player.z };
        const duration = Math.min(num(params, "durationMs", 500), 5000);
        return this.walk({ x: dx / length, z: dz / length }, duration, socket, () => false, () =>
          reply({ position: this.position(), moved: Math.hypot(this.player.x - start.x, this.player.z - start.z) }),
        );
      }
      case "player.moveTo": {
        const target = { x: num(params, "x"), z: num(params, "z") };
        const tolerance = num(params, "tolerance", 0.3);
        const remaining = () => Math.hypot(target.x - this.player.x, target.z - this.player.z);
        const finish = (reason: string) =>
          reply({ arrived: reason === "arrived", reason, position: this.position(), distanceRemaining: remaining() });
        if (remaining() <= tolerance) return finish("arrived");
        return this.walk(
          () => ({ x: (target.x - this.player.x) / remaining(), z: (target.z - this.player.z) / remaining() }),
          Math.min(num(params, "timeoutMs", 10_000), 30_000),
          socket,
          () => remaining() <= tolerance,
          (reason) => finish(reason),
          remaining,
        );
      }
      case "player.act":
        return this.act(params, reply);
      case "world.tiles":
        return reply(this.scanTiles(params));
      case "world.entities":
        return reply(this.scanEntities(params));
      case "entity.inspect":
        return reply(this.inspect(params));
      case "input.raw":
        return reply({ applied: [], errors: ["The mock does not simulate raw input."] });
    }
  }

  private position() {
    return { x: this.player.x, y: 0, z: this.player.z };
  }

  private playerState() {
    return {
      position: this.position(),
      tile: { x: Math.round(this.player.x), z: Math.round(this.player.z) },
      health: this.player.health,
      maxHealth: this.player.maxHealth,
    };
  }

  /**
   * Walks until `done()` or `durationMs`. With a `remaining` distance it also gives up as "stuck"
   * when that distance stops shrinking, which is the same rule the real mod uses for moveTo.
   */
  private walk(
    direction: Vec2 | (() => Vec2),
    durationMs: number,
    socket: net.Socket,
    done: () => boolean,
    finish: (reason: "arrived" | "timeout" | "stuck" | "stopped") => void,
    remaining?: () => number,
  ): void {
    this.cancelMotion?.();
    const tickMs = 10;
    let elapsed = 0;
    let best = remaining ? remaining() : 0;
    let sinceProgressMs = 0;
    const end = (reason: "arrived" | "timeout" | "stuck" | "stopped") => {
      clearInterval(timer);
      this.cancelMotion = undefined;
      finish(reason);
    };
    const timer = setInterval(() => {
      if (socket.destroyed) return end("stopped");
      elapsed += tickMs;
      const dir = typeof direction === "function" ? direction() : direction;
      const step = (WALK_SPEED * tickMs) / 1000;
      const nextX = this.player.x + dir.x * step;
      const nextZ = this.player.z + dir.z * step;
      // Slide along walls: try each axis on its own.
      if (!BLOCKING.has(this.tileAt(nextX, this.player.z))) this.player.x = nextX;
      if (!BLOCKING.has(this.tileAt(this.player.x, nextZ))) this.player.z = nextZ;
      if (done()) return end("arrived");
      if (remaining) {
        const now = remaining();
        if (now < best - 0.05) {
          best = now;
          sinceProgressMs = 0;
        } else {
          sinceProgressMs += tickMs;
          if (sinceProgressMs >= 400) return end("stuck");
        }
      }
      if (elapsed >= durationMs) return end("timeout");
    }, tickMs);
    this.cancelMotion = () => end("stopped");
  }

  private act(params: Params, reply: Reply): void {
    const action = String(params.action);
    const target = point(params, "target");
    const durationMs = Math.min(num(params, "durationMs", 50), 5000);
    const within = (p: Vec2) => Math.hypot(p.x - this.player.x, p.z - this.player.z) <= REACH;
    const result: Record<string, unknown> = { action, target, durationMs, applied: ["mock"], warnings: [] };

    if (action === "mine") {
      if (!target) throw new MockError("invalid_params", "'mine' needs a target tile");
      if (!within(target)) throw new MockError("out_of_reach", "Target tile is too far away; move next to it first.");
      const tile = this.tileAt(target.x, target.z);
      if (tile !== "wall" && tile !== "ore") throw new MockError("nothing_to_mine", `Tile is '${tile}', nothing to mine.`);
      this.tiles.set(`${Math.round(target.x)},${Math.round(target.z)}`, "ground");
      this.give(tile === "ore" ? { objectId: 903, name: "CopperOre", amount: 1, variation: 0 } : { objectId: 3, name: "WallDirtBlock", amount: 1, variation: 0 });
    } else if (action === "place") {
      if (!target) throw new MockError("invalid_params", "'place' needs a target tile");
      if (!within(target)) throw new MockError("out_of_reach", "Target tile is too far away; move next to it first.");
      const slot = this.inventory[num(params, "slot")];
      if (!slot || slot.amount <= 0) throw new MockError("empty_slot", "That inventory slot is empty.");
      if (slot.name !== "WallDirtBlock") throw new MockError("not_placeable", `${slot.name} cannot be placed in the mock.`);
      if (this.tileAt(target.x, target.z) !== "ground") throw new MockError("blocked", "Target tile is not free ground.");
      if (Math.round(target.x) === Math.round(this.player.x) && Math.round(target.z) === Math.round(this.player.z)) {
        throw new MockError("blocked", "Cannot place a wall on the tile the player stands on.");
      }
      slot.amount -= 1;
      this.tiles.set(`${Math.round(target.x)},${Math.round(target.z)}`, "wall");
    } else if (action === "interact") {
      const candidates = this.entities
        .filter((entity) => entity.tags.includes("interactable") && within(entity.position))
        .sort((a, b) => this.distance(a.position) - this.distance(b.position));
      const nearest = candidates[0];
      if (!nearest) throw new MockError("nothing_to_interact", "Nothing interactable within reach.");
      result.interactedWith = nearest.name;
    } else {
      throw new MockError("invalid_params", `Unknown action '${action}'`);
    }
    setTimeout(() => reply(result), durationMs);
  }

  private give(item: Slot): void {
    const existing = this.inventory.find((slot) => slot?.objectId === item.objectId);
    if (existing) existing.amount += item.amount;
    else this.inventory.push(item);
  }

  private distance(p: Vec2): number {
    return Math.hypot(p.x - this.player.x, p.z - this.player.z);
  }

  private scanTiles(params: Params) {
    const radius = Math.max(1, Math.min(Math.round(num(params, "radius", 8)), 24));
    const center = point(params, "center") ?? { x: this.player.x, z: this.player.z };
    const cx = Math.round(center.x);
    const cz = Math.round(center.z);
    const types: string[] = [];
    const grid: number[] = [];
    for (let z = cz - radius; z <= cz + radius; z++) {
      for (let x = cx - radius; x <= cx + radius; x++) {
        const type = this.tileAt(x, z);
        let index = types.indexOf(type);
        if (index < 0) index = types.push(type) - 1;
        grid.push(index);
      }
    }
    return { origin: { x: cx - radius, z: cz - radius }, width: radius * 2 + 1, height: radius * 2 + 1, types, grid };
  }

  private scanEntities(params: Params) {
    const radius = Math.min(num(params, "radius", 16), 64);
    const limit = Math.max(1, Math.min(Math.round(num(params, "limit", 50)), 200));
    const filter = typeof params.nameContains === "string" ? params.nameContains.toLowerCase() : undefined;
    // Like the real bridge: distances and the radius are measured from 'center', or from the player.
    const center = point(params, "center") ?? { x: this.player.x, z: this.player.z };
    const matches = this.entities
      .map((entity) => ({
        ...entity,
        position: { x: entity.position.x, y: 0, z: entity.position.z },
        distance: Math.hypot(entity.position.x - center.x, entity.position.z - center.z),
      }))
      .filter((entity) => entity.distance <= radius && (!filter || entity.name.toLowerCase().includes(filter)))
      .sort((a, b) => a.distance - b.distance);
    return { entities: matches.slice(0, limit), total: matches.length, truncated: matches.length > limit };
  }

  private inspect(params: Params) {
    const id = String(params.id ?? "player");
    const entity = this.entities.find((candidate) => candidate.id === id);
    if (id !== "player" && !entity) throw new MockError("not_found", `No entity with id '${id}'.`);
    const components: Record<string, unknown> = {
      LocalTransform: { Position: entity ? { x: entity.position.x, y: 0, z: entity.position.z } : this.position(), Scale: 1 },
      ObjectDataCD: { objectID: entity?.name ?? "Player", amount: entity?.amount ?? 1, variation: 0 },
    };
    const health = entity ? entity.health : this.player.health;
    if (health !== undefined) components.HealthCD = { health, maxHealth: entity ? entity.maxHealth : this.player.maxHealth };
    const component = params.component;
    if (component === undefined || component === null) return { id, components: Object.keys(components) };
    if (typeof component !== "string" || !(component in components)) {
      throw new MockError("not_found", `Entity has no component '${String(component)}'.`);
    }
    return { id, component, kind: "component", data: components[component] };
  }
}
