#!/usr/bin/env node
// Mock Claude CLI for E2E tests.
// Simulates the --input-format stream-json / --output-format stream-json protocol.
// Responds to user messages with "Echo: <content>" so tests can assert on output.
// Does NOT require an API key or network access.
//
// Usage: node mock-claude.js [--input-format stream-json] [--output-format stream-json] [--print -] ...

'use strict';

// `--resume <id>` is what the real CLI takes to continue a conversation; the mock honours it by
// adopting that id and announcing the resume as its first assistant message, so a test can tell
// "resumed the old conversation" from "started a new one" without a real transcript.
const resumeIdx = process.argv.indexOf('--resume');
const resumedId = resumeIdx >= 0 ? process.argv[resumeIdx + 1] : null;
// Recording a conversation file (below) names it by the session id, which the daemon only accepts as a UUID.
const recordJsonl = process.env.BEAGLE_E2E_MOCK_CLAUDE_JSONL === '1' && !!process.env.CLAUDE_CONFIG_DIR;
const sessionId = resumedId || (recordJsonl ? require('crypto').randomUUID() : ('mock-' + Date.now() + '-' + process.pid));
const model = 'mock-claude-test';

// --- Claude Code's own conversation file, for auto-continue ---
// With BEAGLE_E2E_MOCK_CLAUDE_JSONL=1 and CLAUDE_CONFIG_DIR set (an isolated directory, never the
// user's ~/.claude: nothing is written without it), each turn is appended to
// $CLAUDE_CONFIG_DIR/projects/<cwd as Claude encodes it>/<session id>.jsonl in the entry shapes the
// real CLI writes. The daemon reads that file before a `--resume` spawn to tell a turn a restart cut
// (the last entry a prompt or a tool call) from one that ended (`stop_reason: end_turn`).
function recordEntry(entry) {
  if (!recordJsonl) return;
  const fs = require('fs');
  const path = require('path');
  const dir = path.join(process.env.CLAUDE_CONFIG_DIR, 'projects', process.cwd().replace(/[^A-Za-z0-9]/g, '-'));
  fs.mkdirSync(dir, { recursive: true });
  fs.appendFileSync(path.join(dir, sessionId + '.jsonl'), JSON.stringify(Object.assign({
    sessionId, cwd: process.cwd(), uuid: require('crypto').randomUUID(), timestamp: new Date().toISOString(),
  }, entry)) + '\n');
}
const recordPrompt = (text) => recordEntry({ type: 'user', message: { role: 'user', content: text } });
const recordAnswer = (text) => recordEntry({ type: 'assistant',
  message: { role: 'assistant', model, content: [{ type: 'text', text }], stop_reason: 'end_turn' } });
// A turn left open: the model asked for a tool and nothing answered it.
const recordOpenTurn = () => recordEntry({ type: 'assistant', message: { role: 'assistant', model,
  content: [{ type: 'tool_use', id: 'toolu_mock_open', name: 'Bash', input: { command: 'sleep 600' } }], stop_reason: 'tool_use' } });

// Emit system init
process.stdout.write(JSON.stringify({
  type: 'system',
  subtype: 'init',
  session_id: sessionId,
  model: model,
  tools: ['Read', 'Write', 'Bash'],
  mcp_servers: [],
  permissionMode: 'default',
}) + '\n');

function emitResponse(content, prefix) {
  const response = (prefix || 'Echo: ') + content;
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

if (resumedId) emitResponse(resumedId, 'Resumed session: ');

// --- The host control protocol (`--permission-prompt-tool stdio`), as the real CLI speaks it ---
// Probes, sent as the user's message:
//   /permission  asks to use Write and BLOCKS the turn on the answer -> "PERMISSION: allow|deny"
//   /ask         asks a question (AskUserQuestion) and blocks       -> "ANSWER: <answer>|(dismissed)"
//   /hang        starts a turn that never ends on its own (only an interrupt ends it)
// An interrupt (`control_request` subtype interrupt) is acknowledged, voids an open prompt with
// `control_cancel_request`, and ends the turn with a `result` -- the order the real CLI uses.
const hostPrompts = process.argv.includes('--permission-prompt-tool');
let pending = null;      // { requestId, kind, toolUseId }
let turnOpen = false;
let seq = 0;

function emit(obj) { process.stdout.write(JSON.stringify(obj) + '\n'); }

function emitText(text, stopReason) {
  emit({
    type: 'assistant',
    message: { model, id: 'msg_mock_' + (++seq), type: 'message', role: 'assistant',
      content: [{ type: 'text', text }], stop_reason: stopReason === undefined ? 'end_turn' : stopReason },
    session_id: sessionId,
  });
}

function emitResult(text) {
  turnOpen = false;
  emit({ type: 'result', subtype: 'success', is_error: false, duration_ms: 5, num_turns: 1,
    result: text, session_id: sessionId, total_cost_usd: 0, usage: { input_tokens: 1, output_tokens: 1 } });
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

function onControlResponse(response) {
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
    text = 'ANSWER: ' + (answers ? Object.values(answers).join(', ') : '(dismissed)');
  }
  emitText(text);
  emitResult(text);
}

function onControlRequest(msg) {
  const subtype = msg.request && msg.request.subtype;
  if (subtype !== 'interrupt') {
    emit({ type: 'control_response', response: { subtype: 'error', request_id: msg.request_id, error: 'unsupported: ' + subtype } });
    return;
  }
  if (pending) {
    emit({ type: 'control_cancel_request', request_id: pending.requestId });
    pending = null;
  }
  emit({ type: 'control_response', response: { subtype: 'success', request_id: msg.request_id, response: { still_queued: [] } } });
  if (turnOpen) {
    emit({ type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] }, session_id: sessionId });
    emitResult('interrupted');
  }
}

function onUserMessage(content) {
  turnOpen = true;
  recordPrompt(content);
  if (hostPrompts && content === '/permission') {
    askHost('permission', 'Write', { file_path: '/tmp/mock-file.txt', content: 'x' });
  } else if (hostPrompts && content === '/ask') {
    askHost('question', 'AskUserQuestion', { questions: [{ question: 'Which color?', header: 'Color',
      options: [{ label: 'red', description: '' }, { label: 'blue', description: '' }], multiSelect: false }] });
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
  } else if (content === '/hang') {
    emitText('Working on it...', null);
    recordOpenTurn();
  } else {
    emitResponse(content || '(empty)');
    recordAnswer('Echo: ' + (content || '(empty)'));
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
} else {
  process.exit(0);
}
