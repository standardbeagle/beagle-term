// e2e: linux
/**
 * The desktop's link menu and "Save to computer" (link-actions.ts, the model the phone's link sheet shares;
 * transfer:download; an editor's unsaved text: files:saveLocal), on the computer's own session server.
 *
 *  - Right-clicking a printed file path offers what the terminal can do with it — Open in viewer, Open in editor,
 *    Save to this computer, Copy path, Insert path at prompt, Reveal in file tree — and right-clicking an address
 *    offers both places a page opens plus Copy link address.
 *  - The keyboard reaches the same menu: Shift+F10 in the terminal lists the screen's links, paths among them.
 *  - Save to this computer writes the file into this computer's Downloads folder and the toast says where.
 *  - The viewer saves the file it shows; the editor with unsaved edits asks which one to save, and saves that one.
 *  - Reveal in file tree shows the tree, opened down to the file.
 *  - A touch-first display (pointer: coarse) gets a visible links button that opens the same menu.
 */

import { test, expect, type Page } from '@playwright/test';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden) ';
const menu = (page: Page) => page.locator('[role="menu"]');

/** Viewport pixel of the middle of the first cell of `needle` in the inline terminal showing it, or null. */
async function cellOf(page: Page, needle: string): Promise<{ x: number; y: number } | null> {
  return page.evaluate(({ selector, needle }) => {
    for (const el of [...document.querySelectorAll(selector)].reverse()) {
      const term = (el as HTMLElement & {
        __beagleXterm?: {
          cols: number; rows: number;
          buffer: { active: { length: number; viewportY: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } };
        };
      }).__beagleXterm;
      const screen = el.querySelector('.xterm-screen');
      if (!term || !screen) continue;
      const b = term.buffer.active;
      for (let i = b.length - 1; i >= 0; i--) {
        const col = b.getLine(i)?.translateToString(true).indexOf(needle) ?? -1;
        if (col < 0) continue;
        const row = i - b.viewportY;
        if (row < 0 || row >= term.rows) return null;
        const r = screen.getBoundingClientRect();
        const w = r.width / term.cols, h = r.height / term.rows;
        return { x: r.left + (col + 0.5) * w, y: r.top + (row + 0.5) * h };
      }
    }
    return null;
  }, { selector: `${active}.inline-pty .xterm`, needle });
}

/** What is under a point, for a failure's trace: the element, its classes, and its ancestors' up to the terminal. */
async function under(page: Page, at: { x: number; y: number }): Promise<string> {
  return page.evaluate(({ x, y }) => {
    const out: string[] = [];
    for (let el = document.elementFromPoint(x, y); el && out.length < 6; el = el.parentElement) {
      out.push(`${el.tagName.toLowerCase()}.${[...el.classList].join('.')}`);
    }
    return out.join(' < ');
  }, at);
}

const probes: string[] = [];

/** Hovers `needle` until xterm takes it for a link, then right-clicks it. */
async function rightClick(page: Page, needle: string) {
  await expect.poll(async () => {
    const at = await cellOf(page, needle);
    if (!at) return false;
    // From outside the terminal: xterm reports a link when the pointer ENTERS it.
    await page.mouse.move(1, 1);
    await page.mouse.move(at.x + 4, at.y);
    await page.mouse.move(at.x + 8, at.y);
    const hit = (await page.locator(`${active}.inline-pty .xterm-cursor-pointer`).count()) > 0;
    if (!hit) probes.push(`${needle} @${Math.round(at.x)},${Math.round(at.y)}: ${await under(page, { x: at.x + 8, y: at.y })}`);
    return hit;
  }, { timeout: 10_000, message: `${needle} is not a link` }).toBe(true);
  const at = (await cellOf(page, needle))!;
  await page.mouse.click(at.x + 8, at.y, { button: 'right' });
}

/** The file a "Saved …" toast names (`<name> is in <folder>.`); removed by the caller. */
async function savedFile(page: Page, title: string): Promise<string> {
  const toast = page.locator('.toast').filter({ hasText: title }).last();
  await expect(toast, `no "${title}" toast`).toBeVisible({ timeout: 20_000 });
  const text = (await toast.locator('.toast-message').innerText()).trim();
  const m = /^(.*) is in (.*)\.$/.exec(text);
  expect(m, `toast said: ${text}`).not.toBeNull();
  // Dismissed, so it covers nothing the next step clicks.
  await toast.locator('.toast-close').click();
  await expect(page.locator('.toast').filter({ hasText: title })).toHaveCount(0);
  return join(m![2], m![1]);
}

test.describe('desktop link menu and save to computer', () => {
  test.setTimeout(180_000);

  test('right click, Shift+F10, Save to computer from the menu, the viewer and the editor, and Reveal', async ({ page }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-link-menu-${token}-`));
    const note = join(dir, `note-${token}.md`).replace(/\\/g, '/');
    writeFileSync(note, `# found-${token}\nsecond line\n`);
    const script = join(dir, 'links.js');
    writeFileSync(script, [
      // Relative, as a build or an agent prints it: the host resolves it against where the program runs. A long
      // absolute temp path would wrap across rows, which the cell lookup below does not follow.
      // Below the block's header, which shows on hover over the terminal's first rows.
      `process.stdout.write('start\\r\\n\\r\\n');`,
      `process.stdout.write('file ./note-${token}.md:2 here\\r\\n');`,
      `process.stdout.write('see https://example.com/menu-${token} now ok-${token}\\r\\n');`,
      'setInterval(() => {}, 1 << 30);',
      ''
    ].join('\n'));
    const saved: string[] = [];
    // What crossed the wire for a save, and what the page said: printed when the test fails.
    const trace: string[] = [];
    page.on('websocket', (ws) => {
      ws.on('framesent', (f) => { if (/saveLocal|transfer:/.test(String(f.payload))) trace.push(`>> ${String(f.payload).slice(0, 400)}`); });
      ws.on('framereceived', (f) => { if (/saveLocal|transfer:/.test(String(f.payload))) trace.push(`<< ${String(f.payload).slice(0, 400)}`); });
    });
    page.on('console', (m) => { if (m.type() === 'error') trace.push(`console: ${m.text().slice(0, 400)}`); });
    page.on('pageerror', (e) => trace.push(`pageerror: ${e.message}`));

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `cd '${dir.replace(/\\/g, '/')}'`);
    await runCommand(page, `node '${script}'`);
    await expect(page.locator(`${active}.xterm`).filter({ hasText: `ok-${token}` }).first()).toBeVisible({ timeout: 30_000 });

    try {
      // ---- right click on an address: both places, and copy ----------------------------------------------
      await rightClick(page, `https://example.com/menu-${token}`);
      await expect(menu(page).locator('.context-menu-item')).toHaveCount(3);
      await expect(page.getByTestId('link-menu-copy-link')).toHaveText('Copy link address');
      await page.keyboard.press('Escape');
      await expect(menu(page)).toHaveCount(0);

      // ---- right click on a path: what the terminal can do with it ----------------------------------------
      await rightClick(page, `note-${token}.md`);
      await expect(menu(page)).toBeVisible();
      // The right click is the menu's: it does not also open the path (xterm activates a link on any button's
      // mouseup, which opened the viewer under the menu and took the terminal's focus).
      await expect(page.locator('.viewer-overlay')).toHaveCount(0);
      await expect(menu(page).locator('.context-menu-item')).toHaveText([
        'Open in viewer', 'Open in panel beside', 'Open in editor', 'Open its folder in panel',
        'Save to this computer', 'Copy path', 'Insert path at prompt', 'Reveal in file tree'
      ]);
      await page.screenshot({ path: testInfo.outputPath('desktop-path-menu.png') });
      await page.getByTestId('link-menu-save-local').click({ timeout: 15_000 });
      const fromMenu = await savedFile(page, 'Saved to this computer');
      saved.push(fromMenu);
      expect(readFileSync(fromMenu, 'utf8')).toBe(`# found-${token}\nsecond line\n`);

      // ---- the keyboard: Shift+F10 lists the screen's links, then the chosen one's menu --------------------
      // Into the terminal that shows the links, on plain text below its first rows: the pointer over the first rows
      // shows the block's header, which takes the click (and the focus) instead of the terminal.
      const plain = (await cellOf(page, 'here'))!;
      await page.mouse.click(plain.x, plain.y);
      await page.keyboard.press('Shift+F10');
      const picks = page.getByTestId('link-menu-pick');
      await expect(picks.filter({ hasText: `note-${token}.md:2` })).toHaveCount(1);
      await expect(picks.filter({ hasText: `https://example.com/menu-${token}` })).toHaveCount(1);
      await picks.filter({ hasText: `note-${token}.md:2` }).click({ timeout: 15_000 });
      await page.getByTestId('link-menu-open-viewer').click({ timeout: 15_000 });
      await expect(page.getByTestId('viewer-save')).toBeVisible({ timeout: 15_000 });
      await expect(page.getByRole('heading', { name: `found-${token}` })).toBeVisible();

      // ---- the viewer saves the file it shows ---------------------------------------------------------------
      await page.getByTestId('viewer-save').click({ timeout: 15_000 });
      const fromViewer = await savedFile(page, 'Saved to this computer');
      saved.push(fromViewer);
      expect(readFileSync(fromViewer, 'utf8')).toBe(`# found-${token}\nsecond line\n`);
      await page.keyboard.press('Escape');

      // ---- the editor: with unsaved edits, the menu says which one is saved ----------------------------------
      await rightClick(page, `note-${token}.md`);
      await page.getByTestId('link-menu-open-editor').click({ timeout: 15_000 });
      const editor = page.locator('.file-editor').last();
      await expect(editor.locator('.cm-content')).toContainText(`found-${token}`, { timeout: 15_000 });
      await editor.locator('.cm-content').click({ timeout: 15_000 });
      await page.keyboard.press('Control+End');
      await page.keyboard.type(`edited-${token}`, { delay: 5 });
      await editor.getByTestId('editor-save-local').click({ timeout: 15_000 });
      await expect(page.getByTestId('editor-save-local-buffer')).toHaveText('Your edits (as on screen, unsaved)');
      await expect(page.getByTestId('editor-save-local-disk')).toHaveText('The file on disk (without your edits)');
      await page.screenshot({ path: testInfo.outputPath('desktop-editor-save-local.png') });
      await page.getByTestId('editor-save-local-buffer').click({ timeout: 15_000 });
      const buffer = await savedFile(page, 'Saved your edits to this computer');
      saved.push(buffer);
      expect(readFileSync(buffer, 'utf8')).toContain(`edited-${token}`);
      await editor.getByTestId('editor-save-local').click({ timeout: 15_000 });
      await page.getByTestId('editor-save-local-disk').click({ timeout: 15_000 });
      const disk = await savedFile(page, 'Saved the file on disk to this computer');
      saved.push(disk);
      expect(readFileSync(disk, 'utf8')).toBe(`# found-${token}\nsecond line\n`);
      // The file on the host was never written.
      expect(readFileSync(note, 'utf8')).toBe(`# found-${token}\nsecond line\n`);
      // Close it, unsaved edits and all (the editor asks first).
      page.once('dialog', (d) => void d.accept());
      await editor.locator('.close-btn').click({ timeout: 15_000 });
      await expect(editor).toHaveCount(0);

      // ---- reveal in file tree --------------------------------------------------------------------------------
      await rightClick(page, `note-${token}.md`);
      await page.getByTestId('link-menu-reveal').click({ timeout: 15_000 });
      const row = page.locator(`${active}.filetree [data-testid="filetree-row"][data-path$="note-${token}.md"]`);
      await expect(row).toBeVisible({ timeout: 20_000 });
      await expect(row).toHaveClass(/revealed/);
    } catch (error) {
      console.log(`[link menu] trace:\n${trace.join('\n')}\n[link menu] probes:\n${probes.slice(-4).join('\n')}`);
      throw error;
    } finally {
      for (const f of saved) if (existsSync(f)) rmSync(f, { force: true });
      await page.keyboard.press('Escape').catch(() => {});
      await closeAllSessions();
    }
  });

  test('a touch-first display gets a visible links button that opens the same menu', async ({ page }) => {
    // pointer: coarse — a tablet, or a touch screen with no mouse (the media query, not the user agent).
    await page.addInitScript(() => {
      const real = window.matchMedia.bind(window);
      window.matchMedia = (q: string) => (q === '(pointer: coarse)'
        ? ({ matches: true, media: q, onchange: null, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false } as MediaQueryList)
        : real(q));
    });
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-link-touch-${token}-`));
    const note = join(dir, `touch-${token}.txt`).replace(/\\/g, '/');
    writeFileSync(note, `touch ${token}\n`);
    const script = join(dir, 'links.js');
    writeFileSync(script, [
      `process.stdout.write('file ${note} and https://example.com/touch-${token} ok-${token}\\r\\n');`,
      'setInterval(() => {}, 1 << 30);',
      ''
    ].join('\n'));

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `node '${script}'`);
    await expect(page.locator(`${active}.xterm`).filter({ hasText: `ok-${token}` }).first()).toBeVisible({ timeout: 30_000 });
    try {
      const button = page.locator(`${active}[data-testid="pty-links-button"]`).last();
      await expect(button).toBeVisible();
      await button.click();
      const picks = page.getByTestId('link-menu-pick');
      await expect(picks).toHaveCount(2);
      await picks.filter({ hasText: `touch-${token}.txt` }).click();
      await expect(page.getByTestId('link-menu-open-viewer')).toBeVisible();
      await expect(page.getByTestId('link-menu-save-local')).toBeVisible();
    } finally {
      await page.keyboard.press('Escape').catch(() => {});
      await closeAllSessions();
    }
  });
});
