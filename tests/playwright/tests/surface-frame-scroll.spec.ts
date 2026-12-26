// e2e: windows: local shell or ConPTY terminal
/**
 * A `frame` panel scrolls as ONE region and nothing jumps when it refreshes.
 *
 * The user's screenshot: a status page (a `frame` surface, placement `panel`) re-posted every 15s by a watch
 * tool, above a terminal running an agent. It had three scrollbars nested in the one panel — the page's own
 * document, the card's body (40vh) and the carousel / strip around it — because the frame was sized up to 60%
 * of the window inside boxes capped lower than that; a wheel that reached the end of one moved the next; and
 * every re-post reloaded the page, back to its top.
 *
 * A fake program posts a tall page and re-posts it twice when told to: once as plain HTML (swapped into the
 * running page) and once with a script (the frame reloads, and is put back where the user had scrolled it).
 * Two programs: one named `claude` (an agent, its terminal stretched) and one that is not. Either way the panel is
 * its pane's tab (model `pane-tabs`): it takes the pane, the terminal kept laid out behind it. For each:
 *
 *   1. the panel fills the pane and has one scroller, the box around the page; the page is as high as its content and never scrolls itself;
 *   2. a wheel that runs past the end of the page moves neither the transcript nor the terminal;
 *   3. a plain re-post keeps the page (no reload) and its scroll position, and the frame's height;
 *   4. a re-post with a script reloads it, back at the same scroll position;
 *   5. through all of it the transcript scroller's overflow and position, and the terminal's rows, stay put.
 *
 * Screenshots go to `test-results/surface-frame-scroll-shots/` at the repository root.
 */

import { test, expect, type Page, type Frame } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, runCommand, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const SHOTS = resolve(__dirname, '../../../test-results/surface-frame-scroll-shots');

/** A status page like the fleet queue's: a header and many rows, `version` in its heading. */
function page(version: string, withScript: boolean): string {
  const rows = Array.from({ length: 80 }, (_, i) => `<div class="r">CI &middot; run ${i} &hellip; 1 waiting</div>`).join('');
  return `<style>.r{padding:4px 6px;border-bottom:1px solid #8884}</style><h3 id="v">Fleet queue ${version}</h3>${rows}` +
    (withScript ? '<script>window.__scripted = true;</script>' : '');
}

/** Writes the fake program and its three pages into `dir`; returns its path. */
function writeFake(dir: string, name: string, bc: string, id: string): string {
  const files = [page('v1', false), page('v2', false), page('v3', true)].map((html, i) => {
    const f = join(dir, `page${i + 1}.json`);
    writeFileSync(f, JSON.stringify({ html }));
    return f;
  });
  const post = (f: string) => `surface post ${id} --kind frame --placement panel --title "Fleet queue" --data - < "${f}"`;
  if (isWindows) {
    const f = join(dir, `${name}.cmd`);
    const wait = (n: number) => [`:w${n}`, `if exist "${join(dir, `go${n}`)}" goto p${n}`, 'ping -n 2 127.0.0.1 >nul', `goto w${n}`, `:p${n}`];
    writeFileSync(f, ['@echo off', `title ${name}-task`, `"${bc}" ${post(files[0])}`, `echo ready-${id}`,
      ...wait(2), `"${bc}" ${post(files[1])}`, ...wait(3), `"${bc}" ${post(files[2])}`,
      'ping -n 900 127.0.0.1 >nul', ''].join('\r\n'));
    return f;
  }
  const f = join(dir, name);
  const wait = (n: number) => `while [ ! -f '${join(dir, `go${n}`)}' ]; do sleep 0.2; done`;
  writeFileSync(f, ['#!/bin/sh', `printf '\\033]0;${name}-task\\007'`, `'${bc}' ${post(files[0])}`, `echo ready-${id}`,
    wait(2), `'${bc}' ${post(files[1])}`, wait(3), `'${bc}' ${post(files[2])}`, 'while :; do sleep 60; done', ''].join('\n'));
  chmodSync(f, 0o755);
  return f;
}

/** What the panel and the transcript under it look like right now. */
async function layout(page: Page, id: string) {
  return page.evaluate(([sel, surfaceId]) => {
    const card = document.querySelector<HTMLElement>(`${sel} [data-testid="surface-${surfaceId}"]`);
    const panel = card?.closest<HTMLElement>('[data-testid="pane-panel-view"], [data-testid="agent-carousel"], [data-testid="surface-strip"]') ?? null;
    const iframe = card?.querySelector('iframe') ?? null;
    const scroller = document.querySelector<HTMLElement>(`${sel} .output-container`);
    // Every box in the panel (the panel included) that scrolls: overflow auto/scroll AND more content than room.
    const scrollers: string[] = [];
    let top = 0;
    let seen = 0;
    if (panel) {
      for (const el of [panel, ...panel.querySelectorAll<HTMLElement>('*')]) {
        const oy = getComputedStyle(el).overflowY;
        if ((oy === 'auto' || oy === 'scroll') && el.scrollHeight > el.clientHeight + 1)
          scrollers.push(el.dataset.testid ?? String(el.className || el.tagName));
        if (iframe && (oy === 'auto' || oy === 'scroll') && el.contains(iframe)) {
          seen = el.clientHeight;
          top = Math.round(el.scrollTop - (iframe.getBoundingClientRect().top - el.getBoundingClientRect().top + el.scrollTop));
        }
      }
    }
    const xterm = document.querySelector<HTMLElement & { __beagleXterm?: { rows: number; buffer: { active: { viewportY: number; baseY: number } } } }>(
      `${sel} .exec-slot:not(.parked) .inline-pty:not(.exited) .xterm`)?.__beagleXterm;
    return {
      found: !!(card && panel && iframe && scroller),
      kind: panel?.dataset.testid ?? '',
      scrollers,
      /** How far down the page the reader is, and how much of it shows. */
      top, seen,
      panelHeight: panel?.getBoundingClientRect().height ?? 0,
      frameHeight: iframe?.getBoundingClientRect().height ?? 0,
      overflow: scroller ? scroller.scrollHeight - scroller.clientHeight : -1,
      scrollTop: scroller?.scrollTop ?? -1,
      viewport: innerHeight,
      rows: xterm?.rows ?? 0,
      xtermAtBottom: xterm ? xterm.buffer.active.viewportY === xterm.buffer.active.baseY : null,
    };
  }, [active, id] as const);
}

/** Scrolls the box around the page to `down` in the page. */
const goTo = (page: Page, id: string, down: number) => page.locator(`${active} [data-testid="surface-${id}"] iframe`).evaluate((el, to) => {
  let box = el.parentElement!;
  while (!/auto|scroll/.test(getComputedStyle(box).overflowY)) box = box.parentElement!;
  box.scrollTop = el.getBoundingClientRect().top - box.getBoundingClientRect().top + box.scrollTop + to;
}, down);

/** The page's state; read again when a reload (step 4's, by design) lands between the read and its answer. */
const pageState = async (frame: Frame): Promise<Awaited<ReturnType<typeof readPage>>> => {
  for (let i = 0; ; i++) {
    try {
      return await readPage(frame);
    } catch (e) {
      if (i >= 20 || !/Execution context was destroyed|navigat/i.test(String(e))) throw e;
      await new Promise((r) => setTimeout(r, 100));
    }
  }
};

const readPage = (frame: Frame) => frame.evaluate(() => ({
  scrollable: document.documentElement.scrollHeight > innerHeight + 1,
  version: document.getElementById('v')?.textContent ?? '',
  mark: (window as unknown as { __mark?: number }).__mark ?? null,
  scripted: (window as unknown as { __scripted?: boolean }).__scripted === true,
}));

for (const program of [
  { name: 'claude', agent: true },
  { name: 'fleetq', agent: false },
] as const) {
  test.describe(`frame panel as its pane's tab (${program.name})`, () => {
    test.setTimeout(300_000);

    test('scrolls as one region, never chains out, and keeps its place across re-posts', async ({ page }, testInfo) => {
      mkdirSync(SHOTS, { recursive: true });
      const token = randomUUID().slice(0, 8);
      const id = `fq-${token}`;
      const dir = mkdtempSync(join(e2eTmpdir(), `beagle-frame-scroll-${token}-`));
      const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
      execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
      execFileSync('git', ['init', '-q', dir], { stdio: 'pipe' });
      const fake = writeFake(dir, program.name, bc, id);
      const shoot = async (name: string) => {
        const path = join(SHOTS, `${program.name}-${name}.png`);
        await page.screenshot({ path }).catch(() => {});
        await testInfo.attach(name, { path, contentType: 'image/png' }).catch(() => {});
      };

      await closeAllSessions();
      await page.setViewportSize({ width: 1400, height: 820 });
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      try {
        await runCommand(page, `Set-Location -LiteralPath '${dir.replace(/'/g, "''")}'`);
        await runCommand(page, `/x ${fake.replace(/\\/g, '/')}`);

        const card = page.locator(`${active} [data-testid="surface-${id}"]`);
        await expect(card, 'the panel was not drawn').toBeVisible({ timeout: 45_000 });
        // Where it is drawn: its pane's tab in front, over an agent or not — never squeezed above the output.
        await expect.poll(() => card.evaluate((el) =>
          el.closest<HTMLElement>('[data-testid="pane-panel-view"], [data-testid="agent-carousel"], [data-testid="surface-strip"]')?.dataset.testid ?? 'elsewhere'),
        { timeout: 30_000 }).toBe('pane-panel-view');
        const frameNow = () => card.locator('iframe').elementHandle().then((h) => h?.contentFrame());
        let frame = (await frameNow())!;
        expect(frame, 'no frame in the panel').toBeTruthy();
        await expect.poll(async () => (await pageState(frame)).version, { timeout: 15_000 }).toBe('Fleet queue v1');

        // An agent's terminal is stretched to its pane once the daemon names it an agent: measure after that.
        if (program.agent)
          await expect(page.locator(`${active} .exec-slot:not(.parked) .execution-block.stretched`), 'the agent terminal is not stretched')
            .toHaveCount(1, { timeout: 30_000 });
        // Let the panel and the terminal settle (the frame reports its height after it loads).
        let before = await layout(page, id);
        let stable = 0;
        await expect.poll(async () => {
          const now = await layout(page, id);
          const same = now.frameHeight === before.frameHeight && now.rows === before.rows && now.panelHeight === before.panelHeight;
          before = now;
          stable = same && now.found && now.rows > 0 ? stable + 1 : 0;
          return stable >= 3;
        }, { timeout: 30_000, intervals: [1000] }).toBe(true);
        await shoot('posted');

        // ---- 1. one scroller: the page --------------------------------------------------------------
        expect(before.kind).toBe('pane-panel-view');
        expect(before.scrollers.length, `one scrollbar: ${before.scrollers}`).toBe(1);
        expect((await pageState(frame)).scrollable, 'the page has a scrollbar of its own').toBe(false);
        expect(before.panelHeight, 'the panel did not get the pane').toBeGreaterThan(before.viewport * 0.5);
        expect(before.frameHeight, 'the page does not fill its panel').toBeGreaterThan(before.panelHeight);
        expect(before.seen, 'the page does not fill its panel').toBeGreaterThan(before.panelHeight * 0.7);

        // ---- 2. wheel inside the page, then past its end --------------------------------------------
        const box = (await card.locator('iframe').boundingBox())!;
        await page.mouse.move(box.x + box.width / 2, box.y + Math.min(40, box.height / 2));
        await page.mouse.wheel(0, 300);
        await expect.poll(async () => (await layout(page, id)).top, { timeout: 5_000 }).toBeGreaterThan(0);
        for (let i = 0; i < 12; i++) {
          await page.mouse.wheel(0, 800);
          await page.waitForTimeout(60);
        }
        await page.waitForTimeout(500);
        const afterWheel = await layout(page, id);
        const trail = [`settled ${before.rows}`, `wheel ${afterWheel.rows}`];
        expect(afterWheel.scrollTop, 'a wheel past the end of the page scrolled the transcript').toBe(before.scrollTop);
        expect(afterWheel.scrollers, 'a wheel past the end of the page made another box scroll').toEqual(before.scrollers);
        if (before.xtermAtBottom !== null) expect(afterWheel.xtermAtBottom).toBe(before.xtermAtBottom);

        // Somewhere in the middle, where a reset to the top or a jump to the end would both show.
        await goTo(page, id, 400);
        await expect.poll(async () => (await layout(page, id)).top).toBe(400);
        await frame.evaluate(() => { (window as unknown as { __mark: number }).__mark = 1; });
        await page.mouse.move(5, 5);

        // ---- 3. a plain re-post: swapped in place, same scroll, same height ----------------------------
        writeFileSync(join(dir, 'go2'), '');
        await expect.poll(async () => (await pageState(frame)).version, { timeout: 30_000 }).toBe('Fleet queue v2');
        await page.waitForTimeout(500);
        const v2 = await pageState(frame);
        expect(v2.mark, 'a plain re-post reloaded the page').toBe(1);
        const afterV2 = await layout(page, id);
        expect(afterV2.top, 'a plain re-post moved the page').toBe(400);
        trail.push(`v2 ${afterV2.rows}`);
        expect(afterV2.frameHeight, 'a re-post changed the frame height').toBe(before.frameHeight);
        await shoot('reposted');

        // ---- 4. a re-post with a script: reloaded, back at the same place ------------------------------
        writeFileSync(join(dir, 'go3'), '');
        // A page that is loaded anew has a new frame.
        await expect.poll(async () => { const f = await frameNow().catch(() => null); return f ? (await pageState(f).catch(() => null))?.version : ''; }, { timeout: 30_000 }).toBe('Fleet queue v3');
        frame = (await frameNow())!;
        await expect.poll(async () => (await layout(page, id)).top, { timeout: 5_000, message: 'the reloaded page was not put back' }).toBe(400);
        const v3 = await pageState(frame);
        expect(v3.scripted, 'the script page did not run').toBe(true);
        expect(v3.mark, 'a script page was swapped in place instead of loaded').toBeNull();

        // ---- 5. nothing around it moved -------------------------------------------------------------
        const after = await layout(page, id);
        expect(after.scrollers, 'the updates brought another scrollbar').toEqual(before.scrollers);
        expect(after.frameHeight).toBe(before.frameHeight);
        expect(after.panelHeight).toBe(before.panelHeight);
        expect(after.overflow, 'the transcript got more to scroll because of the panel').toBe(before.overflow);
        expect(after.scrollTop, 'the transcript moved').toBe(before.scrollTop);
        trail.push(`v3 ${after.rows}`);
        expect(after.rows, `the terminal was resized (rows: ${trail.join(', ')})`).toBe(before.rows);
        if (before.xtermAtBottom !== null) expect(after.xtermAtBottom, 'the terminal left its bottom').toBe(before.xtermAtBottom);
        await shoot('done');
      } catch (error) {
        await shoot('failure');
        throw error;
      } finally {
        await closeAllSessions().catch(() => {});
      }
    });
  });
}
