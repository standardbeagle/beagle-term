import net from "node:net";
import { EventEmitter } from "node:events";
import {
  createRequest,
  serializeRequest,
  parseMessage,
  isResponse,
  isNotification,
  type JsonRpcResponse,
} from "./jsonrpc.js";
import { TerminalError, ConnectionError, ConfigError } from "./errors.js";
import type { SessionInfo } from "./session.js";

/** Default timeout in milliseconds for a single RPC request. */
const DEFAULT_REQUEST_TIMEOUT_MS = 30_000;

/**
 * Notification emitted when the socket closes or errors, after every pending request has been
 * rejected.
 *
 * The client does NOT reconnect — deliberately, unlike the app's own frontend bridge, which
 * re-dials every 2s and replays a bounded queue. A library that silently re-dials hides a
 * connection lifetime its consumer may care about (the daemon it was talking to has been
 * replaced, and every session id it holds is stale). So the lifetime is reported instead, and a
 * consumer that wants reconnection implements the policy it wants on top of `connect()`.
 *
 * ```ts
 * client.on(DISCONNECTED_EVENT, () => reconnectWithYourOwnPolicy());
 * ```
 */
export const DISCONNECTED_EVENT = "client:disconnected";

/** Environment variable name for the socket path. */
const ENV_SOCKET_PATH = "BEAGLE_TERMINAL_SOCKET";

/** Environment variable name for the auth key. */
const ENV_AUTH_KEY = "BEAGLE_TERMINAL_AUTH";

/**
 * Pending request state: the resolve/reject pair keyed by request ID.
 */
interface PendingRequest {
  resolve: (result: unknown) => void;
  reject: (error: Error) => void;
  timer: ReturnType<typeof setTimeout>;
}

/**
 * Options for configuring the TerminalClient connection.
 */
export interface ConnectOptions {
  /** Filesystem path to the Unix domain socket. */
  socketPath?: string;
  /** Authentication key for the terminal socket. */
  authKey?: string;
  /** Timeout in milliseconds for individual RPC requests. Defaults to 30000. */
  requestTimeout?: number;
}

/**
 * Client for the BeagleTerm Terminal Socket Protocol.
 *
 * Communicates over a Unix domain socket using JSON-RPC 2.0 with
 * newline-delimited JSON framing. Handles authentication, request/response
 * correlation, and server-initiated notifications.
 *
 * @example
 * ```ts
 * import { TerminalClient } from "@beagleterm/sdk";
 *
 * const client = await TerminalClient.connect();
 * const info = await client.getSessionInfo();
 * console.log("Session:", info.sessionId);
 * client.close();
 * ```
 */
export class TerminalClient {
  private readonly socket: net.Socket;
  private readonly emitter = new EventEmitter();
  private readonly pending = new Map<number, PendingRequest>();
  private readonly requestTimeout: number;
  private nextId = 1;
  private buffer = "";
  private closed = false;

  private constructor(socket: net.Socket, requestTimeout: number) {
    this.socket = socket;
    this.requestTimeout = requestTimeout;

    this.socket.setEncoding("utf8");

    this.socket.on("data", (chunk: string) => {
      this.onData(chunk);
    });

    this.socket.on("close", () => {
      this.onClose();
    });

    this.socket.on("error", (err: Error) => {
      this.onError(err);
    });
  }

  /**
   * Connect to the BeagleTerm terminal socket and authenticate.
   *
   * When called without arguments, reads the socket path from
   * `BEAGLE_TERMINAL_SOCKET` and the auth key from `BEAGLE_TERMINAL_AUTH`.
   *
   * @param options - Optional connection parameters. If omitted, environment variables are used.
   * @returns A connected and authenticated TerminalClient.
   * @throws {ConfigError} If required environment variables are missing.
   * @throws {ConnectionError} If the socket connection fails.
   * @throws {TerminalError} If authentication fails.
   */
  static async connect(options?: ConnectOptions): Promise<TerminalClient>;

  /**
   * Connect to a specific socket path with an explicit auth key.
   *
   * @param socketPath - Filesystem path to the Unix domain socket.
   * @param authKey - Authentication key for the terminal socket.
   * @returns A connected and authenticated TerminalClient.
   */
  static async connect(socketPath: string, authKey: string): Promise<TerminalClient>;

  static async connect(
    socketPathOrOptions?: string | ConnectOptions,
    authKeyArg?: string,
  ): Promise<TerminalClient> {
    let socketPath: string;
    let authKey: string;
    let requestTimeout = DEFAULT_REQUEST_TIMEOUT_MS;

    if (typeof socketPathOrOptions === "string") {
      socketPath = socketPathOrOptions;
      authKey = authKeyArg!;
    } else {
      const opts = socketPathOrOptions ?? {};
      requestTimeout = opts.requestTimeout ?? DEFAULT_REQUEST_TIMEOUT_MS;

      socketPath =
        opts.socketPath ?? process.env[ENV_SOCKET_PATH] ?? "";
      authKey =
        opts.authKey ?? process.env[ENV_AUTH_KEY] ?? "";

      if (!socketPath) {
        throw new ConfigError(
          `Missing socket path. Set the ${ENV_SOCKET_PATH} environment variable or pass socketPath in options.`,
        );
      }
      if (!authKey) {
        throw new ConfigError(
          `Missing auth key. Set the ${ENV_AUTH_KEY} environment variable or pass authKey in options.`,
        );
      }
    }

    const socket = await new Promise<net.Socket>((resolve, reject) => {
      const s = net.createConnection({ path: socketPath }, () => {
        resolve(s);
      });
      s.on("error", (err: Error) => {
        reject(new ConnectionError(`Failed to connect to ${socketPath}: ${err.message}`, { cause: err }));
      });
    });

    const client = new TerminalClient(socket, requestTimeout);

    // Authenticate immediately
    try {
      const result = (await client.request("auth", { key: authKey })) as { authenticated: boolean };
      if (!result.authenticated) {
        client.close();
        throw new TerminalError(-32001, "Authentication failed");
      }
    } catch (err) {
      client.close();
      throw err;
    }

    return client;
  }

  /**
   * Send a JSON-RPC request and wait for the response.
   *
   * @param method - The RPC method name.
   * @param params - Optional parameters for the method.
   * @returns The result field from the JSON-RPC response.
   * @throws {TerminalError} If the server returns an error response.
   * @throws {ConnectionError} If the connection is closed before a response arrives.
   */
  async request(method: string, params?: unknown): Promise<unknown> {
    if (this.closed) {
      throw new ConnectionError("Connection is closed");
    }

    const id = this.nextId++;
    const rpcRequest = createRequest(method, params, id);
    const data = serializeRequest(rpcRequest);

    return new Promise<unknown>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new ConnectionError(`Request ${method} (id=${id}) timed out after ${this.requestTimeout}ms`));
      }, this.requestTimeout);

      this.pending.set(id, { resolve, reject, timer });

      this.socket.write(data, (err) => {
        if (err) {
          this.pending.delete(id);
          clearTimeout(timer);
          reject(new ConnectionError(`Failed to write to socket: ${err.message}`, { cause: err }));
        }
      });
    });
  }

  /**
   * Register a handler for server-initiated notifications.
   *
   * @param method - The notification method name (e.g. `"event.delivery"`, `"iframe.message"`).
   * @param handler - Callback invoked with the notification params.
   */
  on(method: string, handler: (params: unknown) => void): void {
    this.emitter.on(method, handler);
  }

  /**
   * Remove a specific notification handler.
   *
   * @param method - The notification method name.
   * @param handler - The handler to remove.
   */
  off(method: string, handler: (params: unknown) => void): void {
    this.emitter.off(method, handler);
  }

  /**
   * Register a one-time handler for a server-initiated notification.
   *
   * @param method - The notification method name.
   * @param handler - Callback invoked once with the notification params.
   */
  once(method: string, handler: (params: unknown) => void): void {
    this.emitter.once(method, handler);
  }

  /**
   * Remove all handlers for a given notification method, or all handlers entirely.
   *
   * @param method - Optional notification method name. If omitted, all handlers are removed.
   */
  removeAllListeners(method?: string): void {
    if (method !== undefined) {
      this.emitter.removeAllListeners(method);
    } else {
      this.emitter.removeAllListeners();
    }
  }

  // -- Convenience methods that wrap the feature modules --

  /**
   * Get information about the current terminal session.
   *
   * @returns Session information including session ID, socket path, and client count.
   */
  async getSessionInfo(): Promise<SessionInfo> {
    return (await this.request("session.info")) as SessionInfo;
  }

  /**
   * Request an iframe in srcdoc mode with inline HTML content.
   *
   * @param content - The HTML content for the iframe.
   * @param title - Optional title for the iframe panel.
   */
  async requestSrcDoc(content: string, title?: string): Promise<void> {
    const { requestSrcDoc } = await import("./iframe.js");
    await requestSrcDoc(this, content, title);
  }

  /**
   * Request an iframe in src mode pointing to a localhost URL.
   *
   * @param url - The localhost URL for the iframe.
   * @param title - Optional title for the iframe panel.
   */
  async requestSrc(url: string, title?: string): Promise<void> {
    const { requestSrc } = await import("./iframe.js");
    await requestSrc(this, url, title);
  }

  /**
   * Release the iframe, returning the terminal to its normal state.
   */
  async releaseIframe(): Promise<void> {
    const { releaseIframe } = await import("./iframe.js");
    await releaseIframe(this);
  }

  /**
   * Send a postMessage to the iframe.
   *
   * @param data - The data to send.
   */
  async postMessageToIframe(data: unknown): Promise<void> {
    const { postMessageToIframe } = await import("./iframe.js");
    await postMessageToIframe(this, data);
  }

  /**
   * Register a handler for messages received from the iframe.
   *
   * @param handler - Callback invoked with the message data.
   * @returns A function that removes exactly this handler (the registered listener is a
   *   private unwrapping closure, so `off("iframe.message", handler)` cannot find it).
   */
  onIframeMessage(handler: (data: unknown) => void): () => void {
    const wrapper = (params: unknown): void => {
      const p = params as { data?: unknown } | undefined;
      handler(p?.data);
    };
    this.on("iframe.message", wrapper);
    return () => this.off("iframe.message", wrapper);
  }

  /**
   * Publish an event to the terminal event hub.
   *
   * @param topic - The event topic.
   * @param data - Optional event payload.
   */
  async publish(topic: string, data?: unknown): Promise<void> {
    const { publish } = await import("./events.js");
    await publish(this, topic, data);
  }

  /**
   * Subscribe to events on a given topic.
   *
   * @param topic - The event topic.
   * @param handler - Callback invoked when an event is delivered.
   * @returns A function that removes this subscription's local handler and, once no other
   *   subscription on this client still holds the topic, unsubscribes it on the server.
   */
  async subscribe(topic: string, handler: (data: unknown) => void): Promise<() => Promise<void>> {
    const { subscribe } = await import("./events.js");
    return await subscribe(this, topic, handler);
  }

  /**
   * Unsubscribe from events on a given topic on the server. Local handlers registered by
   * `subscribe()` stay registered — use the function `subscribe()` returned to remove both.
   *
   * @param topic - The event topic.
   */
  async unsubscribe(topic: string): Promise<void> {
    const { unsubscribe } = await import("./events.js");
    await unsubscribe(this, topic);
  }

  /**
   * Start a background process.
   *
   * @param command - The command to execute.
   * @param args - Optional arguments.
   * @param cwd - Optional working directory.
   * @returns The request ID assigned to this background process.
   */
  async startBackground(command: string, args?: string[], cwd?: string): Promise<string> {
    const { startBackground } = await import("./background.js");
    return startBackground(this, command, args, cwd);
  }

  /**
   * Close the socket connection.
   *
   * Outstanding requests will be rejected with a ConnectionError.
   */
  close(): void {
    if (this.closed) {
      return;
    }
    this.closed = true;
    this.socket.destroy();
    this.rejectAllPending("Connection closed");
  }

  /** Whether the connection has been closed. */
  get isClosed(): boolean {
    return this.closed;
  }

  // -- Internal --

  /**
   * Handles incoming data from the socket, buffering partial lines
   * and dispatching complete newline-delimited JSON messages.
   */
  private onData(chunk: string): void {
    this.buffer += chunk;

    let newlineIndex: number;
    while ((newlineIndex = this.buffer.indexOf("\n")) !== -1) {
      const line = this.buffer.slice(0, newlineIndex);
      this.buffer = this.buffer.slice(newlineIndex + 1);

      if (line.trim().length === 0) {
        continue;
      }

      const message = parseMessage(line);
      if (message === null) {
        continue;
      }

      if (isResponse(message)) {
        this.handleResponse(message);
      } else if (isNotification(message)) {
        this.handleNotification(message);
      }
    }
  }

  /**
   * Resolves or rejects the pending request matching this response.
   */
  private handleResponse(response: JsonRpcResponse): void {
    const id = typeof response.id === "number" ? response.id : parseInt(response.id as string, 10);
    const pending = this.pending.get(id);
    if (!pending) {
      return;
    }

    this.pending.delete(id);
    clearTimeout(pending.timer);

    if (response.error) {
      pending.reject(TerminalError.fromJsonRpcError(response.error));
    } else {
      pending.resolve(response.result);
    }
  }

  /**
   * Emits the notification to local event handlers.
   */
  private handleNotification(notification: { method: string; params?: unknown }): void {
    this.emitter.emit(notification.method, notification.params);
  }

  /**
   * Handles socket close: reject all pending requests.
   */
  private onClose(): void {
    if (!this.closed) {
      this.closed = true;
    }
    this.rejectAllPending("Connection closed by server");
    // After the rejections, so a handler that reconnects cannot observe a half-settled client.
    this.emitter.emit(DISCONNECTED_EVENT, { reason: "closed" });
  }

  /**
   * Handles socket errors: reject all pending requests.
   */
  private onError(err: Error): void {
    this.rejectAllPending(`Socket error: ${err.message}`);
    this.emitter.emit(DISCONNECTED_EVENT, { reason: "error", message: err.message });
  }

  /**
   * Rejects all pending requests with a ConnectionError.
   */
  private rejectAllPending(reason: string): void {
    for (const [id, pending] of this.pending) {
      clearTimeout(pending.timer);
      pending.reject(new ConnectionError(reason));
    }
    this.pending.clear();
  }
}
