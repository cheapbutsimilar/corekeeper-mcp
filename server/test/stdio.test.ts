import assert from "node:assert/strict";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { MockGame } from "../src/mockGame.js";

// Launches the built CLI the way Claude Code / Claude Desktop do: as a child process on stdio.

const entry = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../src/index.js");

test("the CLI serves MCP over stdio and reaches the bridge named by CKMCP_PORT", async () => {
  const mock = new MockGame();
  const port = await mock.listen();
  const transport = new StdioClientTransport({
    command: process.execPath,
    args: [entry],
    env: { ...(process.env as Record<string, string>), CKMCP_PORT: String(port) },
    stderr: "ignore",
  });
  const client = new Client({ name: "stdio-test", version: "0" });
  try {
    await client.connect(transport);
    assert.equal(client.getServerVersion()?.name, "corekeeper-mcp");
    assert.match(client.getInstructions() ?? "", /get_status/);
    assert.equal((await client.listTools()).tools.length, 15);
    const result = await client.callTool({ name: "get_player", arguments: {} });
    const player = JSON.parse((result.content as { text: string }[])[0]!.text);
    assert.deepEqual(player.tile, { x: 0, z: 0 });
  } finally {
    await client.close();
    await mock.close();
  }
});
