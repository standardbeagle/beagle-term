/**
 * Records what the real `opencode acp` says and hears, for the opencode channel models
 * (docs/design/opencode-channel). One file per exchange goes to tests/fixtures/opencode-channel.
 *
 *   node scripts/record-opencode-channel.mjs [--opencode <program>] [--out <folder>] [exchange ...]
 *
 * The program is the real one; the model behind it is not. A stand-in for a model's HTTP interface answers from the
 * scripts below, so a recording needs no sign-in, costs nothing and comes out the same every time. The program runs in a
 * home and a project folder made for the run, so nothing of the user's is read or written. Ids, paths and times are
 * replaced before anything is saved.
 *
 * This plays the client the way AcpService does: the same `initialize`, one request at a time where it sends one.
 */
import { spawn, execFileSync } from 'node:child_process';
import { createServer } from 'node:http';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const args = process.argv.slice(2);
const option = (name, fallback) => {
  const at = args.indexOf(name);
  return at < 0 ? fallback : args.splice(at, 2)[1];
};
const program = option('--opencode', 'opencode');
const out = resolve(option('--out', join(here, '../tests/fixtures/opencode-channel')));
const wanted = args;
const WAIT_MS = 30_000;
const AT_ONCE = 4;

// ---- The model behind the program -------------------------------------------------------------------------------------

const say = (text) => ({ text });
const think = (text) => ({ think: text });
const call = (id, name, input) => ({ call: { id, name, input } });

/**
 * What the model does for a prompt that contains the key: one entry per request the program makes of it in that turn.
 * `hold` leaves the answer open, for a turn that is stopped; a number is an HTTP error.
 */
const SCRIPTS = {
  'say-hello': [[think('A greeting.'), say('Hello '), say('there.')]],
  'stay-busy': [[say('Working'), 'hold']],
  'run-one': [[call('call_one', 'bash', { command: 'echo one', description: 'Say one' })], [say('Ran it.')]],
  'run-two': [[
    call('call_one', 'bash', { command: 'echo one', description: 'Say one' }),
    call('call_two', 'bash', { command: 'echo two', description: 'Say two' })
  ], [say('Ran both.')]],
  'edit-file': [
    [call('call_read', 'read', { filePath: '{project}/note.txt' })],
    [call('call_edit', 'edit', { filePath: '{project}/note.txt', oldString: 'old line', newString: 'new line' })],
    [say('Changed it.')]
  ],
  'write-two': [[
    call('call_one', 'write', { filePath: '{project}/one.txt', content: 'one' }),
    call('call_two', 'write', { filePath: '{project}/two.txt', content: 'two' })
  ], [say('Wrote both.')]],
  'make-plan': [[call('call_plan', 'todowrite', { todos: [
    { content: 'Read the file', status: 'in_progress', priority: 'high' },
    { content: 'Change it', status: 'pending', priority: 'medium' }
  ] })], [say('That is the plan.')]],
  'read-nothing': [[call('call_none', 'read', { filePath: '{project}/not-there.txt' })], [say('It is not there.')]],
  'use-helper': [[call('call_task', 'task', { description: 'Look around', prompt: 'helper-reads', subagent_type: 'general' })], [say('The helper is done.')]],
  'helper-reads': [[call('call_inner', 'read', { filePath: '{project}/note.txt' })], [say('The note has one line.')]],
  'use-asking-helper': [[call('call_task', 'task', { description: 'Run a command', prompt: 'helper-asks', subagent_type: 'general' })], [say('The helper is done.')]],
  'helper-asks': [[call('call_inner', 'bash', { command: 'echo inner', description: 'Say inner' })], [say('It ran.')]],
  'wrong-key': [401],
  'bad-request': [400],
  'too-long': [[say('This answer is cut'), 'length']],
  'filtered': [['content_filter']],
  'slow-down': [429, [say('After the wait.')]]
};

function startModel(project) {
  const served = new Map();
  const server = createServer((request, response) => {
    let body = '';
    request.on('data', (piece) => { body += piece; });
    request.on('end', () => {
      const asked = JSON.parse(body || '{}');
      const chunk = (delta, finish = null) => response.write(`data: ${JSON.stringify({
        id: 'answer', object: 'chat.completion.chunk', created: 0, model: asked.model,
        choices: [{ index: 0, delta, finish_reason: finish }],
        ...(finish ? { usage: { prompt_tokens: 120, completion_tokens: 8, total_tokens: 128 } } : {})
      })}\n\n`);
      const begin = () => response.writeHead(200, { 'content-type': 'text/event-stream' });
      const end = (finish) => { chunk({}, finish); response.end('data: [DONE]\n\n'); };

      // Without tools it is the program's own errand: a title, or a summary.
      if (!asked.tools?.length) {
        begin();
        chunk({ role: 'assistant', content: 'A short summary' });
        return end('stop');
      }
      const said = asked.messages.filter((m) => m.role === 'user').map((m) => JSON.stringify(m.content));
      const keys = said.flatMap((text) => Object.keys(SCRIPTS).filter((key) => text.includes(key)));
      const key = keys.at(-1);
      if (!key) { begin(); chunk({ role: 'assistant', content: 'Nothing to do.' }); return end('stop'); }
      const step = served.get(key) ?? 0;
      served.set(key, step + 1);
      const script = SCRIPTS[key][Math.min(step, SCRIPTS[key].length - 1)];
      if (typeof script === 'number') {
        response.writeHead(script, { 'content-type': 'application/json', ...(script === 429 ? { 'retry-after': '1' } : {}) });
        return response.end(JSON.stringify({ error: { message: `the stand-in model answers ${script}`, type: 'stand_in' } }));
      }
      begin();
      let calls = 0;
      let finish = 'stop';
      for (const part of script) {
        if (part === 'hold') return;
        if (typeof part === 'string') finish = part;
        else if (part.text) chunk({ role: 'assistant', content: part.text });
        else if (part.think) chunk({ role: 'assistant', reasoning_content: part.think });
        else {
          finish = 'tool_calls';
          chunk({ role: 'assistant', tool_calls: [{ index: calls++, id: part.call.id, type: 'function', function: {
            name: part.call.name, arguments: JSON.stringify(part.call.input).replaceAll('{project}', project)
          } }] });
        }
      }
      end(finish);
    });
  });
  return new Promise((done) => server.listen(0, '127.0.0.1', () => done(server)));
}

// ---- The client ------------------------------------------------------------------------------------------------------

/** What AcpService says at `initialize` when a host can run terminals. */
const INITIALIZE = {
  protocolVersion: 1,
  clientCapabilities: {
    fs: { readTextFile: true, writeTextFile: true },
    session: { configOptions: { boolean: {} }, compaction: {} },
    elicitation: { form: {}, url: {} },
    terminal: true
  }
};

class Client {
  lines = [];
  #waiting = [];
  #answers = new Map();
  #next = 0;
  /** Agent requests nobody has taken yet. */
  #asked = [];

  constructor(child) {
    this.child = child;
    createInterface({ input: child.stdout }).on('line', (line) => {
      const message = JSON.parse(line);
      this.lines.push({ from: 'agent', message });
      if (message.method && message.id !== undefined) this.#asked.push(message);
      else if (message.id !== undefined) this.#answers.get(message.id)?.(message);
      this.#wake();
    });
    this.ended = new Promise((done) => child.on('exit', (code, signal) => {
      this.lines.push({ from: 'agent', ended: { code, signal } });
      done();
      this.#wake();
    }));
  }

  #wake() { for (const check of [...this.#waiting]) check(); }

  #write(message) {
    this.lines.push({ from: 'client', message });
    this.child.stdin.write(`${JSON.stringify(message)}\n`);
  }

  /** Resolves with the whole answer, an error too. */
  request(method, params) {
    const id = ++this.#next;
    const answer = new Promise((done) => this.#answers.set(id, done));
    this.#write({ jsonrpc: '2.0', id, method, params });
    return within(answer, `the answer to ${method}`);
  }

  notify(method, params) { this.#write({ jsonrpc: '2.0', method, params }); }

  answer(request, result) { this.#write({ jsonrpc: '2.0', id: request.id, result }); }
  refuse(request, message) { this.#write({ jsonrpc: '2.0', id: request.id, error: { code: -32603, message } }); }

  /** The next request of the agent's. */
  asked(method) {
    return this.until(() => {
      const at = this.#asked.findIndex((m) => m.method === method);
      return at < 0 ? null : this.#asked.splice(at, 1)[0];
    }, `a ${method} request`);
  }

  update(kind, also = () => true) {
    return this.until(() => this.lines.find((l) => l.message?.params?.update?.sessionUpdate === kind && also(l.message.params.update)), `an update ${kind}`);
  }

  until(find, what) {
    return within(new Promise((done) => {
      const check = () => {
        const found = find();
        if (!found) return;
        this.#waiting = this.#waiting.filter((c) => c !== check);
        done(found);
      };
      this.#waiting.push(check);
      check();
    }), what);
  }
}

function within(promise, what) {
  let timer;
  const late = new Promise((_, fail) => { timer = setTimeout(() => fail(new Error(`no ${what} in ${WAIT_MS / 1000} s`)), WAIT_MS); });
  return Promise.race([promise, late]).finally(() => clearTimeout(timer));
}
const quiet = (ms) => new Promise((done) => setTimeout(done, ms));

// ---- The exchanges ---------------------------------------------------------------------------------------------------

const prompt = (text) => [{ type: 'text', text }];
const once = { outcome: { outcome: 'selected', optionId: 'once' } };
const reject = { outcome: { outcome: 'selected', optionId: 'reject' } };

async function opened(client, project) {
  await client.request('initialize', INITIALIZE);
  const { result } = await client.request('session/new', { cwd: project, mcpServers: [] });
  await client.update('available_commands_update');
  return result.sessionId;
}

/** AcpService answers the file request an allowed edit brings with it. */
async function takeWrite(client) {
  client.answer(await client.asked('fs/write_text_file'), null);
}

const EXCHANGES = {
  async 'start-and-settings'(client, project) {
    const sessionId = await opened(client, project);
    await client.request('session/set_config_option', { sessionId, configId: 'mode', value: 'plan' });
    await client.request('session/set_config_option', { sessionId, configId: 'model', value: 'stand-in/two' });
    await client.request('session/set_config_option', { sessionId, configId: 'effort', value: 'high' });
    await client.request('session/set_config_option', { sessionId, configId: 'model', value: 'stand-in/none' });
    await client.request('session/set_config_option', { sessionId, configId: 'colour', value: 'red' });
    await client.request('session/set_mode', { sessionId, modeId: 'build' });
    await client.request('session/set_model', { sessionId, modelId: 'stand-in/one' });
    await client.request('authenticate', { methodId: 'opencode-login' });
    await client.request('authenticate', { methodId: 'something-else' });
    await client.request('no/such_method', {});
  },
  async 'a-turn'(client, project) {
    const sessionId = await opened(client, project);
    await client.request('session/prompt', { sessionId, prompt: prompt('say-hello') });
    await quiet(500);
  },
  async 'plan-and-failed-call'(client, project) {
    const sessionId = await opened(client, project);
    await client.request('session/prompt', { sessionId, prompt: prompt('make-plan') });
    await client.request('session/prompt', { sessionId, prompt: prompt('read-nothing') });
  },
  async 'two-approvals'(client, project) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('run-two') });
    const first = await client.asked('session/request_permission');
    await quiet(1500); // Both calls want to run; the second is not asked about until the first is answered.
    client.answer(first, once);
    client.answer(await client.asked('session/request_permission'), once);
    await turn;
  },
  async 'one-refused'(client, project) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('run-one') });
    client.answer(await client.asked('session/request_permission'), reject);
    await turn;
  },
  async 'an-edit'(client, project) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('edit-file') });
    client.answer(await client.asked('session/request_permission'), once);
    await takeWrite(client);
    await turn;
  },
  async 'two-edits'(client, project) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('write-two') });
    client.answer(await client.asked('session/request_permission'), once);
    // The first file's request is left open: the program does not wait for it, and asks about the second file meanwhile.
    const write = await client.asked('fs/write_text_file');
    const second = await client.asked('session/request_permission');
    client.answer(write, null);
    client.answer(second, once);
    await takeWrite(client);
    await turn;
  },
  async 'setting-while-asked'(client, project) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('run-one') });
    const asked = await client.asked('session/request_permission');
    await client.request('session/set_config_option', { sessionId, configId: 'mode', value: 'plan' });
    client.answer(asked, once);
    await turn;
  },
  async 'stopped-while-writing'(client, project) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('stay-busy') });
    await client.update('agent_message_chunk');
    client.notify('session/cancel', { sessionId });
    await turn;
    await client.request('session/prompt', { sessionId, prompt: prompt('say-hello') });
  },
  async 'stopped-while-two-wait'(client, project) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('run-two') });
    const first = await client.asked('session/request_permission');
    await quiet(1500);
    // As AcpService.Abort does: the open request is released with an error, then the cancel goes out.
    client.refuse(first, 'Permission request abandoned: the turn was aborted.');
    client.notify('session/cancel', { sessionId });
    const second = client.asked('session/request_permission').catch(() => null);
    await turn;
    const late = await Promise.race([second, quiet(3000)]);
    if (late) client.answer(late, { outcome: { outcome: 'cancelled' } });
    await quiet(500);
  },
  async 'asked-after-a-stop'(client, project) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('run-two') });
    client.refuse(await client.asked('session/request_permission'), 'Permission request abandoned: the turn was aborted.');
    client.notify('session/cancel', { sessionId });
    const late = await client.asked('session/request_permission');
    await turn;
    // The late request is left open. The next turn asks too, and its request does not come before that one is answered.
    const next = client.request('session/prompt', { sessionId, prompt: prompt('run-one') });
    await quiet(5000);
    client.answer(late, { outcome: { outcome: 'cancelled' } });
    client.answer(await client.asked('session/request_permission'), once);
    await next;
  },
  async 'a-helper'(client, project) {
    const sessionId = await opened(client, project);
    await client.request('session/prompt', { sessionId, prompt: prompt('use-helper') });
  },
  async 'a-helper-that-asks'(client, project) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('use-asking-helper') });
    await client.update('tool_call_update', (u) => u.status === 'in_progress');
    await Promise.race([turn, quiet(8000)]); // The helper wants to run a command. Nobody is asked.
    client.notify('session/cancel', { sessionId });
    // The stop is not answered either: a minute's wait brought nothing more, so ten seconds are enough to show it.
    const ended = await Promise.race([turn.then(() => true, () => true), quiet(10_000)]);
    if (!ended) client.lines.push({ from: 'agent', silent: 'session/prompt' });
  },
  async 'loaded-again'(client, project, restart) {
    const sessionId = await opened(client, project);
    const turn = client.request('session/prompt', { sessionId, prompt: prompt('run-one') });
    client.answer(await client.asked('session/request_permission'), once);
    await turn;
    const next = await restart();
    await next.request('initialize', INITIALIZE);
    await next.request('session/list', { cwd: project });
    await next.request('session/load', { sessionId, cwd: project, mcpServers: [] });
    await next.update('available_commands_update');
    await next.request('session/load', { sessionId: 'ses_unknown', cwd: project, mcpServers: [] });
    await next.request('session/resume', { sessionId, cwd: project, mcpServers: [] });
    await next.request('session/fork', { sessionId, cwd: project, mcpServers: [] });
    await quiet(300);
    await next.request('session/close', { sessionId });
    await next.request('session/prompt', { sessionId, prompt: prompt('say-hello') });
  },
  async 'commands'(client, project) {
    const sessionId = await opened(client, project);
    await client.request('session/prompt', { sessionId, prompt: prompt('say-hello') });
    await client.request('session/prompt', { sessionId, prompt: prompt('/compact') });
    await client.request('session/prompt', { sessionId, prompt: prompt('/nothing-like-it') });
  },
  async 'two-prompts'(client, project) {
    const sessionId = await opened(client, project);
    const first = client.request('session/prompt', { sessionId, prompt: prompt('run-one') });
    const asked = await client.asked('session/request_permission');
    const second = client.request('session/prompt', { sessionId, prompt: prompt('say-hello') });
    await quiet(500);
    client.answer(asked, once);
    await Promise.all([first, second]);
  },
  async 'wrong-key'(client, project) {
    const sessionId = await opened(client, project);
    await client.request('session/prompt', { sessionId, prompt: prompt('wrong-key') });
  },
  async 'other-endings'(client, project) {
    const sessionId = await opened(client, project);
    await client.request('session/prompt', { sessionId, prompt: prompt('bad-request') });
    await client.request('session/prompt', { sessionId, prompt: prompt('too-long') });
    await client.request('session/prompt', { sessionId, prompt: prompt('filtered') });
    await client.request('session/prompt', { sessionId, prompt: prompt('slow-down') });
  },
  async 'killed-while-asked'(client, project) {
    const sessionId = await opened(client, project);
    void client.request('session/prompt', { sessionId, prompt: prompt('run-one') }).catch(() => {});
    await client.asked('session/request_permission');
    client.child.kill('SIGKILL');
    await client.ended;
  }
};

// ---- Running and saving ----------------------------------------------------------------------------------------------

/** Ids, folders and times that differ from run to run, in the order they first appear. */
function cleaner(places) {
  const seen = new Map();
  const counts = {};
  return (value) => {
    let text = JSON.stringify(value);
    for (const [path, name] of places) text = text.replaceAll(path, name);
    text = text.replace(/\b(ses|msg|prt|per|toolu)_[0-9A-Za-z]{12,}/g, (id, kind) => {
      if (!seen.has(id)) seen.set(id, `${kind}_${counts[kind] = (counts[kind] ?? 0) + 1}`);
      return seen.get(id);
    });
    text = text.replace(/\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z/g, '2026-01-01T00:00:00Z');
    return JSON.parse(text);
  };
}

async function record(name, version) {
  const root = mkdtempSync(join(tmpdir(), 'opencode-channel-'));
  const project = join(root, 'project');
  const home = join(root, 'home');
  for (const folder of [project, home, join(home, '.config/opencode')]) mkdirSync(folder, { recursive: true });
  writeFileSync(join(project, 'note.txt'), 'old line\n');
  execFileSync('git', ['init', '-q', project]);
  const model = await startModel(project);
  const small = { tool_call: true, reasoning: true, limit: { context: 100_000, output: 4_000 }, cost: { input: 0, output: 0 } };
  writeFileSync(join(home, '.config/opencode/opencode.json'), JSON.stringify({
    model: 'stand-in/one', small_model: 'stand-in/one', enabled_providers: ['stand-in'], autoupdate: false, share: 'disabled',
    permission: { bash: 'ask', edit: 'ask' },
    provider: { 'stand-in': {
      npm: '@ai-sdk/openai-compatible', name: 'Stand-in',
      options: { baseURL: `http://127.0.0.1:${model.address().port}/v1`, apiKey: 'none' },
      models: { one: { name: 'One', ...small }, two: { name: 'Two', ...small, variants: { low: { reasoningEffort: 'low' }, high: { reasoningEffort: 'high' } } } }
    } }
  }));
  const env = {
    PATH: process.env.PATH, HOME: home, LANG: 'C.UTF-8', TERM: 'dumb', SHELL: '/bin/sh',
    XDG_CONFIG_HOME: join(home, '.config'), XDG_DATA_HOME: join(home, '.local/share'),
    XDG_STATE_HOME: join(home, '.local/state'), XDG_CACHE_HOME: join(home, '.cache'),
    OPENCODE_DISABLE_AUTOUPDATE: '1', OPENCODE_DISABLE_MODELS_FETCH: '1', OPENCODE_DISABLE_LSP_DOWNLOAD: '1',
    OPENCODE_DISABLE_DEFAULT_PLUGINS: '1', OPENCODE_DISABLE_CLAUDE_CODE: '1'
  };
  const clients = [];
  const start = () => {
    const client = new Client(spawn(program, ['acp'], { cwd: project, env, stdio: ['pipe', 'pipe', 'pipe'] }));
    client.child.stderr.on('data', (text) => { if (process.env.SHOW_STDERR) process.stderr.write(text); });
    clients.push(client);
    return client;
  };
  const stop = async (client) => {
    client.child.stdin.end();
    await Promise.race([client.ended, quiet(3000)]);
    if (client.child.exitCode === null && client.child.signalCode === null) client.child.kill('SIGKILL');
    await client.ended;
  };
  try {
    const first = start();
    await EXCHANGES[name](first, project, async () => { await stop(first); return start(); });
    await stop(clients.at(-1));
  } finally {
    for (const client of clients) if (client.child.exitCode === null) client.child.kill('SIGKILL');
    model.closeAllConnections();
    model.close();
    const clean = cleaner([[project, '/project'], [home, '/home/dev'], [root, '/tmp']]);
    const lines = clients.flatMap((c, i) => [...(i ? [{ from: 'client', started: 'again' }] : []), ...c.lines]);
    writeFileSync(join(out, `${name}.jsonl`),
      [{ tool: 'opencode', version, exchange: name }, ...lines].map((line) => JSON.stringify(clean(line))).join('\n') + '\n');
    rmSync(root, { recursive: true, force: true });
  }
}

const version = execFileSync(program, ['--version'], { encoding: 'utf8' }).trim();
mkdirSync(out, { recursive: true });
let failed = 0;
const left = wanted.length ? [...wanted] : Object.keys(EXCHANGES);
/** Each exchange has its own program, home and model, so a few can go side by side. */
async function recordRest() {
  for (let name = left.shift(); name; name = left.shift()) {
    try {
      await record(name, version);
      console.log(`${name}: recorded`);
    } catch (error) {
      failed++;
      console.log(`${name}: ${error.message}`);
    }
  }
}
await Promise.all(Array.from({ length: AT_ONCE }, recordRest));
process.exit(failed ? 1 : 0);
