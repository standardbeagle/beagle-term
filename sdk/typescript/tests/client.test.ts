import { describe, it, before, after, beforeEach, afterEach } from "node:test";
import assert from "node:assert/strict";
import net from "node:net";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { TerminalClient, TerminalError, ConnectionError, ConfigError, ErrorCodes, DISCONNECTED_EVENT } from "../src/index.js";

// -- Mock server infrastructure --

const AUTH_KEY = "test-auth-key-abc123";

interface MockServerState {
  server: net.Server;
  socketPath: string;
  clients: net.Socket[];
  /** Topics each connection has subscribed to on the server, as the real event hub tracks them. */
  subscriptions: Map<net.Socket, Set<string>>;
  /** Every `event.unsubscribe` the server received, in order. */
  unsubscribeCalls: string[];
}

/**
 * Creates a mock BeagleTerm terminal socket server for testing.
 * Implements the JSON-RPC 2.0 protocol with newline-delimited JSON.
 */
function createMockServer(handler?: (method: string, params: unknown, id: number | string) => unknown): Promise<MockServerState> {
  return new Promise((resolve, reject) => {
    const socketPath = path.join(os.tmpdir(), `beagle-test-${process.pid}-${Date.now()}.sock`);

    // Clean up stale socket
    try { fs.unlinkSync(socketPath); } catch { /* ignore */ }

    const clients: net.Socket[] = [];
    const subscriptions = new Map<net.Socket, Set<string>>();
    const unsubscribeCalls: string[] = [];
    const server = net.createServer((socket) => {
      clients.push(socket);
      subscriptions.set(socket, new Set());
      let buffer = "";
      let authenticated = false;

      socket.setEncoding("utf8");
      socket.on("data", (chunk: string) => {
        buffer += chunk;
        let newlineIndex: number;
        while ((newlineIndex = buffer.indexOf("\n")) !== -1) {
          const line = buffer.slice(0, newlineIndex);
          buffer = buffer.slice(newlineIndex + 1);
          if (line.trim().length === 0) continue;

          let parsed: { jsonrpc: string; method: string; params?: unknown; id?: number | string };
          try {
            parsed = JSON.parse(line);
          } catch {
            const errResp = JSON.stringify({
              jsonrpc: "2.0",
              id: null,
              error: { code: ErrorCodes.ParseError, message: "Parse error" },
            });
            socket.write(errResp + "\n");
            continue;
          }

          if (parsed.jsonrpc !== "2.0" || !parsed.method) {
            const errResp = JSON.stringify({
              jsonrpc: "2.0",
              id: parsed.id ?? null,
              error: { code: ErrorCodes.InvalidRequest, message: "Invalid request" },
            });
            socket.write(errResp + "\n");
            continue;
          }

          // Auth gate
          if (!authenticated && parsed.method !== "auth") {
            const errResp = JSON.stringify({
              jsonrpc: "2.0",
              id: parsed.id,
              error: { code: ErrorCodes.AuthRequired, message: "Authentication required" },
            });
            socket.write(errResp + "\n");
            continue;
          }

          // Custom handler override
          if (handler && parsed.method !== "auth") {
            try {
              const result = handler(parsed.method, parsed.params, parsed.id!);
              const resp = JSON.stringify({ jsonrpc: "2.0", id: parsed.id, result });
              socket.write(resp + "\n");
            } catch (e) {
              const errResp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                error: { code: -32603, message: (e as Error).message },
              });
              socket.write(errResp + "\n");
            }
            continue;
          }

          // Default method dispatch
          switch (parsed.method) {
            case "auth": {
              const p = parsed.params as { key?: string } | undefined;
              if (p?.key === AUTH_KEY) {
                authenticated = true;
                const resp = JSON.stringify({
                  jsonrpc: "2.0",
                  id: parsed.id,
                  result: { authenticated: true },
                });
                socket.write(resp + "\n");
              } else {
                const errResp = JSON.stringify({
                  jsonrpc: "2.0",
                  id: parsed.id,
                  error: { code: ErrorCodes.AuthFailed, message: "Authentication failed" },
                });
                socket.write(errResp + "\n");
              }
              break;
            }
            case "session.info": {
              const resp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                result: {
                  sessionId: "test-session-001",
                  socketPath,
                  connectedClients: clients.length,
                },
              });
              socket.write(resp + "\n");
              break;
            }
            case "iframe.request": {
              const resp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                result: { requested: true },
              });
              socket.write(resp + "\n");
              break;
            }
            case "iframe.release": {
              const resp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                result: { released: true },
              });
              socket.write(resp + "\n");
              break;
            }
            case "iframe.postMessage": {
              const resp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                result: { sent: true },
              });
              socket.write(resp + "\n");
              break;
            }
            case "background.start": {
              const resp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                result: { requestId: "bg-req-001" },
              });
              socket.write(resp + "\n");
              break;
            }
            case "event.publish": {
              const resp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                result: { published: true },
              });
              socket.write(resp + "\n");
              break;
            }
            case "event.subscribe": {
              const p = parsed.params as { topic?: string } | undefined;
              if (p?.topic) subscriptions.get(socket)?.add(p.topic);
              const resp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                result: { subscribed: p?.topic },
              });
              socket.write(resp + "\n");
              break;
            }
            case "event.unsubscribe": {
              const p = parsed.params as { topic?: string } | undefined;
              if (p?.topic) {
                unsubscribeCalls.push(p.topic);
                subscriptions.get(socket)?.delete(p.topic);
              }
              const resp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                result: { unsubscribed: p?.topic },
              });
              socket.write(resp + "\n");
              break;
            }
            default: {
              const errResp = JSON.stringify({
                jsonrpc: "2.0",
                id: parsed.id,
                error: { code: ErrorCodes.MethodNotFound, message: `Method '${parsed.method}' not found` },
              });
              socket.write(errResp + "\n");
              break;
            }
          }
        }
      });

      socket.on("close", () => {
        const idx = clients.indexOf(socket);
        if (idx !== -1) clients.splice(idx, 1);
        subscriptions.delete(socket);
      });
    });

    server.on("error", reject);
    server.listen(socketPath, () => {
      resolve({ server, socketPath, clients, subscriptions, unsubscribeCalls });
    });
  });
}

function closeMockServer(state: MockServerState): Promise<void> {
  return new Promise<void>((resolve) => {
    for (const c of state.clients) {
      c.destroy();
    }
    state.server.close(() => {
      try { fs.unlinkSync(state.socketPath); } catch { /* ignore */ }
      resolve();
    });
  });
}

/**
 * Sends a JSON-RPC notification from the server to the first connected client.
 */
function sendNotification(state: MockServerState, method: string, params?: unknown): void {
  const msg: Record<string, unknown> = { jsonrpc: "2.0", method };
  if (params !== undefined) {
    msg.params = params;
  }
  const data = JSON.stringify(msg) + "\n";
  for (const client of state.clients) {
    client.write(data);
  }
}

/**
 * Delivers an event the way the real hub does: only to connections that are subscribed to the
 * topic on the SERVER. `sendNotification` writes to every client regardless, which is what let a
 * dispose that unsubscribed the whole topic look harmless to a sibling subscription.
 */
function deliverEvent(state: MockServerState, topic: string, data: unknown): void {
  const msg = JSON.stringify({ jsonrpc: "2.0", method: "event.delivery", params: { topic, data } }) + "\n";
  for (const client of state.clients) {
    if (state.subscriptions.get(client)?.has(topic)) client.write(msg);
  }
}

// -- Tests --

describe("TerminalClient", () => {
  let mockServer: MockServerState;

  before(async () => {
    mockServer = await createMockServer();
  });

  after(async () => {
    await closeMockServer(mockServer);
  });

  describe("connect", () => {
    it("should connect and authenticate with explicit path and key", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
      assert.equal(client.isClosed, false);
      client.close();
    });

    it("should connect and authenticate with options object", async () => {
      const client = await TerminalClient.connect({
        socketPath: mockServer.socketPath,
        authKey: AUTH_KEY,
      });
      assert.equal(client.isClosed, false);
      client.close();
    });

    it("should connect using environment variables", async () => {
      const origSocket = process.env[`BEAGLE_TERMINAL_SOCKET`];
      const origAuth = process.env[`BEAGLE_TERMINAL_AUTH`];

      try {
        process.env.BEAGLE_TERMINAL_SOCKET = mockServer.socketPath;
        process.env.BEAGLE_TERMINAL_AUTH = AUTH_KEY;

        const client = await TerminalClient.connect();
        assert.equal(client.isClosed, false);
        client.close();
      } finally {
        // Restore
        if (origSocket !== undefined) process.env.BEAGLE_TERMINAL_SOCKET = origSocket;
        else delete process.env.BEAGLE_TERMINAL_SOCKET;
        if (origAuth !== undefined) process.env.BEAGLE_TERMINAL_AUTH = origAuth;
        else delete process.env.BEAGLE_TERMINAL_AUTH;
      }
    });

    it("should throw ConfigError when socket path is missing", async () => {
      const origSocket = process.env.BEAGLE_TERMINAL_SOCKET;
      const origAuth = process.env.BEAGLE_TERMINAL_AUTH;

      try {
        delete process.env.BEAGLE_TERMINAL_SOCKET;
        process.env.BEAGLE_TERMINAL_AUTH = AUTH_KEY;

        await assert.rejects(() => TerminalClient.connect(), (err) => {
          assert.ok(err instanceof ConfigError);
          assert.match(err.message, /BEAGLE_TERMINAL_SOCKET/);
          return true;
        });
      } finally {
        if (origSocket !== undefined) process.env.BEAGLE_TERMINAL_SOCKET = origSocket;
        else delete process.env.BEAGLE_TERMINAL_SOCKET;
        if (origAuth !== undefined) process.env.BEAGLE_TERMINAL_AUTH = origAuth;
        else delete process.env.BEAGLE_TERMINAL_AUTH;
      }
    });

    it("should throw ConfigError when auth key is missing", async () => {
      const origSocket = process.env.BEAGLE_TERMINAL_SOCKET;
      const origAuth = process.env.BEAGLE_TERMINAL_AUTH;

      try {
        process.env.BEAGLE_TERMINAL_SOCKET = mockServer.socketPath;
        delete process.env.BEAGLE_TERMINAL_AUTH;

        await assert.rejects(() => TerminalClient.connect(), (err) => {
          assert.ok(err instanceof ConfigError);
          assert.match(err.message, /BEAGLE_TERMINAL_AUTH/);
          return true;
        });
      } finally {
        if (origSocket !== undefined) process.env.BEAGLE_TERMINAL_SOCKET = origSocket;
        else delete process.env.BEAGLE_TERMINAL_SOCKET;
        if (origAuth !== undefined) process.env.BEAGLE_TERMINAL_AUTH = origAuth;
        else delete process.env.BEAGLE_TERMINAL_AUTH;
      }
    });

    it("should throw TerminalError on wrong auth key", async () => {
      await assert.rejects(
        () => TerminalClient.connect(mockServer.socketPath, "wrong-key"),
        (err) => {
          assert.ok(err instanceof TerminalError);
          assert.equal(err.code, ErrorCodes.AuthFailed);
          return true;
        },
      );
    });

    it("should throw ConnectionError on non-existent socket", async () => {
      await assert.rejects(
        () => TerminalClient.connect("/tmp/nonexistent-socket-xyz.sock", AUTH_KEY),
        (err) => {
          assert.ok(err instanceof ConnectionError);
          return true;
        },
      );
    });
  });

  describe("session.info", () => {
    it("should return session information", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
      try {
        const info = await client.getSessionInfo();
        assert.equal(info.sessionId, "test-session-001");
        assert.equal(info.socketPath, mockServer.socketPath);
        assert.equal(typeof info.connectedClients, "number");
        assert.ok(info.connectedClients >= 1);
      } finally {
        client.close();
      }
    });
  });

  describe("iframe methods", () => {
    let client: TerminalClient;

    beforeEach(async () => {
      client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
    });

    afterEach(() => {
      client.close();
    });

    it("should request srcdoc iframe", async () => {
      await client.requestSrcDoc("<h1>Hello</h1>", "Test");
      // No error means success
    });

    it("should request src iframe", async () => {
      await client.requestSrc("http://localhost:3000", "Dev Server");
    });

    it("should release iframe", async () => {
      await client.releaseIframe();
    });

    it("should post message to iframe", async () => {
      await client.postMessageToIframe({ action: "update", value: 42 });
    });
  });

  describe("background.start", () => {
    it("should start a background process and return request ID", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
      try {
        const requestId = await client.startBackground("echo", ["hello"], "/tmp");
        assert.equal(requestId, "bg-req-001");
      } finally {
        client.close();
      }
    });
  });

  describe("event methods", () => {
    let client: TerminalClient;

    beforeEach(async () => {
      client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
    });

    afterEach(() => {
      client.close();
    });

    it("should publish an event", async () => {
      await client.publish("myapp:status", { ready: true });
    });

    it("should subscribe to events", async () => {
      await client.subscribe("myapp:data", () => {});
    });

    it("subscribe returns a function that removes exactly its own handler", async () => {
      mockServer.unsubscribeCalls.length = 0;
      const seen: unknown[] = [];
      const kept: unknown[] = [];
      const dispose = await client.subscribe("myapp:data", (data) => seen.push(data));
      const disposeKept = await client.subscribe("myapp:data", (data) => kept.push(data));

      deliverEvent(mockServer, "myapp:data", 1);
      await new Promise((r) => setTimeout(r, 20));
      assert.deepEqual(seen, [1]);
      assert.deepEqual(kept, [1]);

      // Removes the private wrapper (which client.off(topic, handler) could never find). The
      // sibling still holds the topic, so the SERVER subscription must stay: the server tracks
      // topics per connection, and an unsubscribe here would silence the sibling too.
      await dispose();
      assert.deepEqual(mockServer.unsubscribeCalls, []);
      deliverEvent(mockServer, "myapp:data", 2);
      await new Promise((r) => setTimeout(r, 20));
      assert.deepEqual(seen, [1]);
      assert.deepEqual(kept, [1, 2]);

      // The last local handler going is what unsubscribes on the server — exactly once.
      await disposeKept();
      assert.deepEqual(mockServer.unsubscribeCalls, ["myapp:data"]);
      deliverEvent(mockServer, "myapp:data", 3);
      await new Promise((r) => setTimeout(r, 20));
      assert.deepEqual(kept, [1, 2]);

      // Disposing twice is a no-op, not a second unsubscribe.
      await disposeKept();
      assert.deepEqual(mockServer.unsubscribeCalls, ["myapp:data"]);
    });

    it("sends one server subscribe for concurrent subscriptions on the same topic", async () => {
      mockServer.unsubscribeCalls.length = 0;
      const got: unknown[] = [];
      const [a, b] = await Promise.all([
        client.subscribe("myapp:burst", (d) => got.push(["a", d])),
        client.subscribe("myapp:burst", (d) => got.push(["b", d])),
      ]);
      deliverEvent(mockServer, "myapp:burst", 1);
      await new Promise((r) => setTimeout(r, 20));
      assert.deepEqual(got, [["a", 1], ["b", 1]]);

      await a();
      assert.deepEqual(mockServer.unsubscribeCalls, []);
      await b();
      assert.deepEqual(mockServer.unsubscribeCalls, ["myapp:burst"]);
    });

    it("re-subscribes on the server after a topic was fully disposed", async () => {
      const got: unknown[] = [];
      const first = await client.subscribe("myapp:again", (d) => got.push(d));
      await first();
      assert.equal(mockServer.subscriptions.get(mockServer.clients[0])?.has("myapp:again"), false);

      const second = await client.subscribe("myapp:again", (d) => got.push(d));
      deliverEvent(mockServer, "myapp:again", 7);
      await new Promise((r) => setTimeout(r, 20));
      assert.deepEqual(got, [7]);
      await second();
    });

    it("should unsubscribe from events", async () => {
      await client.unsubscribe("myapp:data");
    });
  });

  describe("notifications", () => {
    it("should receive server-initiated notifications", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);

      try {
        const received = await new Promise<unknown>((resolve) => {
          client.onIframeMessage((data) => {
            resolve(data);
          });

          // Give the handler a tick to register, then send notification
          setTimeout(() => {
            sendNotification(mockServer, "iframe.message", { data: { type: "click", x: 10 } });
          }, 20);
        });

        assert.deepEqual(received, { type: "click", x: 10 });
      } finally {
        client.close();
      }
    });

    it("onIframeMessage returns a function that removes exactly its own handler", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);

      try {
        const seen: unknown[] = [];
        const kept: unknown[] = [];
        const off = client.onIframeMessage((data) => seen.push(data));
        client.onIframeMessage((data) => kept.push(data));

        sendNotification(mockServer, "iframe.message", { data: "a" });
        await new Promise((r) => setTimeout(r, 20));
        off();
        sendNotification(mockServer, "iframe.message", { data: "b" });
        await new Promise((r) => setTimeout(r, 20));

        assert.deepEqual(seen, ["a"]);
        assert.deepEqual(kept, ["a", "b"]);
      } finally {
        client.close();
      }
    });

    it("should receive event.delivery notifications", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);

      try {
        const received = await new Promise<unknown>((resolve) => {
          client.on("event.delivery", (params: unknown) => {
            resolve(params);
          });

          setTimeout(() => {
            sendNotification(mockServer, "event.delivery", {
              topic: "test:event",
              data: { value: 99 },
            });
          }, 20);
        });

        assert.deepEqual(received, { topic: "test:event", data: { value: 99 } });
      } finally {
        client.close();
      }
    });
  });

  describe("error handling", () => {
    it("should throw TerminalError for unknown methods", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
      try {
        await assert.rejects(
          () => client.request("nonexistent.method"),
          (err) => {
            assert.ok(err instanceof TerminalError);
            assert.equal(err.code, ErrorCodes.MethodNotFound);
            return true;
          },
        );
      } finally {
        client.close();
      }
    });

    it("should reject pending requests when connection closes", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);

      // Start a request that will never be answered, then close
      const reqPromise = client.request("session.info");

      // Wait a tick so the write goes through, then stop the server from answering
      // by closing the client
      setTimeout(() => client.close(), 5);

      // The request should succeed or be rejected
      try {
        await reqPromise;
      } catch (err) {
        assert.ok(err instanceof ConnectionError || err instanceof TerminalError);
      }
    });

    it("should throw ConnectionError when writing to a closed client", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
      client.close();

      await assert.rejects(
        () => client.request("session.info"),
        (err) => {
          assert.ok(err instanceof ConnectionError);
          assert.match(err.message, /closed/i);
          return true;
        },
      );
    });
  });

  /**
   * The client does not reconnect — deliberately, unlike the app's own bridge. What it owes a
   * consumer instead is the fact that the lifetime ENDED, so a policy can be written on top of
   * it; before this the socket closed, every pending request rejected, and nothing announced it.
   */
  describe("disconnect notification", () => {
    it("announces the end of the connection", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
      const seen: unknown[] = [];
      client.on(DISCONNECTED_EVENT, (params) => seen.push(params));

      // Drop the connection from the SERVER side: a client-side close is the caller's own act.
      mockServer.clients.forEach((c) => c.destroy());
      await new Promise((resolve) => setTimeout(resolve, 50));

      assert.equal(seen.length >= 1, true);
      client.close();
    });
  });

  describe("close", () => {
    it("should be idempotent", async () => {
      const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
      client.close();
      client.close(); // should not throw
      assert.equal(client.isClosed, true);
    });
  });
});

describe("TerminalClient with custom handler", () => {
  let mockServer: MockServerState;

  before(async () => {
    mockServer = await createMockServer((method, params, _id) => {
      if (method === "iframe.request") {
        const p = params as { mode: string; content?: string; url?: string; title?: string };
        return { requested: true, echoMode: p.mode, echoTitle: p.title };
      }
      if (method === "background.start") {
        const p = params as { command: string; args?: string[]; cwd?: string };
        return { requestId: `custom-${p.command}` };
      }
      throw new Error("Unhandled");
    });
  });

  after(async () => {
    await closeMockServer(mockServer);
  });

  it("should receive custom iframe.request response", async () => {
    const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
    try {
      const result = await client.request("iframe.request", {
        mode: "srcdoc",
        content: "<p>test</p>",
        title: "Custom",
      });
      const r = result as { requested: boolean; echoMode: string; echoTitle: string };
      assert.equal(r.requested, true);
      assert.equal(r.echoMode, "srcdoc");
      assert.equal(r.echoTitle, "Custom");
    } finally {
      client.close();
    }
  });

  it("should receive custom background.start response", async () => {
    const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
    try {
      const requestId = await client.startBackground("mycommand", ["--flag"]);
      assert.equal(requestId, "custom-mycommand");
    } finally {
      client.close();
    }
  });

  it("should receive TerminalError for unhandled methods", async () => {
    const client = await TerminalClient.connect(mockServer.socketPath, AUTH_KEY);
    try {
      await assert.rejects(
        () => client.request("event.publish", { topic: "test" }),
        (err) => {
          assert.ok(err instanceof TerminalError);
          assert.equal(err.code, ErrorCodes.InternalError);
          assert.match(err.message, /Unhandled/);
          return true;
        },
      );
    } finally {
      client.close();
    }
  });
});

describe("jsonrpc module", () => {
  // Import from index to test re-exports
  it("should create and serialize requests", async () => {
    const { createRequest, serializeRequest, parseMessage, isResponse, isNotification } = await import("../src/index.js");

    const req = createRequest("test.method", { key: "value" }, 42);
    assert.equal(req.jsonrpc, "2.0");
    assert.equal(req.method, "test.method");
    assert.deepEqual(req.params, { key: "value" });
    assert.equal(req.id, 42);

    const serialized = serializeRequest(req);
    assert.ok(serialized.endsWith("\n"));
    const parsed = JSON.parse(serialized);
    assert.equal(parsed.jsonrpc, "2.0");
    assert.equal(parsed.method, "test.method");

    // Parse a response
    const response = parseMessage('{"jsonrpc":"2.0","id":1,"result":{"ok":true}}');
    assert.ok(response !== null);
    assert.ok(isResponse(response!));
    assert.ok(!isNotification(response!));

    // Parse a notification
    const notification = parseMessage('{"jsonrpc":"2.0","method":"event.delivery","params":{"topic":"test"}}');
    assert.ok(notification !== null);
    assert.ok(isNotification(notification!));
    assert.ok(!isResponse(notification!));

    // Parse empty/invalid
    assert.equal(parseMessage(""), null);
    assert.equal(parseMessage("   "), null);
    assert.equal(parseMessage("not json"), null);
    assert.equal(parseMessage('{"jsonrpc":"1.0","method":"x"}'), null);
  });
});

describe("errors module", () => {
  it("should create TerminalError from JsonRpcError", async () => {
    const { TerminalError, errorCodeLabel, ErrorCodes } = await import("../src/index.js");

    const err = TerminalError.fromJsonRpcError({
      code: -32601,
      message: "Method not found",
      data: { method: "foo" },
    });
    assert.equal(err.code, -32601);
    assert.equal(err.message, "Method not found");
    assert.deepEqual(err.data, { method: "foo" });
    assert.equal(err.name, "TerminalError");
    assert.ok(err instanceof Error);

    assert.equal(errorCodeLabel(ErrorCodes.ParseError), "ParseError");
    assert.equal(errorCodeLabel(ErrorCodes.AuthRequired), "AuthRequired");
    assert.equal(errorCodeLabel(-99999), "-99999");
  });
});
