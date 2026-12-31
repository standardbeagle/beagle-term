#!/usr/bin/env node
// Mock Claude CLI for E2E tests.
// Simulates the --input-format stream-json / --output-format stream-json protocol.
// Responds to user messages with "Echo: <content>" so tests can assert on output.
// Does NOT require an API key or network access.
//
// Usage: node mock-claude.js [--input-format stream-json] [--output-format stream-json] [--print -] ...

'use strict';

// As the real CLI: says its version and ends, in a terminal too (a spec uses it for an agent that must not stay).
if (process.argv.includes('--version')) {
  process.stdout.write('0.0.0 (Mock Claude)\n');
  process.exit(0);
}

// `--resume <id>` is what the real CLI takes to continue a conversation; the mock honours it by
// adopting that id and announcing the resume as its first assistant message, so a test can tell
// "resumed the old conversation" from "started a new one" without a real transcript.
const resumeIdx = process.argv.indexOf('--resume');
const resumedId = resumeIdx >= 0 ? process.argv[resumeIdx + 1] : null;
// A conversation id is a UUID, as the real CLI's is: BeagleTerm resumes (and hands over, D8) only a real one.
// `--fork-session` copies the conversation under a new id, which `--session-id` can name.
const givenIdx = process.argv.indexOf('--session-id');
const givenId = givenIdx >= 0 ? process.argv[givenIdx + 1] : null;
const forks = process.argv.includes('--fork-session');
const sessionId = (forks ? givenId : resumedId || givenId) || require('crypto').randomUUID();
const model = 'mock-claude-test';

// With MOCK_CLAUDE_PROJECTS (a projects folder), or in a folder with a `.mock-claude-keeps` file, it keeps its conversations there as the real CLI does (2.1.358): a file per
// conversation in a folder named after the one it was started in, which a resume elsewhere goes on writing to. It then
// resumes only what is there, and a conversation it does not know ends it with exit code 1. So does one that holds the words
// "mock: do not resume", which is there and cannot be read.
const projects = process.env.MOCK_CLAUDE_PROJECTS
  || (process.env.CLAUDE_CONFIG_DIR && require('fs').existsSync('.mock-claude-keeps')
    ? require('path').join(process.env.CLAUDE_CONFIG_DIR, 'projects') : null);
let transcript = null;
if (projects) {
  const fs = require('fs');
  const path = require('path');
  const known = (id) => !fs.existsSync(projects) ? null
    : fs.readdirSync(projects).map((dir) => path.join(projects, dir, id + '.jsonl')).find((f) => fs.existsSync(f)) || null;
  const kept = resumedId && known(resumedId);
  const from = kept && !fs.readFileSync(kept, 'utf8').includes('mock: do not resume') ? kept : null;
  if (resumedId && !from) {
    const message = 'No conversation found with session ID: ' + resumedId;
    process.stdout.write(JSON.stringify({ type: 'result', subtype: 'error_during_execution', is_error: true, errors: [message] }) + '\n');
    process.stderr.write(message + '\n');
    process.exit(1);
  }
  const own = path.join(projects, process.cwd().replace(/[^a-zA-Z0-9]/g, '-'), sessionId + '.jsonl');
  transcript = resumedId && !forks ? from : own;
  if (resumedId && forks) {
    fs.mkdirSync(path.dirname(own), { recursive: true });
    fs.writeFileSync(own, fs.readFileSync(from, 'utf8').replaceAll(resumedId, sessionId));
  }
}
function record(role, text) {
  if (!transcript) return;
  const fs = require('fs');
  let gitBranch = 'HEAD';
  try { gitBranch = require('child_process').execFileSync('git', ['branch', '--show-current'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim() || 'HEAD'; } catch (_) { gitBranch = undefined; }
  fs.mkdirSync(require('path').dirname(transcript), { recursive: true });
  fs.appendFileSync(transcript, JSON.stringify({ type: role, isSidechain: false, sessionId, cwd: process.cwd(), gitBranch,
    timestamp: new Date().toISOString(), message: { role, content: role === 'user' ? text : [{ type: 'text', text }] } }) + '\n');
}

// Interactive mode: started in a terminal with neither stream-json nor --print, as BeagleTerm's "Open in terminal"
// (D8) starts `claude --resume <id>`. A line-mode stand-in for the TUI: it names the conversation, echoes each line
// ("You said: ..."), answers /rewind, and exits on /exit (or end of input).
const interactive = !process.argv.includes('--input-format') && !process.argv.includes('--print')
  && !process.argv.includes('-p') && process.stdin.isTTY;
if (interactive) {
  process.stdout.write(`Mock Claude interactive, conversation ${sessionId}${resumedId ? ' (resumed)' : ''}\r\n> `);
  // A backlog item starts with its task as the last argument. Of that, only the lines that name its files.
  const task = process.argv[process.argv.length - 1];
  for (const file of task.split('\n').filter((l) => l.startsWith('- /') && task.includes('Attached files:'))) process.stdout.write(`Got file: ${file}\r\n> `);
  let line = '';
  process.stdin.setRawMode && process.stdin.setRawMode(false);
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', (chunk) => {
    line += chunk;
    let nl;
    while ((nl = line.search(/[\r\n]/)) >= 0) {
      const text = line.slice(0, nl).trim();
      line = line.slice(nl + 1);
      if (!text) continue;
      if (text === '/exit' || text === '/quit') {
        process.stdout.write('Bye.\r\n');
        process.exit(0);
      }
      process.stdout.write((text === '/rewind' ? 'Rewound to the previous checkpoint.' : `You said: ${text}`) + '\r\n> ');
    }
  });
  process.stdin.on('end', () => process.exit(0));
}

// The init. A CLI driven by a host over stream-json sends it with each turn, never before the first prompt; until
// then only its answers to the host's control requests say it is up (measured with the real CLI 2.1.354 to 2.1.357).
const initWithEachTurn = process.argv.includes('--permission-prompt-tool');
let permissionMode = 'default';
const emitInit = () => process.stdout.write(JSON.stringify({
  type: 'system',
  subtype: 'init',
  session_id: sessionId,
  model: model,
  tools: ['Read', 'Write', 'Bash'],
  mcp_servers: [],
  permissionMode,
}) + '\n');
if (!interactive && !initWithEachTurn && !process.argv.includes('-p')) emitInit();

function emitResponse(content, prefix) {
  const response = (prefix || 'Echo: ') + content;
  if (prefix !== 'Resumed session: ') record('assistant', response);
  process.stdout.write(JSON.stringify({
    type: 'assistant',
    message: {
      model: model,
      id: 'msg_mock_' + Date.now(),
      type: 'message',
      role: 'assistant',
      content: [{ type: 'text', text: response }],
      stop_reason: 'end_turn',
      usage: { input_tokens: 10, output_tokens: 5 },
    },
    session_id: sessionId,
  }) + '\n');

  process.stdout.write(JSON.stringify({
    type: 'result',
    subtype: 'success',
    is_error: false,
    duration_ms: 50,
    duration_api_ms: 40,
    num_turns: 1,
    result: response,
    session_id: sessionId,
    total_cost_usd: 0.0,
    usage: { input_tokens: 10, output_tokens: 5 },
  }) + '\n');
}

// Parse args to find --print value (one-shot mode without stream-json input)
const args = process.argv.slice(2);
let hasStreamInput = false;
let printPrompt = '';

for (let i = 0; i < args.length; i++) {
  if (args[i] === '--input-format' && args[i + 1] === 'stream-json') {
    hasStreamInput = true;
    i++;
  } else if (args[i] === '--print' && args[i + 1] && !args[i + 1].startsWith('--')) {
    printPrompt = args[i + 1] === '-' ? '' : args[i + 1];
    i++;
  }
}

if (resumedId && !interactive) emitResponse(resumedId, 'Resumed session: ');

// --- The host control protocol (`--permission-prompt-tool stdio`), as the real CLI speaks it ---
// Probes, sent as the user's message:
//   /permission  asks to use Write and BLOCKS the turn on the answer -> "PERMISSION: allow|deny"
//   /ask         asks a question (AskUserQuestion) and blocks       -> "ANSWER: <answer>|(dismissed)"
//   /ask several asks two questions in one call, the second with several choices -> "ANSWER: <first> | <second>"
//   /permission long, /ask long   the same with a command, or a question, of 60 lines
//   /hang        starts a turn that never ends on its own (only an interrupt ends it)
//   /slow <ms>   a turn that ends normally after <ms> milliseconds ("Slow: done"), or by an interrupt
//   /fail        a turn that ends at once with an error result (is_error: true) and its reason
//   /tools       a turn as the real CLI sends one: text, a tool call, text, the blocks of a message under one id
//   /output N    a call that printed N lines (default 500), then "Printed."
//   /work        a turn of work: thinking, an edit, a command that fails, a long output, two subagents, prices in the answer
//   /write <ms>  an answer written word by word, <ms> apart, as pieces (`stream_event`, with --include-partial-messages) and
//                then whole. An interrupt cuts it off as the real CLI does: the part it has with `aborted`, a result of zeroes
//   /stream <n> <ms>  the real CLI's subscription report (rate_limit_event, a window resetting in 5h), then n
//                assistant paragraphs <ms> apart, then the result: a long answer arriving, as the perf specs need
// An interrupt (`control_request` subtype interrupt) is acknowledged, voids an open prompt with
// `control_cancel_request`, and ends the turn with a `result` -- the order the real CLI uses.
//
// With --lead=<port> a test makes every move of a turn itself (agent-lead.js), and no probe is read.
const hostPrompts = process.argv.includes('--permission-prompt-tool');
let pending = null;      // { requestId, kind, toolUseId }
let turnOpen = false;
let seq = 0;

function emit(obj) { process.stdout.write(JSON.stringify(obj) + '\n'); }

function emitText(text, stopReason) {
  record('assistant', text);
  emit({
    type: 'assistant',
    message: { model, id: 'msg_mock_' + (++seq), type: 'message', role: 'assistant',
      content: [{ type: 'text', text }], stop_reason: stopReason === undefined ? 'end_turn' : stopReason },
    session_id: sessionId,
  });
}

const block = (id, content, extra) => emit({ type: 'assistant', message: { model, id, type: 'message', role: 'assistant',
  content: [content], stop_reason: null }, parent_tool_use_id: null, session_id: sessionId, timestamp: new Date().toISOString(), ...extra });
const piece = (event) => {
  if (process.argv.includes('--include-partial-messages')) emit({ type: 'stream_event', event, parent_tool_use_id: null, session_id: sessionId });
};
const toolResult = (id, content, extra, own) => emit({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: id, content, ...own }] },
  parent_tool_use_id: null, session_id: sessionId, timestamp: new Date().toISOString(), ...extra });

let writing = null;      // { id, text } of the answer being written word by word

function work() {
  const n = ++seq;
  const id = (name) => `toolu_mock_${n}_${name}`;
  const use = (name, tool, input, extra) => block(`msg_mock_${n}`, { type: 'tool_use', id: id(name), name: tool, input }, extra);
  block(`msg_mock_${n}`, { type: 'thinking', thinking: 'The total ignores the quantity.' }, { thinking_duration_ms: 2000 });
  block(`msg_mock_${n}`, { type: 'text', text: 'I will fix the total.' });
  use('edit', 'Edit', { file_path: '/tmp/shop/cart.js', old_string: 'return price', new_string: 'return price * quantity' });
  toolResult(id('edit'), 'The file has been updated.', { tool_use_result: { filePath: '/tmp/shop/cart.js',
    structuredPatch: [{ oldStart: 3, oldLines: 2, newStart: 3, newLines: 2, lines: [' // the total', '-return price', '+return price * quantity'] }] } });
  use('test', 'Bash', { command: 'npm test' });
  toolResult(id('test'), 'Exit code 1\n1 test failed', { tool_use_result: 'Error: Exit code 1' }, { is_error: true });
  use('log', 'Bash', { command: 'git log --oneline' });
  toolResult(id('log'), lines('commit'));
  for (const [name, what] of [['read', 'read the cart'], ['count', 'count the tests']]) {
    use(name, 'Agent', { description: what, subagent_type: 'Explore', prompt: `Please ${what}.` });
    emit({ type: 'system', subtype: 'task_started', task_id: id(name), tool_use_id: id(name), description: what, session_id: sessionId });
    use(name + '_inner', 'Read', { file_path: `/tmp/shop/${name}.js` }, { parent_tool_use_id: id(name) });
  }
  for (const name of ['read', 'count']) {
    toolResult(id(name + '_inner'), 'x', { parent_tool_use_id: id(name) });
    emit({ type: 'system', subtype: 'task_notification', task_id: id(name), tool_use_id: id(name), status: 'completed', summary: `Report of ${name}`, session_id: sessionId });
    toolResult(id(name), [{ type: 'text', text: 'wrapped' }]);
  }
  const text = 'A $55 order with FOLD10 drops to $49.50.';
  block(`msg_mock_${n}_end`, { type: 'text', text });
  emitResult(text);
}

function write(ms) {
  const words = 'This answer is written one word after the other until all of it is there.'.split(' ');
  writing = { id: 'msg_mock_' + (++seq), text: '' };
  piece({ type: 'message_start', message: { id: writing.id, model } });
  piece({ type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } });
  const next = () => {
    if (!writing) return;
    const word = words.shift();
    if (word === undefined) {
      const { id, text } = writing;
      writing = null;
      block(id, { type: 'text', text });
      emitResult(text);
      return;
    }
    const more = (writing.text ? ' ' : '') + word;
    writing.text += more;
    piece({ type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text: more } });
    setTimeout(next, ms);
  };
  next();
}

let slowTimer = null;

function emitResult(text) {
  turnOpen = false;
  if (slowTimer) { clearTimeout(slowTimer); slowTimer = null; }
  emit({ type: 'result', subtype: 'success', is_error: false, duration_ms: 5, num_turns: 1,
    result: text, session_id: sessionId, total_cost_usd: 0, usage: { input_tokens: 1, output_tokens: 1 } });
}

/**
 * `/account <text>` is answered as the account of the config folder allows, which the spec writes into BEAGLE_FAKE_CLAUDE_DIR:
 * `signed-in.json`, as claude.mjs beside it has it, and `limit.json` {until: epoch ms}. The refusals are as the real CLI's
 * (2.1.358): its own message in place of an answer, and a failed turn. The process stays.
 */
function emitOnAccount(text) {
  const read = (name) => { try { return JSON.parse(require('fs').readFileSync(require('path').join(process.env.BEAGLE_FAKE_CLAUDE_DIR, name), 'utf8')); } catch { return {}; } };
  const refuse = (words, error) => {
    turnOpen = false;
    emit({ type: 'assistant', message: { model: '<synthetic>', id: 'msg_mock_' + (++seq), type: 'message', role: 'assistant',
      content: [{ type: 'text', text: words }], stop_reason: 'stop_sequence' }, session_id: sessionId, error });
    emit({ type: 'result', subtype: 'success', is_error: true, terminal_reason: 'api_error', duration_ms: 5, num_turns: 1,
      result: words, session_id: sessionId, total_cost_usd: 0, usage: { input_tokens: 0, output_tokens: 0 } });
  };
  const { until = 0 } = read('limit.json');
  if (!read('signed-in.json')[process.env.CLAUDE_CONFIG_DIR ?? 'default']) refuse('Not logged in \u00b7 Please run /login', 'authentication_failed');
  else if (until > Date.now()) {
    emit({ type: 'rate_limit_event', rate_limit_info: { status: 'rejected', resetsAt: Math.floor(until / 1000), rateLimitType: 'five_hour' }, session_id: sessionId });
    refuse("You've hit your session limit", 'rate_limit');
  } else { emitText('Answered: ' + text); emitResult('Answered: ' + text); }
}

function askHost(kind, toolName, input) {
  const toolUseId = 'toolu_mock_' + (++seq);
  const requestId = 'req_mock_' + seq;
  emit({ type: 'assistant', message: { model, id: 'msg_mock_' + seq, type: 'message', role: 'assistant',
    content: [{ type: 'tool_use', id: toolUseId, name: toolName, input }], stop_reason: null }, session_id: sessionId });
  pending = { requestId, kind, toolUseId };
  emit({ type: 'control_request', request_id: requestId, request: { subtype: 'can_use_tool', tool_name: toolName,
    display_name: toolName, input, description: toolName === 'Write' ? 'mock-file.txt' : undefined, tool_use_id: toolUseId } });
}

/** What a led agent asked and has no answer to: request id -> { name, time, toolUseId, parent }. */
const ledAsks = new Map();
const ledTimes = {};

/** Asks by name: `question` is a question, another name leave to write a file; `helper` asks through a subagent. */
function ledAsk(name) {
  const time = ledTimes[name] = (ledTimes[name] || 0) + 1;
  const n = ++seq;
  const [toolUseId, requestId, parent] = [`toolu_mock_${n}`, `req_mock_${n}`, name === 'helper' ? `toolu_mock_${n}_agent` : null];
  const tool = name === 'question' ? 'AskUserQuestion' : 'Write';
  const input = name === 'question'
    ? { questions: [{ question: `Which color for ${name}.txt?`, header: 'Color', options: [{ label: 'red', description: '' }, { label: 'blue', description: '' }], multiSelect: false }] }
    : { file_path: `/tmp/${name}.txt`, content: 'x' };
  if (parent) block(`msg_mock_${n}`, { type: 'tool_use', id: parent, name: 'Agent', input: { description: 'look at the tests', subagent_type: 'Explore', prompt: 'Look.' } });
  block(`msg_mock_${n}_call`, { type: 'tool_use', id: toolUseId, name: tool, input }, { parent_tool_use_id: parent });
  ledAsks.set(requestId, { name, time, toolUseId, parent });
  emit({ type: 'control_request', request_id: requestId, request: { subtype: 'can_use_tool', tool_name: tool, display_name: tool, input, tool_use_id: toolUseId } });
}

function ledAnswer(requestId, answer) {
  const { name, time, toolUseId, parent } = ledAsks.get(requestId) || { name: 'nothing open', time: 0 };
  ledAsks.delete(requestId);
  const chosen = Object.values((answer.updatedInput && answer.updatedInput.answers) || {}).join();
  const said = answer.behavior !== 'allow' ? 'no' : name !== 'question' || chosen === 'red' ? 'yes' : `chose '${chosen}'`;
  if (toolUseId) toolResult(toolUseId, said, { parent_tool_use_id: parent }, { is_error: said === 'no' });
  lead('answer', { name, time, said });
}

function onControlResponse(response) {
  if (lead && response) { ledAnswer(response.request_id, response.response || {}); return; }
  if (!pending || !response || response.request_id !== pending.requestId) return;
  const answer = response.response || {};
  const { kind, toolUseId } = pending;
  pending = null;
  emit({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: toolUseId,
    content: answer.behavior === 'allow' ? 'ok' : 'denied', is_error: answer.behavior !== 'allow' }] }, session_id: sessionId });
  let text;
  if (kind === 'permission') {
    text = 'PERMISSION: ' + (answer.behavior === 'allow' ? 'allow' : 'deny');
  } else {
    const answers = answer.behavior === 'allow' && answer.updatedInput && answer.updatedInput.answers;
    text = 'ANSWER: ' + (answers ? Object.values(answers).join(' | ') : '(dismissed)');
  }
  emitText(text);
  emitResult(text);
}

function onControlRequest(msg) {
  const subtype = msg.request && msg.request.subtype;
  if (subtype === 'initialize') {
    emit({ type: 'control_response', response: { subtype: 'success', request_id: msg.request_id, response: {} } });
    return;
  }
  if (subtype === 'set_permission_mode') {
    // As the real CLI: the answer, then a status with the mode it is in now.
    permissionMode = msg.request.mode;
    emit({ type: 'control_response', response: { subtype: 'success', request_id: msg.request_id, response: { mode: permissionMode } } });
    emit({ type: 'system', subtype: 'status', status: null, permissionMode, session_id: sessionId });
    return;
  }
  if (subtype !== 'interrupt') {
    emit({ type: 'control_response', response: { subtype: 'error', request_id: msg.request_id, error: 'unsupported: ' + subtype } });
    return;
  }
  if (pending) {
    emit({ type: 'control_cancel_request', request_id: pending.requestId });
    pending = null;
  }
  const withdrawn = [...ledAsks];
  for (const [id] of withdrawn) emit({ type: 'control_cancel_request', request_id: id });
  ledAsks.clear();
  emit({ type: 'control_response', response: { subtype: 'success', request_id: msg.request_id, response: { still_queued: [] } } });
  for (const [, { name, toolUseId, parent }] of withdrawn) {
    toolResult(toolUseId, 'no', { parent_tool_use_id: parent }, { is_error: true });
    lead('withdrawn', { name });
  }
  if (writing) {
    block(writing.id, { type: 'text', text: writing.text }, { aborted: true });
    writing = null;
    turnOpen = false;
    emit({ type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] }, session_id: sessionId });
    emit({ type: 'result', subtype: 'error_during_execution', is_error: true, terminal_reason: 'aborted_streaming', num_turns: 1,
      session_id: sessionId, total_cost_usd: 0, usage: { input_tokens: 0, output_tokens: 0 } });
  } else if (turnOpen) {
    emit({ type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] }, session_id: sessionId });
    emitResult('interrupted');
  }
}

const lines = (text) => Array.from({ length: 60 }, (_, i) => `${text} ${i + 1}`).join('\n');

const lead = hasStreamInput ? require('./agent-lead.js').led({
  say: ({ text }) => emitText(text, null),
  tool: () => block('msg_mock_' + (++seq), { type: 'tool_use', id: 'toolu_mock_' + seq, name: 'Bash', input: { command: 'echo hi' } }),
  toolDone: () => emit({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: 'toolu_mock_' + seq, content: 'hi' }] },
    session_id: sessionId }),
  ask: ({ name }) => ledAsk(name),
  takeBack: ({ name }) => {
    const [id] = [...ledAsks].find(([, ask]) => ask.name === name);
    ledAsks.delete(id);
    emit({ type: 'control_cancel_request', request_id: id });
  },
  finish: ({ text }) => { emitText(text); emitResult(text); },
  exit: () => setTimeout(() => process.exit(0), 20),
  fail: ({ text }) => {
    turnOpen = false;
    emit({ type: 'result', subtype: 'error_during_execution', is_error: true, duration_ms: 5, num_turns: 1, errors: [text],
      session_id: sessionId, total_cost_usd: 0, usage: { input_tokens: 1, output_tokens: 1 } });
  },
}) : null;

function onUserMessage(content) {
  if (initWithEachTurn) emitInit();
  turnOpen = true;
  if (lead) { lead('prompt', { text: content }); return; }
  if (hostPrompts && content === '/permission') {
    askHost('permission', 'Write', { file_path: '/tmp/mock-file.txt', content: 'x' });
  } else if (hostPrompts && content === '/permission long') {
    askHost('permission', 'Bash', { command: lines('echo step') });
  } else if (hostPrompts && content === '/ask long') {
    askHost('question', 'AskUserQuestion', { questions: [{ question: lines('Which color for part'), header: 'Color',
      options: [{ label: 'red', description: '' }, { label: 'blue', description: '' }], multiSelect: false }] });
  } else if (hostPrompts && content === '/ask several') {
    askHost('question', 'AskUserQuestion', { questions: [
      { question: 'Which color?', header: 'Color', multiSelect: false,
        options: [{ label: 'red', description: 'A warm one' }, { label: 'blue', description: 'A cold one' }] },
      { question: 'Which extras?', header: 'Extras', multiSelect: true,
        options: [{ label: 'gift wrap', description: 'In paper' }, { label: 'tracking', description: 'A link by mail' }, { label: 'reviews', description: 'Stars' }] },
    ] });
  } else if (hostPrompts && content === '/ask') {
    askHost('question', 'AskUserQuestion', { questions: [{ question: 'Which color?', header: 'Color',
      options: [{ label: 'red', description: '' }, { label: 'blue', description: '' }], multiSelect: false }] });
  } else if (content.startsWith('/usage ')) {
    // `/usage {"tokens":180000,"minutesAgo":180}`: its conversation file says that the model last replied then, with that context.
    const { tokens, minutesAgo } = JSON.parse(content.slice('/usage '.length));
    if (transcript) {
      const fs = require('fs');
      fs.mkdirSync(require('path').dirname(transcript), { recursive: true });
      fs.appendFileSync(transcript, JSON.stringify({ type: 'assistant', isSidechain: false, sessionId, cwd: process.cwd(),
        timestamp: new Date(Date.now() - minutesAgo * 60000).toISOString(),
        message: { role: 'assistant', content: [{ type: 'text', text: 'as reported' }], usage: { input_tokens: 10, cache_read_input_tokens: tokens - 1010,
          cache_creation_input_tokens: 1000, cache_creation: { ephemeral_1h_input_tokens: 1000, ephemeral_5m_input_tokens: 0 } } } }) + '\n');
    }
    emitResponse(`usage ${tokens}`);
  } else if (content.startsWith('/run ')) {
    // `/run {"cmd":[exe, ...args],"stdin":"..."}`: runs a program AS this chat's process (it inherits
    // BEAGLE_PROCESS_ID and its token), the way the real CLI's Bash tool would, and answers with its
    // exit code and output once it ends. Lets a spec have the chat's own agent post a surface.
    let spec;
    try { spec = JSON.parse(content.slice(5)); } catch (e) { emitResponse(String(e), 'RUN error: '); turnOpen = false; return; }
    const child = require('child_process').spawn(spec.cmd[0], spec.cmd.slice(1), { stdio: ['pipe', 'pipe', 'pipe'] });
    let out = '';
    child.stdout.on('data', (d) => { out += d; });
    child.stderr.on('data', (d) => { out += d; });
    child.on('error', (e) => { out += String(e); });
    child.on('close', (code) => { emitResponse(`exit=${code} ${out.trim()}`, 'RUN: '); turnOpen = false; });
    child.stdin.end(spec.stdin || '');
  } else if (content === '/pwd') {
    // Where the CLI was started: proves a `/claude <dir>` ran it there, not only that the header says so.
    emitResponse(process.cwd(), 'PWD: ');
    turnOpen = false;
  } else if (content === '/hang') {
    emitText('Working on it...', null);
  } else if (content.startsWith('/slow ')) {
    emitText('Slow: start', null);
    slowTimer = setTimeout(() => { slowTimer = null; emitText('Slow: done'); emitResult('Slow: done'); },
      Number(content.slice(6)) || 1000);
  } else if (content.startsWith('/stream ')) {
    const [n, ms] = content.slice(8).split(/\s+/).map(Number);
    emit({ type: 'rate_limit_event', rate_limit_info: { status: 'allowed', rateLimitType: 'five_hour',
      resetsAt: Math.floor(Date.now() / 1000) + 5 * 3600, utilization: 0.42 }, session_id: sessionId });
    let i = 0;
    const next = () => {
      if (!turnOpen) return;
      if (i++ < (n || 10)) {
        emitText(`Paragraph ${i}: **edited** \`src/checkout.ts\` and ran the tests; ${i * 3} passed.`, null);
        slowTimer = setTimeout(next, ms || 200);
      } else { slowTimer = null; emitText('Stream: done'); emitResult('Stream: done'); }
    };
    next();
  } else if (content.startsWith('/bulk ')) {
    // `/bulk <KB> <n>`: a command with that much output, then "Bulk <n> done": a chat whose record is large and its answers short.
    const [kb, n] = content.slice(6).split(/\s+/).map(Number);
    block('msg_mock_' + (++seq), { type: 'tool_use', id: 'toolu_mock_' + seq, name: 'Bash', input: { command: `bulk ${n}` } });
    emit({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: 'toolu_mock_' + seq, content: ('x'.repeat(1023) + '\n').repeat(kb) }] },
      session_id: sessionId });
    block('msg_mock_' + (++seq), { type: 'text', text: `Bulk ${n} done.` });
    emitResult(`Bulk ${n} done.`);
  } else if (content === '/work') {
    work();
  } else if (content.startsWith('/write ')) {
    write(Number(content.slice(7)) || 200);
  } else if (content.startsWith('/output ')) {
    // A call that printed so many lines.
    const id = 'toolu_mock_' + (++seq);
    block('msg_mock_' + seq, { type: 'tool_use', id, name: 'Bash', input: { command: 'print' } });
    toolResult(id, Array.from({ length: Number(content.slice(8)) || 500 }, (_, i) => `output line ${i + 1}`).join('\n'));
    emitText('Printed.');
    emitResult('Printed.');
  } else if (content === '/tools') {
    const first = 'msg_mock_' + (++seq);
    block(first, { type: 'text', text: 'Before the tool.' });
    block(first, { type: 'tool_use', id: 'toolu_mock_' + seq, name: 'Bash', input: { command: 'echo hi' } });
    emit({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: 'toolu_mock_' + seq, content: 'hi' }] },
      session_id: sessionId });
    block('msg_mock_' + (++seq), { type: 'text', text: 'After the tool.' });
    emitResult('After the tool.');
  } else if (content.startsWith('/account ')) {
    emitOnAccount(content.slice('/account '.length));
  } else if (content === '/fail') {
    emitText('Failing...', null);
    turnOpen = false;
    emit({ type: 'result', subtype: 'error_during_execution', is_error: true, duration_ms: 5, num_turns: 1,
      errors: ['The mock disk is full'],
      session_id: sessionId, total_cost_usd: 0, usage: { input_tokens: 1, output_tokens: 1 } });
  } else {
    emitResponse(content || '(empty)');
    turnOpen = false;
  }
}

if (hasStreamInput) {
  // Stream-json mode: read user messages (and the host's control messages) from stdin
  let buf = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', (chunk) => {
    buf += chunk;
    const lines = buf.split('\n');
    buf = lines.pop(); // keep incomplete last line
    for (const line of lines) {
      const trimmed = line.trim();
      if (!trimmed) continue;
      try {
        const msg = JSON.parse(trimmed);
        if (msg.type === 'user') {
          const contentArr = msg.message && msg.message.content;
          let content = '';
          if (Array.isArray(contentArr)) {
            content = contentArr.map(c => (c.type === 'text' ? c.text : '')).join('');
          } else if (typeof contentArr === 'string') {
            content = contentArr;
          }
          record('user', content);
          onUserMessage(content);
        } else if (msg.type === 'control_request') {
          onControlRequest(msg);
        } else if (msg.type === 'control_response') {
          onControlResponse(msg.response);
        }
      } catch (_) { /* skip non-JSON lines */ }
    }
  });
  process.stdin.on('end', () => process.exit(0));
} else if (printPrompt) {
  emitResponse(printPrompt);
  process.exit(0);
} else if (process.argv.includes('-p')) {
  // The question whether a waiting message is separate work (ThreadJudge), on stdin: it is, when it says so.
  let asked = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', (chunk) => { asked += chunk; });
  process.stdin.on('end', () => {
    const message = (asked.match(/<new_message>([\s\S]*)<\/new_message>/) || [])[1] || '';
    process.stdout.write(JSON.stringify(message.includes('separate') ? { to: 'new', title: 'Separate work' } : { to: 'here' }));
  });
} else if (!interactive) {
  process.exit(0);
}
