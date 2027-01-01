#!/usr/bin/env node
// A scripted stand-in for a coding agent in a chat panel: it speaks the Agent Client Protocol on stdin and stdout, as any
// `/acp <command>` does, and never calls a model. Installed in the demo stack as `demo-agent`. The first prompt makes it open
// a small page in a panel, ask one question on a card and wait; the pressed answer decides what it writes into the page.
// The page, the panel, the card and the wait are real (the film answer-beside-the-page); any failure is said in the chat.
import {execFile, spawn} from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import readline from 'node:readline';
import {fileURLToPath} from 'node:url';

const template = fs.readFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), 'cafe.html'), 'utf8');
const button = '<br><button class="book">Book a table</button>';
const page = (where) => template.replace('@TOP@', where === 'top' ? button : '').replace('@HOURS@', where === 'hours' ? button : '');
let shown = page(null);
const send = (o) => process.stdout.write(JSON.stringify({jsonrpc: '2.0', ...o}) + '\n');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const bctl = (...args) => new Promise((ok, fail) => execFile('bctl', args, {cwd: os.homedir() + '/beagle-demo'},
  (e, out, err) => (e ? fail(new Error(`bctl ${args[0]} ${args[1]}: ${(err || e.message).trim()}`)) : ok(out.trim()))));
let calls = 0;

// BeagleTerm's own MCP server, as the session server offers it to every chat: its command, and the chat's identity in its
// environment. Asking goes through it, because plain `bctl` in a chat has no identity to ask with.
let tools = null;
function startTools(offered) {
  const s = (offered ?? []).find((o) => o.name === 'beagleterm');
  if (!s) return;
  const child = spawn(s.command, s.args ?? [], {stdio: ['pipe', 'pipe', 'ignore'],
    env: {...process.env, ...Object.fromEntries((s.env ?? []).map((e) => [e.name, e.value]))}});
  const waiting = new Map(); let next = 0;
  readline.createInterface({input: child.stdout}).on('line', (l) => { const m = JSON.parse(l); waiting.get(m.id)?.(m); waiting.delete(m.id); });
  const request = (method, params) => new Promise((ok) => {
    waiting.set(++next, ok); child.stdin.write(JSON.stringify({jsonrpc: '2.0', id: next, method, params}) + '\n');
  });
  const ready = request('initialize', {protocolVersion: '2025-03-26', capabilities: {}, clientInfo: {name: 'demo-agent', version: '1'}})
    .then(() => child.stdin.write(JSON.stringify({jsonrpc: '2.0', method: 'notifications/initialized'}) + '\n'));
  tools = async (name, args) => {
    await ready;
    const {result, error} = await request('tools/call', {name, arguments: args});
    const text = result?.content?.[0]?.text ?? '';
    if (error || result.isError) throw new Error(`${name}: ${error?.message ?? text}`);
    return JSON.parse(text);
  };
}

async function turn(sessionId, prompt) {
  const update = (u) => send({method: 'session/update', params: {sessionId, update: u}});
  const say = (text) => update({sessionUpdate: 'agent_message_chunk', content: {type: 'text', text: text + '\n\n'}});
  const tool = async (title, kind, work) => {
    const toolCallId = `call-${++calls}`;
    update({sessionUpdate: 'tool_call', toolCallId, title, kind, status: 'in_progress'});
    const result = await work();
    update({sessionUpdate: 'tool_call_update', toolCallId, status: 'completed'});
    return result;
  };
  say('*A scripted stand-in, no model.*');
  if (/tests/.test(prompt)) return tool('Run the tests', 'execute', () => sleep(240_000));     // the other assistant: busy for the whole film
  await tool('Read index.html', 'read', () => sleep(1500));
  const server = http.createServer((_q, r) => { r.setHeader('content-type', 'text/html; charset=utf-8'); r.end(shown); });
  await new Promise((ok, fail) => server.once('error', fail).listen(4180, '127.0.0.1', ok));
  await tool('Open the page beside the chat', 'other', () => bctl('browser', 'open', 'http://localhost:4180/'));
  await bctl('browser', 'wait_for', '--text', 'Opening hours', '--timeout', '20');
  await sleep(3500);
  say('The button fits in two places. Which one is your call.');
  if (!tools) throw new Error('BeagleTerm offered no tools');
  const reply = await tools('notice_post', {title: 'Where should the booking button go?', summary: 'It fits in two places on the page.', kind: 'action',
    question: {options: [{id: 'top', label: 'At the top', detail: 'Seen first, before the hours'},
      {id: 'hours', label: 'Under the opening hours', detail: 'Next to what people come to read'}], recommended: 'top'}, wait_seconds: 600});
  const where = reply.answer?.answer?.choices?.[0];                 // the wait's reply, and in it the answer
  if (!['top', 'hours'].includes(where)) return say(`No button added: ${where || 'no answer'}.`);
  await tool('Edit index.html', 'edit', async () => { await sleep(1200); shown = page(where); });
  await bctl('browser', 'reload');
  await bctl('browser', 'wait_for', '--text', 'Book a table', '--timeout', '20');
  say(where === 'top' ? 'Done. The button is at the top now.' : 'Done. The button is under the opening hours now.');
}

readline.createInterface({input: process.stdin}).on('line', async (line) => {
  const {id, method, params} = JSON.parse(line);
  if (id === undefined || !method) return;
  if (method === 'initialize') send({id, result: {protocolVersion: 1, agentCapabilities: {loadSession: false}}});
  else if (method === 'session/new') { startTools(params.mcpServers); send({id, result: {sessionId: `demo-${process.pid}`}}); }
  else if (method === 'session/prompt') {
    await turn(params.sessionId, (params.prompt ?? []).map((b) => b.text ?? '').join('')).catch((e) => send({method: 'session/update', params: {sessionId: params.sessionId,
      update: {sessionUpdate: 'agent_message_chunk', content: {type: 'text', text: `Failed: ${e.message}`}}}}));
    send({id, result: {stopReason: 'end_turn'}});
  } else send({id, result: {}});
}).on('close', () => process.exit(0));
