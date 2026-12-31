/**
 * The window driver: statewalk's driver protocol v1 (one JSON object per line on stdin and stdout) over the window's own
 * TypeScript, for the models in tests/Statewalk/models/window. Vite loads the modules with its server build, in which
 * `$state` is a plain variable and effects do not run: it drives stores and lifecycles, never a component. happy-dom
 * stands in for the page, and what the page sends goes to the scenario (src/test-setup/statewalk), which plays the backend.
 * Timers are node's mock timers, so a deadline of minutes passes at once.
 *
 *   testwalk --tier models        (testwalk.kdl names it; it needs `pnpm install` in this directory)
 */
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { dirname, join, resolve } from 'node:path';
import { mock } from 'node:test';
import { Window } from 'happy-dom';
import { createServer } from 'vite';
import { svelte } from '@sveltejs/vite-plugin-svelte';

// stdout is the protocol's: anything the window logs goes to stderr.
for (const level of ['log', 'info', 'debug', 'warn']) console[level] = (...args) => console.error(...args);

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const page = new Window({ url: 'http://127.0.0.1/' });
/** What the page sends goes to the running scenario; `deliver` hands the page a message from the backend. */
const link = { sent: (_message) => {}, deliver: (_message) => {} };
/** The app's part of opening the channel (WindowPageKey.cs): it answers the page's hello, and every message after it starts with the key. */
const KEY = 'statewalk';
const fromPage = (text) => {
  if (text.startsWith('{"type":"window:hello"')) {
    queueMicrotask(() => link.deliver({ type: 'window:key', payload: { half: KEY, originHalf: false } }));
  } else if (text.startsWith(`${KEY} `)) {
    link.sent(JSON.parse(text.slice(KEY.length + 1)));
  } else {
    throw new Error(`a message without the window's key: ${text.slice(0, 80)}`);
  }
};
Object.defineProperty(page, 'external', {
  value: {
    sendMessage: fromPage,
    receiveMessage: (callback) => { link.deliver = (message) => callback(JSON.stringify(message)); }
  }
});
const { HTMLElement, HTMLInputElement, HTMLTextAreaElement, KeyboardEvent } = page;
for (const [name, value] of Object.entries({
  window: page, document: page.document, localStorage: page.localStorage, sessionStorage: page.sessionStorage,
  HTMLElement, HTMLInputElement, HTMLTextAreaElement, KeyboardEvent
})) {
  Object.defineProperty(globalThis, name, { value, configurable: true, writable: true });
}

/**
 * Svelte's server build has a `flushSync` that ignores the function it is given, and the stores write their state in one.
 * Here it is called, and there is nothing to draw afterwards.
 */
const flushSyncCallsBack = {
  name: 'flush-sync-calls-back',
  enforce: 'pre',
  resolveId: (id, importer) => (id === 'svelte' && importer?.startsWith(resolve(root, 'src')) ? '\0svelte-with-flush' : null),
  load: (id) => (id === '\0svelte-with-flush' ? "export * from 'svelte';\nexport const flushSync = (fn) => fn?.();" : null)
};

// Vite puts its cache in place at every start, also when it has nothing to cache. Drivers that start together (--jobs, two runs in
// one checkout) would replace the one in node_modules under each other, and the later one ends before it has said hello.
const cacheDir = mkdtempSync(join(tmpdir(), 'statewalk-window-'));
process.on('exit', () => rmSync(cacheDir, { recursive: true, force: true }));

const vite = await createServer({
  root,
  cacheDir,
  configFile: false,
  logLevel: 'silent',
  appType: 'custom',
  plugins: [flushSyncCallsBack, svelte()],
  resolve: { alias: { $lib: resolve(root, 'src/lib') } },
  optimizeDeps: { noDiscovery: true, include: [] },
  server: { middlewareMode: true, hmr: false, ws: false, watch: null }
});
const { scenarios } = await vite.ssrLoadModule('/src/test-setup/statewalk/scenarios.ts');

let scenario = null;

/**
 * The last scenario's deadlines go with it, but the product may still hold one and clear it in this scenario. Node's mock clock
 * keeps the place such a timer had in the old queue, and clearing it removes from the new queue by that place: another timer, or
 * the next one set, then never fires. So only this clock's own timers are cleared.
 */
function newClock() {
  mock.timers.reset();
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'], now: Date.now() });
  const own = new Set();
  for (const [make, clear] of [['setTimeout', 'clearTimeout'], ['setInterval', 'clearInterval']]) {
    const set = globalThis[make], unset = globalThis[clear];
    globalThis[make] = (...args) => {
      const timer = set(...args);
      own.add(timer);
      return timer;
    };
    globalThis[clear] = (timer) => { if (own.delete(timer)) unset(timer); };
  }
}

async function answer(request) {
  switch (request.op) {
    case 'hello':
      return request.protocol === 1
        ? { result: 'ok', driver: 'beagleterm-window', adapters: ['rpc'], capabilities: ['clock'] }
        : { result: 'fault', message: `this driver speaks protocol 1, not ${request.protocol}` };
    case 'reset': {
      const start = scenarios[request.fixture];
      if (!start) return { result: 'fault', message: `no scenario names the fixture '${request.fixture}'` };
      newClock();
      scenario = start({ link, passTime: (ms) => mock.timers.tick(ms) });
      return { result: 'ok' };
    }
    case 'perform':
      if (!scenario) return { result: 'fault', message: 'no reset yet' };
      return scenario.perform(request.action, request.instance)
        ? { result: 'done' }
        : { result: 'unsupported', message: `no action '${request.action}'` };
    case 'observe':
      if (!scenario) return { result: 'fault', message: 'no reset yet' };
      return { result: 'ok', state: scenario.observe(request.instance) };
    case 'bye':
      return { result: 'ok' };
    default:
      return { result: 'fault', message: `unknown op '${request.op}'` };
  }
}

for await (const line of createInterface({ input: process.stdin })) {
  if (line.trim() === '') continue;
  const request = JSON.parse(line);
  let reply;
  try {
    reply = await answer(request);
    // What a step set off in a microtask belongs to that step.
    await new Promise((done) => setImmediate(done));
  } catch (error) {
    console.error(error);
    reply = { result: 'fault', message: `${request.op}: ${error}` };
  }
  process.stdout.write(`${JSON.stringify({ id: request.id, ...reply })}\n`);
  if (request.op === 'bye') break;
}
await vite.close();
process.exit(0);
