#!/usr/bin/env node
/**
 * Records what the real Claude Code and its host say to each other, for the models tests/Statewalk/models/window/claude-code-*.kdl:
 * claude-channel-recordings.test.ts replays the files as walks of those models. It starts `claude` as BeagleTerm does, in an
 * empty folder of its own, with none of the user's settings, tools or memory. It needs a signed-in Claude Code, uses the
 * account a little (Haiku), and is run by hand when a new version is to be compared:
 *
 *   node scripts/record-claude-channel.mjs [scenario ...]
 *
 * A file has one JSON object a line: {"version"}, then {"to": record} (host to CLI), {"from": record} (CLI to host) and
 * {"exit": code, "signal"}. Nothing a person or an account could be known by is kept: `scrub` keeps the words of the protocol
 * and the lines of the CLI listed here, and puts a placeholder for every other text, id and number.
 */
import { spawn, execFileSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { CLAUDE_STREAM_JSON_ARGS } from '../src/BeagleTerm.Frontend/src/lib/utils/claude-pty.ts';

const OUT = resolve(dirname(fileURLToPath(import.meta.url)), '../tests/fixtures/claude-code-channel');
const SCENARIO_LIMIT_MS = 55_000;
const WAIT_MS = 30_000;
/** Scenarios at a time: each is one CLI that mostly waits for the model. */
const AT_ONCE = 4;

/** Fields whose text is a word of the protocol. */
const WORDS = new Set(['type', 'subtype', 'status', 'state', 'behavior', 'mode', 'permissionMode', 'role', 'stop_reason',
  'terminal_reason', 'tool_name', 'last_tool_name', 'decision_reason_type', 'destination', 'rateLimitType', 'task_type',
  'subagent_type', 'trigger', 'compact_result', 'startup_failure_reason', 'output_style', 'level', 'reason', 'effortLevel',
  'claude_code_version', 'current_permission_mode', 'outcome', 'hook_event', 'caller']);
/** Fields whose text is an id: the same id gets the same placeholder. */
const IDS = new Set(['id', 'uuid', 'session_id', 'request_id', 'tool_use_id', 'toolUseID', 'parent_tool_use_id', 'task_id', 'run_id',
  'agent_id', 'agentId', 'message_uuid', 'user_message_uuid']);
/** What the CLI itself says and a model or the chat goes by. */
const LINES = [/^\[Request interrupted by user( for tool use)?\]$/, /^Not logged in · Please run \/login$/,
  /^No conversation found with session ID: /, /^Reached maximum number of turns \(\d+\)$/];
/** Every other field that is kept. One that is not named here or above is dropped, its name with it: a name can be an id or an account's. */
const KEPT = new Set(['message', 'content', 'text', 'thinking', 'name', 'model', 'models', 'value', 'resolvedModel', 'displayName', 'supportsEffort',
  'supportedEffortLevels', 'supportsAutoMode', 'timestamp', 'event', 'index', 'delta', 'content_block', 'error', 'errors', 'is_error', 'result',
  'num_turns', 'total_cost_usd', 'duration_ms', 'aborted', 'isSynthetic', 'isReplay', 'request', 'response', 'input', 'command', 'file_path',
  'description', 'run_in_background', 'prompt', 'plan', 'questions', 'question', 'header', 'options', 'label', 'multiSelect', 'answers',
  'permission_suggestions', 'updatedInput', 'updatedPermissions', 'rules', 'toolName', 'ruleContent', 'directories', 'effective', 'settings',
  'pending_permission_requests', 'still_queued', 'rate_limit_info', 'resetsAt', 'utilization', 'compact_metadata', 'pre_tokens', 'tasks', 'patch',
  'summary', 'is_backgrounded', 'permission_denials', 'tool_input', 'requires_user_interaction', 'queued_turn_count', 'attempt', 'max_retries',
  'retry_delay_ms', 'error_status', 'result_index', 'non_blocking']);
/** Kept as an empty list: the names in it are those of the machine. */
const EMPTIED = new Set(['commands']);

function scrubber(own) {
  const ids = new Map();
  const idOf = (id) => ids.get(id) ?? ids.set(id, `id-${ids.size + 1}`).get(id);
  const text = (value) => {
    if (own.has(value)) return value;
    const line = LINES.find((l) => l.test(value));
    return line ? value.replace(/[0-9a-f-]{36}/g, 'id') : value === '' ? '' : 'text';
  };
  const scrub = (value, key, parent) => {
    if (Array.isArray(value)) return (key === 'models' ? value.slice(0, 3) : value).map((v) => scrub(v, key, parent));
    if (value && typeof value === 'object') {
      return Object.fromEntries(Object.entries(value)
        .filter(([k]) => WORDS.has(k) || IDS.has(k) || KEPT.has(k) || EMPTIED.has(k))
        .map(([k, v]) => [k, EMPTIED.has(k) ? [] : scrub(v, k, value)]));
    }
    if (typeof value === 'number') return key === 'attempt' || key === 'num_turns' || key === 'index' ? value : 0;
    if (typeof value !== 'string') return value;
    if (IDS.has(key)) return value === '' ? '' : idOf(value);
    if (WORDS.has(key)) return value;
    if (key === 'name' && parent.type === 'tool_use') return value;
    if (key === 'timestamp') return '2026-01-01T00:00:00.000Z';
    if (key === 'model' || key === 'resolvedModel' || key === 'value') return /^(claude-[a-z0-9-]+(\[1m\])?|default|opus|sonnet|haiku|<synthetic>)$/.test(value) ? value : 'text';
    return text(value);
  };
  return scrub;
}

const user = (content) => ({ type: 'user', message: { role: 'user', content } });
const request = (id, body) => ({ type: 'control_request', request_id: id, request: body });
const answer = (asked, response) => ({ type: 'control_response', response: { subtype: 'success', request_id: asked.request_id, response } });
const allow = (asked, more = {}) => answer(asked, { behavior: 'allow', updatedInput: { ...asked.request.input, ...more } });
const deny = (asked) => answer(asked, { behavior: 'deny', message: 'The user denied this tool use.' });
const asks = (r) => r.type === 'control_request' && r.request.subtype === 'can_use_tool';
const result = (r) => r.type === 'result';
const TWO_COMMANDS = 'Use the Bash tool twice in parallel, both calls in one single message: `touch one.txt` and `touch two.txt`. Then say done.';
/** Reads run side by side, so both ask at once; commands wait for each other. */
const TWO = 'Use the Read tool twice in parallel, both calls in one single message: /etc/hosts and /etc/services with limit 5. Then say done.';
const SLOW = 'Use the Bash tool once, in the foreground, with exactly this command: `sleep 30 && touch slow.txt`. Then say done.';
const LONG = 'Write a story of 600 words about a lighthouse. Use no tools.';

/** `say(record)` writes to the CLI, `next(test)` waits for the record that passes, and the ones before it go by. */
const SCENARIOS = {
  async 'plain-turns'({ say, next }) {
    say(request('init', { subtype: 'initialize' }), request('settings', { subtype: 'get_settings' }));
    await next((r) => r.response?.request_id === 'settings');
    say(user('Say hello in three words.'));
    await next(result);
    say(user('Say goodbye in three words.'));
    await next(result);
  },
  async 'settings'({ say, next }) {
    say(request('init', { subtype: 'initialize' }));
    await next((r) => r.response?.request_id === 'init');
    say(request('model', { subtype: 'set_model', model: 'sonnet' }));
    say(request('mode', { subtype: 'set_permission_mode', mode: 'acceptEdits' }));
    say(request('bad-mode', { subtype: 'set_permission_mode', mode: 'nonsense' }));
    say(request('effort', { subtype: 'apply_flag_settings', settings: { effortLevel: 'low' } }));
    say(request('unknown', { subtype: 'no_such_request' }));
    await next((r) => r.response?.request_id === 'unknown');
    say(request('model-back', { subtype: 'set_model', model: 'haiku' }));
    await next((r) => r.response?.request_id === 'model-back');
    say(user('Say hello in three words.'));
    await next((r) => r.type === 'stream_event');
    say(request('mode-in-turn', { subtype: 'set_permission_mode', mode: 'default' }));
    await next(result);
  },
  async 'two-commands'({ say, next }) {
    say(user(TWO_COMMANDS));
    say(allow(await next(asks)));
    say(deny(await next(asks)));
    await next(result);
  },
  async 'two-questions'({ say, next }) {
    say(user('In one single message call the AskUserQuestion tool twice in parallel: first whether I like tea or coffee, second whether I like cats or dogs. Then say done.'));
    const first = await next(asks), second = await next(asks, 12_000);
    if (second) say(deny(second));
    say(allow(first, { answers: { [first.request.input.questions[0].question]: first.request.input.questions[0].options[0].label } }));
    if (!second) say(deny(await next(asks)));
    await next(result);
  },
  async 'two-permissions'({ say, next }) {
    say(user(TWO));
    const first = await next(asks), second = await next(asks);
    say(deny(second));
    say(allow(first));
    await next(result);
  },
  async 'interrupt-two-permissions'({ say, next }) {
    say(user(TWO));
    await next(asks); await next(asks);
    say(request('stop', { subtype: 'interrupt' }));
    await next(result);
    say(user('Say hello in three words.'));
    await next(result);
  },
  async 'interrupt-text'({ say, next }) {
    say(user(LONG));
    await next((r) => r.event?.delta?.type === 'text_delta');
    say(request('stop', { subtype: 'interrupt' }));
    await next(result);
  },
  async 'interrupt-tool'({ say, next }) {
    say(user(SLOW));
    say(allow(await next(asks)));
    await next((r) => r.subtype === 'task_started' || r.type === 'tool_progress', 6_000);
    say(request('stop', { subtype: 'interrupt' }));
    await next(result);
  },
  async 'interrupt-idle'({ say, next }) {
    say(request('init', { subtype: 'initialize' }));
    await next((r) => r.response?.request_id === 'init');
    say(request('stop', { subtype: 'interrupt' }));
    await next((r) => r.response?.request_id === 'stop');
  },
  async 'question'({ say, next }) {
    say(user('Ask me with the AskUserQuestion tool whether I like tea or coffee. After my answer say done.'));
    const asked = await next(asks);
    say(allow(asked, { answers: { [asked.request.input.questions[0].question]: asked.request.input.questions[0].options[0].label } }));
    await next(result);
  },
  async 'question-and-permission'({ say, next }) {
    say(user('In one single message make two tool calls in parallel: AskUserQuestion asking whether I like tea or coffee, and Read of /etc/hosts. Then say done.'));
    const first = await next(asks), second = await next(asks);
    for (const asked of [second, first]) {
      const questions = asked.request.input.questions;
      say(questions ? allow(asked, { answers: { [questions[0].question]: questions[0].options[0].label } }) : allow(asked));
    }
    await next(result);
  },
  'plan': {
    args: ['--permission-mode', 'plan'],
    async run({ say, next }) {
      say(user('Plan how to create a file hello.txt with the word hello. Keep the plan to two lines and hand it over with ExitPlanMode at once.'));
      for (;;) {
        const r = await next((x) => asks(x) || result(x));
        if (result(r)) return;
        say(allow(r));
      }
    }
  },
  async 'subagent'({ say, next }) {
    say(user('Use the Agent tool once, in the foreground (run_in_background false), with a general-purpose subagent whose task is: run the Bash command `touch sub.txt` and say done. Then say done.'));
    for (;;) {
      const r = await next((x) => asks(x) || result(x));
      if (result(r)) return;
      say(allow(r));
    }
  },
  async 'background-command'({ say, next }) {
    say(user('Use the Bash tool once with run_in_background true and the command `sleep 4 && touch later.txt`. Then say started and end your turn at once.'));
    let results = 0;
    while (results < 2) {
      const r = await next((x) => asks(x) || result(x), 20_000);
      if (!r) return;
      if (result(r)) results++; else say(allow(r));
    }
  },
  async 'overtaking-prompt'({ say, next }) {
    say(user(SLOW.replace('sleep 30', 'sleep 5')));
    say(allow(await next(asks)));
    say(user('Also say the word banana.'));
    await next(result);
    await next(result, 8_000);
  },
  async 'compact'({ say, next }) {
    say(user('Say hello in three words.'));
    await next(result);
    say(user('/compact'));
    await next(result);
  },
  'max-turns': {
    args: ['--max-turns', '1'],
    async run({ say, next }) {
      say(user('Use the Bash tool to run `touch one.txt`, then say done.'));
      say(allow(await next(asks)));
      await next(result);
    }
  },
  'resume-refused': {
    args: ['--resume', '00000000-0000-4000-8000-000000000000'],
    keeps: true,
    async run({ say, ended }) {
      say(request('init', { subtype: 'initialize' }));
      await ended;
    }
  },
  'resume': {
    keeps: true,
    async run({ say, next, again }) {
      say(user('Say hello in three words.'));
      const { session_id } = await next(result);
      const second = await again(['--resume', session_id]);
      second.say(request('init', { subtype: 'initialize' }));
      await second.next((r) => r.response?.request_id === 'init');
      second.say(user('Say goodbye in three words.'));
      await second.next(result);
    }
  },
  'signed-out': {
    signedOut: true,
    async run({ say, next }) {
      say(request('init', { subtype: 'initialize' }));
      await next((r) => r.response?.request_id === 'init');
      say(user('Say hello in three words.'));
      await next(result);
    }
  },
  async 'stdin-closed-with-permission'({ say, next, close, ended }) {
    say(user('Use the Bash tool to run `touch one.txt`, then say done.'));
    await next(asks);
    close();
    await ended;
  },
  async 'terminated-in-turn'({ say, next, kill, ended }) {
    say(user(LONG));
    await next((r) => r.event?.delta?.type === 'text_delta');
    kill('SIGTERM');
    await ended;
  },
  async 'killed-in-turn'({ say, next, kill, ended }) {
    say(user(LONG));
    await next((r) => r.event?.delta?.type === 'text_delta');
    kill('SIGKILL');
    await ended;
  }
};

/** What the child may know of this environment: nothing of the session that runs this script. */
const env = (more) => Object.fromEntries(Object.entries({
  PATH: process.env.PATH, HOME: process.env.HOME, LANG: 'C.UTF-8', CLAUDE_CONFIG_DIR: process.env.CLAUDE_CONFIG_DIR,
  CLAUDE_CODE_DISABLE_AUTO_MEMORY: '1', ...more
}).filter(([, v]) => v !== undefined));

function open(folder, args, log, more) {
  const child = spawn('claude', [...CLAUDE_STREAM_JSON_ARGS, '--model', 'haiku', '--setting-sources', '', '--strict-mcp-config', ...args],
    { cwd: folder, env: env(more), stdio: ['pipe', 'pipe', 'pipe'] });
  let stderr = '';
  child.stderr.on('data', (d) => { stderr += d; });
  child.stdin.on('error', () => {});
  const seen = [];
  let wake = () => {}, over = false;
  createInterface({ input: child.stdout }).on('line', (line) => {
    if (!line.trim()) return;
    const record = JSON.parse(line);
    log.push({ from: record }); seen.push(record); wake();
  });
  const ended = new Promise((done) => child.on('close', (code, signal) => {
    over = true;
    log.push({ exit: code, ...(signal ? { signal } : {}) }); wake(); done();
  }));
  return {
    ended,
    say(...records) { for (const r of records) { log.push({ to: r }); child.stdin.write(`${JSON.stringify(r)}\n`); } },
    /** The next record that passes; null after `limit` ms. */
    async next(test, limit = WAIT_MS) {
      const until = Date.now() + limit;
      for (;;) {
        while (seen.length) { const r = seen.shift(); if (test(r)) return r; }
        if (over) throw new Error(`Claude Code ended first. ${stderr.slice(0, 300)}`);
        const left = until - Date.now();
        if (left <= 0) { if (limit !== WAIT_MS) return null; throw new Error('nothing that fits came'); }
        await new Promise((done) => { const t = setTimeout(done, left); wake = () => { clearTimeout(t); done(); }; });
      }
    },
    close() { child.stdin.end(); },
    kill(signal) { child.kill(signal); }
  };
}

/** Pieces of one text tell a walk nothing after the first two. */
function shorten(log) {
  let run = 0;
  return log.filter(({ from }) => {
    const piece = from?.event?.type === 'content_block_delta' || from?.subtype === 'thinking_tokens';
    run = piece ? run + 1 : 0;
    return run <= 2;
  });
}

const version = execFileSync('claude', ['--version'], { encoding: 'utf8' }).split(' ')[0];
const wanted = process.argv.slice(2);
mkdirSync(OUT, { recursive: true });
let failed = 0;

async function record([name, entry]) {
  const { run, args = [], keeps = false, signedOut = false } = typeof entry === 'function' ? { run: entry } : entry;
  const folder = mkdtempSync(join(tmpdir(), 'claude-channel-'));
  const log = [];
  const all = [];
  const more = signedOut ? { CLAUDE_CONFIG_DIR: mkdtempSync(join(tmpdir(), 'claude-channel-config-')) } : {};
  const start = (extra) => {
    const chat = open(folder, [...args, ...(keeps ? [] : ['--no-session-persistence']), ...extra], log, more);
    all.push(chat);
    return chat;
  };
  const limit = setTimeout(() => all.forEach((c) => c.kill('SIGKILL')), SCENARIO_LIMIT_MS);
  try {
    const chat = start([]);
    await run({ ...chat, again: async (extra) => { chat.close(); await chat.ended; return start(extra); } });
    for (const c of all) c.close();
    await Promise.all(all.map((c) => c.ended));
    const scrub = scrubber(new Set(['done.', 'The user denied this tool use.']));
    const lines = [{ version }, ...shorten(log).map((l) => ('exit' in l ? l : 'to' in l ? { to: scrub(l.to) } : { from: scrub(l.from) }))];
    writeFileSync(join(OUT, `${name}.jsonl`), `${lines.map((l) => JSON.stringify(l)).join('\n')}\n`);
    console.log(`${name}: ${log.length} records, ${lines.length} kept`);
  } catch (error) {
    failed++;
    all.forEach((c) => c.kill('SIGKILL'));
    console.error(`${name}: ${error.message}; ${log.map(({ to, from }) => `${to ? '>' : '<'}${[(to ?? from)?.type, (to ?? from)?.subtype ?? (to ?? from)?.request?.subtype].filter(Boolean).join('/')}`).filter((l) => l !== '<stream_event').join(' ')}`);
  } finally {
    clearTimeout(limit);
    rmSync(folder, { recursive: true, force: true });
    if (more.CLAUDE_CONFIG_DIR) rmSync(more.CLAUDE_CONFIG_DIR, { recursive: true, force: true });
  }
}

const waiting = Object.entries(SCENARIOS).filter(([name]) => !wanted.length || wanted.includes(name));
await Promise.all(Array.from({ length: AT_ONCE }, async () => { while (waiting.length) await record(waiting.shift()); }));
process.exit(failed ? 1 : 0);
