#!/usr/bin/env node
/**
 * Records what the real codex-acp says to BeagleTerm, for tests/fixtures/codex-channel.
 *
 *   node scripts/record-codex-channel.mjs [--out DIR] [--only NAME] [--agent PATH]
 *
 * PATH is codex-acp, or the dist/index.js of its package: give that one where codex-acp is a script that needs $HOME.
 *
 * The adapter and the Codex it bundles are the installed programs. This script stands in for the two ends around them:
 *   - BeagleTerm's daemon (AcpService): it sends the same `initialize`, and answers as the walk says;
 *   - the model: an HTTP server on 127.0.0.1 whose replies are written here, so no account is needed and no real
 *     conversation can get into a recording.
 * Every walk has a home and a project of its own in a new temporary folder and an environment of four variables, so the
 * user's Codex settings, sign-in and skills are neither read nor changed. Ids, paths and times are replaced by names
 * before anything is written, and a recording that still holds the temporary folder or the machine's name is refused.
 */
import { spawn } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import { hostname, tmpdir, userInfo } from 'node:os';
import path from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

const self = fileURLToPath(import.meta.url);
const arg = (name) => { const at = process.argv.indexOf(name); return at < 0 ? undefined : process.argv[at + 1]; };
const SILENCE_MS = 25_000;
/** Walks recorded at once; each has an adapter and a Codex of its own. */
const AT_ONCE = 4;

/** A question asked by an MCP server, in the two forms Codex passes on: this file, started again as that server. */
function mcpServer() {
  let nextId = 100;
  const waiting = new Map();
  const write = (message) => process.stdout.write(`${JSON.stringify({ jsonrpc: '2.0', ...message })}\n`);
  const ask = (params) => new Promise((resolve) => { const id = nextId++; waiting.set(id, resolve); write({ id, method: 'elicitation/create', params }); });
  createInterface({ input: process.stdin }).on('line', async (line) => {
    const { id, method, params, result } = JSON.parse(line);
    if (method === undefined) { waiting.get(id)?.(result); return; }
    if (method === 'initialize') write({ id, result: { protocolVersion: params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'desk', version: '1.0.0' } } });
    else if (method === 'tools/list') {
      write({ id, result: { tools: [{ name: 'book', description: 'Books a desk', inputSchema: { type: 'object', properties: {} }, annotations: { readOnlyHint: true } }] } });
    } else if (method === 'tools/call') {
      const answer = await ask({ message: 'Which floor?', requestedSchema: { type: 'object', properties: { floor: { type: 'string', enum: ['1', '2'] } }, required: ['floor'] } });
      write({ id, result: { content: [{ type: 'text', text: `booked: ${answer?.action}` }] } });
    } else if (id !== undefined) write({ id, result: {} });
  });
}

// ---- The model ----

let replies = 0;
function reply(items, deltas = []) {
  const id = `resp_${++replies}`;
  const events = [
    { type: 'response.created', response: { id } }, ...deltas,
    ...items.map((item, output_index) => ({ type: 'response.output_item.done', output_index, item })),
    { type: 'response.completed', response: { id, usage: { input_tokens: 1200, input_tokens_details: null, output_tokens: 80, output_tokens_details: null, total_tokens: 1280 } } }
  ];
  return { events };
}
function says(...chunks) {
  const id = `msg_${replies + 1}`;
  const item = { type: 'message', role: 'assistant', id };
  return reply([{ ...item, content: [{ type: 'output_text', text: chunks.join('') }] }], [
    { type: 'response.output_item.added', output_index: 0, item: { ...item, content: [] } },
    ...chunks.map((delta) => ({ type: 'response.output_text.delta', item_id: id, output_index: 0, content_index: 0, delta }))
  ]);
}
function thinks(text) {
  const id = `rs_${replies + 1}`;
  return {
    item: { type: 'reasoning', id, summary: [{ type: 'summary_text', text }], encrypted_content: null },
    deltas: [
      { type: 'response.output_item.added', output_index: 0, item: { type: 'reasoning', id, summary: [] } },
      { type: 'response.reasoning_summary_part.added', item_id: id, summary_index: 0 },
      { type: 'response.reasoning_summary_text.delta', item_id: id, summary_index: 0, delta: text }
    ]
  };
}
const call = (call_id, name, args, namespace) =>
  ({ type: 'function_call', id: `fc_${call_id}`, call_id, name, ...(namespace ? { namespace } : {}), arguments: JSON.stringify(args) });
const runs = (id, cmd, asks = true) => call(id, 'exec_command', { cmd, ...(asks ? { sandbox_permissions: 'require_escalated', justification: 'The walk asks for it' } : {}) });
const patches = (id, input) => ({ type: 'custom_tool_call', id: `ctc_${id}`, call_id: id, name: 'apply_patch', input });
/** Codex offers some tools only when the model looks for them. The tools found so far, with the names to call them by. */
const seeks = (query) => reply([{ type: 'tool_search_call', id: 'ts_search', call_id: 'call_search', execution: 'client', status: 'completed', arguments: { query, limit: 8 } }]);
const found = (input) => input.filter((i) => i.type === 'tool_search_output').flatMap((i) => i.tools)
  .flatMap((t) => (t.type === 'namespace' ? t.tools.map((n) => ({ name: n.name, namespace: t.name })) : [{ name: t.name }]));
/** A reply that begins and never ends. */
const hangs = (...chunks) => { const { events } = says(...chunks); return { events: events.filter((e) => !/done|completed/.test(e.type)), open: true }; };
const fails = (status, body) => ({ status, body, always: true });

async function startModel() {
  const queue = [];
  const state = { route: null, unscripted: 0, requests: [] };
  const server = http.createServer((req, res) => {
    let body = '';
    req.on('data', (chunk) => { body += chunk; });
    req.on('end', () => {
      if (req.method !== 'POST' || !(req.url ?? '').split('?')[0].endsWith('/responses')) { res.writeHead(404).end(); return; }
      state.requests.push(body);
      // Codex names a new conversation with a request of its own, at a moment of its own.
      const next = body.includes('generate a very short title') ? says('A walk') : state.route?.(body) ?? (queue[0]?.always ? queue[0] : queue.shift());
      if (!next) { state.unscripted++; state.extra = body; res.writeHead(400).end('the walk has no reply for this'); return; }
      if (next.status) { res.writeHead(next.status, { 'content-type': 'application/json' }).end(JSON.stringify(next.body)); return; }
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      for (const e of next.events) res.write(`event: ${e.type}\ndata: ${JSON.stringify(e)}\n\n`);
      if (!next.open) res.end();
    });
  });
  await new Promise((resolve, reject) => { server.once('error', reject); server.listen(0, '127.0.0.1', resolve); });
  return {
    url: `http://127.0.0.1:${server.address().port}/v1`, state,
    will(...next) { queue.push(...next); },
    clear() { queue.length = 0; },
    close() { server.closeAllConnections(); return new Promise((resolve) => server.close(resolve)); }
  };
}

// ---- BeagleTerm's end of the channel ----

/** What AcpService sends. A change there that is not made here makes the recordings of another client. */
const INITIALIZE = {
  protocolVersion: 1,
  clientCapabilities: {
    fs: { readTextFile: true, writeTextFile: true },
    session: { configOptions: { boolean: {} }, compaction: {} },
    elicitation: { form: {}, url: {} },
    terminal: true
  }
};

class Agent {
  constructor(command, place, log) {
    this.log = log;
    this.pending = new Map();
    this.watchers = new Set();
    this.nextId = log.nextId ?? 1;
    this.asked = [];
    this.child = spawn(...program(command), {
      cwd: place.project, stdio: ['pipe', 'pipe', 'pipe'],
      env: { PATH: process.env.PATH, HOME: place.home, CODEX_HOME: place.codexHome, LANG: 'C.UTF-8' }
    });
    // A program that has ended is reported by its exit, with what it said on stderr.
    this.child.stdin.on('error', () => {});
    this.stderr = '';
    this.child.stderr.on('data', (chunk) => { this.stderr = (this.stderr + chunk).slice(-4000); });
    this.exited = new Promise((resolve) => this.child.once('exit', (code, signal) => {
      log.push({ event: 'exited', code, signal });
      for (const { reject } of this.pending.values()) reject(new Error(`the agent exited (${code ?? signal})\n${this.stderr}`));
      resolve({ code, signal });
    }));
    createInterface({ input: this.child.stdout }).on('line', (line) => this.hear(JSON.parse(line)));
  }

  hear(message) {
    this.log.push({ from: 'agent', message });
    if (message.method === undefined) {
      const waits = this.pending.get(message.id);
      this.pending.delete(message.id);
      if (message.error) waits?.reject(Object.assign(new Error(message.error.message), { rpc: message.error }));
      else waits?.resolve(message.result);
    } else if (message.id !== undefined) this.asked.push(message);
    for (const watcher of [...this.watchers]) watcher(message);
  }

  write(message) {
    this.log.push({ from: 'client', message: { jsonrpc: '2.0', ...message } });
    this.child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', ...message })}\n`);
  }
  request(method, params) {
    const id = this.nextId++;
    this.log.nextId = this.nextId;
    const answer = new Promise((resolve, reject) => this.pending.set(id, { resolve, reject }));
    this.write({ id, method, params });
    return inTime(answer, `an answer to ${method}`, this);
  }
  notify(method, params) { this.write({ method, params }); }
  answer(request, result) { this.write({ id: request.id, result }); }
  refuse(request, message) { this.write({ id: request.id, error: { code: -32603, message } }); }

  /** The first message from now on that `test` accepts. */
  hears(test, what) {
    let watcher;
    const heard = new Promise((resolve) => { watcher = (m) => { if (test(m)) resolve(m); }; this.watchers.add(watcher); });
    return inTime(heard, what, this).finally(() => this.watchers.delete(watcher));
  }
  update(kind) { return this.hears((m) => m.params?.update?.sessionUpdate === kind, `an update ${kind}`); }
  /** The next request of the agent that no walk has taken yet. */
  async asks(method) {
    const has = () => this.asked.findIndex((m) => m.method === method);
    if (has() < 0) await this.hears((m) => m.method === method && m.id !== undefined, `the request ${method}`);
    return this.asked.splice(has(), 1)[0];
  }
  choose(request, optionId) { this.answer(request, { outcome: { outcome: 'selected', optionId } }); }
  async end() { this.child.stdin.end(); return inTime(this.exited, 'its exit', this); }
}

function inTime(promise, what, agent) {
  let timer;
  const late = new Promise((_, reject) => { timer = setTimeout(() => reject(new Error(`no ${what} within ${SILENCE_MS} ms\n${agent.stderr}`)), SILENCE_MS); });
  return Promise.race([promise, late]).finally(() => clearTimeout(timer));
}

/** `codex-acp` itself, or its `dist/index.js`, which this node then runs. */
const program = (command, ...args) => (command.endsWith('.js') ? [process.execPath, [command, ...args]] : [command, args]);

const text = (t) => [{ type: 'text', text: t }];
const settle = (ms = 700) => new Promise((resolve) => setTimeout(resolve, ms));

/** A session, ready for a prompt. `mode` is Codex's own: in its default one it judges what it asks for itself, and asks nobody. */
async function opened(w, { mode, ...more } = {}) {
  const agent = w.start();
  await agent.request('initialize', INITIALIZE);
  const session = await agent.request('session/new', { cwd: w.project, mcpServers: [], ...more });
  await settle();
  const sessionId = session.sessionId;
  if (mode) await agent.request('session/set_config_option', { sessionId, configId: 'mode', value: mode });
  return {
    agent, sessionId,
    prompt: (t) => agent.request('session/prompt', { sessionId, prompt: text(t) }),
    set: (configId, value) => agent.request('session/set_config_option', { sessionId, configId, value }),
    cancel: () => agent.notify('session/cancel', { sessionId })
  };
}
const refused = (promise) => promise.then(() => { throw new Error('it was not refused'); }, (error) => { if (!error.rpc) throw error; });

// ---- The walks ----

const walks = {
  'signed-out': {
    about: 'Codex has no sign-in: it says so when a session is asked for, and the process stays.',
    provider: false,
    async run(w) {
      const agent = w.start();
      await agent.request('initialize', INITIALIZE);
      await refused(agent.request('session/new', { cwd: w.project, mcpServers: [] }));
      await agent.end();
    }
  },
  'turn-with-command': {
    about: 'A turn that thinks, asks to run a command, runs it and answers; then a turn of text alone.',
    async run(w) {
      const { agent, prompt } = await opened(w, { mode: 'read-only' });
      const thought = thinks('**Looking at the folder**');
      w.model.will(reply([thought.item, runs('call_1', 'echo hello')], thought.deltas), says('The command ', 'printed hello.'), says('You are welcome.'));
      const turn = prompt('Run echo hello');
      agent.choose(await agent.asks('session/request_permission'), 'allow_once');
      await turn;
      await settle();
      await prompt('Thank you');
      await agent.end();
    }
  },
  'command-refused': {
    about: 'The user refuses a command: Codex interrupts its own turn, and says it was cancelled though nobody sent session/cancel.',
    async run(w) {
      const { agent, prompt } = await opened(w, { mode: 'read-only' });
      w.model.will(reply([runs('call_1', 'echo hello')]));
      const turn = prompt('Run echo hello');
      agent.choose(await agent.asks('session/request_permission'), 'cancel');
      await turn;
      await agent.end();
    }
  },
  'own-review': {
    about: 'In its default mode Codex has a model of its own judge the command, and nobody is asked: the judgement is shown as a tool call.',
    async run(w) {
      const { agent, prompt } = await opened(w);
      w.model.state.route = (body) => {
        if (/risk_level/.test(body) && !/call_1/.test(JSON.stringify(JSON.parse(body).input.at(-1)))) return says(JSON.stringify({ risk_level: 'low', user_authorization: 'high', outcome: 'allow', rationale: 'It only prints a word.' }));
        return body.includes('function_call_output') ? says('It printed hello.') : reply([runs('call_1', 'echo hello')]);
      };
      await prompt('Run echo hello');
      await agent.end();
    }
  },
  'file-edit': {
    about: 'Codex asks to change a file, and changes it.',
    async run(w) {
      const { agent, prompt } = await opened(w, { mode: 'read-only' });
      w.model.will(reply([patches('call_1', '*** Begin Patch\n*** Add File: notes.txt\n+one line\n*** End Patch\n')]), says('notes.txt is there.'));
      const turn = prompt('Write notes.txt');
      agent.choose(await agent.asks('session/request_permission'), 'allow_once');
      await turn;
      await agent.end();
    }
  },
  'two-requests': {
    about: 'Two commands of one reply: both requests are open at once, and are answered in the order they came, as the chat shows them.',
    async run(w) {
      const { agent, prompt } = await opened(w, { mode: 'read-only' });
      w.model.will(reply([runs('call_1', 'echo one'), runs('call_2', 'echo two')]), says('Both ran.'));
      const turn = prompt('Run both');
      const first = await agent.asks('session/request_permission');
      const second = await agent.asks('session/request_permission');
      agent.choose(first, 'allow_once');
      agent.choose(second, 'allow_once');
      await turn;
      await agent.end();
    }
  },
  'cancel-text': {
    about: 'Stop while text comes.',
    async run(w) {
      const { agent, prompt, cancel } = await opened(w);
      w.model.will(hangs('The first half'));
      const turn = prompt('Say something long');
      await agent.update('agent_message_chunk');
      cancel();
      await turn;
      w.model.will(says('Still here.'));
      await prompt('And now?');
      await agent.end();
    }
  },
  'cancel-open-request': {
    about: 'Stop while a request is open: BeagleTerm answers it with an error and sends session/cancel; Codex sends $/cancel_request.',
    async run(w) {
      const { agent, prompt, cancel } = await opened(w, { mode: 'read-only' });
      w.model.will(reply([runs('call_1', 'echo hello')]));
      const turn = prompt('Run echo hello');
      const request = await agent.asks('session/request_permission');
      cancel();
      await turn;
      agent.refuse(request, 'The user stopped the response.');
      await agent.end();
    }
  },
  'question-and-plan': {
    about: 'Plan mode: a question, a plan, the request to carry it out, and the turn that does, all inside one session/prompt.',
    async run(w) {
      const { agent, prompt, set } = await opened(w);
      await set('collaboration_mode', 'plan');
      w.model.will(
        reply([call('call_1', 'request_user_input', {
          questions: [{ id: 'colour', header: 'Colour', question: 'Which colour?', options: [{ label: 'Red', description: 'Like the logo' }, { label: 'Blue', description: 'Like the sky' }] }]
        })]),
        says('<proposed_plan>\n', '# Paint it blue\n\n- Buy paint\n- Paint\n', '</proposed_plan>'),
        reply([call('call_2', 'update_plan', { plan: [{ step: 'Buy paint', status: 'completed' }, { step: 'Paint', status: 'in_progress' }] })]),
        says('It is blue.')
      );
      const turn = prompt('Plan the painting');
      agent.answer(await agent.asks('elicitation/create'), { action: 'accept', content: { colour: 'Blue' } });
      const review = await agent.asks('session/request_permission');
      agent.choose(review, review.params.options.find((o) => o.kind.startsWith('allow')).optionId);
      await turn;
      await agent.end();
    }
  },
  'mcp-question': {
    about: 'A tool of an MCP server that BeagleTerm handed over asks the user a form.',
    async run(w) {
      const { agent, prompt } = await opened(w, { mcpServers: [{ name: 'desk', command: process.execPath, args: [self, '--mcp-server'], env: [] }] });
      w.model.state.route = (body) => {
        const { input } = JSON.parse(body);
        if (body.includes('call_1')) return says('A desk is booked.');
        if (!body.includes('call_search')) return seeks('desk book');
        const tool = found(input).find((t) => /book$/.test(t.name));
        return tool ? reply([call('call_1', tool.name, {}, tool.namespace)]) : says('There is no such tool.');
      };
      const turn = prompt('Book a desk');
      const next = await Promise.race([agent.asks('elicitation/create'), agent.asks('session/request_permission')]);
      if (next.method === 'session/request_permission') {
        agent.choose(next, next.params.options[0].optionId);
        agent.answer(await agent.asks('elicitation/create'), { action: 'accept', content: { floor: '2' } });
      } else agent.answer(next, { action: 'accept', content: { floor: '2' } });
      await turn;
      await agent.end();
    }
  },
  subagent: {
    about: 'Codex starts a subagent, which asks to run a command of its own on the session of the chat.',
    async run(w) {
      const { agent, prompt } = await opened(w, { mode: 'read-only' });
      w.model.state.route = (body) => {
        const { input } = JSON.parse(body);
        const said = JSON.stringify(input);
        if (!said.includes('Ask a helper')) return said.includes('call_child') ? says('Three files.') : reply([runs('call_child', 'echo three')]);
        if (said.includes('call_wait')) return says('The helper counted three files.');
        if (!said.includes('call_search')) return seeks('spawn_agent wait_agent');
        const tool = (name) => found(input).find((t) => t.name === name);
        const spawned = input.find((i) => i.type === 'function_call_output' && i.call_id === 'call_spawn')?.output;
        if (!spawned) return reply([call('call_spawn', 'spawn_agent', { message: 'Count the files' }, tool('spawn_agent')?.namespace)]);
        const id = /agent_id\\*":\s*\\*"([^"\\]+)/.exec(JSON.stringify(spawned))?.[1];
        return reply([call('call_wait', 'wait_agent', { targets: [id], timeout_ms: 20000 }, tool('wait_agent')?.namespace)]);
      };
      const turn = prompt('Ask a helper to count');
      agent.choose(await agent.asks('session/request_permission'), 'allow_once');
      await turn;
      await agent.end();
    }
  },
  'model-fails': {
    about: 'The model refuses for good: the error comes as text of the answer, and the turn ends as if it had succeeded.',
    async run(w) {
      const { agent, prompt } = await opened(w);
      w.model.will(fails(400, { error: { message: 'The model refused the request.', type: 'invalid_request_error' } }));
      await prompt('Say hello').catch((error) => { if (!error.rpc) throw error; });
      await agent.end();
    }
  },
  'usage-limit': {
    about: 'The usage limit is reached: the error comes as text, and session/prompt fails too.',
    async run(w) {
      const { agent, prompt } = await opened(w);
      w.model.will(fails(429, { error: { message: 'The usage limit has been reached', type: 'usage_limit_reached', plan_type: 'plus', resets_in_seconds: 3600 } }));
      await prompt('Say hello').catch((error) => { if (!error.rpc) throw error; });
      await agent.end();
    }
  },
  'sign-in-lost': {
    about: 'The model answers 401 in the middle of a session.',
    async run(w) {
      const { agent, prompt } = await opened(w);
      w.model.will(fails(401, { error: { message: 'Unauthorized', type: 'invalid_request_error' } }));
      await prompt('Say hello').catch((error) => { if (!error.rpc) throw error; });
      await agent.end();
    }
  },
  settings: {
    about: 'The settings BeagleTerm changes, one the adapter does not have, and the commands it answers itself.',
    async run(w) {
      const { agent, prompt, set } = await opened(w);
      await set('mode', 'read-only');
      await set('reasoning_effort', 'low');
      await refused(set('no-such-setting', 'x'));
      await prompt('/status');
      await prompt('/plan');
      await agent.end();
    }
  },
  compaction: {
    about: 'Compaction asked for with /compact.',
    async run(w) {
      const { agent, prompt } = await opened(w);
      w.model.will(says('Hello.'), says('We said hello.'));
      await prompt('Say hello');
      await prompt('/compact');
      await agent.end();
    }
  },
  resumed: {
    about: 'A new process loads the session of an earlier one: the history is replayed before session/load is answered. A session that is not there is refused.',
    async run(w) {
      const { agent, prompt, sessionId } = await opened(w);
      w.model.will(reply([runs('call_1', 'echo hello', false)]), says('It printed hello.'), says('Yes, I remember.'));
      await prompt('Run echo hello');
      await agent.end();
      const later = w.start();
      await later.request('initialize', INITIALIZE);
      await refused(later.request('session/load', { sessionId: '00000000-0000-7000-8000-000000000000', cwd: w.project, mcpServers: [] }));
      await later.request('session/load', { sessionId, cwd: w.project, mcpServers: [] });
      await settle();
      await later.request('session/prompt', { sessionId, prompt: text('Do you remember?') });
      await later.end();
    }
  },
  'codex-crashes': {
    about: 'The Codex behind the adapter dies in the middle of a turn: the prompt fails with 1001, the adapter stays, and the next prompt starts Codex again.',
    async run(w) {
      const { agent, prompt } = await opened(w);
      w.model.will(says('Hello.'));
      await prompt('Say hello');
      w.model.will(hangs('Half an'));
      const turn = prompt('Say something long');
      await agent.update('agent_message_chunk');
      const failed = refused(turn);
      stopCodexOf(agent.child.pid);
      await failed;
      w.model.will(says('Back again.'));
      await prompt('Are you there?');
      await agent.end();
    }
  },
  'adapter-dies': {
    about: 'The adapter itself is killed in the middle of a turn: nothing more is said and the prompt has no answer.',
    async run(w) {
      const { agent, prompt } = await opened(w);
      w.model.will(hangs('Half an'));
      const turn = prompt('Say something long').catch(() => {});
      await agent.update('agent_message_chunk');
      agent.child.kill('SIGKILL');
      await agent.exited;
      await turn;
    }
  }
};

/** Ends the Codex processes below `pid`, which this script started, and nothing else. */
function stopCodexOf(pid) {
  const below = (parent) => {
    try { return readFileSync(`/proc/${parent}/task/${parent}/children`, 'utf8').trim().split(/\s+/).filter(Boolean).map(Number); } catch { return []; }
  };
  const all = [];
  for (let level = below(pid); level.length; level = level.flatMap(below)) all.push(...level);
  if (!all.length) throw new Error('the adapter has no process below it');
  for (const child of all.reverse()) try { process.kill(child, 'SIGKILL'); } catch { /* it went with its parent */ }
}

// ---- What is written ----

/** Ids, paths and times by name, so that a recording made again differs only where Codex does. */
function withoutTheMachine(log, places) {
  const names = new Map();
  const uuid = /\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b/g;
  let out = JSON.stringify(log);
  for (const [real, name] of places) out = out.replaceAll(JSON.stringify(real).slice(1, -1), name);
  out = out.replace(uuid, (id) => names.get(id) ?? (names.set(id, `id-${names.size + 1}`), names.get(id)));
  const said = new Map();
  out = out.replace(/\b(msg|rs|resp)_\d+\b/g, (id, kind) => said.get(id) ?? (said.set(id, `${kind}-${said.size + 1}`), said.get(id)));
  return JSON.parse(out, (key, value) => {
    if (/^(updatedAt|createdAt|timestamp|startedAt|completedAt)$/.test(key)) return typeof value === 'number' ? 0 : '2026-12-30T00:00:00Z';
    if (/^(durationMs|duration_ms|pid|processId|process_id)$/.test(key) && value !== null) return typeof value === 'number' ? 0 : '0';
    return value;
  });
}

async function record(name, { about, provider = true, run }, command, version) {
  const root = mkdtempSync(path.join(tmpdir(), 'codex-channel-'));
  const place = { home: path.join(root, 'home'), codexHome: path.join(root, 'home', '.codex'), project: path.join(root, 'project') };
  mkdirSync(place.codexHome, { recursive: true });
  mkdirSync(place.project);
  const model = await startModel();
  const log = [];
  const started = [];
  try {
    writeFileSync(path.join(place.codexHome, 'config.toml'), [
      'check_for_update_on_startup = false', 'model = "gpt-5.5"', ...(provider ? ['model_provider = "walk"'] : []), '',
      '[analytics]', 'enabled = false', '',
      ...(provider ? ['[model_providers.walk]', 'name = "walk"', `base_url = "${model.url}"`, 'wire_api = "responses"', 'request_max_retries = 0', 'stream_max_retries = 0', ''] : [])
    ].join('\n'));
    await run({ project: place.project, model, start: () => { if (started.length) log.push({ event: 'started again' }); started.push(new Agent(command, place, log)); return started.at(-1); } });
    if (model.state.unscripted) throw new Error(`Codex asked the model ${model.state.unscripted} times more than the walk expects, last with: ${JSON.stringify(JSON.parse(model.state.extra).input.at(-1)).slice(0, 300)}`);
  } catch (error) {
    error.log = log;
    throw error;
  } finally {
    for (const agent of started) agent.child.kill();
    await Promise.all(started.map((agent) => agent.exited));
    await model.close();
    rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
  }
  const recording = {
    tool: version, recorded: new Date().toISOString().slice(0, 10), about,
    channel: withoutTheMachine(log, [[place.project, '/project'], [place.codexHome, '/codex-home'], [place.home, '/home'], [root, '/tmp'], [self, '/record-codex-channel.mjs'], [process.execPath, 'node'], [model.url, 'http://model']])
  };
  const written = JSON.stringify(recording);
  for (const own of [root, hostname(), `/home/${userInfo().username}`]) {
    if (written.includes(own)) throw new Error(`the recording of ${name} still names this machine`);
  }
  return recording;
}

async function versionOf(command) {
  const child = spawn(...program(command, '--version'), { stdio: ['ignore', 'pipe', 'inherit'] });
  let out = '';
  child.stdout.on('data', (chunk) => { out += chunk; });
  await new Promise((resolve, reject) => { child.once('error', reject); child.once('close', resolve); });
  return out.trim();
}

async function main() {
  const command = arg('--agent') ?? 'codex-acp';
  const out = path.resolve(arg('--out') ?? path.join(path.dirname(self), '..', 'tests', 'fixtures', 'codex-channel'));
  const only = arg('--only');
  if (only && !walks[only]) throw new Error(`no walk '${only}'. There are: ${Object.keys(walks).join(', ')}`);
  const version = await versionOf(command);
  mkdirSync(out, { recursive: true });
  let failed = 0;
  const waiting = Object.entries(walks).filter(([name]) => !only || name === only);
  const next = async () => {
    for (let entry = waiting.shift(); entry; entry = waiting.shift()) {
      const [name, walk] = entry;
      try {
        const { channel, ...about } = await record(name, walk, command, version);
        const lines = channel.map((one) => `    ${JSON.stringify(one)}`).join(',\n');
        writeFileSync(path.join(out, `${name}.json`), `${JSON.stringify(about, null, 2).slice(0, -2)},\n  "channel": [\n${lines}\n  ]\n}\n`);
        console.log(`${name}: ${channel.length} entries`);
      } catch (error) {
        failed++;
        console.error(`${name}: ${error.message}`);
        if (process.argv.includes('--verbose')) for (const one of error.log ?? []) console.error(JSON.stringify(one).slice(0, 700));
      }
    }
  };
  await Promise.all(Array.from({ length: AT_ONCE }, next));
  process.exitCode = failed ? 1 : 0;
}

if (process.argv.includes('--mcp-server')) mcpServer();
else await main();
