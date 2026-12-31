import { spawn } from 'node:child_process';
import { createWriteStream, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { homedir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from '@playwright/test';
import { startAgents } from './agents.mjs';
import { watchAttaches } from './chats.mjs';
import { stackEnv } from '../fixtures/stack-env.mjs';
import { waitUntil } from './statewalk-io.mjs';

const playwrightDir = fileURLToPath(new URL('..', import.meta.url));
const repo = join(playwrightDir, '..', '..');
const frontend = join(repo, 'src', 'BeagleTerm.Frontend');

const freePort = () => new Promise((resolve, reject) => {
  const probe = createServer();
  probe.on('error', reject);
  probe.listen(0, '127.0.0.1', () => {
    const { port } = /** @type {import('node:net').AddressInfo} */ (probe.address());
    probe.close(() => resolve(port));
  });
});

/**
 * One whole app of this driver's own, for all its scenarios: backend, session server, Vite, a browser with one page, and
 * the agents it leads. An instance, ports and folders nobody else has, so several drivers run side by side
 * and none meets a developer's app. Everything goes when the driver ends.
 *
 * @param {string} work the run's folder, where build.mjs put the backend
 */
export async function startStack(work) {
  const root = mkdtempSync(join(resolve(work), 'stack-'));
  const frontendPort = await freePort();
  // `e2e-w<number>` is a test instance (BeagleTermPaths.IsTestInstance): on any other name closing all sessions leaves work running.
  const instance = `e2e-w${process.pid}`;
  const agents = await startAgents(root);

  // The driver's own environment first: stack-env starts from it, and session-daemons.mjs reads the instance and port there.
  const folders = { BEAGLE_DATA_DIR: 'data', BEAGLE_STATE_DIR: 'state', BEAGLE_LOG_DIR: 'logs', BEAGLE_CRASH_DIR: 'crash',
    BEAGLE_TRANSCRIPT_DIR: 'transcripts', BEAGLE_PLUGINS_DIR: 'plugins', BEAGLE_SCREENS_DIR: 'screens', BEAGLE_DEBUG_LOG_DIR: 'logs',
    BEAGLE_E2E_TEMP_ROOT: 'files', CLAUDE_CONFIG_DIR: 'claude' };
  for (const [name, dir] of Object.entries(folders)) {
    mkdirSync(join(root, dir), { recursive: true });
    process.env[name] = join(root, dir);
  }
  // As somebody who has used Claude here left it, or the daemon asks to trust the folder first (ClaudeAccountSetup).
  writeFileSync(join(root, 'claude', '.claude.json'),
    JSON.stringify({ hasCompletedOnboarding: true, projects: { [homedir()]: { hasTrustDialogAccepted: true } } }));
  Object.assign(process.env, {
    BEAGLE_HISTORY_FILE: join(root, 'history.txt'),
    BEAGLE_PATHS_FILE: join(root, 'paths.conf.absent'),
    BEAGLE_E2E_INSTANCE: instance,
    BEAGLE_E2E_UID: 'statewalk',
    BACKEND_PORT: '0', // the backend chooses one itself, and says which (below)
    BEAGLE_FRONTEND_PORT: String(frontendPort),
    BEAGLE_DEV_TOKEN_FILE: join(root, 'token', 'devserver.token'),
    BEAGLE_VITE_CACHE_DIR: join(root, 'vite'),
    BEAGLE_CLAUDE_PATH: agents.program('claude'),
    BEAGLE_ACP_COMMAND: agents.program('acp'),
    BEAGLE_PLAYWRIGHT_BUILD_ROOT: join(resolve(work), 'build'),
    BEAGLE_E2E_BACKEND_BUILT: 'true',
  });
  const env = stackEnv(playwrightDir);
  const stack = { instance, uid: 'statewalk', backendPort: 0, frontendPort, devTokenFile: process.env.BEAGLE_DEV_TOKEN_FILE ?? '',
    agentRefusalsLog: join(root, 'agent-refusals.log') };

  /** @type {import('node:child_process').ChildProcess[]} */
  const children = [];
  /** @param {string} name @param {string[]} command @param {object} environment @param {string} cwd */
  const start = (name, [program, ...args], environment, cwd) => {
    const child = spawn(program, args, { cwd, env: /** @type {any} */ (environment), stdio: ['ignore', 'pipe', 'pipe'] });
    const log = createWriteStream(join(root, `${name}.log`));
    child.stdout?.pipe(log);
    child.stderr?.pipe(log);
    children.push(child);
    return child;
  };
  /**
   * What `read` gives once it gives something. A child that ends first is an error, with its log.
   * @template T @param {string} name @param {string} what @param {import('node:child_process').ChildProcess} child @param {() => T | Promise<T>} read
   */
  const from = async (name, what, child, read) => {
    let ended = false;
    try {
      const value = await waitUntil(`${name} to ${what}`, () => (ended = child.exitCode !== null) || read(), Boolean, 120_000);
      if (ended) throw new Error(`${name} ended with ${child.exitCode}`);
      return value;
    } catch (e) {
      throw new Error(`${/** @type {Error} */ (e).message}\n${tail(join(root, `${name}.log`))}\n${crashes(join(root, 'crash'))}`);
    }
  };
  // The backend writes its token once it listens. Asked in the moment before that, .NET's HttpListener ends the backend (it accepts
  // a connection before it can hold one: HttpEndPointListener's constructor, .NET 10).
  /** @param {string} name @param {string} url @param {import('node:child_process').ChildProcess} child */
  const answers = (name, url, child) => from(name, 'answer', child,
    async () => (name !== 'backend' || existsSync(stack.devTokenFile)) && fetch(url).then((r) => r.ok, () => false));

  /** @type {import('@playwright/test').Browser | undefined} */
  let browser;
  const stop = async () => {
    await browser?.close().catch(() => {});
    agents.stop();
    for (const child of children.reverse()) await end(child);
    // The PTY host outlives its daemon on purpose (live-upgrade.md §10.7), so nobody else ends this instance's. Read after the
    // environment is set: the module takes its instance from there.
    const { e2ePtyHosts } = await import('../fixtures/session-daemons.mjs');
    for (const pid of e2ePtyHosts()) try { process.kill(pid, 'SIGTERM'); } catch { /* it had just ended */ }
    rmSync(root, { recursive: true, force: true });
  };
  try {
    const backend = start('backend', [process.execPath, 'fixtures/start-backend.mjs'], env.backendEnvironment(stack), playwrightDir);
    const backendLog = join(root, 'backend.log');
    stack.backendPort = Number(await from('backend', 'say its port', backend, () => existsSync(backendLog)
      && /listening on ws:\/\/localhost:(\d+)\s/.exec(readFileSync(backendLog, 'utf8'))?.[1]));
    process.env.BACKEND_PORT = String(stack.backendPort); // session-daemons.mjs and dev-token.ts ask it there
    const vite = start('vite', [process.execPath, 'node_modules/vite/bin/vite.js', '--host', '127.0.0.1', '--port', String(frontendPort), '--strictPort'],
      env.frontendEnvironment(stack), frontend);
    [browser] = await Promise.all([chromium.launch(), answers('backend', `http://127.0.0.1:${stack.backendPort}/health`, backend),
      answers('vite', `http://127.0.0.1:${frontendPort}/`, vite)]);
    const context = await browser.newContext({ baseURL: `http://127.0.0.1:${frontendPort}` });
    const page = await context.newPage();
    const { installBackendSocketSeam } = await import('../fixtures/layout-signals.ts');
    await installBackendSocketSeam(page);
    watchAttaches(page);
    if (process.env.BEAGLE_STATEWALK_FRAMES) logFrames(page);
    page.on('pageerror', (e) => console.error(`[page] ${e.message}`));
    page.setDefaultTimeout(10_000);
    /** A second window of the same user on the same app: a page of its own, until the scenario ends. @type {import('@playwright/test').Page | undefined} */
    let second;
    const elsewhere = async () => {
      if (second) return second;
      const { waitForLayoutPersisted } = await import('../fixtures/layout-signals.ts');
      await waitForLayoutPersisted(page);
      second = await context.newPage();
      watchAttaches(second);
      second.setDefaultTimeout(10_000);
      await second.goto('/');
      return second;
    };
    const closeElsewhere = async () => {
      await second?.close();
      second = undefined;
    };
    return { page, agents, root, stop, elsewhere, closeElsewhere };
  } catch (e) {
    await stop();
    throw e;
  }
}

/** What page and backend say to each other about chats, for a scenario that fails and doesn't say why. @param {import('@playwright/test').Page} page */
function logFrames(page) {
  page.on('websocket', (socket) => {
    const log = (/** @type {string} */ way) => (/** @type {{ payload: string | Buffer }} */ { payload }) => {
      const text = String(payload);
      if (/"type":"(acp|process|sm|connection|desktop):/.test(text)) console.error(`FRAME ${Math.round(performance.now())} ${way} ${text.slice(0, 400)}`);
    };
    socket.on('framesent', log('>'));
    socket.on('framereceived', log('<'));
    socket.on('close', () => console.error('FRAME closed'));
  });
}

/** @param {import('node:child_process').ChildProcess} child */
async function end(child) {
  if (child.exitCode !== null || child.signalCode !== null) return;
  const gone = new Promise((resolve) => child.once('exit', resolve));
  child.kill('SIGTERM');
  // Its own end stops the session daemon too (start-backend.mjs), which takes a moment.
  const late = setTimeout(() => child.kill('SIGKILL'), 20_000);
  await gone;
  clearTimeout(late);
}

/** The app's own crash reports, which go with the stack's folder. @param {string} dir */
const crashes = (dir) => readdirSync(dir, { recursive: true, withFileTypes: true }).filter((f) => f.isFile())
  .map((f) => readFileSync(join(f.parentPath, f.name), 'utf8').slice(0, 6_000)).join('\n');

/** @param {string} file */
export const tail = (file) => (existsSync(file) ? readFileSync(file, 'utf8').split('\n').slice(-30).join('\n') : '');
