#!/usr/bin/env node
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { BridgeClient, DEFAULT_PORT } from "./bridgeClient.js";
import { MockGame } from "./mockGame.js";
import { createServer, SERVER_VERSION } from "./tools.js";

const USAGE = `corekeeper-mcp ${SERVER_VERSION}

Usage:
  corekeeper-mcp [--host H] [--port N]   Run the MCP server on stdio (what MCP clients launch).
  corekeeper-mcp mock [--port N]         Run a fake game bridge for trying the tools without Core Keeper.

Environment:
  CKMCP_HOST   Bridge host (default 127.0.0.1)
  CKMCP_PORT   Bridge port (default ${DEFAULT_PORT}); must match the mod
  CKMCP_TOKEN  Shared secret, if the mod was started with one
`;

function option(argv: string[], name: string): string | undefined {
  const index = argv.indexOf(name);
  return index >= 0 ? argv[index + 1] : undefined;
}

function parsePort(value: string | undefined): number {
  if (value === undefined || value === "") return DEFAULT_PORT;
  const port = Number(value);
  if (!Number.isInteger(port) || port < 0 || port > 65535) {
    throw new Error(`Invalid port '${value}'`);
  }
  return port;
}

async function main(): Promise<void> {
  const argv = process.argv.slice(2);
  if (argv.includes("--help") || argv.includes("-h")) {
    process.stdout.write(USAGE);
    return;
  }

  const port = parsePort(option(argv, "--port") ?? process.env.CKMCP_PORT);
  const host = option(argv, "--host") ?? process.env.CKMCP_HOST ?? "127.0.0.1";
  const token = process.env.CKMCP_TOKEN || undefined;

  if (argv[0] === "mock") {
    const mock = new MockGame(token);
    const bound = await mock.listen(port, host);
    // stderr, so the output never mixes with an MCP stdio stream.
    process.stderr.write(`Mock Core Keeper bridge listening on ${host}:${bound}. Press Ctrl+C to stop.\n`);
    return;
  }

  // stdout belongs to the MCP protocol from here on; diagnostics go to stderr only.
  const bridge = new BridgeClient({ host, port, token });
  const server = createServer(bridge);
  await server.connect(new StdioServerTransport());
  process.stderr.write(`corekeeper-mcp ready; game bridge expected at ${bridge.address}\n`);
}

main().catch((error: Error) => {
  process.stderr.write(`corekeeper-mcp: ${error.message}\n`);
  process.exitCode = 1;
});
