// e2e: windows: the app's own window, whose engine is WebView2
/**
 * The first press on a program's page that had taken the focus, in the real app window (model `frame-focus`; frame-focus.spec.ts is the
 * same in a browser). The app is the one built from this checkout with its own frontend (src/BeagleTerm/wwwroot), in an instance of its
 * own; Playwright drives its WebView2 over the debugging port. It starts only where nobody has a desktop (session 0): no window is shown.
 */
import { chromium, expect, test, type Browser } from '@playwright/test';
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { createServer, type AddressInfo } from 'node:net';
import { basename, join, resolve } from 'node:path';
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
const powershell = (command: string) =>
  execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', command], { encoding: 'utf8', windowsHide: true, timeout: 60_000 }).trim();
const quote = (s: string) => `'${s.replace(/'/g, "''")}'`;

// Here and not in the test: one that ran out of time would leave the app and its daemon running.
let cleanUp: (() => Promise<void>) | undefined;
test.afterEach(async () => {
  test.setTimeout(180_000);
  await cleanUp?.();
  cleanUp = undefined;
});

test('the first press on a shut page does what is under it, in the app window', async () => {
  test.setTimeout(300_000);
  test.skip(process.platform !== 'win32', 'the app window has WebView2 on Windows only');
  test.skip(powershell('(Get-Process -Id $PID).SessionId') !== '0', 'a window would open on the desktop of whoever is signed in');
  const app = join(bin, 'BeagleTerm.exe');
  expect(existsSync(join(bin, 'wwwroot', 'index.html')), 'the app was built without its frontend (scripts/build-e2e.ps1)').toBe(true);

  const temp = testTempDir('app-window');
  const sockets = shortTempDir();
  const task = `BeagleTerm-e2e-${basename(temp.path)}`;
  let browser: Browser | undefined;
  // Its own instance and directories: nothing of the machine's app or of the suite's backend is read or written.
  const env: Record<string, string> = {
    BEAGLETERM_INSTANCE: 'press', BEAGLE_PATHS_FILE: temp.file('none'), BEAGLE_RUNTIME_DIR: sockets.path,
    BEAGLE_TRANSCRIPT_DIR: 'off', BEAGLE_HISTORY_FILE: temp.file('history'), BEAGLE_UPDATE: 'off', BEAGLE_AGENT_PLUGIN: 'off'
  };
  const said = (name: string) => (existsSync(temp.file(name)) ? readFileSync(temp.file(name), 'utf8').trim() : '');
  cleanUp = async () => {
    // By the folder's random name, which nothing but this test has in its command line or its path.
    const ours = `function Ours { Get-CimInstance Win32_Process | Where-Object { $_.ProcessId -ne $PID -and
        ($_.CommandLine -like ${quote(`*${basename(temp.path)}*`)} -or $_.ExecutablePath -like ${quote(`*${basename(temp.path)}*`)}) } }`;
    try {
      // The task first, or it could still start the app afterwards; then the app: the child of the task's script, from
      // this checkout and no older than the script, since Windows gives a pid out again.
      powershell(`${ours}
        Stop-ScheduledTask -TaskName ${quote(task)} -ErrorAction Ignore
        $end = (Get-Date).AddSeconds(20)
        while ((Get-Date) -lt $end -and @(Ours | Where-Object CommandLine -like '*start.ps1*').Count) { Start-Sleep -Milliseconds 300 }
        Unregister-ScheduledTask -TaskName ${quote(task)} -Confirm:$false -ErrorAction Ignore
        $script = Get-Content -LiteralPath ${quote(temp.file('script'))} -ErrorAction Ignore
        if ($script) {
          $since = (Get-Item -LiteralPath ${quote(temp.file('script'))}).LastWriteTime.AddSeconds(-1)
          Get-CimInstance Win32_Process -Filter "ParentProcessId=$script AND Name='BeagleTerm.exe'" |
            Where-Object { $_.ExecutablePath -eq ${quote(app)} -and $_.CreationDate -ge $since } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction Ignore } }`);
    } catch (err) { console.log(`the app may still run: ${err}`); }
    const pids: string[] = [];
    const daemon = join(bin, 'BeagleTerm.SessionServer.exe');
    if (existsSync(daemon)) {
      const stopped = spawnSync(daemon, ['--stop-local', '--immediately'], { env: { ...process.env, BEAGLE_SERVER_LOG: undefined, ...env }, timeout: 30_000, encoding: 'utf8', windowsHide: true });
      pids.push(...[...(stopped.stdout ?? '').matchAll(/\(pid (\d+)/g)].map((m) => m[1]));
      if (stopped.status !== 0 || stopped.stderr) console.log(`stopping the daemon: ${stopped.error ?? `exit ${stopped.status}`} ${(stopped.stderr ?? '').slice(-1000)}`);
    }
    await Promise.race([browser?.close().catch(() => {}), new Promise((r) => setTimeout(r, 10_000))]);
    // They hold their files until they are gone, and a server that is still ending makes its folder again. The PTY host, which runs from the
    // folder, would wait a minute for another daemon.
    try {
      powershell(`${ours}
        Unregister-ScheduledTask -TaskName ${quote(task)} -Confirm:$false -ErrorAction Ignore
        Ours | Where-Object Name -eq 'BeagleTerm.PtyHost.exe' | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction Ignore }
        $end = (Get-Date).AddSeconds(30)
        while ((Get-Date) -lt $end -and (@(Get-Process -Id ${pids.join(',') || '0'} -ErrorAction Ignore | Where-Object Id -ne 0).Count + @(Ours).Count)) { Start-Sleep -Milliseconds 500 }`);
    } finally {
      try { temp.dispose(); } finally { sockets.dispose(); }
    }
  };
  for (const [name, dir] of Object.entries({ DATA: 'data', STATE: 'state', LOG: 'log', CRASH: 'crash', PLUGINS: 'plugins', DEBUG_LOG: 'debug' })) {
    env[`BEAGLE_${name}_DIR`] = temp.file(dir);
    mkdirSync(temp.file(dir), { recursive: true });
  }
  const port = await freePort();
  env.WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = `--remote-debugging-port=${port}`;
  try {
    // With the user's ordinary rights: WebView2 ignores WEBVIEW2_* in an elevated process, and the box runs its tests elevated. A task that
    // needs nobody signed in (S4U) gives them, and no window. It does not inherit the environment, so it gets what the app needs, by name.
    writeFileSync(temp.file('start.ps1'), `\ufeff${Object.entries({ ...env, PATH: process.env.PATH ?? '' }).map(([k, v]) => `$env:${k} = ${quote(v)}`).join('\n')}
Set-Content -LiteralPath ${quote(temp.file('script'))} $PID
$app = Start-Process -FilePath ${quote(app)} -WorkingDirectory ${quote(temp.path)} -PassThru -RedirectStandardOutput ${quote(temp.file('app.txt'))} -RedirectStandardError ${quote(temp.file('app-err.txt'))}
$null = $app.Handle
Set-Content -LiteralPath ${quote(temp.file('pid'))} $app.Id
$app.WaitForExit()
Set-Content -LiteralPath ${quote(temp.file('ended'))} "exit $($app.ExitCode)"
`);
    powershell(`$ErrorActionPreference = 'Stop'
      $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ${quote(`-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "${temp.file('start.ps1')}"`)}
      $principal = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType S4U -RunLevel Limited
      $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Priority 4 -ExecutionTimeLimit (New-TimeSpan -Minutes 10)
      $null = Register-ScheduledTask -TaskName ${quote(task)} -Action $action -Principal $principal -Settings $settings
      Start-ScheduledTask -TaskName ${quote(task)}`);
    await expect.poll(async () => said('ended') || fetch(`http://127.0.0.1:${port}/json/version`).then((r) => (r.ok ? 'up' : `status ${r.status}`), () => 'no answer'),
      { message: 'the app window did not start', timeout: 90_000 }).toMatch(/^up$|^exit/);
    expect(said('ended'), 'the app ended instead of opening its window').toBe('');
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
    console.log(`started as ${said('pid') || 'nothing'}, ${said('ended') || 'not ended'}\n${said('app.txt').slice(-2000)}\n${said('app-err.txt').slice(-2000)}`);
    try {
      for (const log of readdirSync(temp.file('debug'), { recursive: true, encoding: 'utf8' }).filter((name) => name.endsWith('.log')))
        console.log(`${log}:\n${readFileSync(temp.file('debug', log), 'utf8').split('\n').filter((line) => !line.includes('[DispatchNotification]')).slice(-60).map((line) => line.slice(0, 240)).join('\n')}`);
    } catch (unread) { console.log(`its logs could not be read: ${unread}`); }
    throw err;
  }
});
