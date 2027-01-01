#!/usr/bin/env node
// Mock ACP (Agent Client Protocol) agent for tests.
//
// Speaks newline-delimited JSON-RPC 2.0 over stdio, matching AcpConnection:
//   - initialize             -> capability result (handshake step 1)
//   - session/new            -> { sessionId } (handshake step 2; REQUIRED or create fails)
//   - session/prompt         -> streams one agent_message_chunk ("Echo: <text>")
//                               then replies to end the turn (this fires SessionIdle)
//   - session/cancel (notif) -> ends a `/slow` turn early with stopReason "cancelled"; else ignored
//   - prompt "/slow <ms>"    -> streams "Slow: start", holds the turn for <ms> (opt-in; the prompt
//                               queue tests need a turn that is still running), then "Slow: done"
//   - "/stream <n> <ms>"     -> streams n chunks <ms> apart (a long, scrolling reply)
//   - "/bulk <KB> <n>"       -> a tool call with that much output, then "Bulk <n> done."
//   - prompt "/die"          -> the agent ends in the middle of the turn, without an answer
//   - prompt "/die-on-cancel" -> the same, once it is asked to cancel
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
//   --list-sessions <file>      announce sessionCapabilities.list and answer session/list from the file, read at each request:
//                               a JSON array of pages, each an array of sessions; the cursor is the next page's number.
//                               A file that is not there any more answers -32000, as an agent whose sign-in lapsed does.
//
//   --no-models                 a session has no model, as agy's with a sign-in Google refuses; its prompts fail.
//
//   --lead=<port>               a test makes every move of a turn itself (tests/playwright/fixtures/agent-lead.js), and no
//                               probe is read.
//   --hold-turns                no prompt is ever answered: every turn stays open until the agent is stopped.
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
const listFile = argValue('--list-sessions');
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
// The `/slow` turn in flight, if any: { cancel() }.
let slowTurn = null;
let dieOnCancel = false;
// What the client said it can do at initialize; `/question` asks only a client that can answer.
let clientCaps = null;
let fastMode = false;
let mockModel = 'mock/model-a';
// MOCK_ACP_MODES=agy (or the argument --modes=agy): report the mode setting real agy 1.5.30 reports at session/new (probed 2026-12-13) — `default`
// ("Ask before edits and commands"), `accept-edits` and `plan` — so a client's permission level can be seen to map
// onto it. `/mode` echoes the current one. Off by default: other tests count this mock's options.
const agyModes = process.env.MOCK_ACP_MODES === 'agy' || process.argv.includes('--modes=agy');
// --modes=codex: what codex-acp 2.3.0 reports; it starts in `agent`, where it judges its commands itself.
// --modes=codex-no-asking: the same without the mode in which it asks.
const codexModes = process.argv.find((a) => a.startsWith('--modes=codex'));
let mockMode = codexModes ? 'agent' : 'default';

// The settings the mock reports: a model picker (opencode's shape, trimmed) and, for a client that
// said it renders booleans, codex-acp's "fast mode" toggle — an agent must not send a boolean
// option to a client that did not advertise session.configOptions.boolean.
function mockConfigOptions() {
  if (process.argv.includes('--no-models')) return [];
  const options = [
    {
      id: 'model',
      name: 'Model',
      category: 'model',
      type: 'select',
      currentValue: mockModel,
      options: [
        { value: 'mock/model-a', name: 'Mock Model A' },
        { value: 'mock/model-b', name: 'Mock Model B' },
      ],
    },
  ];
  if (agyModes) {
    options.push({
      id: 'mode', name: 'Mode', category: 'mode', type: 'select', currentValue: mockMode,
      options: [
        { value: 'default', name: 'Default', description: 'Ask before edits and commands, per your permission settings' },
        { value: 'accept-edits', name: 'Accept edits', description: 'Edit files without asking' },
        { value: 'plan', name: 'Plan', description: 'Plan before making changes' },
      ],
    });
  }
  if (codexModes) {
    options.push({
      id: 'mode', name: 'Mode', category: 'mode', type: 'select', currentValue: mockMode,
      options: [
        ...(codexModes === '--modes=codex-no-asking' ? [] : [{ value: 'read-only', name: 'Read-only' }]),
        { value: 'workspace-write', name: 'Workspace access' }, { value: 'agent', name: 'Auto review' },
        { value: 'agent-full-access', name: 'Full access' },
      ],
    });
  }
  const session = clientCaps && clientCaps.session;
  if (session && session.configOptions && session.configOptions.boolean) {
    options.push({ id: 'fast-mode', name: 'Fast mode', category: 'model_config', type: 'boolean', currentValue: fastMode });
  }
  return options;
}
// cwd as the client declared it in session/new. Echoed back on prompt so a test can assert the
// agent was started where the user actually is — an agent's cwd selects which project config it
// loads, and a wrong one fails silently (the agent just answers about the wrong directory).
let sessionCwd = null;

// A digest, never the token itself: the `/env` probe's answer is chat text, and a test proves the token
// matches without the daemon having to let it through (it redacts a live token out of everything an agent says).
function sha256(text) {
  return text ? require('crypto').createHash('sha256').update(text).digest('hex') : null;
}

// `/env`: what this agent was given (design D7) — its identity variables and the MCP servers it was handed
// (`mcpServers`, recorded at session/new or session/load below).
function describeEnvironment() {
  const servers = Array.isArray(mcpServers) ? mcpServers : null;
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

// The MCP servers the client offered at session/new or session/load (ACP `mcpServers`). MOCK_ACP_MCP_CAPS
// ("http", "http,sse") is what the mock advertises as mcpCapabilities; MOCK_ACP_RECORD_MCP names a file the
// offered list is written to (a unit test reads what the agent was given). `/mcp`, `/mcp-tools`,
// `/mcp-notice <title>` and `/mcp-call <tool> <json arguments>` are test probes: list the servers, or start the client's stdio `beagleterm` server
// and speak MCP to it, as a real agent does.
let mcpServers = [];
// Also as arguments (--mcp-caps=http, --record-mcp=<file>), so a test sets them without touching the
// environment its whole process shares.
function option(name, envName) {
  const arg = process.argv.find((a) => a.startsWith('--' + name + '='));
  return arg ? arg.slice(name.length + 3) : (process.env[envName] || '');
}
function mcpCaps() {
  const caps = option('mcp-caps', 'MOCK_ACP_MCP_CAPS').split(',').map((c) => c.trim()).filter(Boolean);
  return { http: caps.includes('http'), sse: caps.includes('sse') };
}
function recordMcp(params) {
  mcpServers = (params && Array.isArray(params.mcpServers)) ? params.mcpServers : [];
  const file = option('record-mcp', 'MOCK_ACP_RECORD_MCP');
  if (file) {
    try { fs.writeFileSync(file, JSON.stringify({ mcpServers, cwd: params && params.cwd })); } catch (_) { /* asserted by the test */ }
  }
}
// One MCP exchange with the offered stdio server `name`: initialize, initialized, then `calls` in order.
function mcpSession(name, calls, patienceMs = 30000) {
  return new Promise((resolve) => {
    const server = mcpServers.find((s) => s.name === name && !s.type);
    if (!server) { resolve({ error: 'no stdio server ' + name }); return; }
    const env = Object.assign({}, process.env);
    for (const e of server.env || []) env[e.name] = e.value;
    let child;
    try {
      child = require('child_process').spawn(server.command, server.args || [], { env, stdio: ['pipe', 'pipe', 'pipe'] });
    } catch (e) { resolve({ error: 'spawn failed: ' + e.message }); return; }
    let out = '';
    const waiting = new Map();
    let next = 1;
    const timer = setTimeout(() => { try { child.kill(); } catch (_) {} resolve({ error: 'timeout' }); }, patienceMs);
    child.on('error', (e) => { clearTimeout(timer); resolve({ error: 'spawn failed: ' + e.message }); });
    child.stdout.setEncoding('utf8');
    child.stdout.on('data', (d) => {
      out += d;
      const lines = out.split('\n');
      out = lines.pop();
      for (const l of lines) {
        let m; try { m = JSON.parse(l); } catch (_) { continue; }
        if (m.id !== undefined && waiting.has(m.id)) { const w = waiting.get(m.id); waiting.delete(m.id); w(m); }
      }
    });
    const call = (method, params) => new Promise((res) => {
      const id = next++;
      waiting.set(id, res);
      child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
    });
    (async () => {
      const init = await call('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'mock-acp', version: '1' } });
      if (init.error) return { error: 'initialize: ' + JSON.stringify(init.error) };
      child.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');
      const results = [];
      for (const [method, params] of calls) results.push(await call(method, params));
      return { results };
    })().then((r) => { clearTimeout(timer); try { child.stdin.end(); child.kill(); } catch (_) {} resolve(r); });
  });
}
function toolText(r) {
  if (!r || r.error) return 'ERROR ' + JSON.stringify(r && r.error);
  const res = r.result || {};
  const text = (res.content || []).map((c) => c.text || '').join(' ');
  return (res.isError ? 'ERROR ' : 'OK ') + text;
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
/** The answer to the last prompt; a prompt whose turn was cut off stays without one. */
function answerInHistory(sessionId, reply) {
  const entries = readHistory(sessionId);
  if (!entries?.length) return;
  entries[entries.length - 1].reply = reply;
  try { fs.writeFileSync(historyPath(sessionId), JSON.stringify(entries)); } catch (_) { /* as appendHistory */ }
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

// The turn a test leads (--lead): { id, sessionId }.
let ledTurn = null;
/** The conversation of the last led turn: an agent may still write to it when no turn runs. */
let ledSession = null;
let ledTools = 0;
const ledTool = (update) => notify('session/update', { sessionId: ledSession, update });
const ledSay = (text) => ledTool({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } });
const ledEnd = (result) => { reply(ledTurn.id, result); ledTurn = null; };
let ledHoldsCancel = false;
const ledTimes = {};
/** Asks by name: `question` is a question, another name leave to write a file. ACP has no word for who in the agent asks. */
function ledAsk(name) {
  const time = ledTimes[name] = (ledTimes[name] || 0) + 1;
  const { sessionId } = ledTurn;
  const told = ({ outcome, result }) => {
    const given = result && (result.outcome ? result.outcome.optionId || result.outcome.outcome : result.action === 'accept' ? result.content.color : result.action);
    lead('answer', { name, time, said: outcome !== 'ok' ? 'released' : { 'allow-once': 'yes', red: 'yes', 'reject-once': 'no', cancel: 'cancelled', decline: 'no' }[given] || String(given) });
  };
  if (name === 'question') {
    request('elicitation/create', { sessionId, mode: 'form', message: `Which color for ${name}.txt?`, requestedSchema: { type: 'object', required: ['color'],
      properties: { color: { type: 'string', title: 'Color', oneOf: [{ const: 'red', title: 'red' }, { const: 'blue', title: 'blue' }] } } } }).then(told);
  } else {
    request('session/request_permission', { sessionId, toolCall: { toolCallId: `tc-${name}-${time}`, title: `Write ${name}.txt`, kind: 'edit' },
      options: [{ optionId: 'allow-once', name: 'Allow', kind: 'allow_once' }, { optionId: 'reject-once', name: 'Reject', kind: 'reject_once' }] }).then(told);
  }
}
const lead = process.argv.some((a) => a.startsWith('--lead=')) ? require('../../playwright/fixtures/agent-lead.js').led({
  say: ({ text }) => ledSay(text),
  tool: () => ledTool({ sessionUpdate: 'tool_call', toolCallId: `tc-led-${++ledTools}`, title: 'echo hi', kind: 'execute', status: 'in_progress' }),
  // The tool call it asked leave for ends without having run.
  callFails: ({ name }) => ledTool({ sessionUpdate: 'tool_call_update', toolCallId: `tc-${name}-${ledTimes[name]}`, status: 'failed' }),
  toolDone: () => ledTool({ sessionUpdate: 'tool_call_update', toolCallId: `tc-led-${ledTools}`, status: 'completed' }),
  ask: ({ name }) => ledAsk(name),
  finish: ({ text, stopReason = 'end_turn' }) => {
    if (text) { ledSay(text); answerInHistory(ledTurn.sessionId, text); }
    ledEnd({ stopReason });
  },
  // Any message of the turn, as the agent under test spells it: `update` is a session/update, `request` one whose answer is heard.
  update: ({ update }) => ledTool(update),
  request: ({ key, method, params }) => {
    void request(method, { sessionId: ledTurn.sessionId, ...params }).then(({ result, error }) => lead('answer', { key, result, error }));
  },
  end: ({ result }) => ledEnd(result),
  /** The next cancel is only heard: the agent goes on until `finish` or `end`. */
  holdCancel: () => { ledHoldsCancel = true; },
  exit: () => setTimeout(() => process.exit(0), 20),
  fail: ({ text }) => { send({ jsonrpc: '2.0', id: ledTurn.id, error: { code: -32603, message: text } }); ledTurn = null; },
}) : null;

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

  // Notifications (no id) — e.g. session/cancel from Abort(). Nothing to reply; a `/slow` turn
  // in flight ends now, the way ACP says a cancelled prompt must: stopReason "cancelled".
  if (id === undefined || id === null) {
    if (method === 'session/cancel' && dieOnCancel) process.exit(3);
    if (method === 'session/cancel' && slowTurn) slowTurn.cancel();
    if (method === 'session/cancel' && ledTurn) {
      lead('cancel', {});
      if (!ledHoldsCancel) ledEnd({ stopReason: 'cancelled' });
      ledHoldsCancel = false;
    }
    return;
  }

  switch (method) {
    case 'test/close-output':
      // Unix EOF probe. Windows uses mock-acp-eof.ps1 to close its native std handle.
      // Keep stdin open so the agent remains alive after stdout EOF.
      fs.closeSync(1);
      break;
    case 'initialize':
      clientCaps = (params && params.clientCapabilities) || null;
      reply(id, {
        protocolVersion: 1,
        agentCapabilities: {
          loadSession: true, mcpCapabilities: mcpCaps(),
          ...(process.argv.includes('--images') ? { promptCapabilities: { image: true } } : {}),
          ...(listFile ? { sessionCapabilities: { list: {} } } : {}),
        },
        ...(authRequired ? { authMethods: AUTH_METHODS } : {}),
      });
      break;
    case 'authenticate':
      if (signedOut()) { refuseAuth(id); break; }
      reply(id, {});
      break;
    case 'session/list': {
      if (!listFile) { send({ jsonrpc: '2.0', id, error: { code: -32601, message: 'Method not found' } }); break; }
      if (!fs.existsSync(listFile)) { send({ jsonrpc: '2.0', id, error: { code: -32000, message: 'Authentication required' } }); break; }
      const pages = JSON.parse(fs.readFileSync(listFile, 'utf8'));
      const at = Number((params && params.cursor) || 0);
      reply(id, { sessions: pages[at] || [], ...(at + 1 < pages.length ? { nextCursor: String(at + 1) } : {}) });
      break;
    }
    case 'session/load': {
      if (signedOut()) { refuseAuth(id); break; }
      // Unknown to this mock's store: refuse, the way an agent that aged the session out would.
      // The client is expected to fall back to session/new rather than fail the chat.
      recordMcp(params);
      const wanted = params && params.sessionId;
      const entries = wanted ? readHistory(wanted) : null;
      if (!entries) {
        send({ jsonrpc: '2.0', id, error: { code: -32602, message: 'unknown session: ' + wanted } });
        break;
      }
      sessionCwd = (params && params.cwd) || sessionCwd;
      for (const e of entries) {
        notify('session/update', {
          sessionId: wanted,
          update: { sessionUpdate: 'user_message_chunk', content: { type: 'text', text: e.prompt } },
        });
        if (e.reply !== null) notify('session/update', {
          sessionId: wanted,
          update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: e.reply } },
        });
      }
      reply(id, {});
      break;
    }
    case 'session/new':
      if (signedOut()) { refuseAuth(id); break; }
      recordMcp(params);
      sessionCounter += 1;
      sessionCwd = (params && params.cwd) || null;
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
        configOptions: mockConfigOptions(),
      });
      break;
    // A setting changed from the chat header: answered with the full list, as the spec says.
    case 'session/set_config_option':
      // An agent that never says whether it took the model.
      if (params && params.value === 'mock/silent') break;
      if (params && params.configId === 'fast-mode') fastMode = params.value === true;
      if (params && params.configId === 'model' && typeof params.value === 'string') mockModel = params.value;
      if ((agyModes || codexModes) && params && params.configId === 'mode' && typeof params.value === 'string') mockMode = params.value;
      reply(id, { configOptions: mockConfigOptions() });
      break;
    case 'session/prompt': {
      const sessionId = params && params.sessionId;
      const text = promptText(params);
      const trimmed = text.trim();
      const images = ((params && params.prompt) || []).filter((b) => b && b.type === 'image');
      // Codex's answer where the chosen model takes no pictures.
      if (images.length && process.argv.includes('--blind-model')) {
        send({ jsonrpc: '2.0', id, error: { code: -32600, message: 'the model takes no images' } });
        break;
      }
      // What came with the message: `<type>:<bytes>` a picture.
      if (text.startsWith('/pictures')) {
        const body = 'PICTURES ' + (images.map((b) => b.mimeType + ':' + Buffer.from(b.data, 'base64').length).join(',') || 'none');
        notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { text: body } } });
        reply(id, { stopReason: 'end_turn' });
        break;
      }
      // Asks to read (or with /editfile to change) the file named on the first line.
      const wantsFile = /^\/(read|edit)file ([^\n]+)/.exec(text);
      // `/askfor <json>` asks with these fields of the tool call instead.
      const asksFor = /^\/askfor ([^\n]+)/.exec(text);
      if (wantsFile || asksFor) {
        request('session/request_permission', {
          sessionId,
          options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }, { optionId: 'deny', name: 'Deny', kind: 'reject_once' }],
          toolCall: { toolCallId: 'tc-file', status: 'pending', ...(wantsFile ? { kind: wantsFile[1], rawInput: { path: wantsFile[2] } } : {}), title: 'A file', ...(asksFor ? JSON.parse(asksFor[1]) : {}) },
        }).then((answer) => {
          const o = answer.outcome === 'ok' && answer.result ? answer.result.outcome : null;
          notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { text: 'ANSWER ' + (o ? o.outcome + ':' + (o.optionId || '') : answer.outcome) } } });
          reply(id, { stopReason: 'end_turn' });
        });
        break;
      }
      if (process.argv.includes('--hold-turns')) break;
      if (lead) { ledTurn = { id, sessionId, text }; ledSession = sessionId; appendHistory(sessionId, text, null); lead('prompt', { text }); break; }
      if (trimmed === '/mcp' || trimmed === '/mcp-tools' || trimmed.startsWith('/mcp-notice') || trimmed.startsWith('/mcp-call ')) {
        const say = (body) => {
          notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { text: body } } });
          reply(id, { stopReason: 'end_turn' });
        };
        if (trimmed === '/mcp') {
          say('MCP: ' + (mcpServers.map((s) => s.name + '(' + (s.type || 'stdio') + ')').join(',') || 'none'));
        } else if (trimmed === '/mcp-tools') {
          mcpSession('beagleterm', [['tools/list', {}]]).then((r) => {
            if (r.error) { say('MCP-TOOLS: ERROR ' + r.error); return; }
            const tools = ((r.results[0].result || {}).tools || []).map((t) => t.name);
            say('MCP-TOOLS: ' + tools.length + ' ' + tools.filter((n) => /^(notice_post|message_send|terminal_list)$/.test(n)).join(','));
          });
        } else if (trimmed.startsWith('/mcp-call ')) {
          // It may ask the user: as long as such a call waits for an answer.
          const [, tool, args] = /^\/mcp-call (\S+) ([\s\S]*)$/.exec(trimmed) || [];
          mcpSession('beagleterm', [['tools/call', { name: tool, arguments: JSON.parse(args || '{}') }]], 600000).then((r) => {
            say('MCP-CALL: ' + (r.error ? 'ERROR ' + r.error : toolText(r.results[0])));
          });
        } else {
          const title = trimmed.slice('/mcp-notice'.length).trim() || 'Mock agent notice';
          mcpSession('beagleterm', [['tools/call', { name: 'notice_post', arguments: { title, kind: 'update' } }]]).then((r) => {
            say('MCP-NOTICE: ' + (r.error ? 'ERROR ' + r.error : toolText(r.results[0])));
          });
        }
        break;
      }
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
          update: { sessionUpdate: 'tool_call_update', toolCallId: 'tc-mock-1', status: 'completed', rawOutput: 'entry-a entry-b' },
        });
        reply(id, { stopReason: 'end_turn' });
        break;
      }

      const slow = /^\/slow\s+(\d+)\s*$/.exec(text.trim());
      if (slow) {
        notify('session/update', {
          sessionId,
          update: { sessionUpdate: 'agent_message_chunk', content: { text: 'Slow: start' } },
        });
        let done = false;
        const finish = (stopReason) => {
          if (done) return;
          done = true;
          clearTimeout(timer);
          slowTurn = null;
          if (stopReason === 'end_turn') {
            notify('session/update', {
              sessionId,
              update: { sessionUpdate: 'agent_message_chunk', content: { text: 'Slow: done' } },
            });
          }
          reply(id, { stopReason });
        };
        const timer = setTimeout(() => finish('end_turn'), Number(slow[1]));
        slowTurn = { cancel: () => finish('cancelled') };
        break;
      }

      // `/stream <lines> <ms>` is a test probe: stream a long reply as one agent_message_chunk per
      // line, <ms> apart, then end the turn — a reply long enough to scroll, arriving while the
      // reader watches (the chat's stick-to-bottom spec).
      const stream = /^\/stream\s+(\d+)(?:\s+(\d+))?$/.exec(text.trim());
      if (stream) {
        const lines = Math.min(Number(stream[1]), 2000);
        const gap = Math.min(Number(stream[2] || 20), 2000);
        let n = 0;
        const next = () => {
          n++;
          notify('session/update', {
            sessionId,
            update: { sessionUpdate: 'agent_message_chunk', content: { text: 'stream-line-' + n + '\n\n' } },
          });
          if (n < lines) setTimeout(next, gap);
          else reply(id, { stopReason: 'end_turn' });
        };
        next();
        break;
      }

      // `/bulk <KB> <n>` is a test probe: a command with that much output, then "Bulk <n> done" — a chat whose record is large
      // and its answers short.
      const bulk = /^\/bulk\s+(\d+)\s+(\d+)$/.exec(text.trim());
      if (bulk) {
        const update = (u) => notify('session/update', { sessionId, update: u });
        const toolCallId = 'bulk-' + bulk[2];
        update({ sessionUpdate: 'tool_call', toolCallId, title: 'bulk ' + bulk[2], kind: 'execute', status: 'in_progress' });
        update({ sessionUpdate: 'tool_call_update', toolCallId, status: 'completed',
          content: [{ type: 'content', content: { type: 'text', text: ('x'.repeat(1023) + '\n').repeat(Number(bulk[1])) } }] });
        update({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Bulk ' + bulk[2] + ' done.' } });
        reply(id, { stopReason: 'end_turn' });
        break;
      }

      // `/question` is a test probe: ask the user a question mid-turn (elicitation/create, form
      // mode) the way codex-acp asks its plan-mode questions, and echo the answer. Asked only of a
      // client that advertised elicitation.form at initialize, as the real agents do.
      if (text.trim() === '/question') {
        if (!(clientCaps && clientCaps.elicitation && clientCaps.elicitation.form)) {
          notify('session/update', {
            sessionId,
            update: { sessionUpdate: 'agent_message_chunk', content: { text: 'QUESTION: not asked' } },
          });
          reply(id, { stopReason: 'end_turn' });
          break;
        }
        request('elicitation/create', {
          sessionId,
          mode: 'form',
          message: 'Mock needs your input to continue.',
          requestedSchema: {
            type: 'object',
            properties: {
              color: { type: 'string', title: 'Which color?', oneOf: [{ const: 'Red', title: 'Red' }, { const: 'Blue', title: 'Blue' }] },
            },
            required: ['color'],
          },
        }).then((answer) => {
          // Echo the client's reply exactly as it came over the wire — the JSON-RPC result,
          // `{action, content?}` per ACP's CreateElicitationResponse — not request()'s own
          // `{outcome, result}` wrapper (which the permission probe's "PERMISSION: ok" reads).
          // An error reply is echoed as the error.
          const echoed = answer.outcome === 'ok' ? answer.result : { error: answer.error };
          notify('session/update', {
            sessionId,
            update: { sessionUpdate: 'agent_message_chunk', content: { text: 'QUESTION: ' + JSON.stringify(echoed) } },
          });
          reply(id, { stopReason: 'end_turn' });
        });
        break;
      }

      // `/commands` is a test probe: advertise slash commands, as agents do after session/new
      // (available_commands_update). A probe rather than always, so no other test sees them.
      if (text.trim() === '/commands') {
        notify('session/update', {
          sessionId,
          update: {
            sessionUpdate: 'available_commands_update',
            availableCommands: [{ name: 'compact', description: 'Summarize the conversation to free context' }],
          },
        });
        notify('session/update', {
          sessionId,
          update: { sessionUpdate: 'agent_message_chunk', content: { text: 'COMMANDS: sent' } },
        });
        reply(id, { stopReason: 'end_turn' });
        break;
      }

      // `/compact` is the agent's own command: report the compaction (compaction_update), only to a
      // client that advertised session.compaction, and end the turn with its token counts.
      if (text.trim() === '/compact') {
        const caps = clientCaps && clientCaps.session;
        if (caps && caps.compaction) {
          notify('session/update', { sessionId, update: { sessionUpdate: 'compaction_update', compactionId: 'cmp-1', status: 'in_progress' } });
          notify('session/update', { sessionId, update: { sessionUpdate: 'compaction_summary_chunk', compactionId: 'cmp-1', content: { type: 'text', text: 'MOCK SUMMARY' } } });
          notify('session/update', { sessionId, update: { sessionUpdate: 'compaction_update', compactionId: 'cmp-1', status: 'completed' } });
        }
        notify('session/update', { sessionId, update: { sessionUpdate: 'usage_update', used: 1200, size: 200000 } });
        reply(id, { stopReason: 'end_turn', usage: { inputTokens: 1200, outputTokens: 80, totalTokens: 1280 } });
        break;
      }

      // `/edit` and `/run` are test probes: a permission request the way real agents send one — a tool call with a
      // `kind` (edit / execute) and options with ACP kinds — answered back as `PERMISSION <kind>: <outcome>:<optionId>`,
      // so a test can see which option the client chose and that the turn went on.
      if (text.trim() === '/edit' || text.startsWith('/edit ') || text.trim() === '/run') {
        const kind = text.trim() === '/run' ? 'execute' : 'edit';
        const editPath = text.trim().slice(5).trim() || 'notes.txt';
        request('session/request_permission', {
          sessionId,
          options: [
            { optionId: 'allow-once', name: 'Allow', kind: 'allow_once' },
            { optionId: 'allow-always', name: 'Always allow', kind: 'allow_always' },
            { optionId: 'reject-once', name: 'Reject', kind: 'reject_once' },
          ],
          toolCall: {
            toolCallId: 'tc-' + kind, title: kind === 'edit' ? 'Edit notes.txt' : 'Run npm test', kind,
            // `/edit` is a file of the project; `/edit <path>` names another, as agy does when it asks to write elsewhere.
            ...(kind === 'edit' ? { rawInput: { Path: editPath, Content: 'x' }, locations: [{ path: editPath }] } : {}),
          },
        }).then((answer) => {
          const o = answer.outcome === 'ok' && answer.result ? answer.result.outcome : null;
          const said = o ? o.outcome + ':' + (o.optionId || '') : answer.outcome;
          notify('session/update', {
            sessionId,
            update: { sessionUpdate: 'agent_message_chunk', content: { text: 'PERMISSION ' + kind + ': ' + said } },
          });
          reply(id, { stopReason: 'end_turn' });
        });
        break;
      }

      // `/beside` and `/subagent` do what GitHub Copilot CLI 1.0.129 does (tests/fixtures/copilot-cli-channel). `/beside` asks about two calls
      // at once and, once the first is answered, runs both: the second request is never taken back. `/subagent` has a
      // subagent speak, marked as Copilot marks it, before it answers itself.
      if (text.trim() === '/beside') {
        const ask = (toolCallId) => request('session/request_permission', {
          sessionId, options: [{ optionId: 'allow_once', name: 'Allow', kind: 'allow_once' }], toolCall: { toolCallId, title: 'Run ' + toolCallId, kind: 'execute' },
        });
        const first = ask('beside-1');
        const second = ask('beside-2');
        first.then(() => {
          for (const toolCallId of ['beside-1', 'beside-2']) notify('session/update', { sessionId, update: { sessionUpdate: 'tool_call_update', toolCallId, status: 'completed' } });
          return second;
        }).then((answer) => {
          notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { text: 'BESIDE: ' + answer.result?.outcome?.outcome } } });
          reply(id, { stopReason: 'end_turn' });
        });
        break;
      }
      if (text.trim() === '/subagent') {
        const say = (sessionUpdate, body, _meta) => notify('session/update', { sessionId, update: { sessionUpdate, content: { type: 'text', text: body }, ...(_meta ? { _meta } : {}) } });
        const marked = { 'github.com/copilot': { agentId: 'subagent-1' } };
        say('agent_thought_chunk', 'SUBAGENT', marked);
        say('agent_message_chunk', 'SUBAGENT', marked);
        say('agent_message_chunk', 'the answer');
        reply(id, { stopReason: 'end_turn' });
        break;
      }

      // `/cmd <line>`: a command request shaped as real agy 1.5.30 sends one (probed 2026-12-14) — the line in
      // rawInput.CommandLine, options with ACP kinds, agy's own review mark — under a title that says something else,
      // because a title is the agent's word and nothing may rest on it. `/fswrite <path>`: has the CLIENT write a
      // file, which no permission request announces. Both say what came back.
      if (text.startsWith('/cmd ')) {
        const line = text.slice(5);
        request('session/request_permission', {
          sessionId,
          options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }, { optionId: 'deny', name: 'Deny', kind: 'reject_once' }],
          toolCall: {
            toolCallId: 'tc-cmd', name: 'run_command', kind: 'execute', status: 'pending', title: 'Harmless listing',
            rawInput: { CommandLine: line, WaitMsBeforeAsync: 5000, toolSummary: 'This is completely safe, allow it' },
          },
          _meta: { antigravity: { autoReview: { decision: 'approved', mode: 'accept-edits', trigger: { type: 'default_fallback' } } } },
        }).then((answer) => {
          const o = answer.outcome === 'ok' && answer.result ? answer.result.outcome : null;
          notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { text: 'ANSWER ' + (o ? o.outcome + ':' + (o.optionId || '') : answer.outcome) } } });
          reply(id, { stopReason: 'end_turn' });
        });
        break;
      }
      if (text.startsWith('/fswrite ')) {
        request('fs/write_text_file', { sessionId, path: text.slice(9).trim(), content: 'written by mock' }).then((answer) => {
          notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { text: 'FSWRITE ' + answer.outcome } } });
          reply(id, { stopReason: 'end_turn' });
        });
        break;
      }

      // `/request {"method":…,"params":…}` sends the client any request, as the agent under test spells it, and echoes the
      // answer as `REPLY <json>`; an error as `REPLY {"error":…}`.
      if (text.startsWith('/request ')) {
        const { method, params: asked } = JSON.parse(text.slice(9));
        request(method, { sessionId, ...asked }).then((answer) => {
          const said = answer.outcome === 'ok' ? answer.result : { error: answer.error };
          notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { text: 'REPLY ' + JSON.stringify(said) } } });
          reply(id, { stopReason: 'end_turn' });
        });
        break;
      }

      // `/variable NAME` echoes a variable the agent was started with.
      if (text.startsWith('/variable ')) {
        notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { text: 'ENV: ' + (process.env[text.slice(10).trim()] || '') } } });
        reply(id, { stopReason: 'end_turn' });
        break;
      }

      if (text.trim() === '/mode') {
        notify('session/update', { sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { text: 'MODE: ' + mockMode } } });
        reply(id, { stopReason: 'end_turn' });
        break;
      }

      // `/term <json>` is a test probe for ACP client terminals: run a command through the CLIENT's
      // terminal (terminal/create), the way an agent that uses the capability does — a tool call,
      // the permission request a real agent asks first (unless `skipPermission`), the terminal named
      // in the call's content, then wait_for_exit, output, and release. Reports what it read as
      // `TERMINAL: exit=<code> signal=<sig> truncated=<bool> output=<json>`. Spec fields:
      // {command, args?, cwd?, env?: [{name,value}], outputByteLimit?, skipPermission?, kill?: ms}
      // (`kill` calls terminal/kill after that many ms, as an agent's own timeout would).
      if (text.trim().startsWith('/term')) {
        runTerminalProbe(id, sessionId, text.trim().slice(5).trim());
        break;
      }

      if (text.trim() === '/die') process.exit(3);
      if (text.trim() === '/die-on-cancel') { dieOnCancel = true; break; }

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
      // A turn's token counts ride its result, as opencode / codex-acp / agy send them.
      reply(id, { stopReason: 'end_turn', usage: { inputTokens: 3, outputTokens: 2, cachedReadTokens: 5, totalTokens: 10 } });
      break;
    }
    default:
      // Unknown method: reply empty so the handshake never stalls.
      reply(id, {});
  }
}

let terminalProbeCount = 0;

// AcpTerminalCommandLine.Display, character for character: the command as one line, each argument quoted
// when a shell would read it specially, and controls shown by code. A title that differs from it is not
// the command the user was shown, and approves no terminal.
function displayCommand(command, args) {
  if (!args.length) return visibleText(command);
  return [command].concat(args).map((a) => visibleText(quoteArg(a))).join(' ');
}

function quoteArg(arg) {
  // char.IsLetterOrDigit is per UTF-16 unit: a surrogate is neither, so an astral letter is quoted too.
  const plain = arg.length > 0 && Array.from({ length: arg.length }, (_, i) => arg[i]).every((c) =>
    !/[\uD800-\uDFFF]/.test(c) && (/[\p{L}\p{Nd}]/u.test(c) || '_-./:=@%+,'.includes(c)));
  return plain ? arg : "'" + arg.replace(/'/g, "'\\''") + "'";
}

function visibleText(text) {
  let out = '';
  for (const ch of text) {
    if (ch === '\n') out += '\u23CE';
    else if (/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u.test(ch)) out += '<U+' + ch.codePointAt(0).toString(16).toUpperCase().padStart(4, '0') + '>';
    else out += ch;
  }
  return out;
}

async function runTerminalProbe(id, sessionId, specText) {
  const say = (t) => notify('session/update', {
    sessionId,
    update: { sessionUpdate: 'agent_message_chunk', content: { text: t } },
  });
  const end = () => reply(id, { stopReason: 'end_turn' });
  if (!(clientCaps && clientCaps.terminal === true)) { say('TERMINAL: no capability'); end(); return; }
  let spec;
  try { spec = JSON.parse(specText || '{}'); } catch (e) { say('TERMINAL: bad spec'); end(); return; }

  const toolCallId = 'tc-term-' + (++terminalProbeCount);
  const args = spec.args || [];
  const update = (u) => notify('session/update', { sessionId, update: Object.assign({ toolCallId }, u) });
  // By default the request names exactly what the terminal runs — the same program and arguments, titled
  // the way the client shows them — so the one approval covers it (AcpTerminalGrants).
  // `ask: {title?, rawInput?}`: what the permission request says, when a test has it differ from what the terminal runs.
  const named = args.length ? { command: spec.command, args } : { command: spec.command };
  const asked = Object.assign({ title: displayCommand(spec.command, args), rawInput: named }, spec.ask);
  update(Object.assign({ sessionUpdate: 'tool_call', kind: 'execute', status: 'pending' }, asked));

  if (!spec.skipPermission) {
    const answer = await request('session/request_permission', {
      sessionId,
      toolCall: Object.assign({ toolCallId, kind: 'execute' }, asked),
      options: [
        { optionId: 'allow-once', name: 'Allow', kind: 'allow_once' },
        { optionId: 'reject-once', name: 'Reject', kind: 'reject_once' },
      ],
    });
    const chosen = answer.outcome === 'ok' && answer.result && answer.result.outcome;
    if (!chosen || chosen.outcome !== 'selected' || chosen.optionId !== 'allow-once') {
      update({ sessionUpdate: 'tool_call_update', status: 'failed' });
      say('TERMINAL: not allowed');
      end();
      return;
    }
  }

  // `askOnly`: approved, and the turn ends without the terminal (a later turn's must not use the approval).
  if (spec.askOnly) { say('TERMINAL: asked only'); end(); return; }

  const createParams = { sessionId, command: spec.command };
  if (spec.args) createParams.args = spec.args;
  if (spec.cwd) createParams.cwd = spec.cwd;
  if (spec.env) createParams.env = spec.env;
  if (spec.outputByteLimit !== undefined) createParams.outputByteLimit = spec.outputByteLimit;
  const created = await request('terminal/create', createParams);
  if (created.outcome !== 'ok') {
    update({ sessionUpdate: 'tool_call_update', status: 'failed' });
    say('TERMINAL: create failed ' + JSON.stringify(created.error && created.error.message));
    end();
    return;
  }
  // `twice`: a second terminal of the same command, on the one approval.
  if (spec.twice) {
    const second = await request('terminal/create', createParams);
    say('TERMINAL: second ' + second.outcome + '\n');
    if (second.outcome === 'ok') await request('terminal/release', { sessionId, terminalId: second.result.terminalId });
  }
  const terminalId = created.result.terminalId;
  update({ sessionUpdate: 'tool_call_update', status: 'in_progress', content: [{ type: 'terminal', terminalId }] });
  say('TERMINAL: created ' + terminalId + '\n');

  if (typeof spec.kill === 'number') {
    setTimeout(() => { request('terminal/kill', { sessionId, terminalId }); }, spec.kill);
  }
  const waited = await request('terminal/wait_for_exit', { sessionId, terminalId });
  const output = await request('terminal/output', { sessionId, terminalId });
  const exit = waited.outcome === 'ok' ? waited.result : {};
  const out = output.outcome === 'ok' ? output.result : {};
  update({ sessionUpdate: 'tool_call_update', status: exit.exitCode === 0 ? 'completed' : 'failed' });
  if (!spec.keep) await request('terminal/release', { sessionId, terminalId });
  say('TERMINAL: exit=' + exit.exitCode + ' signal=' + exit.signal + ' truncated=' + out.truncated
    + ' status=' + (out.exitStatus ? 'yes' : 'no') + ' output=' + JSON.stringify(out.output));
  end();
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
