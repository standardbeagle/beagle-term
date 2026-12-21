/**
 * Nothing renders between a pane's output and its command bar: the output's last line sits directly on the bar.
 *
 * Reported as "there shouldn't be ui elements between the cli content and the cli command bar". The rows that sat
 * there — the "Running… / Background / Stop all" line at the end of the list, the console's live strip, and (with the
 * entry at the top) the headers stacked between the entry and the list — are gone from that position: duplicates are
 * removed, the queue's controls sit at the bar's own end, what else has no home floats in the output area's corner
 * (PaneCorner), and an error tints the bar itself.
 *
 * Each case puts the pane in one state and asks the page, geometrically, what is between the output's edge and the
 * bar's edge: no in-flow element may be there, and the scroller's own last in-flow child must be list content. A
 * screenshot of every state goes to `test-results/output-meets-command-bar/` at the repository root.
 */

import { test, expect, type Page } from '@playwright/test';
import { chmodSync, mkdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { hostname, userInfo } from 'node:os';
import { closeAllSessions, isWindows, runCommand, textarea, waitForSession } from '../fixtures';
import { e2eTmpdir, testTempDir, type TestTempDir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const SHOTS = resolve(__dirname, '../../../test-results/output-meets-command-bar');

/**
 * The shots go into a pull request, so the machine's name, the user's and the run's temp paths are swapped for
 * neutral words while the shot is taken, and put back after.
 */
async function shoot(page: Page, name: string): Promise<void> {
  mkdirSync(SHOTS, { recursive: true });
  // Every file a case makes is under the run's temp root (testTempDir), so that one path is all there is to hide.
  const words: [string, string][] = [[e2eTmpdir(), '<temp>']];
  const names: [string, string][] = [[hostname().split('.')[0], 'devbox'], [userInfo().username, 'user']];
  await page.evaluate(({ pairs, names }) => {
    const esc = (t: string) => t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    const w = window as unknown as { __shotRestore?: [Text, string][] };
    w.__shotRestore = [];
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let n = walker.nextNode() as Text | null; n; n = walker.nextNode() as Text | null) {
      let text = n.data;
      for (const [from, to] of pairs) if (from && from.length > 2) text = text.split(from).join(to);
      for (const [from, to] of names) if (from) text = text.replace(new RegExp(`\\b${esc(from)}\\b`, 'g'), to);
      if (text !== n.data) { w.__shotRestore.push([n, n.data]); n.data = text; }
    }
  }, { pairs: words, names });
  try {
    await page.screenshot({ path: join(SHOTS, `${name}.png`) });
  } finally {
    await page.evaluate(() => {
      const w = window as unknown as { __shotRestore?: [Text, string][] };
      for (const [n, data] of w.__shotRestore ?? []) n.data = data;
      w.__shotRestore = [];
    });
  }
}

/** The directories the cases' programs live in, removed after each case once its sessions are closed. */
const programDirs: TestTempDir[] = [];

/** A program that prints a few lines and then stays running, ticking: an inline terminal that is live for the whole case. */
function longProgram(): string {
  const tmp = testTempDir('cmdbar');
  programDirs.push(tmp);
  const dir = tmp.path;
  const js = join(dir, 'longrun.js');
  // It keeps drawing (a tick a second), so a terminal attached late still gets output to show.
  writeFileSync(js, `for (let i = 1; i <= 5; i++) process.stdout.write('pty-row-' + i + '\\r\\n');
let n = 0; setInterval(() => process.stdout.write('pty-tick-' + (++n) + '\\r\\n'), 1000);\n`);
  const path = join(dir, isWindows ? 'longrun.cmd' : 'longrun');
  writeFileSync(path, isWindows ? `@node "${js}"\r\n` : `#!/bin/sh\nexec node "${js}"\n`);
  if (!isWindows) chmodSync(path, 0o755);
  return path.replace(/\\/g, '/');
}

/**
 * What lies between the output and the command bar, in words; empty when the output meets the bar.
 *
 * - the band between the scroller's edge and the bar's edge is at most the bar's own margin, and no in-flow element
 *   outside the two is drawn in it;
 * - scrolled to its end, the scroller's last in-flow child is list content, not a status row.
 */
async function between(page: Page): Promise<string[]> {
  return page.evaluate((sel) => {
    const problems: string[] = [];
    const desktop = document.querySelector(sel);
    const bar = desktop?.querySelector<HTMLElement>('.command-input');
    const out = desktop?.querySelector<HTMLElement>('.output-container');
    // The pane that holds both: what is positioned above it (a desktop layer) says nothing about its rows.
    const root = bar?.closest('.terminal');
    if (!root || !bar || !out) return ['no output or no command bar on the active desktop'];
    const name = (el: Element) => {
      const id = el.getAttribute('data-testid');
      const cls = typeof el.className === 'string' && el.className.trim() ? `.${el.className.trim().split(/\s+/).join('.')}` : '';
      return `${el.tagName.toLowerCase()}${id ? `[data-testid=${id}]` : ''}${cls} "${(el.textContent ?? '').trim().slice(0, 40)}"`;
    };
    const floats = (el: Element) => {
      for (let e: Element | null = el; e && e !== root; e = e.parentElement) {
        const p = getComputedStyle(e).position;
        if (p === 'absolute' || p === 'fixed') return true;
      }
      return false;
    };
    const shown = (el: Element) => {
      const cs = getComputedStyle(el);
      const r = el.getBoundingClientRect();
      return cs.display !== 'none' && cs.visibility !== 'hidden' && r.width > 0 && r.height > 0;
    };

    const b = bar.getBoundingClientRect();
    const o = out.getBoundingClientRect();
    const atTop = b.top < o.top;
    const [from, to] = atTop ? [b.bottom, o.top] : [o.bottom, b.top];
    if (to - from > 12) problems.push(`${Math.round(to - from)}px between the output and the command bar`);

    for (const el of root.querySelectorAll('*')) {
      if (bar.contains(el) || el.contains(bar) || out.contains(el) || el.contains(out)) continue;
      if (!shown(el) || floats(el)) continue;
      const r = el.getBoundingClientRect();
      if (r.bottom > from + 0.5 && r.top < to - 0.5) problems.push(`between the output and the bar: ${name(el)}`);
    }

    // The scroller's own end: its last in-flow child (display:contents slots flattened) is list content.
    out.scrollTop = atTop ? 0 : out.scrollHeight;
    const kids: Element[] = [];
    const flat = (parent: Element) => {
      for (const c of parent.children) {
        if (getComputedStyle(c).display === 'contents') flat(c);
        else if (shown(c) && !floats(c) && getComputedStyle(c).position !== 'sticky') kids.push(c);
      }
    };
    flat(out);
    if (!out.classList.contains('split') && kids.length > 0) {
      const edge = atTop
        ? kids.reduce((a, c) => (c.getBoundingClientRect().top < a.getBoundingClientRect().top ? c : a))
        : kids.reduce((a, c) => (c.getBoundingClientRect().bottom > a.getBoundingClientRect().bottom ? c : a));
      const content = edge.matches('.execution-block, .stub-row, .waiting-row, .earlier-fold, .pane-interruption')
        || !!edge.querySelector('.execution-block');
      if (!content) problems.push(`the output ends with ${name(edge)}, not with its content`);
    }
    return problems;
  }, active);
}

async function expectMeets(page: Page, state: string): Promise<void> {
  await page.waitForTimeout(400);
  await shoot(page, state);
  // Soft: every state is shot and judged, so one failing state does not hide the next one's.
  expect.soft(await between(page), `${state}: the output's last line must sit directly on the command bar`).toEqual([]);
  // What moved into the bar stays inside it: a busy tab's controls are never cut off past its edge.
  const outside = await page.evaluate((sel) => {
    const bar = document.querySelector(`${sel} .command-input`)?.getBoundingClientRect();
    if (!bar) return [];
    return [...document.querySelectorAll<HTMLElement>(`${sel} .command-input [data-testid="bar-busy"] button`)]
      .filter((b) => { const r = b.getBoundingClientRect(); return r.left < bar.left - 0.5 || r.right > bar.right + 0.5 || r.top < bar.top - 0.5 || r.bottom > bar.bottom + 0.5; })
      .map((b) => b.textContent?.trim());
  }, active);
  expect.soft(outside, `${state}: the bar's own controls are cut off`).toEqual([]);
}

/** Whether the middle of `testId` (on the active desktop) is drawn on top, not under something else. */
async function onTop(page: Page, testId: string): Promise<boolean> {
  return page.evaluate(({ sel, testId }) => {
    const el = document.querySelector<HTMLElement>(`${sel} [data-testid="${testId}"]`);
    if (!el) return false;
    const r = el.getBoundingClientRect();
    const top = document.elementFromPoint(r.left + r.width / 2, r.top + Math.min(12, r.height / 2));
    return !!top && el.contains(top);
  }, { sel: active, testId });
}

async function setEntryAtTop(page: Page, top: boolean): Promise<void> {
  await page.evaluate(async (v) => {
    const m = (await import('/src/lib/stores/settings.svelte.ts' as string)) as {
      settingsStore: { setInputPosition(v: 'top' | 'bottom'): void };
    };
    m.settingsStore.setInputPosition(v ? 'top' : 'bottom');
  }, top);
}

async function open(page: Page, width = 1280, height = 820): Promise<void> {
  await closeAllSessions();
  await page.setViewportSize({ width, height });
  await waitForSession(page, '/?auto-session');
  await setEntryAtTop(page, false);
  // At phone width the sessions rail is drawn over the pane; put it away, as a phone user does.
  const rail = page.getByTestId('rail-collapse');
  if (width < 600 && (await rail.getAttribute('aria-label')) === 'Collapse sidebar') await rail.click();
}

/** Two sleeps: one running, one queued behind it, so the pane is busy with a queue to stop. */
async function startBusy(page: Page): Promise<void> {
  for (const cmd of ['Start-Sleep -Seconds 60', 'Start-Sleep -Seconds 61']) {
    await textarea(page).fill(cmd);
    await textarea(page).press('Enter');
  }
  await expect(textarea(page)).toHaveAttribute('placeholder', /Running|queued/i, { timeout: 15_000 });
  await page.waitForTimeout(600); // past the 300 ms debounce of the busy indicator
}

async function startLongPty(page: Page): Promise<void> {
  await runCommand(page, `/x ${longProgram()}`);
  const block = page.locator(`${active} .exec-slot:not(.parked) .execution-block`).filter({ has: page.locator('.xterm') }).last();
  await expect(block).toContainText(/pty-(row-5|tick)/, { timeout: 30_000 });
  // Back to the prompt, so the shot shows the bar, not the terminal holding the keyboard.
  await textarea(page).focus();
}

test.describe('the output meets the command bar', () => {
  test.setTimeout(150_000);
  test.afterEach(async () => {
    await closeAllSessions().catch(() => {});
    for (const d of programDirs.splice(0)) {
      try { d.dispose(); } catch { /* a program still exiting holds it on Windows; the run's root goes with the run */ }
    }
  });

  test('idle, after a command finished', async ({ page }) => {
    await open(page);
    await runCommand(page, "1..40 | ForEach-Object { \"idle-line-$_\" }");
    await expectMeets(page, 'idle');
  });

  test('a command running with another queued behind it', async ({ page }) => {
    await open(page);
    await runCommand(page, "1..40 | ForEach-Object { \"before-busy-$_\" }");
    await startBusy(page);
    await expectMeets(page, 'running');
    // The queue's controls are still one press away, at the bar's own end: Background and Stop all.
    await expect(page.locator(`${active} .command-input [data-testid="queue-stop"]`)).toBeVisible();
    await expect(page.locator(`${active} .command-input .background-btn`)).toBeVisible();
    await page.locator(`${active} [data-testid="queue-stop"]`).click();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 20_000 });
  });

  test('a long-running inline terminal', async ({ page }) => {
    await open(page);
    await startLongPty(page);
    await expectMeets(page, 'long-pty');
    // The live list is still one press away, from the console header's count.
    await page.locator(`${active} [data-testid="console-header-count"]`).click();
    await expect(page.locator(`${active} [data-testid="live-list"]`)).toBeVisible();
    await shoot(page, 'long-pty-live-list');
    // Over the terminal's sticky header, not under it.
    expect(await onTop(page, 'live-list'), 'the live list is drawn under the terminal it lists').toBe(true);
  });

  test('a failed folder change tints the bar instead of adding a row', async ({ page }) => {
    await open(page);
    await runCommand(page, 'cd /no/such/folder-for-cmdbar-spec');
    await expect(page.locator(`${active} [data-testid="command-failed"]`)).toBeVisible({ timeout: 10_000 });
    await expectMeets(page, 'failed-cd');
  });

  test('a pane whose session the daemon restarted', async ({ page }) => {
    await open(page);
    await runCommand(page, "1..20 | ForEach-Object { \"recovered-line-$_\" }");
    // The interruption store is what a real restart feeds (restore reports each casualty there).
    await page.evaluate(async () => {
      const { interruptions } = (await import('/src/lib/stores/interruptions.svelte.ts' as string)) as {
        interruptions: { report(i: { sessionManagerId: string; sessionIds: string[]; reason: string; ownerProcessId?: string }): void };
      };
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
        desktopStore: { activeForegroundProcess?: { id: string; sessionId?: string; sessionManagerId?: string } };
      };
      const fg = desktopStore.activeForegroundProcess!;
      interruptions.report({ sessionManagerId: fg.sessionManagerId ?? 'sm', sessionIds: [fg.sessionId ?? fg.id], reason: 'daemon-restarted', ownerProcessId: fg.id });
    });
    await expect(page.locator(`${active} [data-testid="pane-interruption"]`)).toBeVisible({ timeout: 10_000 });
    await expectMeets(page, 'recovered');
  });

  test('phone width, running and with a live terminal', async ({ page }) => {
    await open(page, 390, 844);
    await runCommand(page, "1..30 | ForEach-Object { \"phone-line-$_\" }");
    await expectMeets(page, 'phone-idle');
    await startLongPty(page);
    await expectMeets(page, 'phone-long-pty');
    await startBusy(page);
    await expectMeets(page, 'phone-running');
    await page.locator(`${active} [data-testid="queue-stop"]`).click();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 20_000 });
  });

  test('entry at the top: nothing between the entry and the list either', async ({ page }) => {
    await open(page);
    await setEntryAtTop(page, true);
    try {
      await runCommand(page, "1..30 | ForEach-Object { \"top-line-$_\" }");
      await startLongPty(page);
      await expectMeets(page, 'entry-top-long-pty');
      await startBusy(page);
      await expectMeets(page, 'entry-top-running');
      await page.locator(`${active} [data-testid="queue-stop"]`).click();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 20_000 });
    } finally {
      await setEntryAtTop(page, false);
    }
  });
});
