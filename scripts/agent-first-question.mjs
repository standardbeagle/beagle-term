#!/usr/bin/env node
// In an account nobody set anything up in, Codex and opencode ask the user a question as a card: installs the real programs, opens a
// terminal in the running session server, types `codex "hi"` / `opencode run hi` there, and looks for the card.
// (docs/features/addons.md, "Agents".) The model is a stand-in on this machine that calls one tool, notice_post, and says "done": no
// sign-in, no account, nothing sent anywhere but the npm registry.
//
//   node scripts/agent-first-question.mjs <bctl> [<directory for its findings>]
//
// For a throwaway account with a BeagleTerm running in it (installer-smoke.yml, a container): it writes each agent's own settings
// (the stand-in model, and nothing of BeagleTerm's), so it refuses an account that has any.
import { spawnSync } from 'node:child_process';
import { createServer } from 'node:http';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, writeFileSync } from 'node:fs';
import { homedir, tmpdir } from 'node:os';
import { delimiter, join, resolve } from 'node:path';

const PACKAGES = ['@openai/codex@0.180.0', 'opencode-ai@1.19.6'];
const WIN = process.platform === 'win32';
const [bctl, outArg] = process.argv.slice(2);
if (!bctl) { console.error('usage: agent-first-question.mjs <bctl> [<out>]'); process.exit(2); }
const work = realpathSync(mkdtempSync(join(tmpdir(), 'first-question-')));
const out = resolve(outArg ?? join(work, 'out'));
mkdirSync(out, { recursive: true });

const fail = (why) => { console.error(`FAILED: ${why}`); process.exit(1); };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
/** bctl, as another program of the user's runs it: outside every terminal. */
const ctl = (...args) => {
  const r = spawnSync(bctl, args, { encoding: 'utf8', timeout: 60_000 });
  if (r.status !== 0) throw new Error(`bctl ${args.join(' ')}: exit ${r.status} ${r.stderr}${r.stdout}`);
  return r.stdout;
};

// ---- the stand-in model ----------------------------------------------------------------------------------------------

const seen = [];
function* toolNames(tools, namespace) {
  for (const t of tools ?? []) {
    if (t.type === 'namespace') yield* toolNames(t.tools, t.name);
    else yield { name: t.name ?? t.function?.name, namespace };
  }
}
const model = createServer(async (req, res) => {
  const chunks = [];
  for await (const c of req) chunks.push(c);
  if (req.method !== 'POST') return res.setHeader('content-type', 'application/json').end('{"object":"list","data":[{"id":"mock","object":"model"}]}');
  const body = JSON.parse(Buffer.concat(chunks).toString() || '{}');
  const responses = req.url.endsWith('/responses');
  const agent = responses ? 'codex' : 'opencode';
  const tool = [...toolNames(body.tools)].find((t) => t.name?.includes('notice_post'));
  const answered = /"function_call_output"|"role":"tool"/.test(JSON.stringify(body.input ?? body.messages));
  seen.push({ agent, tools: [...toolNames(body.tools)].length, tool: tool?.name, answered });
  const args = JSON.stringify({
    title: `Which colour, ${agent}?`, body: 'The first thing this agent ever asked.',
    question: { options: [{ id: 'red', label: 'Red' }, { id: 'blue', label: 'Blue' }], recommended: 'red' },
  });
  const call = tool && !answered;
  res.writeHead(200, { 'content-type': 'text/event-stream' });
  if (responses) {
    const item = call
      ? { type: 'function_call', id: 'fc_1', call_id: 'call_1', name: tool.name, ...(tool.namespace && { namespace: tool.namespace }), arguments: args, status: 'completed' }
      : { type: 'message', id: 'msg_1', role: 'assistant', status: 'completed', content: [{ type: 'output_text', text: 'done', annotations: [] }] };
    const usage = { input_tokens: 1, output_tokens: 1, total_tokens: 2, input_tokens_details: { cached_tokens: 0 }, output_tokens_details: { reasoning_tokens: 0 } };
    for (const e of [
      { type: 'response.created', response: { id: 'r1', status: 'in_progress', output: [] } },
      { type: 'response.output_item.added', output_index: 0, item },
      { type: 'response.output_item.done', output_index: 0, item },
      { type: 'response.completed', response: { id: 'r1', status: 'completed', output: [item], usage } },
    ]) res.write(`event: ${e.type}\ndata: ${JSON.stringify(e)}\n\n`);
    return res.end();
  }
  const delta = call
    ? { role: 'assistant', tool_calls: [{ index: 0, id: 'call_1', type: 'function', function: { name: tool.name, arguments: args } }] }
    : { role: 'assistant', content: 'done' };
  for (const c of [{ delta, index: 0, finish_reason: null }, { delta: {}, index: 0, finish_reason: call ? 'tool_calls' : 'stop' }])
    res.write(`data: ${JSON.stringify({ id: 'c1', object: 'chat.completion.chunk', model: 'mock', created: 1, choices: [c] })}\n\n`);
  res.end('data: [DONE]\n\n');
});
await new Promise((r) => model.listen(0, '127.0.0.1', r));
const url = `http://127.0.0.1:${model.address().port}/v1`;

// ---- the account ------------------------------------------------------------------------------------------------------

const project = join(work, 'project');
mkdirSync(project);
spawnSync('git', ['init', '-q', project]);
const settings = {
  codex: [join(homedir(), '.codex', 'config.toml'),
    `model = "mock"\nmodel_provider = "mock"\n\n[model_providers.mock]\nname = "mock"\nbase_url = "${url}"\nwire_api = "responses"\n`],
  opencode: [join(homedir(), '.config', 'opencode', 'opencode.json'), JSON.stringify({
    model: 'mock/mock', small_model: 'mock/mock',
    provider: { mock: { npm: '@ai-sdk/openai-compatible', name: 'mock', options: { baseURL: url, apiKey: 'none' }, models: { mock: { name: 'mock', tool_call: true } } } },
  }, null, 2)],
};
for (const [file, text] of Object.values(settings)) {
  if (existsSync(file)) fail(`${file} is there already: this is not a fresh account`);
  mkdirSync(join(file, '..'), { recursive: true });
  writeFileSync(file, text);
}

const npm = (args) => spawnSync('npm', args, { cwd: work, encoding: 'utf8', shell: WIN, timeout: 300_000 });
let installed;
for (let i = 0; i < 3 && installed?.status !== 0; i++) installed = npm(['install', '--prefix', work, '--no-audit', '--no-fund', ...PACKAGES]);
if (installed.status !== 0) fail(`npm install: ${installed.stderr}`);
const bin = join(work, 'node_modules', '.bin');

// ---- the question -----------------------------------------------------------------------------------------------------

/** What a user types into a new terminal. The programs' folder goes at the end of PATH, where an installer's entry is. */
const shell = WIN ? ['pwsh', '-NoLogo'] : ['bash', '-i'];
const findPrograms = WIN ? `$env:PATH += "${delimiter}${bin}"; cd "${project}"` : `PATH="$PATH${delimiter}${bin}"; cd "${project}"`;
const typed = { codex: 'codex "hi"', opencode: 'opencode run hi' };
const cards = () => JSON.parse(ctl('notice', 'list', '--all', '--json'));
const failures = [];
for (const agent of ['codex', 'opencode']) {
  const started = ctl('op', 'start', '--cwd', project, '--', ...shell);
  const id = JSON.parse(started).processId;
  await sleep(3000);
  ctl('term', 'send', id, '--enter', '--', findPrograms);
  await sleep(1000);
  ctl('term', 'send', id, '--enter', '--', typed[agent]);
  let card, trusted = false;
  for (const until = Date.now() + 90_000; !card && Date.now() < until; await sleep(1000)) {
    // Codex asks whether it may work in a folder it has not seen: the user's first answer to it, and nothing of BeagleTerm's.
    if (!trusted && ctl('term', 'read', id).includes('Trust and continue')) { ctl('term', 'key', id, 'enter'); trusted = true; }
    card = (cards().notices ?? []).find((n) => n.title === `Which colour, ${agent}?`);
  }
  writeFileSync(join(out, `${agent}-screen.txt`), ctl('term', 'read', id));
  writeFileSync(join(out, `${agent}-card.json`), JSON.stringify(card ?? null, null, 2));
  const [file, before] = settings[agent];
  const after = readFileSync(file, 'utf8');
  if (!card) failures.push(`${agent}: no card. Its screen:\n${readFileSync(join(out, `${agent}-screen.txt`), 'utf8')}`);
  else if (card.from?.processId !== id) failures.push(`${agent}: the card is from ${card.from?.processId}, not from its terminal ${id}`);
  else if (!JSON.stringify(card).includes('"Blue"')) failures.push(`${agent}: the card has no options to choose from`);
  if (/beagleterm|bctl/.test(after)) failures.push(`${agent}: BeagleTerm is in its own settings, and nobody said yes:\n${after}`);
  else if (after !== before) console.log(`${agent} changed its own settings itself:\n${after}`);
  if (!failures.length) console.log(`${agent}: asked "${card.title}" as a card, from its own terminal, with nothing of BeagleTerm's in its settings`);
}
writeFileSync(join(out, 'model.json'), JSON.stringify(seen, null, 2));
if (failures.length) { console.error(JSON.stringify(seen)); fail(failures.join('\n\n')); }
console.log('FIRST QUESTION PASSED');
process.exit(0);
