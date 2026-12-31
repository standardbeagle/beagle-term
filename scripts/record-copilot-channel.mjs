#!/usr/bin/env node
/**
 * Records what the real GitHub Copilot CLI and its client say to each other over ACP, for the models
 * tests/Statewalk/models/window/copilot-cli-*.kdl: copilot-channel-recordings.test.ts replays the files as walks of those models.
 * Run by hand when a new version is to be compared, with a `copilot` that need not be installed (`npm pack @github/copilot-linux-x64`):
 *
 *   node scripts/record-copilot-channel.mjs <path of copilot> [scenario ...]
 *
 * It needs no account and uses none. The program runs offline, in a home of its own and without the login keyring, and its model is a
 * script in this file, served on 127.0.0.1. So the program and its protocol are real, and what the model says is made up.
 *
 * A file has one JSON object a line: {"program", "version", "model"}, then {"to": message} (client to program), {"from": message}
 * (program to client), {"ends": how} when the client closes the input or kills the program, and {"exit": code, "signal"}. `scrub` takes out paths, ids, times and what the machine has installed.
 */
import { spawn } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

const OUT = resolve(dirname(fileURLToPath(import.meta.url)), '../tests/fixtures/copilot-cli-channel');
const ANSWER_LIMIT_MS = 40_000;
/** Scenarios at a time: each is one program that mostly waits. */
const AT_ONCE = 6;
const MODE = 'https://agentclientprotocol.com/protocol/session-modes#';
/** What BeagleTerm says it can do (AcpService.InitializeAsync). */
const CLIENT = {
  fs: { readTextFile: true, writeTextFile: true }, session: { configOptions: { boolean: {} }, compaction: {} },
  elicitation: { form: {}, url: {} }, terminal: true
};

// The model: a prompt names its script as [[name]], and each request for that prompt gets the script's next step.

const says = (text, more = {}) => ({ text, ...more });
const uses = (...calls) => ({ calls });
const bash = (command, more = {}) => ['bash', { command, description: command, ...more }];
const question = ['ask_user', {
  message: 'Which?', requestedSchema: { type: 'object', properties: { choice: { type: 'string', enum: ['x', 'y'] } }, required: ['choice'] }
}];
const script = {
  hello: [says('Hello there.', { thinks: 'thinking' })],
  read: [uses(['view', { path: 'WORK/a.txt' }]), says('read it')],
  list: [uses(bash('ls')), says('listed')],
  two: [uses(bash('touch one.txt'), bash('touch two.txt')), says('both done')],
  edit: [uses(['edit', { path: 'WORK/a.txt', old_str: 'alpha', new_str: 'beta' }]), says('edited')],
  create: [uses(['create', { path: 'WORK/new.txt', file_text: 'new\n' }]), says('created')],
  ask: [uses(question), says('thank you')],
  mixed: [uses(question, bash('touch one.txt')), says('both done')],
  todos: [uses(['sql', { description: 'todos', query: "INSERT INTO todos (id,title,status) VALUES ('a','First','in_progress'),('b','Second','pending')" }]), says('planned')],
  exitplan: [uses(['exit_plan_mode', { summary: '- do it', actions: ['interactive'], recommendedAction: 'interactive' }]), says('went on')],
  explore: [uses(['task', { agent_type: 'explore', name: 'look', description: 'look around', prompt: '[[hello]]', mode: 'sync' }]), says('explored')],
  background: [uses(bash('sleep 3', { mode: 'async' })), says('started')],
  slow: [says('one two three four five six seven eight nine ten', { every: 300 })],
  refused: [{ status: 400 }],
  limited: [{ status: 429 }]
};

const textOf = (message) => (typeof message.content === 'string' ? message.content : JSON.stringify(message.content ?? ''));

/** An OpenAI-style chat/completions server for one scenario, which answers from `script`. */
async function startModel(work) {
  let calls = 0;
  const server = createServer((request, response) => {
    let body = '';
    request.on('data', (chunk) => { body += chunk; if (body.length > 8_000_000) request.destroy(); });
    request.on('end', async () => {
      if (!request.url.includes('chat/completions')) { response.writeHead(404).end('{}'); return; }
      const { messages } = JSON.parse(body);
      const at = messages.findLastIndex((m) => m.role === 'user' && /\[\[\w+\]\]/.test(textOf(m)));
      const name = textOf(messages[at]).match(/.*\[\[(\w+)\]\]/s)[1];
      const step = script[name][messages.slice(at).filter((m) => m.role === 'assistant').length] ?? says('and done');
      if (step.status) {
        response.writeHead(step.status, { 'content-type': 'application/json', 'retry-after': '1' })
          .end(JSON.stringify({ error: { message: 'scripted failure', type: 'invalid_request_error', code: 'scripted' } }));
        return;
      }
      const event = (choices, more = {}) => response.write(`data: ${JSON.stringify({ id: 'c', object: 'chat.completion.chunk', created: 1, model: 'scripted', choices, ...more })}\n\n`);
      const piece = (delta, finish_reason = null) => event([{ index: 0, delta, finish_reason }]);
      response.writeHead(200, { 'content-type': 'text/event-stream' });
      piece({ role: 'assistant', content: '' });
      if (step.thinks) piece({ reasoning_content: step.thinks });
      for (const word of step.text?.match(/\S+\s*/g) ?? []) {
        piece({ content: word });
        if (step.every) await sleep(step.every);
        if (response.destroyed) return;
      }
      step.calls?.forEach(([tool, args], index) => piece({
        tool_calls: [{ index, id: `call-${++calls}`, type: 'function', function: { name: tool, arguments: JSON.stringify(args).replaceAll('WORK', work) } }]
      }));
      piece({}, step.calls ? 'tool_calls' : 'stop');
      event([], { usage: { prompt_tokens: 100, completion_tokens: 10, total_tokens: 110 } });
      response.end('data: [DONE]\n\n');
    });
  });
  server.maxConnections = 16;
  server.requestTimeout = 30_000;
  await new Promise((listening) => server.listen(0, '127.0.0.1', listening));
  return { port: server.address().port, stop() { server.close(); server.closeAllConnections(); } };
}

const sleep = (ms) => new Promise((done) => setTimeout(done, ms));

/** One running Copilot CLI and everything said on its channel. */
function startCopilot(program, { home, work, port }) {
  const child = spawn(program, ['--acp', '--stdio'], {
    cwd: work,
    env: {
      HOME: home, PATH: '/usr/bin:/bin', TERM: 'dumb', COPILOT_AUTO_UPDATE: 'false',
      // Without these the program finds the machine's own login in the keyring.
      DBUS_SESSION_BUS_ADDRESS: 'disabled:', XDG_RUNTIME_DIR: '/nonexistent',
      ...(port ? { COPILOT_OFFLINE: 'true', COPILOT_PROVIDER_BASE_URL: `http://127.0.0.1:${port}/v1`, COPILOT_MODEL: 'scripted', COPILOT_PROVIDER_API_KEY: 'none' } : {})
    }
  });
  const log = [];
  const waiting = new Map();
  const watchers = new Set();
  let lastId = 0;
  const put = (message) => { log.push({ to: message }); child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', ...message })}\n`); };
  const add = (entry) => { log.push(entry); for (const look of [...watchers]) look(); };
  child.stderr.resume();
  child.stdin.on('error', () => {});
  child.on('exit', (exit, signal) => add({ exit, signal }));
  createInterface({ input: child.stdout }).on('line', (line) => {
    const { jsonrpc: _version, ...message } = JSON.parse(line);
    add({ from: message });
    if (message.method === undefined) waiting.get(message.id)?.(message);
  });
  /** Waits until `find` gives something. */
  const until = (what, find) => new Promise((done, failed) => {
    const look = () => { const found = find(); if (found) { watchers.delete(look); clearTimeout(limit); done(found); } };
    const limit = setTimeout(() => { watchers.delete(look); failed(new Error(`no ${what}`)); }, ANSWER_LIMIT_MS);
    watchers.add(look);
    look();
  });
  const copilot = {
    child, log, until,
    call(method, params) {
      const id = ++lastId;
      put({ id, method, params });
      return until(`answer to ${method}`, () => log.find((e) => e.from?.id === id && !e.from.method)?.from);
    },
    tell: (method, params) => put({ method, params }),
    /** The program's open requests, once there are `count` in all. */
    async asks(count) {
      const all = () => log.filter((e) => e.from?.method && e.from.id !== undefined).map((e) => e.from);
      await until(`request ${count}`, () => all().length >= count);
      return all();
    },
    reply: (request, result) => put({ id: request.id, result }),
    fail: (request, message) => put({ id: request.id, error: { code: -32603, message } }),
    choose: (request, kind) => put({
      id: request.id, result: { outcome: { outcome: 'selected', optionId: request.params.options.find((o) => o.kind === kind).optionId } }
    }),
    updates: (kind) => log.filter((e) => e.from?.params?.update?.sessionUpdate === kind).length,
    initialize: (meta) => copilot.call('initialize', { protocolVersion: 1, clientCapabilities: { ...CLIENT, ...(meta ? { _meta: { 'github.com/copilot': meta } } : {}) } }),
    async open(meta) {
      await copilot.initialize(meta);
      copilot.session = (await copilot.call('session/new', { cwd: work, mcpServers: [] })).result.sessionId;
      // What it says of itself after the answer belongs before the first prompt.
      await sleep(700);
    },
    prompt: (name) => copilot.call('session/prompt', { sessionId: copilot.session, prompt: [{ type: 'text', text: `[[${name}]]` }] }),
    cancel: () => copilot.tell('session/cancel', { sessionId: copilot.session }),
    /** The end of a recording: the client closes the program's input, or ends it. */
    async end(signal) {
      log.push({ ends: signal ?? 'input closed' });
      if (signal) child.kill(signal); else child.stdin.end();
      await until('exit', () => log.find((e) => 'exit' in e));
    }
  };
  return copilot;
}

const streaming = (c) => c.until('text', () => c.updates('agent_message_chunk') >= 4);

const scenarios = {
  async 'plain-turns'(c) { await c.open(); await c.prompt('hello'); await c.prompt('hello'); await c.end(); },
  async 'read-file'(c) { await c.open(); await c.prompt('read'); await c.end(); },
  async 'read-only-command'(c) {
    await c.open(); const turn = c.prompt('list'); c.choose((await c.asks(1))[0], 'allow_once'); await turn; await c.end();
  },
  async 'two-commands'(c) {
    await c.open(); const turn = c.prompt('two'); const [first, second] = await c.asks(2);
    c.choose(first, 'reject_once'); await sleep(300); c.choose(second, 'allow_once'); await turn; await c.end();
  },
  async 'always-allow'(c) {
    await c.open(); const turn = c.prompt('two'); const [first, second] = await c.asks(2);
    c.choose(first, 'allow_always'); await sleep(300); c.choose(second, 'allow_once'); await turn; await c.end();
  },
  async 'edit-and-create'(c) {
    await c.open(); let turn = c.prompt('edit'); c.choose((await c.asks(1))[0], 'allow_once'); await turn;
    turn = c.prompt('create'); c.choose((await c.asks(2))[1], 'allow_once'); await turn; await c.end();
  },
  async 'question'(c) {
    await c.open(); const turn = c.prompt('ask'); c.reply((await c.asks(1))[0], { action: 'accept', content: { choice: 'x' } }); await turn; await c.end();
  },
  async 'question-declined'(c) {
    await c.open(); const turn = c.prompt('ask'); c.reply((await c.asks(1))[0], { action: 'decline' }); await turn; await c.end();
  },
  async 'question-and-permission'(c) {
    await c.open(); const turn = c.prompt('mixed'); const asked = await c.asks(2);
    for (const request of asked) {
      if (request.params.options) c.choose(request, 'allow_once'); else c.reply(request, { action: 'accept', content: { choice: 'y' } });
      await sleep(300);
    }
    await turn; await c.end();
  },
  async 'question-beside-refusal'(c) {
    await c.open(); const turn = c.prompt('mixed'); const asked = await c.asks(2); c.choose(asked.find((r) => r.params.options), 'reject_once');
    await sleep(1500); c.reply(asked.find((r) => !r.params.options), { action: 'cancel' }); await turn; await c.end();
  },
  async 'slash-command'(c) {
    await c.open(); await c.call('session/prompt', { sessionId: c.session, prompt: [{ type: 'text', text: '/context' }] }); await c.end();
  },
  async 'todos'(c) { await c.open(); await c.prompt('todos'); await c.end(); },
  async 'plan-mode'(c) {
    await c.open(); await c.call('session/set_mode', { sessionId: c.session, modeId: `${MODE}plan` }); await c.prompt('exitplan'); await c.end();
  },
  async 'subagent'(c) { await c.open(); await c.prompt('explore'); await c.end(); },
  async 'background-command'(c) {
    await c.open(); const turn = c.prompt('background'); c.choose((await c.asks(1))[0], 'allow_once'); await turn; await c.end();
  },
  async 'model-refuses'(c) { await c.open(); await c.prompt('refused'); await c.end(); },
  async 'model-limit'(c) { await c.open(); await c.prompt('limited'); await c.end(); },
  async 'cancel-text'(c) {
    await c.open(); const turn = c.prompt('slow'); await streaming(c); c.cancel(); await turn; c.cancel(); await sleep(300); await c.prompt('hello'); await c.end();
  },
  async 'cancel-two-permissions'(c) {
    await c.open(); const turn = c.prompt('two'); const asked = await c.asks(2); c.cancel(); await sleep(300);
    for (const request of asked) c.reply(request, { outcome: { outcome: 'cancelled' } });
    await turn; await c.end();
  },
  /** As BeagleTerm's Stop does it: the open requests are failed first, then the turn is cancelled. */
  async 'stop-with-permission'(c) {
    await c.open(); const turn = c.prompt('two'); for (const request of await c.asks(2)) c.fail(request, 'The operation was canceled.');
    c.cancel(); await turn; await c.end();
  },
  async 'cancel-question'(c) {
    await c.open(); const turn = c.prompt('ask'); const [request] = await c.asks(1); c.reply(request, { action: 'cancel' }); c.cancel(); await turn; await c.end();
  },
  async 'overtaking-prompt'(c) {
    await c.open(); const turn = c.prompt('slow'); await streaming(c); await Promise.all([turn, c.prompt('hello')]); await c.end();
  },
  async 'steering'(c) {
    await c.open(); const steer = () => c.call('_session/steering', { sessionId: c.session, prompt: [{ type: 'text', text: 'and this' }] });
    await steer(); const turn = c.prompt('slow'); await streaming(c); await steer(); await turn; await c.end();
  },
  async 'activity-events'(c) {
    await c.open({ interactive: true, events: ['assistant.turn_start', 'assistant.idle', 'session.idle'] });
    const turn = c.prompt('background'); c.choose((await c.asks(1))[0], 'allow_once'); await turn; await c.end();
  },
  async 'load'(c) {
    await c.open(); await c.prompt('read'); await c.call('session/list', {}); await c.call('session/close', { sessionId: c.session });
    await c.prompt('hello'); await c.call('session/load', { sessionId: c.session, cwd: c.work, mcpServers: [] }); await sleep(700);
    await c.prompt('hello'); await c.end();
  },
  async 'load-unknown'(c) {
    await c.initialize(); await c.call('session/load', { sessionId: '00000000-0000-4000-8000-000000000000', cwd: c.work, mcpServers: [] });
    c.session = (await c.call('session/new', { cwd: c.work, mcpServers: [] })).result.sessionId; await sleep(700); await c.prompt('hello'); await c.end();
  },
  async 'settings'(c) {
    await c.open(); const set = (configId, value) => c.call('session/set_config_option', { sessionId: c.session, configId, value });
    await c.call('session/set_mode', { sessionId: c.session, modeId: `${MODE}plan` }); await set('mode', `${MODE}autopilot`); await set('mode', `${MODE}agent`);
    await set('allow_all', 'on'); await set('allow_all', 'off'); await set('model', 'nope'); await c.call('session/set_model', { sessionId: c.session, modelId: 'scripted' });
    await c.call('session/set_mode', { sessionId: c.session, modeId: 'nope' }); await c.end();
  },
  async 'settings-in-a-turn'(c) {
    await c.open(); const turn = c.prompt('slow'); await streaming(c); await c.call('session/set_mode', { sessionId: c.session, modeId: `${MODE}plan` });
    await c.call('session/set_config_option', { sessionId: c.session, configId: 'model', value: 'nope' }); await turn; await c.end();
  },
  async 'unknown-methods'(c) {
    await c.open(); for (const method of ['session/resume', 'session/fork', 'session/delete']) await c.call(method, { sessionId: c.session, cwd: c.work, mcpServers: [] });
    await c.call('logout', {}); await c.end();
  },
  async 'signed-out'(c) {
    await c.initialize(); await c.call('session/new', { cwd: c.work, mcpServers: [] }); await c.call('authenticate', { methodId: 'copilot-login' });
    await c.call('session/load', { sessionId: '00000000-0000-4000-8000-000000000000', cwd: c.work, mcpServers: [] }); await c.end();
  },
  async 'terminated-in-turn'(c) { await c.open(); c.prompt('slow').catch(() => {}); await streaming(c); await c.end('SIGTERM'); },
  async 'killed-in-turn'(c) { await c.open(); c.prompt('slow').catch(() => {}); await streaming(c); await c.end('SIGKILL'); },
  async 'killed-at-start'(c) { await c.initialize(); await c.end('SIGKILL'); },
  async 'killed-between-turns'(c) { await c.open(); await c.prompt('hello'); await c.end('SIGKILL'); },
  async 'input-closed-with-permission'(c) { await c.open(); c.prompt('two').catch(() => {}); await c.asks(2); await c.end(); }
};

/** Said twice, or a detail of this program's tools that no client goes by. */
const DROPPED = new Set(['detailedContent', 'terminal-auth', 'structuredContent']);

/** What says something of the machine or changes with every run goes; the words of the protocol stay. */
function scrubber(places) {
  const ids = new Map();
  const text = (value) => {
    let s = value;
    for (const [path, name] of places) s = s.replaceAll(path, name);
    return s.replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/g, (id) => ids.get(id) ?? ids.set(id, `id-${ids.size + 1}`).get(id))
      .replace(/\d{4}-\d\d-\d\dT[\d:.]+Z/g, '2026-01-01T00:00:00.000Z')
      .replace(/^(Viewing|Editing|Creating) \S+\//, '$1 ')
      .replace(/^Warning: \d+ of \d+ skills .*/s, 'Warning: some skills exceeded the skill prompt budget.')
      .replace(/ \(Request ID: [^)]*\)/g, '');
  };
  return function scrub(value, key) {
    if (typeof value === 'string') return text(value);
    if (value === null || typeof value !== 'object') return ['used', 'size'].includes(key) ? 0 : value;
    if (Array.isArray(value)) return key === 'availableCommands' ? [] : value.map((v) => scrub(v));
    if (key === 'option') return { id: value.id, category: value.category, currentValue: text(String(value.currentValue)), values: value.options?.map((o) => text(o.value)) };
    return Object.fromEntries(Object.entries(value).filter(([k]) => !DROPPED.has(k) && !(k === 'description' && 'name' in value))
      .map(([k, v]) => [k, k === 'configOptions' && Array.isArray(v) ? v.map((o) => scrub(o, 'option')) : scrub(v, k)]));
  };
}

async function record(program, name) {
  const base = mkdtempSync(join(tmpdir(), 'copilot-channel-'));
  const home = join(base, 'home'), work = join(base, 'work');
  for (const dir of [home, work]) mkdirSync(dir);
  writeFileSync(join(work, 'a.txt'), 'alpha\n');
  const model = name === 'signed-out' ? null : await startModel(work);
  const copilot = Object.assign(startCopilot(program, { home, work, port: model?.port }), { work });
  try {
    await scenarios[name](copilot);
    const version = copilot.log.find((e) => e.from?.result?.agentInfo)?.from.result.agentInfo.version;
    const scrub = scrubber([[work, '/work'], [home, '/home'], [program, 'copilot']]);
    const lines = [{ program: 'GitHub Copilot CLI', version, model: model ? 'scripted' : null }, ...copilot.log.map((e) => scrub(e))];
    writeFileSync(join(OUT, `${name}.jsonl`), `${lines.map((l) => JSON.stringify(l)).join('\n')}\n`);
    console.log(`${name}: ${copilot.log.length} messages`);
  } catch (error) {
    process.exitCode = 1;
    console.error(`${name}: ${error.message}\n  last: ${copilot.log.slice(-3).map((e) => JSON.stringify(e).slice(0, 300)).join('\n        ')}`);
  } finally {
    if (copilot.child.exitCode === null) copilot.child.kill('SIGKILL');
    model?.stop();
    rmSync(base, { recursive: true, force: true });
  }
}

const [programPath, ...names] = process.argv.slice(2);
if (!programPath) { console.error('usage: node scripts/record-copilot-channel.mjs <path of copilot> [scenario ...]'); process.exit(2); }
mkdirSync(OUT, { recursive: true });
const todo = names.length ? names : Object.keys(scenarios);
await Promise.all(Array.from({ length: AT_ONCE }, async () => { for (let name = todo.shift(); name; name = todo.shift()) await record(resolve(programPath), name); }));
process.exit();
