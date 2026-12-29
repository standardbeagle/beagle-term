// e2e: linux and windows: runs bctl.exe there
/**
 * Review panels through the real window (docs/features/surfaces.md, Reviews): a program in a tile
 * asks (`bctl surface ask`, which posts a panel and waits on it), the daemon marks it pending,
 * and the window lists it in the Inbox's "Needs you" and in the Projects lens's Reviews. The user
 * opens it from the list and answers; the answer reaches the waiting command unchanged, the panel
 * leaves the active list and the strip, and the daemon files it in its archive — which a reload
 * reads back from the daemon (`surface.archiveList`), not from the page. The archived entry opens
 * read-only with what was asked and what was answered.
 *
 * bctl is built from source and run INSIDE a `/tile pwsh`, with the tile's own identity (as in
 * interview.spec.ts). A second desktop exists throughout and must not draw the panel
 * (`.claude/rules/test-multi-desktop.md`).
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, existsSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, tabs, addDesktop, isWindows, desktopSidebar } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);
const cliDir = resolve(__dirname, '../../../tools/bctl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

/** The active desktop's terminals as text (xterm draws to a canvas). */
const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${active} .inline-pty .xterm`);

const readText = (path: string) => (existsSync(path) ? readFileSync(path, 'utf8').replace(/^﻿/, '').trim() : '');

async function lens(page: Page, id: 'inbox' | 'projects' | 'sessions'): Promise<void> {
  const tab = desktopSidebar(page).locator(`[data-testid="rail-lenses"] [data-lens="${id}"]`);
  await expect(tab).toBeVisible({ timeout: 15_000 });
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
}

test.describe('review panels', () => {
  test.setTimeout(300_000);

  test('a waiting panel is listed, answered from the list, archived, and still archived after a reload', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    const id = `rv-${token}`;
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-review-e2e-${token}-`));
    const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
    const out = join(dir, 'answer.txt');

    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    const askTab = (await tabs(page).count()) - 1;
    await addDesktop(page);
    const otherTab = (await tabs(page).count()) - 1;
    await tabs(page).nth(askTab).click();
    await expect(tabs(page).nth(askTab)).toHaveClass(/active/, { timeout: 10_000 });
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

    // ---- the asking program: a pwsh tile running bctl with the tile's own identity ----------
    const initial = await processTabs(page).count();
    const script = Buffer.from(`$bc = ${psQuote(bc)}; Write-Output 'asker-${token}'`, 'utf16le').toString('base64');
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
    await textarea(page).press('Enter');
    await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the tile did not open' })
      .toBeGreaterThan(Math.max(initial, 1));
    const asker = terminals(page).last();
    await expect.poll(() => screens(page), { timeout: 30_000, message: 'the tile never ran its script' })
      .toContain(`asker-${token}`);
    await typeIn(page, asker, `& $bc surface ask ${id} 'Ship the migration ${token}?' --title 'Review ${token}' `
      + `--wait 180 | Set-Content ${psQuote(out)}`);

    // A question is a post (post-placement.ts): it never renders among the terminals. The tile that asked carries
    // only a marker; the card itself lives in the desktop's post column, opened by a click (marker, Inbox, rail).
    const marker = page.locator(`${active} [data-testid="post-marker"]`);
    await expect(marker, 'the tile that asked shows no marker').toHaveAccessibleName(/^Asks you something: /, { timeout: 45_000 });
    const card = page.locator(`[data-testid="notice-column"] [data-testid="surface-${id}"]`);
    await expect(page.locator(`${active} [data-testid="surface-${id}"]`), 'the panel was drawn among the terminals').toHaveCount(0);

    // ---- listed: the Inbox's Needs you, and the Projects lens's Reviews ----------------------------
    await lens(page, 'inbox');
    const inboxRow = desktopSidebar(page).locator(`[data-testid="inbox-needs"] [data-inbox-key$=":${id}"]`);
    await expect(inboxRow, 'the waiting panel never reached the Inbox').toBeVisible({ timeout: 30_000 });
    await expect(inboxRow).toContainText(`Review ${token}`);
    await expect(inboxRow).toContainText('waiting for your answer');

    await lens(page, 'projects');
    const pending = desktopSidebar(page).locator(`[data-testid="review-pending"][data-surface-id="${id}"]`);
    await expect(pending, 'the waiting panel never reached the Projects list').toBeVisible({ timeout: 15_000 });

    // ---- opened from the list, from another desktop: in THAT desktop's column, which stays in front -----
    // (post-open.ts: a post opens on the desktop the user is looking at; the card's owner link brings the tile
    // forward when they want it. The desktop tabs are the Desktops lens's panel, so each switch goes through it.)
    await lens(page, 'sessions');
    await tabs(page).nth(otherTab).click();
    await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
    await expect(page.locator(`${active} [data-testid="surface-${id}"]`)).toHaveCount(0);
    await lens(page, 'projects');
    await pending.click();
    await expect(card, 'the list did not open the panel in the post column').toBeVisible({ timeout: 15_000 });
    await lens(page, 'sessions');
    await expect(tabs(page).nth(otherTab)).toHaveClass(/active/);
    await lens(page, 'projects');

    // ---- answered: the command gets exactly what it always got ---------------------------------
    const approve = page.getByTestId('notice-column').getByRole('button', { name: 'Approve' });
    await approve.click();
    await expect.poll(() => readText(out), { timeout: 60_000, message: 'the answer never reached bctl' }).toBe('approve');

    // ---- off the active list and the strip; into the archive -----------------------------------
    await expect(pending).toHaveCount(0, { timeout: 15_000 });
    // The column keeps the answered post (it says what was answered), and its card takes no second answer.
    await expect(approve, 'an answered panel still takes an answer').toHaveCount(0, { timeout: 15_000 });
    const archivedRow = (p: Page) => desktopSidebar(p).locator(`[data-testid="review-archived"][data-surface-id="${id}"]`);
    // Earlier runs' reviews are archived too (the daemon keeps them), so unfold every project's.
    const openArchive = async (p: Page) => {
      await expect.poll(async () => {
        if ((await archivedRow(p).count()) > 0) return true;
        // Always the first one still folded: an unfolded one leaves this list, so a position in it does not stay valid.
        const folded = desktopSidebar(p).locator('[data-testid="review-archive-toggle"][aria-expanded="false"]');
        for (let left = await folded.count(); left > 0; left--) await folded.first().click();
        return (await archivedRow(p).count()) > 0;
      }, { timeout: 30_000, message: 'the answered panel is not in the archive' }).toBe(true);
    };
    await openArchive(page);
    await expect(archivedRow(page)).toHaveAttribute('data-outcome', 'submitted');

    // ---- a reload reads the archive back from the daemon -----------------------------------------
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await lens(page, 'projects');
    await openArchive(page);
    await expect(archivedRow(page)).toHaveAttribute('data-outcome', 'submitted');
    await expect(desktopSidebar(page).locator(`[data-testid="review-pending"][data-surface-id="${id}"]`)).toHaveCount(0);
    // Not back among the terminals, and nothing takes a second answer. (The post column, if it was left open,
    // still shows the answered post: "You answered … Approve".)
    await expect(page.locator(`[data-testid="surface-${id}"]:not([data-testid="notice-column"] *)`)).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Approve' })).toHaveCount(0);

    // ---- read-only: what was asked, and what was answered --------------------------------------
    await archivedRow(page).click();
    const viewer = desktopSidebar(page).getByTestId('review-viewer');
    await expect(viewer).toBeVisible({ timeout: 15_000 });
    await expect(viewer.getByTestId(`archived-surface-${id}`)).toContainText(`Ship the migration ${token}?`, { timeout: 15_000 });
    await expect(viewer.getByTestId('review-answer')).toContainText('Approve');
    await expect(viewer.getByRole('button', { name: 'Approve' })).toHaveCount(0);
  });
});
