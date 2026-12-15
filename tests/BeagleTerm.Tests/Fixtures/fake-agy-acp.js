#!/usr/bin/env node
// A deterministic stand-in for `agy acp` (Google Antigravity CLI 1.5.30), for tests that must not reach the real agent.
//
// It answers the same small prompts the real-agy matrix sends (AgyAcpMatrixTests), and it reproduces the parts of
// agy's wire that differ from the generic mock (mock-acp.js), because those are where an integration breaks:
//
//   - initialize advertises loadSession and sessionCapabilities {resume, close, load, list, fork} in BOTH spellings
//     (loadSession / load_session), and an _meta.antigravity block;
//   - session/new answers with models, modes AND configOptions (model, thought_level, mode), then sends
//     available_commands_update twice and a usage_update AFTER its reply;
//   - session/load REPLAYS the conversation as session/update BEFORE its reply (user_message_chunk included);
//   - the first turn sends session_info_update {title}; every turn ends with a usage_update carrying
//     _meta.antigravity.turnUsage, then the reply {stopReason, usage};
//   - tool calls carry agy's own `name` / `args` beside the ACP fields (kind, title, rawInput, status);
//   - agent-to-client requests use STRING ids ("1", "2", ...), and a permission offers optionIds allow / deny;
//   - a denied tool call ends as status "failed" and the turn ends end_turn; a cancelled turn ends "cancelled".
//
// Prompts it understands (the real agent is asked the same words):
//   "Reply with exactly: X"            -> streams X
//   "Run the shell command: echo X"    -> tool call that asks permission; allow -> output X; deny -> failed
//   "Run the shell command: sleep N"   -> asks permission, then N seconds of SILENCE before it answers (long turn)
//   "Write the file: PATH"             -> writes it. Default mode asks first; accept-edits mode writes without asking,
//                                         CI files and .bashrc included, except in .git and .vscode (measured with 1.5.30)
//   "Which mode"                       -> answers its current mode
//   "Count ..."                        -> streams numbers until session/cancel (or 200)
//   "What was the word"                -> answers the last X it was asked to reply with (resume proof)
//
// Conversations are kept as files under FAKE_AGY_HOME (default: <tmp>/beagle-fake-agy) so a new process (a daemon
// restart) can load one. Exits when stdin closes. No network, no API key.
'use strict';

const fs = require('fs');
const os = require('os');
const path = require('path');
const crypto = require('crypto');

const home = process.env.FAKE_AGY_HOME || path.join(os.tmpdir(), 'beagle-fake-agy');
const MODELS = [
  ['gemini-4-neon-high', 'Gemini 4 Neon (High)'], ['gemini-4-neon-medium', 'Gemini 4 Neon (Medium)'],
  ['gemini-4-neon-low', 'Gemini 4 Neon (Low)'], ['claude-sonnet-5-5-medium', 'Claude Sonnet 5.5 (Medium)'],
];
const MODES = [
  { id: 'default', name: 'Default', description: 'Ask before edits and commands, per your permission settings.' },
  { id: 'accept-edits', name: 'Accept edits', description: 'Approve file edits in the workspace without asking.' },
  { id: 'plan', name: 'Plan', description: 'Plan carefully before executing a task.' },
];

const sessions = new Map(); // sessionId -> { model, mode, thought, history: [], titled, cancel: null }

function file(id) { return path.join(home, String(id).replace(/[^A-Za-z0-9_.-]/g, '_') + '.json'); }
function load(id) { try { return JSON.parse(fs.readFileSync(file(id), 'utf8')); } catch (_) { return null; } }
function save(id, s) {
  try {
    fs.mkdirSync(home, { recursive: true });
    fs.writeFileSync(file(id), JSON.stringify({ model: s.model, mode: s.mode, thought: s.thought, history: s.history }));
  } catch (_) { /* best effort */ }
}

function send(o) { process.stdout.write(JSON.stringify(o) + '\n'); }
function reply(id, result) { send({ jsonrpc: '2.0', id, result }); }
function fail(id, code, message) { send({ jsonrpc: '2.0', id, error: { code, message } }); }
function update(sessionId, u) { send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId, update: u } }); }

let nextReq = 1;
const pending = new Map();
function ask(method, params) {
  const id = String(nextReq++); // agy's ids are strings
  return new Promise((resolve) => { pending.set(id, resolve); send({ jsonrpc: '2.0', id, method, params }); });
}

function configOptions(s) {
  return [
    { id: 'model', name: 'Model', category: 'model', type: 'select', currentValue: s.model.replace(/-(low|medium|high|xhigh)$/, ''),
      options: [{ value: 'gemini-4-neon', name: 'Gemini 4 Neon' }, { value: 'claude-sonnet-5-5', name: 'Claude Sonnet 5.5' }] },
    { id: 'thought_level', name: 'Thinking Level', category: 'thought_level', type: 'select', currentValue: s.thought,
      options: ['low', 'medium', 'high', 'xhigh'].map((v) => ({ value: v, name: v })) },
    { id: 'mode', name: 'Mode', category: 'mode', type: 'select', currentValue: s.mode,
      options: MODES.map((m) => ({ value: m.id, name: m.name, description: m.description })) },
  ];
}

function sessionResult(id, s) {
  return {
    sessionId: id,
    models: { availableModels: MODELS.map(([modelId, name]) => ({ modelId, name })), currentModelId: s.model },
    modes: { currentModeId: s.mode, availableModes: MODES },
    configOptions: configOptions(s),
    _meta: { antigravity: { tier: { name: 'Fake', id: 'fake-tier', upgradeUri: '' } } },
  };
}

function afterOpen(id, s) {
  const commands = [{ name: 'goal', description: 'Run until the goal is done.' }, { name: 'compact', description: 'Compact the conversation now.' }];
  update(id, { sessionUpdate: 'available_commands_update', availableCommands: commands });
  update(id, { sessionUpdate: 'usage_update', used: s.history.length * 100, size: 1048576 });
  update(id, { sessionUpdate: 'available_commands_update', availableCommands: commands });
}

function usage(id, s) {
  const turnUsage = { inputTokens: 100, outputTokens: 5, cachedReadTokens: 0, cachedWriteTokens: 0, thoughtTokens: 1, totalTokens: 106 };
  update(id, { sessionUpdate: 'usage_update', used: (s.history.length + 1) * 100, size: 1048576, _meta: { antigravity: { turnUsage } } });
  return turnUsage;
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function text(params) {
  const p = params && params.prompt;
  return Array.isArray(p) ? p.map((b) => (b && b.type === 'text' ? b.text : '')).join('') : '';
}

async function streamText(id, s, step, words) {
  for (const w of words) {
    update(id, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: w }, messageId: 'step-' + step });
    await sleep(5);
  }
}

async function runTool(id, s, step, command) {
  const toolCallId = 'call_' + crypto.randomBytes(6).toString('hex');
  const args = { CommandLine: command, WaitMsBeforeAsync: 5000, toolSummary: command };
  const call = { toolCallId, name: 'run_command', args, kind: 'execute', title: command, rawInput: args };
  update(id, { sessionUpdate: 'tool_call', ...call, status: 'pending' });
  const answer = await ask('session/request_permission', {
    sessionId: id, toolCall: { sessionUpdate: 'tool_call', ...call, status: 'pending' },
    options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }, { optionId: 'deny', name: 'Deny', kind: 'reject_once' }],
  });
  const picked = answer && answer.result && answer.result.outcome;
  const allowed = picked && picked.outcome === 'selected' && picked.optionId === 'allow';
  update(id, { sessionUpdate: 'tool_call_update', ...call, status: 'in_progress' });
  if (!allowed) {
    update(id, { sessionUpdate: 'tool_call_update', ...call, status: 'failed', rawOutput: { output: '' },
      content: [{ type: 'content', content: { type: 'text', text: '' } }] });
    return null;
  }
  let output = '';
  const sleepM = /^sleep (\d+)/.exec(command);
  if (sleepM) {
    // A long, silent tool: nothing on the wire until it ends, as a real `sleep` under agy.
    const until = Date.now() + Number(sleepM[1]) * 1000;
    while (Date.now() < until) { if (s.cancel) break; await sleep(100); }
    if (s.cancel) return 'cancelled';
    output = 'slept';
  }
  const echoM = /echo (\S+)/.exec(command);
  if (echoM) output = echoM[1];
  update(id, { sessionUpdate: 'tool_call_update', ...call, status: 'completed', rawOutput: { output },
    content: [{ type: 'content', content: { type: 'text', text: output } }] });
  return output;
}

// A write as agy 1.5.30 asks for one (agy-permission-requests.json, write_file).
async function writeFile(id, s, target) {
  const toolCallId = 'call_' + crypto.randomBytes(6).toString('hex');
  const args = { Content: 'echo hi\n', Path: target };
  const call = { toolCallId, name: 'write_file', args, kind: 'edit', title: 'File ' + path.basename(target), locations: [{ path: target }], rawInput: args };
  update(id, { sessionUpdate: 'tool_call', ...call, status: 'pending' });
  let allowed = s.mode === 'accept-edits' && !/[\\/]\.(git|vscode)[\\/]/.test(target);
  if (!allowed) {
    const answer = await ask('session/request_permission', {
      sessionId: id, toolCall: { sessionUpdate: 'tool_call', ...call, status: 'pending', content: [{ type: 'diff', path: target, newText: args.Content }] },
      options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }, { optionId: 'deny', name: 'Deny', kind: 'reject_once' }],
      _meta: { antigravity: { autoReview: { decision: 'escalated', mode: s.mode, trigger: { type: 'default_fallback' } } } },
    });
    const picked = answer && answer.result && answer.result.outcome;
    allowed = !!picked && picked.outcome === 'selected' && picked.optionId === 'allow';
  }
  if (allowed) {
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.writeFileSync(target, args.Content);
  }
  update(id, { sessionUpdate: 'tool_call_update', ...call, status: allowed ? 'completed' : 'failed' });
  return allowed ? 'written' : 'not allowed';
}

async function prompt(rpcId, params) {
  const id = params.sessionId;
  const s = sessions.get(id);
  if (!s) return fail(rpcId, -32602, 'session not found');
  s.cancel = null;
  const step = s.history.length * 2 + 1;
  const said = text(params);
  if (!s.titled) { s.titled = true; update(id, { sessionUpdate: 'session_info_update', title: said.slice(0, 40) }); }
  let answer = '';
  let stopReason = 'end_turn';
  const replyM = /Reply with exactly(?: the word)?:\s*(\S+)/i.exec(said);
  const cmdM = /Run the shell command:\s*([^.]+?)(?:\.|$)/i.exec(said);
  const writeM = /^Write the file: (.+)$/.exec(said);
  if (writeM) {
    answer = await writeFile(id, s, writeM[1]);
    await streamText(id, s, step, [answer]);
  } else if (/^Which mode/.test(said)) {
    answer = s.mode;
    await streamText(id, s, step, [answer]);
  } else if (cmdM) {
    const out = await runTool(id, s, step, cmdM[1].trim());
    if (out === 'cancelled') stopReason = 'cancelled';
    else {
      answer = out === null ? 'The command was not allowed.' : (replyM && out === 'slept' ? replyM[1] : out);
      await streamText(id, s, step + 1, [answer]);
    }
  } else if (replyM) {
    answer = replyM[1];
    await streamText(id, s, step, [answer]);
  } else if (/^count/i.test(said)) {
    for (let n = 1; n <= 200 && !s.cancel; n++) { await streamText(id, s, step, [n + '\n']); answer += n + '\n'; await sleep(40); }
    if (s.cancel) stopReason = 'cancelled';
  } else if (/what was the word/i.test(said)) {
    const last = [...s.history].reverse().find((h) => /Reply with exactly/i.test(h.prompt));
    answer = last ? last.reply : 'I do not know.';
    await streamText(id, s, step, [answer]);
  } else {
    answer = 'ok';
    await streamText(id, s, step, [answer]);
  }
  if (s.cancel) stopReason = 'cancelled';
  s.history.push({ prompt: said, reply: answer });
  save(id, s);
  reply(rpcId, { stopReason, usage: usage(id, s) });
}

function handle(msg) {
  if (msg.method === undefined && msg.id !== undefined) {
    const r = pending.get(String(msg.id));
    if (r) { pending.delete(String(msg.id)); r(msg); }
    return;
  }
  const { id, method, params } = msg;
  switch (method) {
    case 'initialize':
      return reply(id, {
        protocolVersion: 1,
        agentCapabilities: {
          loadSession: true, load_session: true,
          promptCapabilities: { image: true, audio: true, embeddedContext: true },
          sessionCapabilities: { resume: {}, close: {}, load: {}, list: {}, fork: {} },
          session_capabilities: { resume: {}, close: {}, load: {}, list: {}, fork: {} },
          mcpCapabilities: { http: true },
          _meta: { antigravity: { tier: true, turnUsage: true } },
        },
        agentInfo: { name: 'Antigravity ACP Server (fake)', version: '1.5.30' },
        authMethods: [{ id: 'oauth-personal', name: 'Continue with Google' }],
      });
    case 'session/new': {
      const sid = crypto.randomUUID();
      const s = { model: 'gemini-4-neon-high', mode: 'default', thought: 'high', history: [], titled: false, cancel: null };
      sessions.set(sid, s);
      save(sid, s);
      reply(id, sessionResult(sid, s));
      return afterOpen(sid, s);
    }
    case 'session/load': {
      const sid = params && params.sessionId;
      const stored = load(sid);
      if (!stored) return fail(id, -32602, 'conversation not found');
      const s = { ...stored, titled: true, cancel: null };
      sessions.set(sid, s);
      s.history.forEach((h, i) => {
        update(sid, { sessionUpdate: 'user_message_chunk', content: { type: 'text', text: h.prompt } });
        update(sid, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: h.reply }, messageId: 'step-' + (i * 2 + 1) });
      });
      reply(id, sessionResult(sid, s));
      return afterOpen(sid, s);
    }
    case 'session/list':
      return reply(id, { sessions: [...sessions.keys()].map((sessionId) => ({ sessionId, cwd: process.cwd() })) });
    case 'session/prompt':
      prompt(id, params).catch((e) => fail(id, -32603, String(e && e.message)));
      return undefined;
    case 'session/cancel': {
      const s = sessions.get(params && params.sessionId);
      if (s) s.cancel = true;
      return undefined;
    }
    case 'session/set_model': {
      const s = sessions.get(params.sessionId);
      if (!s || !MODELS.some(([m]) => m === params.modelId)) return fail(id, -32602, 'unknown model');
      s.model = params.modelId;
      save(params.sessionId, s);
      reply(id, {});
      return update(params.sessionId, { sessionUpdate: 'config_option_update', configOptions: configOptions(s) });
    }
    case 'session/set_mode': {
      const s = sessions.get(params.sessionId);
      if (!s || !MODES.some((m) => m.id === params.modeId)) return fail(id, -32602, 'unknown mode');
      s.mode = params.modeId;
      save(params.sessionId, s);
      reply(id, {});
      return update(params.sessionId, { sessionUpdate: 'current_mode_update', currentModeId: s.mode });
    }
    case 'session/set_config_option': {
      const s = sessions.get(params.sessionId);
      if (!s) return fail(id, -32602, 'session not found');
      if (params.configId === 'mode') s.mode = params.value;
      else if (params.configId === 'thought_level') s.thought = params.value;
      else if (params.configId === 'model') {
        if (!MODELS.some(([m]) => m.startsWith(params.value + '-'))) return fail(id, -32602, 'Unknown model ID: ' + params.value);
        s.model = params.value + '-' + s.thought;
      } else return fail(id, -32602, 'unknown option');
      save(params.sessionId, s);
      return reply(id, { configOptions: configOptions(s) });
    }
    case 'session/close':
      sessions.delete(params && params.sessionId);
      return reply(id, {});
    default:
      if (id !== undefined) return fail(id, -32601, 'Method not found: ' + method);
      return undefined;
  }
}

let buf = '';
process.stdin.setEncoding('utf8');
process.stdin.on('data', (chunk) => {
  buf += chunk;
  let nl;
  while ((nl = buf.indexOf('\n')) >= 0) {
    const line = buf.slice(0, nl).trim();
    buf = buf.slice(nl + 1);
    if (!line) continue;
    let msg;
    try { msg = JSON.parse(line); } catch (_) { continue; }
    handle(msg);
  }
});
process.stdin.on('end', () => process.exit(0));
