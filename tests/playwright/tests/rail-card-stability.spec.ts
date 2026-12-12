/**
 * The Sessions rail's rows hold still while their details load.
 *
 * A terminal's row learns where it works (project · branch, else its folder) from the daemon's activity
 * listing, which a page asks for after it connects (processActivity.seed) and the daemon re-pushes as the
 * terminal moves. Each shell row used to be ONE line until that arrived and two after, so a reload grew the
 * rows one by one, a moment apart, and every row below each one stepped down: the rail stuttered.
 *
 * This spec holds every activity frame back from a fresh page, records where each rail row is on every
 * animation frame from first paint, then lets the frames through one at a time, 60ms apart, as a slow host
 * would. No row may move by more than 1px: a row keeps the line its place will fill from the first paint
 * (a skeleton slot), and the place fills it.
 */

import { execFileSync } from 'node:child_process';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { expect } from '@playwright/test';
import type { Page, WebSocketRoute } from '@playwright/test';
import { test } from '../fixtures/shared';
import { addDesktop, closeDockedProcesses, desktopSidebar, resetAppState, runCommand, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const SHELLS = 3;

async function expandAll(page: Page): Promise<void> {
  const closed = desktopSidebar(page).locator('.chev[title="Show what runs here"]');
  for (let i = await closed.count(); i > 0; i--) await closed.first().dispatchEvent('mousedown');
}

async function openSessions(page: Page): Promise<void> {
  const tab = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="sessions"]');
  if (await tab.isVisible().catch(() => false)) {
    if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
    await expect(tab).toHaveAttribute('aria-selected', 'true');
  }
}

function typeOf(message: string | Buffer): string | undefined {
  if (typeof message !== 'string') return undefined;
  const m = /"type"\s*:\s*"([^"]+)"/.exec(message);
  return m?.[1];
}

/** What the daemon says about where terminals are: the activity pushes and the listing's reply. */
const isActivityFrame = (type: string | undefined) =>
  !!type && (type === 'process:activity' || type.startsWith('process:listActivity'));

interface Sample { t: number; rows: Array<{ key: string; top: number; height: number }> }

test('rail rows do not move while their place, project and activity load', async ({ localPage, browser }, testInfo) => {
  test.setTimeout(180_000);
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
  const project = `stillproj-${randomUUID().slice(0, 8)}`;
  const repo = join(e2eTmpdir(), project);
  mkdirSync(repo, { recursive: true });
  execFileSync('git', ['init', '-q', '-b', 'main', repo]);

  const context = await browser.newContext({ reducedMotion: 'no-preference' });
  try {
    // One shell per desktop: an inline `/x` terminal takes its desktop's prompt, so a second one needs another desktop.
    for (let i = 0; i < SHELLS; i++) {
      if (i > 0) await addDesktop(localPage);
      await runCommand(localPage, `Set-Location -LiteralPath '${repo.replace(/'/g, "''")}'`);
      await runCommand(localPage, '/x pwsh -NoLogo -NoProfile -Command Start-Sleep 600');
    }
    // The daemon has named every shell's place: the window that started them shows it.
    await openSessions(localPage);
    await expandAll(localPage);
    await expect(
      desktopSidebar(localPage).locator('[role="treeitem"][aria-level="2"]').filter({ hasText: project }),
      'the shells never showed their project on the rail'
    ).toHaveCount(SHELLS, { timeout: 60_000 });

    // A second window opens the same desktops with every activity frame held back.
    const page = await context.newPage();
    const held: Array<() => void> = [];
    let holding = true;
    await page.routeWebSocket(/\/ws$/, (ws: WebSocketRoute) => {
      const server = ws.connectToServer();
      ws.onMessage((message) => server.send(message));
      server.onMessage((message) => {
        if (holding && isActivityFrame(typeOf(message))) { held.push(() => ws.send(message)); return; }
        ws.send(message);
      });
    });
    await waitForSession(page, '/');
    await openSessions(page);
    await expandAll(page);
    const rows = desktopSidebar(page).locator('[role="treeitem"]');
    const shellRows = desktopSidebar(page).locator('[role="treeitem"][aria-level="2"][data-kind]');
    await expect.poll(() => shellRows.count(), { timeout: 30_000 }).toBeGreaterThanOrEqual(SHELLS);
    // First paint is done when the rail has stopped adding rows.
    let last = -1;
    await expect.poll(async () => { const n = await rows.count(); const same = n === last; last = n; return same; },
      { timeout: 15_000, intervals: [300] }).toBe(true);
    expect(held.length, 'no activity frame was held: the route did not see the app socket').toBeGreaterThan(0);

    // Record every row's box on every frame from here on.
    await page.evaluate(() => {
      const w = window as unknown as { __railSamples: Sample[]; __railStop: boolean };
      w.__railSamples = [];
      w.__railStop = false;
      const t0 = performance.now();
      const nav = document.querySelector('nav.sidebar');
      const tick = () => {
        if (w.__railStop || !nav) return;
        const rows = [...nav.querySelectorAll<HTMLElement>('[role="treeitem"]')].map((el, i) => {
          const r = el.getBoundingClientRect();
          return { key: el.dataset.rowKey ?? el.getAttribute('aria-label') ?? `#${i}`, top: r.top, height: r.height };
        });
        w.__railSamples.push({ t: performance.now() - t0, rows });
        requestAnimationFrame(tick);
      };
      requestAnimationFrame(tick);
    });
    const rail = desktopSidebar(page);
    const shots: Array<{ name: string; at: number }> = [];
    const shoot = async (name: string, at: number) => {
      const path = testInfo.outputPath(`${name}.png`);
      await rail.screenshot({ path });
      await testInfo.attach(name, { path, contentType: 'image/png' });
      shots.push({ name, at });
    };
    await shoot('rail-0-first-paint', 0);

    // The held frames arrive one at a time, as a slow host's would.
    holding = false;
    const frames = held.splice(0);
    for (let i = 0; i < frames.length; i++) {
      frames[i]();
      await page.waitForTimeout(60);
      if (i === Math.floor(frames.length / 2)) await shoot('rail-1-loading', i);
    }
    await page.waitForTimeout(1500);
    await shoot('rail-2-loaded', frames.length);

    const samples = await page.evaluate(() => {
      const w = window as unknown as { __railSamples: Sample[]; __railStop: boolean };
      w.__railStop = true;
      return w.__railSamples;
    });

    // The final content: every shell row says its project.
    await expect(rail.locator('[role="treeitem"][aria-level="2"]').filter({ hasText: project })).toHaveCount(SHELLS, { timeout: 10_000 });
    await expect(rail.locator('[data-testid="meta-skeleton"]')).toHaveCount(0);

    // No row moved after first paint.
    const first = new Map(samples[0].rows.map((r) => [r.key, r]));
    const moves: Array<{ key: string; t: number; dy: number; dh: number }> = [];
    for (const s of samples) {
      for (const r of s.rows) {
        const f = first.get(r.key);
        if (!f) continue;
        const dy = r.top - f.top;
        if (Math.abs(dy) > 1) moves.push({ key: r.key, t: Math.round(s.t), dy: Math.round(dy), dh: Math.round(r.height - f.height) });
      }
    }
    const worst = new Map<string, { key: string; t: number; dy: number; dh: number }>();
    for (const m of moves) if (!worst.has(m.key) || Math.abs(m.dy) > Math.abs(worst.get(m.key)!.dy)) worst.set(m.key, m);
    const report = {
      frames: frames.length,
      samples: samples.length,
      rows: samples[0].rows.length,
      movedRows: worst.size,
      worst: [...worst.values()],
      // The rail's height over time: a staircase before, flat after.
      trace: samples.filter((_, i) => i % 3 === 0).map((s) => [Math.round(s.t), s.rows.map((r) => Math.round(r.top))])
    };
    console.log(`[rail-stability] ${JSON.stringify(report)}`);
    await testInfo.attach('rail-stability.json', { body: JSON.stringify(report, null, 2), contentType: 'application/json' });
    expect(worst.size, `rows moved after first paint: ${JSON.stringify([...worst.values()])}`).toBe(0);
    // The rows kept their order.
    const last2 = samples[samples.length - 1].rows.map((r) => r.key).filter((k) => first.has(k));
    expect(last2).toEqual(samples[0].rows.map((r) => r.key).filter((k) => last2.includes(k)));
  } finally {
    await context.close();
    await closeDockedProcesses(localPage);
    await resetAppState(localPage);
  }
});
