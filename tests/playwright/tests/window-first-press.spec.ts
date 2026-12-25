// e2e: windows: the app's own window, whose engine is WebView2
/**
 * The first press on a program's page that had taken the focus, in the real app window (model `frame-focus`; frame-focus.spec.ts is the
 * same in a browser). The app is the one built from this checkout with its own frontend (src/BeagleTerm/wwwroot), in an instance of its
 * own; Playwright drives its WebView2 over the debugging port. It starts only where nobody has a desktop (session 0): no window is shown.
 */
import { chromium, expect, test, type Browser } from '@playwright/test';
import { execFileSync, spawn, spawnSync, type ChildProcess } from 'node:child_process';
import { closeSync, existsSync, mkdirSync, openSync, readdirSync, readFileSync } from 'node:fs';
import { createServer, type AddressInfo } from 'node:net';
import { join, resolve } from 'node:path';
import { textarea } from '../fixtures';
import { firstPressLands, pressPoster } from '../fixtures/press-page';
import { shortTempDir, testTempDir } from '../fixtures/temp';

const bin = resolve(__dirname, '../../../src/BeagleTerm/bin/Debug/net10.0');

const freePort = () => new Promise<number>((done) => {
  const server = createServer().listen(0, '127.0.0.1', () => {
    const { port } = server.address() as AddressInfo;
    server.close(() => done(port));
  });
});
const session = () => execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', '(Get-Process -Id $PID).SessionId'], { encoding: 'utf8', windowsHide: true }).trim();

// Here and not in the test: one that ran out of time would leave the app and its daemon running.
let cleanUp: (() => Promise<void>) | undefined;
test.afterEach(async () => {
  test.setTimeout(120_000);
  await cleanUp?.();
  cleanUp = undefined;
});

test('the first press on a shut page does what is under it, in the app window', async () => {
  test.setTimeout(300_000);
  test.skip(process.platform !== 'win32', 'the app window has WebView2 on Windows only');
  test.skip(session() !== '0', 'a window would open on the desktop of whoever is signed in');
  const app = join(bin, 'BeagleTerm.exe');
  expect(existsSync(join(bin, 'wwwroot', 'index.html')), 'the app was built without its frontend (scripts/build-e2e.ps1)').toBe(true);

  const temp = testTempDir('app-window');
  const sockets = shortTempDir();
  const sub = (name: string) => { const dir = temp.file(name); mkdirSync(dir, { recursive: true }); return dir; };
  const port = await freePort();
  // Its own instance and directories: nothing of the machine's app or of the suite's backend is read or written.
  const env: NodeJS.ProcessEnv = {
    ...process.env, BEAGLE_SERVER_LOG: undefined, BEAGLETERM_INSTANCE: 'press', BEAGLE_PATHS_FILE: temp.file('none'),
    BEAGLE_RUNTIME_DIR: sockets.path, BEAGLE_DATA_DIR: sub('data'), BEAGLE_STATE_DIR: sub('state'), BEAGLE_LOG_DIR: sub('log'),
    BEAGLE_CRASH_DIR: sub('crash'), BEAGLE_PLUGINS_DIR: sub('plugins'), BEAGLE_DEBUG_LOG_DIR: sub('debug'),
    BEAGLE_TRANSCRIPT_DIR: 'off', BEAGLE_HISTORY_FILE: temp.file('history'), BEAGLE_UPDATE: 'off', BEAGLE_AGENT_PLUGIN: 'off',
    WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: `--remote-debugging-port=${port}`
  };
  const out = openSync(temp.file('app.txt'), 'w');
  let child: ChildProcess | undefined;
  let ended: string | undefined;
  let browser: Browser | undefined;
  cleanUp = async () => {
    child?.kill();
    const daemon = join(bin, 'BeagleTerm.SessionServer.exe');
    if (existsSync(daemon)) spawnSync(daemon, ['--stop-local'], { env, timeout: 30_000, stdio: 'ignore', windowsHide: true });
    await Promise.race([browser?.close().catch(() => {}), new Promise((r) => setTimeout(r, 10_000))]);
    closeSync(out);
    try { temp.dispose(); } finally { sockets.dispose(); }
  };
  try {
    child = spawn(app, [], { cwd: temp.path, env, stdio: ['ignore', out, out], windowsHide: true });
    child.on('error', (err) => { ended = err.message; });
    child.on('exit', (code, signal) => { ended ??= `exit ${code ?? signal}`; });
    await expect.poll(async () => ended ?? fetch(`http://127.0.0.1:${port}/json/version`).then((r) => (r.ok ? 'up' : `status ${r.status}`), () => 'no answer'),
      { message: 'the app window did not start', timeout: 90_000 }).toMatch(/^up$|^exit|^spawn/);
    expect(ended, 'the app ended instead of opening its window').toBeUndefined();
    browser = await chromium.connectOverCDP(`http://127.0.0.1:${port}`);
    console.log(`app window: ${browser.version()}`);
    await expect.poll(() => browser!.contexts()[0]?.pages().length ?? 0).toBeGreaterThan(0);
    const page = browser.contexts()[0].pages()[0];
    // A first start shows the tour, and then asks what to connect to: the first target is this computer.
    await expect(async () => {
      const skip = page.getByRole('button', { name: 'Skip', exact: true });
      if (await skip.isVisible()) await skip.click({ timeout: 2000 });
      else if (await page.locator('.autocomplete-item:not(.unavailable)').first().isVisible() && !(await textarea(page).isVisible()))
        await page.locator('.autocomplete-item:not(.unavailable)').first().click({ timeout: 2000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 1000 });
    }).toPass({ timeout: 90_000 });
    await firstPressLands(page, pressPoster(temp), 'app-window');
  } catch (err) {
    console.log(readFileSync(temp.file('app.txt'), 'utf8').slice(-2000));
    for (const log of readdirSync(temp.file('debug'), { recursive: true, encoding: 'utf8' }).filter((name) => name.endsWith('.log')))
      console.log(`${log}:\n${readFileSync(temp.file('debug', log), 'utf8').split('\n').slice(-40).map((line) => line.slice(0, 240)).join('\n')}`);
    throw err;
  }
});
