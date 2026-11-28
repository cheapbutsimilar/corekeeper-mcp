import net from "node:net";

/** Version of the line protocol spoken with the in-game mod. Must match BridgeServer.ProtocolVersion. */
export const PROTOCOL_VERSION = 1;
export const HELLO_MAGIC = "corekeeper-mcp";
export const DEFAULT_PORT = 8765;

export class BridgeError extends Error {
  constructor(
    readonly code: string,
    message: string,
  ) {
    super(message);
    this.name = "BridgeError";
  }
}

export interface BridgeOptions {
  host?: string;
  port?: number;
  token?: string;
  /** How long to wait for the TCP connection and handshake. */
  connectTimeoutMs?: number;
}

interface Waiter {
  resolve: (value: unknown) => void;
  reject: (error: Error) => void;
  timer: NodeJS.Timeout;
}

interface Connection {
  socket: net.Socket;
  modVersion: string;
}

/**
 * Client for the mod's loopback TCP bridge: one JSON object per line.
 * Connects lazily and reconnects on the next request after the game was closed or restarted,
 * so the MCP server can be started before the game.
 */
export class BridgeClient {
  private readonly host: string;
  private readonly port: number;
  private readonly token: string | undefined;
  private readonly connectTimeoutMs: number;
  private connection: Connection | undefined;
  private connecting: Promise<Connection> | undefined;
  private readonly waiters = new Map<number, Waiter>();
  private nextId = 1;

  constructor(options: BridgeOptions = {}) {
    this.host = options.host ?? "127.0.0.1";
    this.port = options.port ?? DEFAULT_PORT;
    this.token = options.token;
    this.connectTimeoutMs = options.connectTimeoutMs ?? 3000;
  }

  get address(): string {
    return `${this.host}:${this.port}`;
  }

  get modVersion(): string | undefined {
    return this.connection?.modVersion;
  }

  async request<T = unknown>(method: string, params: Record<string, unknown> = {}, timeoutMs = 10_000): Promise<T> {
    const { socket } = await this.connect();
    const id = this.nextId++;
    return new Promise<T>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.waiters.delete(id);
        reject(new BridgeError("timeout", `The game did not answer '${method}' within ${timeoutMs} ms.`));
      }, timeoutMs);
      this.waiters.set(id, { resolve: resolve as (value: unknown) => void, reject, timer });
      socket.write(JSON.stringify({ id, method, params }) + "\n");
    });
  }

  close(): void {
    this.connection?.socket.destroy();
    this.connection = undefined;
  }

  private connect(): Promise<Connection> {
    if (this.connection) return Promise.resolve(this.connection);
    this.connecting ??= this.open().finally(() => {
      this.connecting = undefined;
    });
    return this.connecting;
  }

  private open(): Promise<Connection> {
    return new Promise<Connection>((resolve, reject) => {
      const socket = net.createConnection({ host: this.host, port: this.port });
      socket.setNoDelay(true);
      let settled = false;
      let buffered = "";

      const fail = (error: BridgeError) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        socket.destroy();
        reject(error);
      };

      const timer = setTimeout(
        () => fail(new BridgeError("not_connected", `Timed out connecting to the Core Keeper mod at ${this.address}.`)),
        this.connectTimeoutMs,
      );

      socket.on("connect", () => {
        socket.write(JSON.stringify({ hello: HELLO_MAGIC, protocol: PROTOCOL_VERSION, token: this.token }) + "\n");
      });

      socket.setEncoding("utf8");
      socket.on("data", (chunk: string) => {
        buffered += chunk;
        let newline: number;
        while ((newline = buffered.indexOf("\n")) >= 0) {
          const line = buffered.slice(0, newline).trim();
          buffered = buffered.slice(newline + 1);
          if (line.length === 0) continue;
          let message: Record<string, unknown>;
          try {
            message = JSON.parse(line) as Record<string, unknown>;
          } catch {
            continue;
          }

          if (!settled) {
            if (message.event === "hello") {
              settled = true;
              clearTimeout(timer);
              this.connection = { socket, modVersion: String(message.mod ?? "unknown") };
              resolve(this.connection);
            } else if (message.event === "error") {
              fail(new BridgeError(String(message.code ?? "handshake_failed"), String(message.message ?? "Handshake failed.")));
            }
            continue;
          }
          this.dispatch(message);
        }
      });

      socket.on("error", (error: NodeJS.ErrnoException) => {
        fail(
          new BridgeError(
            "not_connected",
            `Cannot reach the Core Keeper mod at ${this.address} (${error.code ?? error.message}). ` +
              "Is the game running with the CoreKeeperMCP mod loaded?",
          ),
        );
      });

      socket.on("close", () => {
        fail(new BridgeError("not_connected", `The Core Keeper mod at ${this.address} closed the connection during the handshake.`));
        if (this.connection?.socket === socket) this.connection = undefined;
        for (const [id, waiter] of this.waiters) {
          clearTimeout(waiter.timer);
          waiter.reject(new BridgeError("not_connected", "The connection to the game was lost before it answered."));
          this.waiters.delete(id);
        }
      });
    });
  }

  private dispatch(message: Record<string, unknown>): void {
    if (typeof message.id !== "number") return;
    const waiter = this.waiters.get(message.id);
    if (!waiter) return;
    this.waiters.delete(message.id);
    clearTimeout(waiter.timer);
    if (message.ok === true) {
      waiter.resolve(message.result);
    } else {
      const error = (message.error ?? {}) as { code?: unknown; message?: unknown };
      waiter.reject(new BridgeError(String(error.code ?? "error"), String(error.message ?? "The game reported an error.")));
    }
  }
}
