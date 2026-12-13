#!/usr/bin/env node
// Mock ACP (Agent Client Protocol) agent for tests.
//
// Speaks newline-delimited JSON-RPC 2.0 over stdio, matching AcpConnection:
//   - initialize             -> capability result (handshake step 1)
//   - session/new            -> { sessionId } (handshake step 2; REQUIRED or create fails)
//   - session/prompt         -> streams one agent_message_chunk ("Echo: <text>")
//                               then replies to end the turn (this fires SessionIdle)
//   - session/cancel (notif) -> ignored (from AcpService.Abort)
//   - prompt probes: /cwd, /tool, /permission, /env (identity + mcpServers, digests only), /printtoken
//
// Signed-out mode (D9), for the sign-in card:
//   --auth-required             initialize lists authMethods; session/new answers ACP's
//                               auth-required error (-32000 "Authentication required").
//   --signed-in-file <path>     ...unless this file exists: the "user ran the login" switch a
//                               test flips before pressing Retry.
//   --auth-error-code <n>       answer session/new with this code instead (e.g. -32603), with a
//                               message that says nothing about auth: the "authMethods, then
//                               session/new refused" case.
//   `authenticate` is refused while signed out (-32000).
//
// Exits on stdin end. No network, no real agent, no API key required.
// Used by both AcpServiceLifecycleTests (C#) and the /acp E2E test
// (point BEAGLE_ACP_COMMAND at "node <this file>").
'use strict';

const fs = require('fs');
const os = require('os');
const path = require('path');

function argValue(flag) {
  const i = process.argv.indexOf(flag);
  return i >= 0 && i + 1 < process.argv.length ? process.argv[i + 1] : null;
}
const authRequired = process.argv.includes('--auth-required');
const signedInFile = argValue('--signed-in-file');
const authErrorCode = Number(argValue('--auth-error-code') ?? -32000);
function signedOut() {
  if (!authRequired) return false;
  return !(signedInFile && fs.existsSync(signedInFile));
}
const AUTH_METHODS = [
  { id: 'mock-login', name: 'Mock login', description: 'Run `mock-acp login` in the terminal' },
];
function refuseAuth(id) {
  send({
    jsonrpc: '2.0', id,
    error: authErrorCode === -32000
      ? { code: -32000, message: 'Authentication required' }
      : { code: authErrorCode, message: 'Internal error' },
  });
}

let sessionCounter = 0;
// cwd as the client declared it in session/new. Echoed back on prompt so a test can assert the
// agent was started where the user actually is — an agent's cwd selects which project config it
// loads, and a wrong one fails silently (the agent just answers about the wrong directory).
let sessionCwd = null;
// mcpServers as the client passed them in session/new or session/load, for the `/env` probe.
let sessionMcpServers = null;

// A digest, never the token itself: the `/env` probe's answer is chat text, and a test proves the token
// matches without the daemon having to let it through (it redacts a live token out of everything an agent says).
function sha256(text) {
  return text ? require('crypto').createHash('sha256').update(text).digest('hex') : null;
}

// `/env`: what this agent was given (design D7) — its identity variables and the MCP servers it was handed.
function describeEnvironment() {
  const servers = Array.isArray(sessionMcpServers) ? sessionMcpServers : null;
  return JSON.stringify({
    processId: process.env.BEAGLE_PROCESS_ID || null,
    tokenSha256: sha256(process.env.BEAGLE_PROCESS_TOKEN),
    claudeCode: process.env.CLAUDECODE === undefined ? null : process.env.CLAUDECODE,
    probe: process.env.ACP_ENV_PROBE || null,
    autoSecret: process.env.ACP_AUTO_SECRET_PROBE || null,
    mcpServers: servers && servers.map((m) => {
      const env = {};
      for (const e of (m && m.env) || []) env[e.name] = e.value;
      return {
        name: m.name,
        command: m.command,
        args: m.args,
        envNames: Object.keys(env).sort(),
        processId: env.BEAGLE_PROCESS_ID || null,
        tokenSha256: sha256(env.BEAGLE_PROCESS_TOKEN),
      };
    }),
  });
}

// session/load is what a real agent offers to continue a conversation after its process is gone
// (here: after the session daemon that spawned it restarted). The mock keeps each session's
// exchanges in a file under the temp dir — memory would die with the process, which is the whole
// point — and replays them as ordinary session/update notifications on load, the way opencode
// does. A session id is a mock-minted token, but it is still used as a file name: keep only the
// safe characters.
const historyDir = path.join(os.tmpdir(), 'beagle-mock-acp');
function historyPath(sessionId) {
  return path.join(historyDir, String(sessionId).replace(/[^A-Za-z0-9_.-]/g, '_') + '.json');
}
function readHistory(sessionId) {
  try { return JSON.parse(fs.readFileSync(historyPath(sessionId), 'utf8')); } catch (_) { return null; }
}
function appendHistory(sessionId, prompt, reply) {
  try {
    fs.mkdirSync(historyDir, { recursive: true });
    const entries = readHistory(sessionId) || [];
    entries.push({ prompt, reply });
    fs.writeFileSync(historyPath(sessionId), JSON.stringify(entries));
  } catch (_) { /* best effort: a test that needs it asserts on the replay */ }
}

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
    case 'test/close-output':
      // Unix EOF probe. Windows uses mock-acp-eof.ps1 to close its native std handle.
      // Keep stdin open so the agent remains alive after stdout EOF.
      fs.closeSync(1);
      break;
    case 'initialize':
      reply(id, {
        protocolVersion: 1,
        agentCapabilities: { loadSession: true },
        ...(authRequired ? { authMethods: AUTH_METHODS } : {}),
      });
      break;
    case 'authenticate':
      if (signedOut()) { refuseAuth(id); break; }
      reply(id, {});
      break;
    case 'session/load': {
      if (signedOut()) { refuseAuth(id); break; }
      // Unknown to this mock's store: refuse, the way an agent that aged the session out would.
      // The client is expected to fall back to session/new rather than fail the chat.
      const wanted = params && params.sessionId;
      const entries = wanted ? readHistory(wanted) : null;
      if (!entries) {
        send({ jsonrpc: '2.0', id, error: { code: -32602, message: 'unknown session: ' + wanted } });
        break;
      }
      sessionCwd = (params && params.cwd) || sessionCwd;
      sessionMcpServers = (params && params.mcpServers) || null;
      for (const e of entries) {
        notify('session/update', {
          sessionId: wanted,
          update: { sessionUpdate: 'user_message_chunk', content: { type: 'text', text: e.prompt } },
        });
        notify('session/update', {
          sessionId: wanted,
          update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: e.reply } },
        });
      }
      reply(id, {});
      break;
    }
    case 'session/new':
      if (signedOut()) { refuseAuth(id); break; }
      sessionCounter += 1;
      sessionCwd = (params && params.cwd) || null;
      sessionMcpServers = (params && params.mcpServers) || null;
      // configOptions in the session/new result is where a real agent reports its model/mode
      // settings — opencode's shape, trimmed. It is the ONLY place they arrive, so a client that
      // mishandles this block shows no picker for the session's whole life. Included here so the
      // ordering contract (acp.created before acp.configOptions) is testable without a real agent.
      reply(id, {
        // pid in the id: a session/load after a daemon restart reaches a NEW mock process, and
        // a per-process counter alone would let it collide with the old process's ids. The
        // random suffix: the history dir outlives every run and PIDs are reused, so pid+counter
        // alone let a new session load a stale conversation from an earlier run.
        sessionId: 'acp-mock-' + process.pid + '-' + sessionCounter + '-'
          + require('crypto').randomBytes(4).toString('hex'),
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

      // `/env` and `/printtoken` are test probes (design D7): the first reports what the agent was given,
      // the second prints its token the way `env` would — to stdout and stderr — so a test can prove the
      // daemon masks it before a chat or a log sees it.
      if (text.trim() === '/printtoken') {
        process.stderr.write('stderr token: ' + (process.env.BEAGLE_PROCESS_TOKEN || '<none>') + '\n');
      }
      const body = text.trim() === '/cwd'
        ? 'CWD: ' + (sessionCwd === null ? '<none>' : sessionCwd) + ' PROC: ' + process.cwd()
        : text.trim() === '/env'
          ? 'ENV: ' + describeEnvironment()
          : text.trim() === '/printtoken'
            ? 'TOKEN: ' + (process.env.BEAGLE_PROCESS_TOKEN || '<none>')
            : 'Echo: ' + text;
      // Never a token on disk, not even a test's.
      if (text.trim() !== '/printtoken') appendHistory(sessionId, text, body);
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
    let message;
    try { message = JSON.parse(trimmed); } catch (_) { continue; }
    handle(message);
  }
});
process.stdin.on('end', () => process.exit(0));
