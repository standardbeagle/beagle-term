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
const sessionId = resumedId || ('mock-' + Date.now() + '-' + process.pid);
const model = 'mock-claude-test';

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
  } else if (args[i] === '--print' && args[i + 1]) {
    printPrompt = args[i + 1] === '-' ? '' : args[i + 1];
    i++;
  }
}

if (resumedId) emitResponse(resumedId, 'Resumed session: ');

if (hasStreamInput) {
  // Stream-json mode: read user messages from stdin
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
          emitResponse(content || '(empty)');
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
