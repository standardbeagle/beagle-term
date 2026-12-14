/**
 * MEASUREMENT, not a regression test: what happens to each kind of local work when a process of the
 * local stack goes away (docs/design/windows-local-persistence.md, the recovery matrix). It never
 * asserts on the outcome; it prints one `MATRIX {json}` line per event. Opt-in, run alone:
 *
 *   BEAGLE_E2E_RECOVERY=daemon-kill,ptyhost-kill,... tman e2e1 tests/windows-recovery-matrix.spec.ts
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync, spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { closeSync, existsSync, mkdirSync, mkdtempSync, openSync, readFileSync, readdirSync, statSync, writeFileSync, writeSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import {
  acpChat, acpChatInput, acpChatMessages, addDesktop, backendHealthy, chatMessages, claudeChat, closeAllSessions, cmContent,
  e2eSessionDaemons, resetAppState, tabs, textarea, unfoldActiveDesktop,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';

const EVENTS = (process.env.BEAGLE_E2E_RECOVERY ?? '').split(/[,+.]/).map((s) => s.trim()).filter(Boolean);
const repo = resolve(__dirname, '../../..');
const active = '.desktop-content:not(.hidden) ';
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
const b64 = (s: string) => Buffer.from(s, 'utf16le').toString('base64');
const q = (s: string) => `'${s.replace(/'/g, "''")}'`;

function pwsh(script: string, timeout = 30_000): string {
  try {
    return execFileSync('pwsh', ['-NoLogo', '-NoProfile', '-EncodedCommand', b64(script)], { encoding: 'utf8', timeout, windowsHide: true }).trim();
  } catch (e) { return `ERR ${(e as Error).message.slice(0, 300)}`; }
}

const SUSPEND = `Add-Type -Namespace N -Name P -MemberDefinition '[DllImport("ntdll.dll")] public static extern int NtSuspendProcess(IntPtr h); [DllImport("ntdll.dll")] public static extern int NtResumeProcess(IntPtr h);';`;
const suspend = (pids: number[]) => pwsh(`${SUSPEND} foreach ($p in ${pids.join(',')}) { [void][N.P]::NtSuspendProcess((Get-Process -Id $p).Handle) }`);
const resume = (pids: number[]) => pwsh(`${SUSPEND} foreach ($p in ${pids.join(',')}) { [void][N.P]::NtResumeProcess((Get-Process -Id $p).Handle) }`);

interface Proc { pid: number; ppid: number; name: string; cmd: string; mb: number }
function procs(): Proc[] {
  const out = pwsh(`Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name,CommandLine,WorkingSetSize | ConvertTo-Json -Compress`);
  try {
    return (JSON.parse(out) as Array<Record<string, unknown>>).map((p) => ({
      pid: Number(p.ProcessId), ppid: Number(p.ParentProcessId), name: String(p.Name ?? ''), cmd: String(p.CommandLine ?? ''), mb: Math.round(Number(p.WorkingSetSize) / 1048576),
    }));
  } catch { return []; }
}
const dataDir = () => join(process.env.BEAGLE_DATA_DIR ?? join(process.env.USERPROFILE ?? '', '.config', 'beagleterm'), 'instances', 'e2e');
/** This instance's PTY hosts and runspace hosts: named by the data directory on their command lines. */
const hosts = (all: Proc[]) => all.filter((p) => /BeagleTerm\.PtyHost/i.test(p.cmd + p.name) && p.cmd.toLowerCase().includes(dataDir().toLowerCase()));
const psHosts = (all: Proc[]) => all.filter((p) => /--ps-host/.test(p.cmd) && p.cmd.toLowerCase().includes(dataDir().toLowerCase()));
const daemonPid = () => e2eSessionDaemons()[0]?.pid ?? 0;
const alive = (pid: number) => { try { process.kill(pid, 0); return true; } catch { return false; } };

async function terminalText(page: Page): Promise<string> {
  return page.evaluate(() => {
    type Term = { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } };
    const out: string[] = [];
    for (const el of Array.from(document.querySelectorAll('.xterm'))) {
      const t = (el as HTMLElement & { __beagleXterm?: Term }).__beagleXterm;
      if (!t) continue;
      for (let i = 0; i < t.buffer.active.length; i++) out.push(t.buffer.active.getLine(i)?.translateToString(true) ?? '');
      out.push('----');
    }
    return out.join('\n');
  }).catch(() => '');
}
/** What the window says: toasts, banners, markers and notices, whatever desktop they are on. */
async function said(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const sel = '[role="alert"],[role="status"],[class*="toast"],[class*="banner"],[data-testid="pane-interruption"],[data-testid="recovered-transcript"],[class*="interruption"]';
    const set = new Set<string>();
    for (const el of Array.from(document.querySelectorAll(sel))) {
      const t = (el.textContent ?? '').replace(/\s+/g, ' ').trim();
      if (t) set.add(t.slice(0, 220));
    }
    return [...set];
  }).catch(() => ['<page gone>']);
}
const maxOf = (text: string, re: RegExp) => { let m = -1; for (const x of text.matchAll(re)) m = Math.max(m, Number(x[1])); return m; };

interface Work { token: string; dir: string; setup: Record<string, string>; pids: Record<string, number> }

const pidFile = (w: Work, n: string) => { try { return Number(readFileSync(join(w.dir, `${n}.pid`), 'utf8').trim()) || 0; } catch { return 0; } };
const lastTick = (w: Work, n: string) => { try { return maxOf(readFileSync(join(w.dir, `${n}.log`), 'utf8'), /(\d+)/g); } catch { return -1; } };

async function setup(page: Page): Promise<Work> {
  const w: Work = { token: randomUUID().slice(0, 8), dir: mkdtempSync(join(tmpdir(), 'bt-matrix-')), setup: {}, pids: {} };
  const step = async (name: string, f: () => Promise<void>) => {
    try { await f(); w.setup[name] = 'ok'; console.log(`setup ${name} ok`); } catch (e) { w.setup[name] = (e as Error).message.split('\n')[0].slice(0, 200); console.log(`setup ${name}: ${w.setup[name]}`); }
  };
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
  await resetAppState(page);
  const run = async (line: string) => { await textarea(page).fill(line); await textarea(page).press('Enter'); };
  const dir = q(w.dir);
  await step('psvar', async () => {
    await run(`$global:rm = 'pv-${w.token}'; Import-Module Microsoft.PowerShell.Archive; Write-Output "set-$global:rm"`);
    await expect(page.locator(`${active}.execution-block`).last()).toContainText(`set-pv-${w.token}`, { timeout: 20_000 });
  });
  // A desktop with the three kinds of terminal as tiles.
  const tile = async (name: string, script: string) => step(name, async () => {
    await page.locator('.children[data-active] [data-testid="process-row"]').first().click({ timeout: 2_000 }).catch(() => {});
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 20_000 });
    await run(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${b64(script)}`);
    await expect.poll(() => pidFile(w, name), { timeout: 45_000 }).toBeGreaterThan(0);
    w.pids[name] = pidFile(w, name);
  });
  await tile('shell', `$PID | Set-Content (Join-Path ${dir} 'shell.pid'); $x = 'idle-${w.token}'; Write-Output 'shell-ready-${w.token}'`);
  await tile('build', `$PID | Set-Content (Join-Path ${dir} 'build.pid'); $i = 0; while ($true) { "tick-${w.token}-$i"; $i | Add-Content (Join-Path ${dir} 'build.log'); $i++; Start-Sleep -Milliseconds 500 }`);
  await tile('tui', `$PID | Set-Content (Join-Path ${dir} 'tui.pid'); [Console]::Write([char]27 + '[?1049h' + [char]27 + '[2J' + [char]27 + '[5;5Htui-menu-${w.token}'); [void][Console]::ReadKey($true)`);
  await step('psrun', async () => {
    await addDesktop(page);
    await run(`foreach ($n in 0..1200) { "psrun-${w.token}-$n"; $n | Add-Content (Join-Path ${dir} 'psrun.log'); Start-Sleep -Milliseconds 500 }`);
    await expect.poll(() => lastTick(w, 'psrun'), { timeout: 20_000 }).toBeGreaterThan(1);
  });
  await step('claude', async () => {
    await addDesktop(page);
    await run(`/claude cl-${w.token}`);
    await expect(claudeChat(page)).toBeVisible({ timeout: 20_000 });
    await expect(chatMessages(page)).toContainText(`Echo: cl-${w.token}`, { timeout: 30_000 });
  });
  await step('acp', async () => {
    await addDesktop(page);
    await run('/acp');
    await expect(acpChat(page)).toBeVisible({ timeout: 20_000 });
    await expect(acpChatInput(page)).toBeEnabled({ timeout: 30_000 });
    await acpChatInput(page).fill(`ac-${w.token}`);
    await acpChatInput(page).press('Enter');
    await expect(acpChatMessages(page)).toContainText(`Echo: ac-${w.token}`, { timeout: 30_000 });
  });
  await step('draft', async () => {
    await addDesktop(page);
    const file = join(w.dir, 'draft.txt');
    writeFileSync(file, 'saved\n');
    await run(`/edit ${file}`);
    await expect(cmContent(page).last()).toContainText('saved', { timeout: 20_000 });
    await cmContent(page).last().click();
    await page.keyboard.type(`dr-${w.token}`);
    await waitForLayoutPersisted(page, (ds) => ds.some((d) => (d.attachments ?? []).some((a) => a.kind === 'editor' && typeof a.payload?.draft === 'string')));
  });
  return w;
}

/** The state of each kind of work, as the OS and the window have it. */
async function observe(page: Page, w: Work) {
  const text = await terminalText(page);
  const all = procs();
  const body = await page.evaluate(() => document.body.innerText).catch(() => '');
  return {
    daemon: daemonPid(), hosts: hosts(all).map((p) => p.pid), psHosts: psHosts(all).length, psHostMb: psHosts(all).map((p) => p.mb), daemonMb: all.find((p) => p.pid === daemonPid())?.mb, hostMb: hosts(all).map((p) => p.mb),
    alive: Object.fromEntries(Object.entries(w.pids).map(([k, p]) => [k, alive(p)])),
    buildWindowTick: maxOf(text, new RegExp(`tick-${w.token}-(\\d+)`, 'g')), buildFileTick: lastTick(w, 'build'),
    tuiShown: text.includes(`tui-menu-${w.token}`), shellShown: text.includes(`shell-ready-${w.token}`),
    psrunFileTick: lastTick(w, 'psrun'),
    claudeMocks: all.filter((p) => /mock-claude\.js/.test(p.cmd) && /^node/i.test(p.name)).length,
    acpMocks: all.filter((p) => /mock-acp\.js/.test(p.cmd) && /^node/i.test(p.name)).length,
    desktops: await tabs(page).count().catch(() => -1), said: await said(page), bodyLost: (body.match(/lost[^\n]{0,60}/gi) ?? []).slice(0, 6),
  };
}

/** Records what the window says as it changes, with the time since the event. */
async function timeline(page: Page, t0: number, forMs: number, stop?: () => Promise<boolean>) {
  const seen = new Map<string, number>();
  const until = Date.now() + forMs;
  while (Date.now() < until) {
    for (const s of await said(page)) if (!seen.has(s)) seen.set(s, Date.now() - t0);
    if (stop && (await stop())) break;
    await sleep(400);
  }
  return [...seen].map(([s, ms]) => `${(ms / 1000).toFixed(1)}s ${s}`);
}

/** Each desktop after the event: what works again, walking the tabs as a user would. */
async function walk(page: Page, w: Work) {
  const out: Record<string, unknown> = {};
  const n = await tabs(page).count().catch(() => 0);
  for (let i = 0; i < n; i++) {
    await tabs(page).nth(i).click({ timeout: 5_000 }).catch(() => {});
    await sleep(700);
    const d = await page.evaluate(() => {
      const el = document.querySelector('.desktop-content:not(.hidden)') as HTMLElement | null;
      const ta = el?.querySelector('textarea') as HTMLTextAreaElement | null;
      return { text: (el?.innerText ?? '').replace(/\s+/g, ' ').slice(0, 700), placeholder: ta?.placeholder ?? null, disabled: ta?.disabled ?? null };
    }).catch(() => null);
    out[`desktop${i + 1}`] = d;
  }
  // The PowerShell tab's variable.
  await tabs(page).first().click({ timeout: 5_000 }).catch(() => {});
  await unfoldActiveDesktop(page).catch(() => {});
  out.rows = await page.locator('.children[data-active] [data-testid="process-row"]').allInnerTexts().catch(() => []);
  await page.locator('.children[data-active] [data-testid="process-row"]').first().click({ timeout: 5_000 }).catch(() => {});
  await sleep(1_000);
  try {
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
    await textarea(page).fill(`Write-Output "var=[$global:rm] mod=[$((Get-Module Microsoft.PowerShell.Archive).Name)]"`);
    await textarea(page).press('Enter');
    await sleep(3_000);
    const last = await page.locator(`${active}.execution-block`).last().innerText();
    out.psvar = /var=\[([^\]$]*)\] mod=\[([^\]$]*)\]/.exec(last.split('\n').slice(1).join('\n'))?.[0] ?? last.slice(0, 200);
  } catch (e) { out.psvar = `no prompt: ${(e as Error).message.split('\n')[0].slice(0, 120)}`; }
  return out;
}

/**
 * THIS checkout's backend process(es), by command line. Never by the port's owner: the listener is http.sys, so that
 * answers pid 4, the System process.
 */
function backendPids(): number[] {
  const port = process.env.BACKEND_PORT || '5280';
  return procs().filter((p) => /^BeagleTerm(\.exe)?$/i.test(p.name) && p.cmd.includes('--dev-server') && p.cmd.includes(`--port ${port}`)
    && p.cmd.toLowerCase().includes(repo.toLowerCase())).map((p) => p.pid);
}
async function startBackend(extra: Record<string, string> = {}): Promise<number> {
  const t = Date.now();
  const child = spawn('pwsh', ['-NoProfile', '-File', join(repo, 'scripts', 'start-backend-e2e.ps1'), '-NoBuild'], {
    cwd: repo, detached: true, stdio: 'ignore', windowsHide: true, env: { ...process.env, ...extra },
  });
  child.unref();
  while (Date.now() - t < 90_000 && !(await backendHealthy())) await sleep(300);
  return Date.now() - t;
}
const kill = (pids: number[]) => { for (const p of pids.filter((x) => x > 100)) { try { process.kill(p, 'SIGKILL'); } catch { /* gone */ } } };
async function untilNewDaemon(old: number, ms = 60_000): Promise<number | null> {
  const t = Date.now();
  while (Date.now() - t < ms) { const d = daemonPid(); if (d && d !== old && alive(d)) return Date.now() - t; await sleep(100); }
  return null;
}

type Ctx = { page: Page; w: Work; t0: number; r: Record<string, unknown>; reopen: () => Promise<Page> };
const EVENT: Record<string, (c: Ctx) => Promise<Page | void>> = {
  'window-close': async ({ page, reopen }) => { await page.close(); await sleep(5_000); return reopen(); },
  'backend-kill': async ({ w, r, reopen }) => {
    const p = backendPids(); r.killed = p; kill(p); await sleep(5_000);
    r.whileDown = { daemonAlive: alive(daemonPid()), alive: Object.fromEntries(Object.entries(w.pids).map(([k, x]) => [k, alive(x)])), buildTick: lastTick(w, 'build') };
    r.backendUpMs = await startBackend(); return reopen();
  },
  'daemon-kill': async ({ r }) => { const d = daemonPid(); kill([d]); r.newDaemonMs = await untilNewDaemon(d); },
  'daemon-hang': async ({ page, w, r, t0 }) => {
    const d = daemonPid(); suspend([d]); r.hungFor = 75;
    r.whileHung = await timeline(page, t0, 75_000);
    r.hungState = { daemonSame: daemonPid() === d, build: lastTick(w, 'build') };
    resume([d]);
  },
  'ptyhost-kill': async ({ r }) => { const h = hosts(procs()).map((p) => p.pid); r.killed = h; kill(h); },
  'crash-loop': async ({ r }) => {
    const times: Array<number | null> = [];
    for (let i = 0; i < 6; i++) { const d = daemonPid(); kill([d]); const ms = await untilNewDaemon(d, 45_000); times.push(ms); if (ms === null) break; await sleep(1_500); }
    r.respawns = times;
  },
  // Sign-out / reboot as a process sees it: everything of the user's ends with no notice. SIMULATED.
  'sign-out': async ({ w, r, reopen }) => {
    const all = procs(); const b = backendPids(); r.backend = b; const d = daemonPid();
    kill([...b, ...hosts(all).map((p) => p.pid), ...psHosts(all).map((p) => p.pid), d, ...Object.values(w.pids)]);
    await sleep(3_000); r.backendUpMs = await startBackend(); return reopen();
  },
  // Sleep / resume as a process sees it: nothing of the stack runs for a while. SIMULATED (90 s).
  'sleep': async ({ w, r }) => {
    const all = procs(); const list = [...backendPids(), daemonPid(), ...hosts(all).map((p) => p.pid), ...Object.values(w.pids)];
    suspend(list); await sleep(90_000); resume(list); r.suspended = list.length;
  },
  'db-locked': async ({ r }) => {
    const d = daemonPid(); const files = readdirSync(dataDir()).filter((f) => /\.db$/.test(f)); r.files = files;
    const script = `$h = @(); foreach ($f in ${files.map((f) => q(join(dataDir(), f))).join(',')}) { foreach ($n in 1..200) { try { $h += [IO.File]::Open($f, 'Open', 'ReadWrite', 'None'); break } catch { Start-Sleep -Milliseconds 50 } } }; "held=$($h.Count)" | Set-Content ${q(join(tmpdir(), 'bt-held.txt'))}; Start-Sleep 45`;
    kill([d]);
    const holder = spawn('pwsh', ['-NoProfile', '-EncodedCommand', b64(script)], { stdio: 'ignore', windowsHide: true });
    r.newDaemonMs = await untilNewDaemon(d, 40_000);
    await sleep(40_000); r.held = existsSync(join(tmpdir(), 'bt-held.txt')) ? readFileSync(join(tmpdir(), 'bt-held.txt'), 'utf8').trim() : '?';
    holder.kill();
  },
  'db-corrupt': async ({ page, r, t0 }) => {
    const d = daemonPid(); const f = join(dataDir(), 'desktops.db'); r.file = existsSync(f) ? statSync(f).size : 'missing';
    kill([d]);
    for (let i = 0; i < 40; i++) {
      try { const fd = openSync(f, 'r+'); writeSync(fd, Buffer.alloc(8192, 0x5a), 0, 8192, 0); closeSync(fd); r.corruptedMs = Date.now() - t0; break; }
      catch { await sleep(50); }
    }
    r.newDaemonMs = await untilNewDaemon(d, 40_000);
    r.said = await timeline(page, t0, 20_000);
  },
  'data-unwritable': async ({ r }) => {
    // A full disk or a folder the policy made read-only, as a writer sees it: every create and write refused. SIMULATED.
    const me = pwsh('[Security.Principal.WindowsIdentity]::GetCurrent().Name'); const d = daemonPid();
    r.acl = pwsh(`icacls ${q(dataDir())} /deny ${q(`${me}:(OI)(CI)(W)`)} | Select-Object -Last 1`);
    try { kill([d]); r.newDaemonMs = await untilNewDaemon(d, 45_000); await sleep(10_000); } finally { r.aclBack = pwsh(`icacls ${q(dataDir())} /remove:d ${q(me)} | Select-Object -Last 1`); }
  },
  'upgrade': async ({ r }) => {
    const dll = resolve(repo, 'src/BeagleTerm.SessionServer/bin/Debug/net10.0/BeagleTerm.SessionServer.dll'); const d = daemonPid(); const t = Date.now();
    r.upgrade = pwsh(`$env:BEAGLETERM_INSTANCE='e2e'; $env:UID='beagle-e2e'; dotnet ${q(dll)} --upgrade-daemon --local 2>&1 | Select-Object -Last 3`, 120_000);
    r.upgradeMs = Date.now() - t; r.newPid = daemonPid() !== d;
  },
  'stop': async ({ r }) => {
    const dll = resolve(repo, 'src/BeagleTerm.SessionServer/bin/Debug/net10.0/BeagleTerm.SessionServer.dll'); const d = daemonPid();
    r.stop = pwsh(`$env:BEAGLETERM_INSTANCE='e2e'; $env:UID='beagle-e2e'; dotnet ${q(dll)} --stop-local --grace 5 2>&1 | Select-Object -Last 3`, 90_000);
    r.newDaemonMs = await untilNewDaemon(d);
  },
  // Replaces the daemon with one that keeps PowerShell sessions in runspace hosts; the backend attaches to it.
  'pshost-on': async ({ r }) => {
    const dll = resolve(repo, 'src/BeagleTerm.SessionServer/bin/Debug/net10.0/BeagleTerm.SessionServer.dll');
    const start = () => { const c = spawn('dotnet', ['exec', dll, '--local'], { detached: true, stdio: 'ignore', windowsHide: true, env: {
      ...process.env, BEAGLETERM_INSTANCE: 'e2e', UID: 'beagle-e2e', PSHOME: resolve(dll, '..'), BEAGLE_PS_HOST: 'on', BEAGLE_E2E_MINIMAL_SHELLS: '1',
      BEAGLE_CLAUDE_PATH: `node ${join(repo, 'tests/playwright/fixtures/mock-claude.js')}`,
      BEAGLE_ACP_COMMAND: `node ${join(repo, 'tests/BeagleTerm.Tests/Fixtures/mock-acp.js')}` } }); c.unref(); return c.pid; };
    for (let i = 0; i < 4; i++) {
      const d = daemonPid(); kill([d]); const mine = start();
      await untilNewDaemon(d, 20_000); r.ours = mine; r.serving = daemonPid();
      if (daemonPid() === mine) break;
    }
    await sleep(8_000);
  },
};

test.describe('recovery matrix', () => {
  test.skip(EVENTS.length === 0 || process.platform !== 'win32', 'a measurement, opt-in: set BEAGLE_E2E_RECOVERY to the events');
  test.describe.configure({ mode: 'default', retries: 0 });
  for (const name of EVENTS) {
    test(`event ${name}`, async ({ browser }, info) => {
      test.setTimeout(420_000);
      let context = await browser.newContext();
      let page = await context.newPage();
      page.setDefaultTimeout(10_000);
      await installBackendSocketSeam(page);
      const r: Record<string, unknown> = { event: name };
      const reopen = async () => {
        await context.close().catch(() => {});
        context = await browser.newContext(); page = await context.newPage(); page.setDefaultTimeout(10_000); await installBackendSocketSeam(page);
        await page.goto('/', { timeout: 60_000 }); return page;
      };
      try {
        if (!(await backendHealthy())) r.restartedBackendMs = await startBackend();
        let psHost = name.startsWith('pshost');
        if (psHost) { await EVENT['pshost-on']({ page, w: null as never, t0: 0, r, reopen }); }
        const w = await setup(page);
        r.setup = w.setup;
        r.before = await observe(page, w);
        const t0 = Date.now();
        if (psHost) {
          if (name === 'pshost-kill') { const h = psHosts(procs()).map((p) => p.pid); r.killed = h; kill(h); }
          else { const d = daemonPid(); r.killedHosts = psHosts(procs()).map((p) => p.pid); kill([d]); r.newDaemonMs = await untilNewDaemon(d); await sleep(5_000); r.hostsStillAlive = (r.killedHosts as number[]).filter(alive); }
        } else {
          await EVENT[name]({ page, w, t0, r, reopen });
        }
        r.eventMs = Date.now() - t0;
        r.timeline = await timeline(page, t0, 45_000);
        r.after = await observe(page, w);
        await page.screenshot({ path: info.outputPath(`${name}.png`) }).catch(() => {});
        r.walk = await walk(page, w);
        await page.screenshot({ path: info.outputPath(`${name}-walk.png`) }).catch(() => {});
        kill(Object.values(w.pids));
      } catch (e) {
        r.error = (e as Error).message.slice(0, 500);
      } finally {
        console.log(`MATRIX ${JSON.stringify(r)}`);
        const out = join(tmpdir(), 'bt-matrix'); mkdirSync(out, { recursive: true });
        writeFileSync(join(out, `${name}.json`), JSON.stringify(r, null, 1));
        await context.close().catch(() => {});
      }
    });
  }
});
