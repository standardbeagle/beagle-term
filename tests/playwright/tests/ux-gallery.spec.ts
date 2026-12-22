// e2e: windows: not yet tried on Linux
/**
 * A UX gallery and a frontend perf report, from the real app in realistic states: what a developer running a
 * dozen agent terminals sees on the desktop and on the phone, and what it costs the page.
 *
 * Three desktops of inline terminals, each a script that behaves like one kind of agent terminal: streaming
 * work, asking for input (`bctl activity report --state needs-input`, the way an agent's hook does),
 * gone quiet, a test run that failed (a FINDING: `bctl check report --state failed`), a crash (exit 137),
 * a long scrollback, a full-screen TUI (`top`), and a program suspended with Ctrl+Z. Nothing here is a load
 * test: the output rates are an agent's, not a benchmark's.
 *
 * It writes screenshots (desktop: every rail lens, a TUI and a scrollback close-up, the dock; phone: inbox and
 * terminals, dark and light) and `ux-perf.json` / `ux-perf.txt`:
 *   firstPaint / firstContentfulPaint / ready   fresh load, and reload with every terminal restored
 *   frames                                      rAF intervals while the busy terminals stream, and while a
 *                                               long scrollback is wheeled (p50/p95/max, frames over 16.7/33 ms)
 *   longTasks                                   in each of those windows
 *   mutations                                   DOM mutation records per second by region (rail, dock, desktop)
 *   heapMb                                      usedJSHeapSize with every terminal up
 *
 * A MEASUREMENT, opt-in: BEAGLE_E2E_GALLERY=1. BEAGLE_E2E_GALLERY_OUT names the output directory (default: the
 * test's output directory). Linux/macOS hosts only (the scripts are POSIX shell).
 */

import { test, expect, devices, type Page, type Browser } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { addDesktop, closeAllSessions, desktopSidebar, isWindows, showDock, textarea, waitForSession } from '../fixtures';
import { attachPerf, longTasks, mark, type LongTasks } from '../fixtures/perf-harness';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

interface FrameStats { n: number; p50: number; p95: number; max: number; over16: number; over33: number }
interface Report {
  terminals: number;
  load: Record<string, { firstPaint: number | null; fcp: number | null; readyMs: number }>;
  frames: Record<string, FrameStats & { longTasks: LongTasks }>;
  mutationsPerSec: Record<string, number>;
  heapMb: number | null;
  audits: Record<string, unknown>;
  domNodes: number;
  notes: string[];
}

/** A shell script per terminal, so nothing passes through two layers of quoting. */
function script(dir: string, name: string, body: string): string {
  const path = join(dir, `${name}.sh`);
  writeFileSync(path, `#!/bin/sh\nprintf '\\033]0;%s\\007' '${name}'\n${body}\n`);
  chmodSync(path, 0o755);
  return path;
}

async function startTerminal(page: Page, command: string): Promise<void> {
  const stops = page.locator(`${ACTIVE} [data-testid="execution-stop"]`);
  const before = await stops.count();
  await textarea(page).fill(command);
  await textarea(page).press('Enter');
  await expect(stops).toHaveCount(before + 1, { timeout: 30_000 });
}

async function loadTimes(page: Page): Promise<{ firstPaint: number | null; fcp: number | null }> {
  return page.evaluate(() => {
    const paint = performance.getEntriesByType('paint');
    const at = (n: string) => {
      const e = paint.find((p) => p.name === n);
      return e ? Math.round(e.startTime) : null;
    };
    return { firstPaint: at('first-paint'), fcp: at('first-contentful-paint') };
  });
}

/** rAF intervals over `ms`, while `during` runs. */
async function sampleFrames(page: Page, ms: number, during?: () => Promise<void>): Promise<FrameStats> {
  const sampling = page.evaluate((ms) => new Promise<number[]>((res) => {
    const out: number[] = [];
    let last = performance.now();
    const end = last + ms;
    const tick = (t: number) => {
      out.push(t - last);
      last = t;
      if (t < end) requestAnimationFrame(tick); else res(out);
    };
    requestAnimationFrame(tick);
  }), ms);
  if (during) await during();
  const d = (await sampling).slice(1).sort((a, b) => a - b);
  const q = (p: number) => Math.round(d[Math.min(d.length - 1, Math.floor(p * d.length))] * 10) / 10;
  return {
    n: d.length, p50: q(0.5), p95: q(0.95), max: Math.round(d[d.length - 1] ?? 0),
    over16: d.filter((x) => x > 16.7).length, over33: d.filter((x) => x > 33.4).length,
  };
}

async function mutationRates(page: Page, ms: number): Promise<Record<string, number>> {
  return page.evaluate((ms) => new Promise<Record<string, number>>((res) => {
    const regions: Record<string, Element | null> = {
      rail: document.querySelector('nav.sidebar'),
      dock: document.querySelector('aside.dock-sidebar'),
      desktops: document.querySelector('.desktop-content')?.parentElement ?? null,
      tabs: document.querySelector('.status-bar'),
    };
    const counts: Record<string, number> = { all: 0 };
    const obs = new MutationObserver((records) => {
      counts.all += records.length;
      for (const r of records) {
        for (const [k, el] of Object.entries(regions)) {
          if (el && el.contains(r.target)) counts[k] = (counts[k] ?? 0) + 1;
        }
      }
    });
    obs.observe(document.body, { subtree: true, childList: true, attributes: true, characterData: true });
    setTimeout(() => {
      obs.disconnect();
      const perSec: Record<string, number> = {};
      for (const [k, v] of Object.entries(counts)) perSec[k] = Math.round((v * 1000) / ms);
      res(perSec);
    }, ms);
  }), ms);
}

const AXE = resolve(__dirname, '../../../src/BeagleTerm.Frontend/node_modules/axe-core/axe.min.js');

/** An accessibility, DOM and layer audit of what the page shows now (axe-core, plus computed styles). */
async function audit(page: Page): Promise<Record<string, unknown>> {
  await page.addScriptTag({ path: AXE }).catch(() => undefined);
  return page.evaluate(async () => {
    const out: Record<string, unknown> = {};
    const axe = (window as unknown as { axe?: { run(ctx: Document, opts: unknown): Promise<{ violations: Array<{ id: string; impact: string; nodes: unknown[] }> }> } }).axe;
    if (axe) {
      const r = await axe.run(document, { resultTypes: ['violations'] });
      const byImpact: Record<string, number> = {};
      for (const v of r.violations) byImpact[v.impact] = (byImpact[v.impact] ?? 0) + v.nodes.length;
      out.axe = {
        rules: r.violations.map((v) => `${v.id}(${v.impact}) x${v.nodes.length}`), byImpact,
        where: r.violations.flatMap((v) => (v.nodes as Array<{ target: string[]; any?: Array<{ message: string }> }>).slice(0, 8)
          .map((n) => `${v.id}: ${n.target.join(' ')} — ${(n.any?.[0]?.message ?? '').slice(0, 120)}`)),
      };
    }
    const all = [...document.querySelectorAll('*')];
    let depth = 0;
    for (const el of all) { let d = 0; for (let n: Element | null = el; n; n = n.parentElement) d++; depth = Math.max(depth, d); }
    let willChange = 0, backdrop = 0, fixed = 0, transformed = 0;
    for (const el of all) {
      const cs = getComputedStyle(el);
      if (cs.willChange !== 'auto') willChange++;
      if (cs.backdropFilter && cs.backdropFilter !== 'none') backdrop++;
      if (cs.position === 'fixed') fixed++;
      if (cs.transform !== 'none') transformed++;
    }
    out.dom = { nodes: all.length, maxDepth: depth };
    out.layers = { willChange, backdropFilter: backdrop, fixed, transformed, runningAnimations: document.getAnimations().filter((x) => x.playState === 'running').length };
    return out;
  });
}

async function openPhone(browser: Browser, baseURL: string | undefined, colorScheme: 'light' | 'dark'): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL, colorScheme });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

test.describe('ux gallery', () => {
  test.skip(!process.env.BEAGLE_E2E_GALLERY, 'a measurement: BEAGLE_E2E_GALLERY=1');
  test.skip(isWindows, 'the terminal scripts are POSIX shell');
  test.setTimeout(1_200_000);
  test.use({ actionTimeout: 15_000 });

  test('desktop and phone in realistic states, with a perf report', async ({ browser, baseURL }, testInfo) => {
    const out = process.env.BEAGLE_E2E_GALLERY_OUT || testInfo.outputPath('gallery');
    mkdirSync(out, { recursive: true });
    const report: Report = { terminals: 0, load: {}, frames: {}, mutationsPerSec: {}, heapMb: null, domNodes: 0, audits: {}, notes: [] };
    const shot = async (p: Page, name: string, opts: { fullPage?: boolean; locator?: string } = {}) => {
      const path = join(out, `${name}.png`);
      try {
        if (opts.locator) await p.locator(opts.locator).first().screenshot({ path, timeout: 15_000 });
        else await p.screenshot({ path, fullPage: opts.fullPage ?? false, timeout: 15_000 });
        console.log(`[ux-gallery] shot ${name}`);
      } catch (e) {
        report.notes.push(`shot ${name}: ${String(e).split('\n')[0]}`);
      }
    };

    const work = mkdtempSync(join(e2eTmpdir(), 'beagle-gallery-'));
    const bc = join(work, 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 300_000, stdio: 'pipe' });
    const repo = join(work, 'shop-api');
    mkdirSync(join(repo, 'src'), { recursive: true });
    execFileSync('git', ['init', '-q', '-b', 'feat/checkout', repo]);

    // An agent's working stream: a line or two every few hundred ms, with color, as a coding agent prints.
    const working = (task: string, files: string[]) => script(work, `claude-${task}`, `
"${bc}" activity report --state working --status "${task.replace(/-/g, ' ')}" >/dev/null 2>&1
i=0
while true; do
  i=$((i+1))
  f=$(echo "${files.join(' ')}" | tr ' ' '\\n' | sed -n "$(( (i % ${files.length}) + 1 ))p")
  printf '\\033[2m%s\\033[0m \\033[36m●\\033[0m Edit \\033[1m%s\\033[0m  +%d -%d\\n' "$(date +%H:%M:%S)" "$f" $((i % 17)) $((i % 5))
  [ $((i % 7)) -eq 0 ] && printf '  \\033[32m✓\\033[0m Ran \\033[2mpnpm vitest run %s\\033[0m (%d passed)\\n' "$f" $((i % 40 + 3))
  sleep 0.4
done`);
    const needsInput = (task: string, question: string) => script(work, `claude-${task}`, `
printf '\\033[36m●\\033[0m Read src/payments/refund.ts (212 lines)\\n\\033[36m●\\033[0m Plan: update the refund guard and its tests\\n\\n'
printf '\\033[1;33m? \\033[0m\\033[1m%s\\033[0m\\n  \\033[7m 1. Yes \\033[0m   2. Yes, and don\\047t ask again   3. No, tell Claude what to do\\n' "${question}"
"${bc}" activity report --state needs-input --evidence "${question}" >/dev/null 2>&1
sleep 3600`);
    const quiet = (task: string) => script(work, `claude-${task}`, `
printf '\\033[36m●\\033[0m Summary: migrated the orders table; 14 files changed.\\n\\033[2m> waiting for your next prompt\\033[0m\\n'
"${bc}" activity report --state idle >/dev/null 2>&1
sleep 3600`);
    const failedTests = script(work, 'vitest-run', `
printf ' \\033[32m✓\\033[0m src/cart.test.ts (48 tests) 212ms\\n \\033[31m✗\\033[0m src/checkout.test.ts (3 failed | 61 passed)\\n'
printf '   \\033[31mFAIL\\033[0m checkout > applies the coupon once\\n   \\033[31mFAIL\\033[0m checkout > rounds tax per line\\n   \\033[31mFAIL\\033[0m checkout > refuses an expired card\\n'
printf '\\n Test Files  1 failed | 11 passed (12)\\n      Tests  3 failed | 209 passed (212)\\n'
"${bc}" check report --kind test --tool vitest --state failed --passed 209 --failed 3 --cwd "${repo}" --command "pnpm vitest run" >/dev/null 2>&1
sleep 3600`);
    const crashed = script(work, 'deploy-preview', `
printf 'Deploying preview to staging...\\n  uploading bundle (4.2 MB)\\n'
sleep 2
printf '\\033[31merror:\\033[0m connection to build runner lost (ssh: handshake timeout)\\n'
exit 137`);
    const scrollback = script(work, 'build-log', `
i=0; while [ $i -lt 6000 ]; do i=$((i+1)); printf '\\033[2m[%05d]\\033[0m compiling \\033[34mmodule_%d\\033[0m ... ok (%dms)\\n' $i $((i % 311)) $((i % 97)); done
printf '\\033[32mBuild finished\\033[0m in 41.2s\\n'
sleep 3600`);
    const sleeper = script(work, 'claude-resume-later', `printf 'Holding for review; Ctrl+Z to park.\\n'; sleep 3600`);

    // ---- the desktop window ---------------------------------------------------------------------
    await closeAllSessions();
    const context = await browser.newContext({ viewport: { width: 1600, height: 1000 }, colorScheme: 'dark' });
    const page = await context.newPage();
    await attachPerf(page);
    const t0 = Date.now();
    await waitForSession(page, '/?auto-session');
    report.load.fresh = { ...(await loadTimes(page)), readyMs: Date.now() - t0 };

    await textarea(page).fill(`Set-Location -LiteralPath '${repo}'`);
    await textarea(page).press('Enter');
    await page.waitForTimeout(800);

    const plan: Array<{ desktop: number; command: string }> = [
      { desktop: 0, command: `/x ${working('checkout-flow', ['src/checkout.ts', 'src/cart.ts', 'src/tax.ts'])}` },
      { desktop: 0, command: `/x ${needsInput('refunds', 'Allow Bash: pnpm prisma migrate reset --force?')}` },
      { desktop: 0, command: `/x ${failedTests}` },
      { desktop: 0, command: `/x ${working('api-docs', ['docs/api.md', 'openapi.yaml'])}` },
      { desktop: 1, command: `/x ${working('search-index', ['src/search/index.ts', 'src/search/rank.ts'])}` },
      { desktop: 1, command: `/x ${quiet('orders-migration')}` },
      { desktop: 1, command: `/x ${needsInput('auth-tokens', 'Allow Edit: src/auth/session.ts?')}` },
      { desktop: 1, command: `/x ${scrollback}` },
      { desktop: 2, command: `/x ${crashed}` },
      { desktop: 2, command: '/x top' },
      { desktop: 2, command: `/x ${working('flaky-e2e', ['tests/login.spec.ts'])}` },
      { desktop: 2, command: `/x ${quiet('readme')}` },
    ];
    for (let d = 0; d < 3; d++) {
      if (d > 0) {
        await addDesktop(page);
        await textarea(page).fill(`Set-Location -LiteralPath '${repo}'`);
        await textarea(page).press('Enter');
        await page.waitForTimeout(500);
      }
      for (const p of plan.filter((x) => x.desktop === d)) {
        try { await startTerminal(page, p.command); report.terminals++; console.log(`[ux-gallery] started ${p.command.split('/').pop()}`); } catch (e) { report.notes.push(`start ${p.command}: ${String(e).split('\n')[0]}`); }
      }
    }
    // A program parked with Ctrl+Z (suspended), on the last desktop.
    try {
      await startTerminal(page, `/x ${sleeper}`);
      report.terminals++;
      await page.waitForTimeout(1000);
      const blocks = page.locator(`${ACTIVE} .xterm`);
      await blocks.last().click({ timeout: 10_000 });
      await page.keyboard.press('Control+z');
    } catch (e) { report.notes.push(`suspend: ${String(e).split('\n')[0]}`); }
    await page.waitForTimeout(6000);

    // ---- desktop screenshots --------------------------------------------------------------------
    const lenses = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens]');
    const lensIds = await lenses.evaluateAll((els) => els.map((e) => (e as HTMLElement).dataset.lens ?? ''));
    for (const id of lensIds) {
      await desktopSidebar(page).locator(`[data-testid="rail-lenses"] [data-lens="${id}"]`).click({ timeout: 5_000 }).catch(() => undefined);
      await page.waitForTimeout(700);
      await shot(page, `desktop-lens-${id}`);
    }
    // The Inbox's Needs-you card says what the terminal asks, in its own words (the daemon's evidence).
    await desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click({ timeout: 5_000 }).catch(() => undefined);
    await expect.soft(desktopSidebar(page).locator('[data-testid="inbox-ask"]', { hasText: /Allow (Bash|Edit): / }))
      .toBeVisible({ timeout: 15_000 });
    const sessionsTab = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="sessions"]');
    if (await sessionsTab.count()) await sessionsTab.click({ timeout: 5_000 }).catch(() => undefined);
    const closed = desktopSidebar(page).locator('.chev[title="Show what runs here"]');
    for (let i = await closed.count(); i > 0; i--) await closed.first().dispatchEvent('mousedown').catch(() => undefined);
    await page.waitForTimeout(700);
    await shot(page, 'desktop-sessions-expanded');
    await shot(page, 'desktop-rail', { locator: 'nav.sidebar' });
    // The TUI and the crash are on this (the last) desktop.
    await shot(page, 'desktop-3-tui-crash');
    await shot(page, 'block-tui', { locator: `${ACTIVE} .execution-block:has(.xterm) >> nth=1` });
    console.log('[ux-gallery] dock');
    try { await showDock(page); await page.waitForTimeout(800); await shot(page, 'desktop-dock'); } catch (e) { report.notes.push(`dock: ${String(e).split('\n')[0]}`); }

    console.log('[ux-gallery] perf');
    // ---- perf with every terminal up -----------------------------------------------------------
    await mark(page, { frames: {}, t0: 0 });
    report.frames.streaming = { ...(await sampleFrames(page, 5000)), longTasks: await longTasks(page) };
    report.mutationsPerSec = await mutationRates(page, 5000);
    report.heapMb = await page.evaluate(() => {
      const m = (performance as unknown as { memory?: { usedJSHeapSize: number } }).memory;
      return m ? Math.round(m.usedJSHeapSize / 1048576) : null;
    });
    report.domNodes = await page.evaluate(() => document.getElementsByTagName('*').length);

    // Scrolling the long build log (desktop 2): wheel over its terminal while the agents keep streaming.
    try {
      const tab = page.locator('nav.sidebar [role="treeitem"][aria-level="1"]').nth(1);
      if (await tab.count()) await tab.click({ timeout: 5_000 });
      await page.waitForTimeout(800);
      const log = page.locator(`${ACTIVE} .execution-block:has-text("Build finished") .xterm`).first();
      const box = await log.boundingBox({ timeout: 10_000 }).catch(() => null);
      if (box) {
        await shot(page, 'block-scrollback', { locator: `${ACTIVE} .execution-block:has-text("Build finished")` });
        await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
        await mark(page, { frames: {}, t0: 0 });
        report.frames.scrolling = {
          ...(await sampleFrames(page, 4000, async () => {
            for (let i = 0; i < 40; i++) { await page.mouse.wheel(0, i < 20 ? -400 : 400); await page.waitForTimeout(90); }
          })),
          longTasks: await longTasks(page),
        };
      } else report.notes.push('scrollback block not found');
    } catch (e) { report.notes.push(`scroll: ${String(e).split('\n')[0]}`); }

    try { report.audits.desktop = await audit(page); } catch (e) { report.notes.push(`audit desktop: ${String(e).split('\n')[0]}`); }

    // Reload with every terminal restored.
    const t1 = Date.now();
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    report.load.reload = { ...(await loadTimes(page)), readyMs: Date.now() - t1 };
    await page.waitForTimeout(4000);
    await shot(page, 'desktop-after-reload');

    console.log('[ux-gallery] phone');
    // ---- the phone ------------------------------------------------------------------------------
    for (const scheme of ['dark', 'light'] as const) {
      try {
        const phone = await openPhone(browser, baseURL, scheme);
        await phone.waitForTimeout(2500);
        await shot(phone, `phone-${scheme}-inbox`);
        if (scheme === 'dark') { try { report.audits.phone = await audit(phone); } catch (e) { report.notes.push(`audit phone: ${String(e).split('\n')[0]}`); } }
        await phone.getByTestId('mobile-tab-terminals').click({ timeout: 10_000 });
        await phone.waitForTimeout(1500);
        await shot(phone, `phone-${scheme}-terminals`);
        if (scheme === 'dark') {
          await shot(phone, 'phone-dark-terminals-full', { fullPage: true });
          const card = phone.getByTestId('mobile-terminal-card').first();
          if (await card.count()) { await card.click({ timeout: 10_000 }); await phone.waitForTimeout(2000); await shot(phone, 'phone-dark-terminal-open'); }
        }
        await phone.context().close();
      } catch (e) { report.notes.push(`phone ${scheme}: ${String(e).split('\n')[0]}`); }
    }

    // ---- light desktop --------------------------------------------------------------------------
    try {
      const light = await browser.newContext({ viewport: { width: 1600, height: 1000 }, colorScheme: 'light' });
      const lp = await light.newPage();
      await waitForSession(lp, '/');
      await lp.waitForTimeout(3000);
      await shot(lp, 'desktop-light');
      await light.close();
    } catch (e) { report.notes.push(`light: ${String(e).split('\n')[0]}`); }

    const f = (s?: FrameStats & { longTasks: LongTasks }) => s
      ? `frames ${s.n}, p50 ${s.p50}ms, p95 ${s.p95}ms, max ${s.max}ms, >16.7ms ${s.over16}, >33ms ${s.over33}; long tasks ${s.longTasks.n} (${s.longTasks.totalMs}ms total, max ${s.longTasks.maxMs}ms)`
      : 'not measured';
    const txt = [
      `terminals: ${report.terminals} on 3 desktops`,
      ...Object.entries(report.load).map(([k, v]) => `load ${k}: first paint ${v.firstPaint}ms, FCP ${v.fcp}ms, ready (prompt accepts input) ${v.readyMs}ms`),
      `streaming (all terminals up, 5s): ${f(report.frames.streaming)}`,
      `scrolling a 6000-line scrollback (4s): ${f(report.frames.scrolling)}`,
      `DOM mutations/s: ${Object.entries(report.mutationsPerSec).map(([k, v]) => `${k}=${v}`).join(' ')}`,
      `JS heap: ${report.heapMb} MB; DOM nodes: ${report.domNodes}`,
      ...Object.entries(report.audits).map(([k, v]) => `audit ${k}: ${JSON.stringify(v)}`),
      ...report.notes.map((n) => `note: ${n}`),
    ].join('\n');
    writeFileSync(join(out, 'ux-perf.json'), JSON.stringify(report, null, 2));
    writeFileSync(join(out, 'ux-perf.txt'), txt + '\n');
    console.log(`[ux-gallery]\n${txt}`);
    await context.close();
  });
});
