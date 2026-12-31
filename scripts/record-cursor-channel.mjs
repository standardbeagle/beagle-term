#!/usr/bin/env node
/**
 * Records what passes between a client and the real Cursor CLI (`agent acp`), for the replay in
 * src/BeagleTerm.Frontend/src/lib/stores/cursor-cli-channel-recordings.test.ts.
 *
 *   node scripts/record-cursor-channel.mjs <cursor-agent> <version> <out dir>
 *
 * It runs signed out, in an empty home of its own, so it reaches neither the user's sign-in nor their conversations, and it never asks
 * Cursor to sign in: that would open a browser. Paths are replaced before anything is written.
 */
import { spawn } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const [program, version, out] = process.argv.slice(2);
if (!program || !version || !out) throw new Error('usage: record-cursor-channel.mjs <cursor-agent> <version> <out dir>');

const PROJECT = '/work/project';
const OLD = '00000000-0000-4000-8000-000000000000';
const ANSWER_WITHIN_MS = 15_000, OUTLIVES_INPUT_MS = 10_000;

const start = {
  method: 'initialize',
  params: {
    protocolVersion: 1, clientInfo: { name: 'recorder', version: '1' },
    clientCapabilities: { fs: { readTextFile: true, writeTextFile: true }, terminal: true }
  }
};
/** Requests in one inner list are sent together, before any of them is answered. */
const recordings = {
  // What BeagleTerm sends for a chat that goes on with an old conversation.
  'signed-out-start': (cwd) => [
    [start],
    [{ method: 'session/load', params: { sessionId: OLD, cwd, mcpServers: [] } }],
    [{ method: 'session/new', params: { cwd, mcpServers: [] } }]
  ],
  // Every other request that can be made without a sign-in, and two that are open at once.
  'signed-out-requests': (cwd) => [
    [start],
    [{ method: 'session/list', params: {} }],
    [{ method: 'session/resume', params: { sessionId: 'x', cwd } }],
    [{ method: 'session/prompt', params: { sessionId: 'x', prompt: [{ type: 'text', text: 'hi' }] } }],
    [{ method: 'session/set_mode', params: { sessionId: 'x', modeId: 'plan' } }],
    [{ method: 'session/set_config_option', params: { sessionId: 'x', configId: 'mode', value: 'plan' } }],
    [{ method: 'session/close', params: { sessionId: 'x' } }],
    [{ method: 'cursor/list_available_models', params: {} }],
    [{ method: 'authenticate', params: { methodId: 'nope' } }],
    [{ method: 'session/new', params: {} }],
    [{ method: 'session/list', params: {} }, { method: 'session/new', params: { cwd, mcpServers: [] } }]
  ]
};

async function record(name, script) {
  const home = mkdtempSync(join(tmpdir(), 'cursor-home-')), cwd = mkdtempSync(join(tmpdir(), 'cursor-project-'));
  const lines = [{ recording: name, program: 'cursor-agent', version, signedIn: false }];
  const child = spawn(program, ['acp'], {
    cwd, stdio: ['pipe', 'pipe', 'ignore'],
    env: { PATH: '/usr/bin:/bin', HOME: home, LANG: 'C.UTF-8', AGENT_CLI_CREDENTIAL_STORE: 'file' }
  });
  try {
    const answered = new Map();
    let rest = '', id = 0;
    child.stdout.setEncoding('utf8').on('data', (chunk) => {
      const parts = (rest + chunk).split('\n');
      rest = parts.pop();
      for (const part of parts.filter((p) => p.trim())) {
        const message = JSON.parse(part);
        lines.push({ from: 'agent', message });
        if (!message.method) answered.get(message.id)?.();
      }
    });
    const ended = new Promise((done) => child.on('exit', (code, signal) => done({ code, signal })));
    for (const together of script(cwd)) {
      await Promise.all(together.map((request) => new Promise((done, fail) => {
        const message = { jsonrpc: '2.0', id: ++id, ...request };
        const late = setTimeout(() => fail(new Error(`${name}: no answer to ${request.method}`)), ANSWER_WITHIN_MS);
        answered.set(id, () => { clearTimeout(late); done(); });
        lines.push({ from: 'client', message });
        child.stdin.write(`${JSON.stringify(message)}\n`);
      })));
    }
    child.stdin.end();
    lines.push({ event: 'input-closed' });
    const early = await Promise.race([ended, new Promise((done) => setTimeout(done, OUTLIVES_INPUT_MS))]);
    if (!early) {
      lines.push({ event: 'still-running', afterMs: OUTLIVES_INPUT_MS });
      child.kill('SIGTERM');
      lines.push({ event: 'told-to-end' });
    }
    lines.push({ event: 'ended', ...(await ended) });
    const text = lines.map((line) => JSON.stringify(line)).join('\n').replaceAll(cwd, PROJECT);
    if (text.includes(home) || text.includes(tmpdir())) throw new Error(`${name}: a path of this machine is left in the recording`);
    mkdirSync(out, { recursive: true });
    writeFileSync(join(out, `${name}.jsonl`), `${text}\n`);
  } finally {
    child.kill('SIGKILL');
    rmSync(home, { recursive: true, force: true });
    rmSync(cwd, { recursive: true, force: true });
  }
}

for (const [name, script] of Object.entries(recordings)) await record(name, script);
