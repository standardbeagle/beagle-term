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

function send(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

function reply(id, result) {
  send({ jsonrpc: '2.0', id, result });
}

function notify(method, params) {
  send({ jsonrpc: '2.0', method, params });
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
      reply(id, { sessionId: 'acp-mock-' + sessionCounter });
      break;
    case 'session/prompt': {
      const sessionId = params && params.sessionId;
      const text = promptText(params);
      // Stream one assistant chunk (agent_message_chunk), then end the turn.
      notify('session/update', {
        sessionId,
        update: {
          sessionUpdate: 'agent_message_chunk',
          content: { text: 'Echo: ' + text },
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
