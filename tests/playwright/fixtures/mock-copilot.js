#!/usr/bin/env node
// Mock Copilot CLI server for E2E tests.
//
// The GitHub Copilot SDK (GitHub.Copilot.SDK) does not talk to a chat API directly: it spawns
// the `copilot` CLI with `--headless ... --stdio` and speaks JSON-RPC 2.0 over the child's
// stdin/stdout with LSP-style framing (`Content-Length: N\r\n\r\n{...}`, StreamJsonRpc's
// HeaderDelimitedMessageHandler). Stdio is the only transport this mock implements:
// CopilotClientOptions.UseStdio defaults to true and no BeagleTerm call site turns it off, so
// the SDK's TCP fallback (scraping "listening on port N" from stdout) is unreachable here.
// CopilotClientOptions.CliPath ending in `.js` is run through node, which is what makes this
// mock injectable with nothing but BEAGLE_COPILOT_PATH (CopilotRpcHandler.ResolveCopilotCliPath).
//
// Protocol facts this file encodes (from decompiling GitHub.Copilot.SDK 0.1.32 — re-derive if
// the SDK is bumped and the handshake starts failing):
//   - requests carry POSITIONAL params: `"params": [ {request} ]`
//   - serialization is JsonSerializerDefaults.Web → camelCase
//   - handshake: `ping` must answer { message, timestamp, protocolVersion } with
//     2 <= protocolVersion <= 3, or StartAsync throws
//   - events reach the SDK as `session.event` NOTIFICATIONS with positional params
//     [sessionId, event], where event is { type, data } and `type` is the discriminator
//     (e.g. "assistant.message_delta" with data { messageId, deltaContent }, "session.idle"
//     with data {})
//   - the sessionId in events is the SDK-side id `session.create` returned, not the
//     BeagleTerm-side wrapper id
//   - stdout may carry NOTHING but frames: any stray line is parsed as a JSON-RPC header and
//     kills the connection with BadRpcHeaderException, surfaced as "connection lost" mid-ping
//
// Behaviour: every prompt is answered with a streamed "Echo: <prompt>" delta followed by
// session.idle — same contract as mock-claude.js / mock-acp.js, so tests can assert on output
// without an API key or network access.

'use strict';

let nextSession = 1;

// Stderr only: the SDK buffers CLI stderr for diagnostics and never parses it, so tracing here
// is free — and it surfaces in the SDK's own "connection lost" exception text when things break.
// A value containing a path separator appends to that file instead (per-process visibility when
// the parent's stderr never reaches a human, e.g. under a test host).
const traceTarget = process.env.MOCK_COPILOT_TRACE;
const trace = traceTarget
  ? (...a) => {
      const line = '[mock-copilot ' + process.pid + '] ' + a.join(' ') + '\n';
      if (/[\\/]/.test(traceTarget)) {
        try { require('node:fs').appendFileSync(traceTarget, line); } catch { /* best effort */ }
      } else {
        process.stderr.write(line);
      }
    }
  : () => {};

process.on('uncaughtException', (err) => {
  trace('CRASH', err && err.stack ? err.stack : String(err));
  process.exit(70);
});
process.on('exit', (code) => trace('exit', String(code)));

// ---------------------------------------------------------------------------------------------
// LSP-style framing over the stdio pipe pair.
// ---------------------------------------------------------------------------------------------

function createFramer(readable, writable, onMessage) {
  let buf = Buffer.alloc(0);
  readable.on('data', (chunk) => {
    trace('raw', JSON.stringify(chunk.toString('latin1').slice(0, 300)));
    buf = Buffer.concat([buf, chunk]);
    for (;;) {
      const headerEnd = buf.indexOf('\r\n\r\n');
      if (headerEnd < 0) return;
      const header = buf.slice(0, headerEnd).toString('ascii');
      const m = /content-length:\s*(\d+)/i.exec(header);
      if (!m) {
        // Unparseable frame — drop the header and resync rather than wedging the connection.
        buf = buf.slice(headerEnd + 4);
        continue;
      }
      const len = parseInt(m[1], 10);
      const bodyStart = headerEnd + 4;
      if (buf.length < bodyStart + len) return; // body not complete yet
      const body = buf.slice(bodyStart, bodyStart + len).toString('utf8');
      buf = buf.slice(bodyStart + len);
      try {
        onMessage(JSON.parse(body));
      } catch {
        // Malformed JSON — skip; the SDK never sends any.
      }
    }
  });

  return {
    send(obj) {
      const body = Buffer.from(JSON.stringify(obj), 'utf8');
      writable.write(`Content-Length: ${body.length}\r\n\r\n`);
      writable.write(body);
    },
  };
}

// ---------------------------------------------------------------------------------------------
// JSON-RPC method handlers. `p` is params[0] (the SDK always sends one positional request
// object); `send` writes a frame; sessions is this connection's session table.
// ---------------------------------------------------------------------------------------------

function emitEvent(send, sessionId, event) {
  send({ jsonrpc: '2.0', method: 'session.event', params: [sessionId, event] });
}

function respondToPrompt(send, sessionId, prompt, messageId) {
  emitEvent(send, sessionId, {
    type: 'assistant.message_delta',
    data: { messageId, deltaContent: 'Echo: ' + prompt },
  });
  // "[hang]" in a prompt: an agent that never finishes its turn (no idle), for tests of what
  // ends a session nobody will close.
  if (String(prompt).includes('[hang]')) return;
  // "[slow]": the turn ends, but only after a while — long enough for a test to reload mid-answer.
  if (String(prompt).includes('[slow]')) {
    setTimeout(() => emitEvent(send, sessionId, { type: 'session.idle', data: {} }), 8000);
    return;
  }
  emitEvent(send, sessionId, { type: 'session.idle', data: {} });
}

const methods = {
  ping(p) {
    return { message: (p && p.message) || '', timestamp: Date.now(), protocolVersion: 3 };
  },

  'session.create'(p, send, sessions) {
    const sessionId = (p && p.sessionId) || `mock-copilot-${process.pid}-${nextSession++}`;
    sessions.set(sessionId, { messages: 0 });
    return { sessionId, workspacePath: null };
  },

  'session.resume'(p, send, sessions) {
    const sessionId = (p && p.sessionId) || `mock-copilot-${process.pid}-${nextSession++}`;
    if (!sessions.has(sessionId)) sessions.set(sessionId, { messages: 0 });
    return { sessionId, workspacePath: null };
  },

  'session.send'(p, send, sessions) {
    const sessionId = p.sessionId;
    const state = sessions.get(sessionId) || { messages: 0 };
    sessions.set(sessionId, state);
    const messageId = `msg-${sessionId}-${++state.messages}`;
    // Respond first, then stream: the SDK awaits the send response independently of events.
    setImmediate(() => respondToPrompt(send, sessionId, p.prompt || '', messageId));
    return { messageId };
  },

  'session.abort'(p, send) {
    // An aborted turn still ends: idle is what re-enables the input.
    if (p && p.sessionId) emitEvent(send, p.sessionId, { type: 'session.idle', data: {} });
    return {};
  },

  'session.destroy'(p, send, sessions) {
    if (p && p.sessionId) sessions.delete(p.sessionId);
    return {};
  },

  'session.delete'() {
    return { success: true, error: null };
  },

  'models.list'() {
    return {
      models: [
        { id: 'mock-copilot-model', name: 'Mock Copilot Model', capabilities: { supports: {}, limits: {} } },
      ],
    };
  },

  'auth.getStatus'() {
    return { isAuthenticated: true, authType: 'token', host: null };
  },
};

// ---------------------------------------------------------------------------------------------
// Server: stdio only. The SDK always passes --stdio through BeagleTerm; a mock invoked without
// it is a wiring bug worth failing loudly on, not a transport to accommodate.
// ---------------------------------------------------------------------------------------------

if (!process.argv.includes('--stdio')) {
  process.stderr.write(
    'mock-copilot.js: expected --stdio (the SDK passes it when UseStdio is on, its default). '
      + 'A caller without it has misconfigured CopilotClientOptions.\n');
  process.exit(64);
}

const sessions = new Map();
process.stdin.on('error', () => {});
process.stdout.on('error', () => {});
const framer = createFramer(process.stdin, process.stdout, (msg) => {
  trace('recv', JSON.stringify(msg).slice(0, 300));
  if (msg.method === undefined) return; // a response — the mock sends no requests
  const handler = methods[msg.method];
  const p = Array.isArray(msg.params) ? msg.params[0] : msg.params;
  if (msg.id === undefined) return; // notification ($/cancelRequest etc.) — nothing to do
  let result = {};
  try {
    if (handler) result = handler(p, framer.send, sessions) ?? {};
  } catch (err) {
    framer.send({
      jsonrpc: '2.0', id: msg.id,
      error: { code: -32000, message: String((err && err.message) || err) },
    });
    return;
  }
  framer.send({ jsonrpc: '2.0', id: msg.id, result });
});

// The pipe IS the connection: stdin ending means the SDK is gone (it also kills this process
// outright on StopAsync/Dispose).
process.stdin.on('end', () => process.exit(0));
