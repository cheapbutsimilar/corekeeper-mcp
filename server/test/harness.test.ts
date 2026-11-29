import assert from "node:assert/strict";
import { spawn, type ChildProcess } from "node:child_process";
import { existsSync } from "node:fs";
import net from "node:net";
import path from "node:path";
import { after, before, test } from "node:test";
import { fileURLToPath } from "node:url";
import { BridgeClient, BridgeError } from "../src/bridgeClient.js";

// Wire compatibility between this TypeScript client and the real C# bridge core
// (mod/CoreKeeperMCP/Bridge), hosted by the dotnet harness instead of the game.
// Build the harness first: dotnet build -c Release mod/harness

const here = path.dirname(fileURLToPath(import.meta.url));
const harnessDll = path.resolve(here, "../../../mod/harness/bin/Release/net8.0/BridgeHarness.dll");
const skip = existsSync(harnessDll) ? false : `harness not built (${harnessDll})`;

function startHarness(extraArgs: string[] = []): Promise<{ child: ChildProcess; port: number }> {
  return new Promise((resolve, reject) => {
    const child = spawn("dotnet", [harnessDll, "--serve", ...extraArgs], { stdio: ["ignore", "pipe", "inherit"] });
    let output = "";
    child.stdout!.on("data", (chunk: Buffer) => {
      output += chunk.toString();
      const match = /PORT (\d+)/.exec(output);
      if (match) resolve({ child, port: Number(match[1]) });
    });
    child.on("error", reject);
    child.on("exit", (code) => reject(new Error(`harness exited early with code ${code}`)));
  });
}

/** Sends raw bytes and reports what the server sent back before closing (or before `waitMs`). */
function rawExchange(port: number, payload: string, waitMs = 1500): Promise<{ received: string; closed: boolean }> {
  return new Promise((resolve) => {
    const socket = net.createConnection({ host: "127.0.0.1", port });
    let received = "";
    const timer = setTimeout(() => {
      socket.destroy();
      resolve({ received, closed: false });
    }, waitMs);
    socket.on("connect", () => socket.write(payload));
    socket.on("data", (chunk) => (received += chunk.toString()));
    socket.on("error", () => undefined);
    socket.on("close", () => {
      clearTimeout(timer);
      resolve({ received, closed: true });
    });
  });
}

let harness: { child: ChildProcess; port: number };
let bridge: BridgeClient;

before(async () => {
  if (skip) return;
  harness = await startHarness();
  bridge = new BridgeClient({ port: harness.port });
});

after(() => {
  bridge?.close();
  harness?.child.kill();
});

test("handshake and echo round-trip, including awkward strings", { skip }, async () => {
  const value = { text: "tab\t quote\" backslash\\ newline\n unicode é中  end", list: [1, 2.5, true, null], nested: { a: "b" } };
  const result = (await bridge.request("echo", { value })) as { value: unknown };
  assert.deepEqual(result.value, value);
  assert.equal(bridge.modVersion, "harness");
});

test("errors keep their code; unexpected exceptions become internal_error", { skip }, async () => {
  await assert.rejects(bridge.request("fail"), (e: BridgeError) => e.code === "not_in_world" && /No world/.test(e.message));
  await assert.rejects(bridge.request("crash"), (e: BridgeError) => e.code === "internal_error" && /boom/.test(e.message));
  await assert.rejects(bridge.request("nope"), (e: BridgeError) => e.code === "unknown_method");
});

test("deferred commands answer later without blocking other commands", { skip }, async () => {
  const started = Date.now();
  const slow = bridge.request("slow", { ms: 300 }) as Promise<{ waitedMs: number }>;
  const quick = (await bridge.request("echo", { value: "fast" })) as { value: string };
  assert.equal(quick.value, "fast");
  assert.ok(Date.now() - started < 250, "echo should not wait for the slow command");
  assert.ok((await slow).waitedMs >= 300);
});

test("a deferred command is cancelled when its client disconnects", { skip }, async () => {
  const before = ((await bridge.request("cancelCount")) as { cancelled: number }).cancelled;
  const leaving = new BridgeClient({ port: harness.port });
  const pending = leaving.request("slow", { ms: 60_000 });
  pending.catch(() => undefined);
  await new Promise((resolve) => setTimeout(resolve, 100));
  leaving.close();
  await new Promise((resolve) => setTimeout(resolve, 300));
  const afterCount = ((await bridge.request("cancelCount")) as { cancelled: number }).cancelled;
  assert.equal(afterCount, before + 1);
});

test("a connection whose first line is not the handshake is dropped silently", { skip }, async () => {
  // What a web page could send to this local port: the JSON body must never be executed.
  const http = await rawExchange(
    harness.port,
    'POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: text/plain\r\n\r\n{"id":1,"method":"echo","params":{"value":"pwned"}}\n',
  );
  assert.deepEqual(http, { received: "", closed: true });

  const noHello = await rawExchange(harness.port, '{"id":1,"method":"echo","params":{"value":"x"}}\n');
  assert.deepEqual(noHello, { received: "", closed: true });
});

test("a client that stops reading cannot stall the main loop and is disconnected", { skip }, async () => {
  // Responses are written by a background thread with a bounded queue, so a peer that never
  // reads must not block Pump() (the game's Update) once the TCP buffers are full.
  const stalled = net.createConnection({ host: "127.0.0.1", port: harness.port });
  let received = 0;
  let closed = false;
  stalled.on("data", (chunk) => (received += chunk.length));
  stalled.on("error", () => undefined);
  stalled.on("close", () => (closed = true));
  await new Promise((resolve) => stalled.once("connect", resolve));
  stalled.write('{"hello":"corekeeper-mcp","protocol":1}\n');
  await new Promise((resolve) => setTimeout(resolve, 100));
  stalled.pause(); // stop reading from here on

  const payload = "x".repeat(256 * 1024);
  const requests = 240; // about 60 MB of responses, far more than socket buffers hold
  for (let i = 0; i < requests; i++) stalled.write(JSON.stringify({ id: i, method: "echo", params: { value: payload } }) + "\n");

  // While those responses pile up, other clients must still be served promptly.
  for (let i = 0; i < 10; i++) {
    const started = Date.now();
    await bridge.request("echo", { value: i }, 2000);
    assert.ok(Date.now() - started < 1000, `main loop stalled for ${Date.now() - started} ms`);
    await new Promise((resolve) => setTimeout(resolve, 100));
  }

  // The stalled client is dropped instead of being buffered without limit.
  stalled.resume();
  const deadline = Date.now() + 10_000;
  while (!closed && Date.now() < deadline) await new Promise((resolve) => setTimeout(resolve, 50));
  stalled.destroy();
  assert.equal(closed, true, "stalled client should have been disconnected");
  assert.ok(received < requests * payload.length, "responses should have been cut off");
});

test("protocol mismatch is reported; malformed requests do not kill the connection", { skip }, async () => {
  const mismatch = await rawExchange(harness.port, '{"hello":"corekeeper-mcp","protocol":999}\n');
  assert.equal(mismatch.closed, true);
  assert.equal(JSON.parse(mismatch.received).code, "protocol_mismatch");

  const session = await rawExchange(
    harness.port,
    '{"hello":"corekeeper-mcp","protocol":1}\nnot json\n{"id":7}\n{"id":8,"method":"echo","params":{"value":1}}\n',
    600,
  );
  const lines = session.received.trim().split("\n").map((line) => JSON.parse(line));
  assert.equal(lines[0].event, "hello");
  assert.equal(lines[1].error.code, "parse_error");
  assert.equal(lines[2].error.code, "invalid_request");
  assert.deepEqual(lines[3], { id: 8, ok: true, result: { value: 1 } });
});

test("token is enforced when the bridge has one", { skip }, async () => {
  const guarded = await startHarness(["--token", "s3cret"]);
  try {
    await assert.rejects(new BridgeClient({ port: guarded.port }).request("echo"), (e: BridgeError) => e.code === "unauthorized");
    await assert.rejects(new BridgeClient({ port: guarded.port, token: "wrong" }).request("echo"), (e: BridgeError) => e.code === "unauthorized");
    const allowed = new BridgeClient({ port: guarded.port, token: "s3cret" });
    await allowed.request("echo", { value: 1 });
    allowed.close();
  } finally {
    guarded.child.kill();
  }
});
