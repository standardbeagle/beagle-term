#!/usr/bin/env node
// Mock ACP (Agent Client Protocol) agent for tests.
//
// Speaks newline-delimited JSON-RPC 2.0 over stdio, matching AcpConnection:
//   - initialize             -> capability result (handshake step 1)
//   - session/new            -> { sessionId } (handshake step 2; REQUIRED or create fails)
//   - session/prompt         -> streams one agent_message_chunk ("Echo: <text>")
//                               then replies to end the turn (this fires SessionIdle)
//   - session/cancel (notif) -> ignored (from AcpService.Abort)
//
// Exits on stdin end. No network, no real agent, no API key required.
// Used by both AcpServiceLifecycleTests (C#) and the /acp E2E test
// (point BEAGLE_ACP_COMMAND at "node <this file>").
'use strict';

let sessionCounter = 0;
// cwd as the client declared it in session/new. Echoed back on prompt so a test can assert the
// agent was started where the user actually is — an agent's cwd selects which project config it
// loads, and a wrong one fails silently (the agent just answers about the wrong directory).
let sessionCwd = null;

function send(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

function reply(id, result) {
  send({ jsonrpc: '2.0', id, result });
}

function notify(method, params) {
  send({ jsonrpc: '2.0', method, params });
}

// Outgoing requests (agent -> client). ACP lets the agent ask the client things; the one that
// matters for tests is session/request_permission, because it BLOCKS the turn until the client
// answers. Replies are correlated by id, and an error reply resolves the waiter too — that is
// exactly what a client releasing an abandoned permission sends.
let nextRequestId = 1000;
const pendingRequests = new Map();

function request(method, params) {
  const id = nextRequestId++;
  return new Promise((resolve) => {
    pendingRequests.set(id, resolve);
    send({ jsonrpc: '2.0', id, method, params });
  });
}

function promptText(params) {
  const p = params && params.prompt;
  if (Array.isArray(p)) {
    return p.map((b) => (b && b.type === 'text' ? b.text : '')).join('');
  }
  return '';
}

function handle(msg) {
  const { id, method, params } = msg;

  // A reply to one of OUR requests (has id, no method). Resolve the waiter either way: an error
  // reply is a legitimate answer and must unblock the turn, not strand it.
  if ((id !== undefined && id !== null) && method === undefined && pendingRequests.has(id)) {
    const resolve = pendingRequests.get(id);
    pendingRequests.delete(id);
    resolve(msg.error ? { outcome: 'error', error: msg.error } : { outcome: 'ok', result: msg.result });
    return;
  }

  // Notifications (no id) — e.g. session/cancel from Abort(). Nothing to reply.
  if (id === undefined || id === null) return;

  switch (method) {
    case 'initialize':
      reply(id, {
        protocolVersion: 1,
        agentCapabilities: { loadSession: false },
      });
      break;
    case 'session/new':
      sessionCounter += 1;
      sessionCwd = (params && params.cwd) || null;
      // configOptions in the session/new result is where a real agent reports its model/mode
      // settings — opencode's shape, trimmed. It is the ONLY place they arrive, so a client that
      // mishandles this block shows no picker for the session's whole life. Included here so the
      // ordering contract (acp.created before acp.configOptions) is testable without a real agent.
      reply(id, {
        sessionId: 'acp-mock-' + sessionCounter,
        configOptions: [
          {
            id: 'model',
            name: 'Model',
            category: 'model',
            type: 'select',
            currentValue: 'mock/model-a',
            options: [
              { value: 'mock/model-a', name: 'Mock Model A' },
              { value: 'mock/model-b', name: 'Mock Model B' },
            ],
          },
        ],
      });
      break;
    case 'session/prompt': {
      const sessionId = params && params.sessionId;
      const text = promptText(params);
      // `/cwd` is a test probe, not part of ACP: it reports the cwd the client declared in
      // session/new alongside the process's real working directory. A separate keyword rather
      // than appending to every echo, so existing "Echo: ..." assertions keep working.
      // `/permission` is a test probe: ask the client for permission and BLOCK the turn on the
      // answer, the way a real agent does before a tool call. A client that never answers leaves
      // this turn unfinished forever — which is the hang this fixture exists to reproduce.
      // `/tool` is a test probe: report a tool call the way a real agent does — a `tool_call`
      // followed by sparse `tool_call_update`s that rename it and carry its status. Captured from
      // opencode, which renames "bash" to the command once it knows it.
      if (text.trim() === '/tool') {
        notify('session/update', {
          sessionId,
          update: {
            sessionUpdate: 'tool_call',
            toolCallId: 'tc-mock-1',
            title: 'bash',
            kind: 'execute',
            status: 'pending',
            locations: [{ path: '/tmp' }],
          },
        });
        notify('session/update', {
          sessionId,
          update: {
            sessionUpdate: 'tool_call_update',
            toolCallId: 'tc-mock-1',
            title: 'ls',
            status: 'in_progress',
            content: [{ type: 'content', text: 'entry-a entry-b' }],
          },
        });
        notify('session/update', {
          sessionId,
          update: { sessionUpdate: 'tool_call_update', toolCallId: 'tc-mock-1', status: 'completed' },
        });
        reply(id, { stopReason: 'end_turn' });
        break;
      }

      if (text.trim() === '/permission') {
        request('session/request_permission', {
          sessionId,
          options: [{ optionId: 'allow', name: 'Allow' }, { optionId: 'deny', name: 'Deny' }],
          toolCall: { toolCallId: 'tc-1', title: 'tasks' },
        }).then((answer) => {
          notify('session/update', {
            sessionId,
            update: { sessionUpdate: 'agent_message_chunk', content: { text: 'PERMISSION: ' + answer.outcome } },
          });
          reply(id, { stopReason: 'end_turn' });
        });
        break;
      }

      const body = text.trim() === '/cwd'
        ? 'CWD: ' + (sessionCwd === null ? '<none>' : sessionCwd) + ' PROC: ' + process.cwd()
        : 'Echo: ' + text;
      // Stream one assistant chunk (agent_message_chunk), then end the turn.
      notify('session/update', {
        sessionId,
        update: {
          sessionUpdate: 'agent_message_chunk',
          content: { text: body },
        },
      });
      reply(id, { stopReason: 'end_turn' });
      break;
    }
    default:
      // Unknown method: reply empty so the handshake never stalls.
      reply(id, {});
  }
}

let buf = '';
process.stdin.setEncoding('utf8');
process.stdin.on('data', (chunk) => {
  buf += chunk;
  const lines = buf.split('\n');
  buf = lines.pop(); // keep incomplete trailing line
  for (const line of lines) {
    const trimmed = line.trim();
    if (!trimmed) continue;
    try { handle(JSON.parse(trimmed)); } catch (_) { /* skip non-JSON */ }
  }
});
process.stdin.on('end', () => process.exit(0));
