// e2e: linux
/**
 * The phone's file browser, viewer and editor (docs/design/web-client/DESIGN.md, "Files"), at a phone viewport against
 * the dev backend.
 *
 * A plain program stands in a folder of real files (it `chdir`s there, then prints a file's absolute path and waits).
 * On the phone, with Transfer files and Full terminal (`?scopes=files,terminal`, what Settings › Remote access grants):
 *  - Files › Browse files opens where the terminal stands (Linux: the host reads the program's working directory;
 *    a host with no /proc opens at home), folders first;
 *  - the printed path opens from the link sheet, in its folder;
 *  - a large file opens cut ON THE HOST with "Showing the first … of …" and no Edit; an image shows inline; a binary
 *    file says so; a subfolder opens and Up comes back;
 *  - a text file is edited and saved, and the bytes on disk are the edit;
 *  - a save after the file changed on disk is REFUSED, says so, keeps the draft, and Reload shows the disk's version;
 *  - an unsaved draft survives a reload of the page.
 *
 * The web host's gate (a save needs Full terminal as well as Transfer files) is `FileTransferGateTests`; the relay and
 * the daemon's version check are `FileTransferHandlerTests`; the store's rules are `file-browser.test.ts`.
 */

import { test, expect, devices, type Page, type Browser, type Locator } from '@playwright/test';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, isWindows, runCommand, waitForSession } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const SHOTS = process.env.BEAGLE_E2E_SHOT_DIR;

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

// A 2x2 PNG (red, green / blue, white).
const PNG = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEklEQVR4nGP4z8DAAMIM/4EAAB/uBfsL2WiLAAAAAElFTkSuQmCC',
  'base64'
);

interface Rig {
  token: string;
  dir: string;
  notes: string;
}

const temps: TestTempDir[] = [];
test.afterEach(async () => {
  await closeAllSessions().catch(() => {});
  // After the sessions: the program a terminal ran lives in it, or writes there.
  for (const d of temps.splice(0)) {
    try { d.dispose(); } catch { /* a program still exiting holds it on Windows; the run's root goes with the run */ }
  }
});

function makeFolder(): Rig {
  const token = randomUUID().slice(0, 8);
  const tmp = testTempDir('mobileview');
  temps.push(tmp);
  const dir = tmp.path.replace(/\\/g, '/');
  const notes = `${dir}/notes-${token}.md`;
  writeFileSync(notes, `# Notes ${token}\n\nfirst line\n`);
  writeFileSync(`${dir}/big.log`, 'log line 0123456789\n'.repeat(55_000)); // ~1.0 MB
  writeFileSync(`${dir}/shot.png`, PNG);
  writeFileSync(`${dir}/blob.bin`, Buffer.from([0x7f, 0x45, 0x4c, 0x46, 0, 0, 0, 1, 2, 3, 0, 0]));
  mkdirSync(`${dir}/sub`);
  writeFileSync(`${dir}/stand.js`, [
    `process.chdir(${JSON.stringify(dir)});`,
    `process.stdout.write('wrote ${notes} ok-${token}\\r\\n');`,
    'setInterval(() => {}, 1 << 30);',
    ''
  ].join('\n'));
  return { token, dir, notes };
}

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto('/m/?scopes=files,terminal');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

async function startProgram(page: Page, rig: Rig): Promise<void> {
  await closeAllSessions();
  await waitForSession(page, '/?auto-session');
  await runCommand(page, `node '${rig.dir}/stand.js'`);
  await expect(page.locator(`${ACTIVE} .xterm`).filter({ hasText: `ok-${rig.token}` }).first()).toBeVisible({ timeout: 30_000 });
}

async function openTerminal(phone: Page, rig: Rig): Promise<Locator> {
  await phone.getByTestId('mobile-refresh').tap();
  await phone.getByTestId('mobile-tab-terminals').tap();
  const card = phone.getByTestId('mobile-terminal-card').filter({ hasText: /node/i }).first();
  await expect(card, 'the program never reached the Terminals tab').toBeVisible({ timeout: 30_000 });
  await card.tap();
  const view = phone.getByTestId('terminal-view');
  await expect(view.getByTestId('watch-screen')).toContainText(`ok-${rig.token}`, { timeout: 30_000 });
  return view;
}

/** Opens the file the program printed, from the screen's Links list: the host resolves it, the viewer shows it. */
async function openPrinted(phone: Page, view: Locator, rig: Rig): Promise<Locator> {
  await view.getByTestId('watch-links').tap();
  await phone.getByTestId('links-sheet').getByTestId('links-sheet-item').filter({ hasText: `notes-${rig.token}.md` }).first().tap();
  await phone.getByTestId('path-sheet').getByTestId('path-sheet-open').tap();
  const browser = phone.getByTestId('mobile-file-browser');
  await expect(browser.getByTestId('file-viewer-name')).toHaveText(`notes-${rig.token}.md`, { timeout: 30_000 });
  await expect(browser.getByTestId('mobile-code-view')).toContainText('first line', { timeout: 30_000 });
  return browser;
}

/** Puts the caret at the very start of the editor and types `text` there. */
async function typeAtStart(phone: Page, browser: Locator, text: string): Promise<void> {
  const code = browser.getByTestId('mobile-code-view');
  await expect(code).toHaveAttribute('data-editable', 'true');
  await code.locator('.cm-line').first().tap();
  await code.locator('.cm-content').evaluate((el) => {
    // The first position of the document, whatever the tap chose.
    const range = document.createRange();
    range.setStart(el.querySelector('.cm-line')!.firstChild ?? el.querySelector('.cm-line')!, 0);
    range.collapse(true);
    const sel = window.getSelection()!;
    sel.removeAllRanges();
    sel.addRange(range);
  });
  await phone.keyboard.type(text);
}

/** The folder the browser shows, with `/` separators (a Windows host answers with `\`). */
async function shownFolder(browser: Locator): Promise<string> {
  return ((await browser.getByTestId('file-browser-path').textContent()) ?? '').replace(/\\/g, '/');
}

async function shoot(phone: Page, name: string, testInfo: { outputPath(p: string): string }): Promise<void> {
  await phone.screenshot({ path: testInfo.outputPath(name) });
  if (SHOTS) await phone.screenshot({ path: join(SHOTS, name) });
}

test.describe('mobile file viewer', () => {
  test.setTimeout(240_000);

  test('browse → open → view (cut, image, binary) → edit → save', async ({ page, browser: pw, baseURL }, testInfo) => {
    const rig = makeFolder();
    await startProgram(page, rig);
    const phone = await openPhone(pw, baseURL);
    try {
      const view = await openTerminal(phone, rig);

      // ---- Files › Browse files: where the terminal stands -------------------------------------------------
      await view.getByTestId('terminal-files').tap();
      await phone.getByTestId('mobile-files-sheet').getByTestId('mobile-files-browse').tap();
      const browser = phone.getByTestId('mobile-file-browser');
      await expect(browser).toBeVisible();
      await expect(browser.getByTestId('file-browser-path')).not.toHaveText('', { timeout: 30_000 });
      if (!isWindows) {
        // The host read where the program is working: the folder it chdir'd into.
        await expect(browser.getByTestId('file-browser-path')).toHaveText(rig.dir);
        const names = browser.getByTestId('file-browser-entry');
        await expect(names.first()).toHaveAttribute('data-name', 'sub');
        await expect(browser.locator('[data-testid="file-browser-entry"][data-name$=".md"]')).toHaveCount(1);
        const row = await names.first().boundingBox();
        expect(row?.height ?? 0, 'a touch target').toBeGreaterThanOrEqual(44);
        await shoot(phone, 'phone-files-list-portrait.png', testInfo);
      }
      await browser.getByTestId('file-browser-close').tap();
      await expect(browser).toHaveCount(0);

      // ---- a printed path opens in its folder (on every host: the path is absolute) --------------------------
      await openPrinted(phone, view, rig);
      await expect(browser.getByTestId('file-viewer-edit')).toBeVisible();
      await browser.getByTestId('file-viewer-back').tap();
      await expect.poll(() => shownFolder(browser)).toBe(rig.dir);

      // A subfolder, and Up.
      await browser.locator('[data-testid="file-browser-entry"][data-name="sub"]').tap();
      await expect(browser.getByTestId('file-browser-empty')).toBeVisible({ timeout: 15_000 });
      await browser.getByTestId('file-browser-up').tap();
      await expect.poll(() => shownFolder(browser), { timeout: 15_000 }).toBe(rig.dir);

      // ---- a large file: cut on the host, and said -------------------------------------------------------
      await browser.locator('[data-testid="file-browser-entry"][data-name="big.log"]').tap();
      await expect(browser.getByTestId('file-viewer-truncated')).toHaveText(/^Showing the first 512\.0 KB of 1\.0 MB\./, { timeout: 30_000 });
      await expect(browser.getByTestId('mobile-code-view')).toContainText('log line 0123456789');
      await expect(browser.getByTestId('file-viewer-edit')).toHaveCount(0);
      await browser.getByTestId('file-viewer-back').tap();

      // ---- an image, inline -----------------------------------------------------------------------------
      await browser.locator('[data-testid="file-browser-entry"][data-name="shot.png"]').tap();
      const image = browser.getByTestId('file-viewer-image');
      await expect(image).toBeVisible({ timeout: 30_000 });
      expect(await image.evaluate((c: HTMLCanvasElement) => [c.width, c.height])).toEqual([2, 2]);
      await browser.getByTestId('file-viewer-back').tap();

      // ---- a binary file says so --------------------------------------------------------------------------
      await browser.locator('[data-testid="file-browser-entry"][data-name="blob.bin"]').tap();
      await expect(browser.getByTestId('file-viewer-binary')).toContainText('binary file', { timeout: 30_000 });
      await browser.getByTestId('file-viewer-back').tap();

      // ---- edit and save --------------------------------------------------------------------------------
      await browser.locator(`[data-testid="file-browser-entry"][data-name="notes-${rig.token}.md"]`).tap();
      await expect(browser.getByTestId('mobile-code-view')).toContainText('first line', { timeout: 30_000 });
      await shoot(phone, 'phone-file-view-portrait.png', testInfo);
      await browser.getByTestId('file-viewer-edit').tap();
      await typeAtStart(phone, browser, `edited-${rig.token} `);
      await expect(browser.getByTestId('file-viewer-dirty')).toBeVisible();
      await shoot(phone, 'phone-file-edit-portrait.png', testInfo);
      await phone.setViewportSize({ width: 844, height: 390 });
      await expect(browser.getByTestId('file-editor-save')).toBeInViewport();
      await shoot(phone, 'phone-file-edit-landscape.png', testInfo);
      await browser.getByTestId('file-editor-save').tap();
      await expect(browser.getByTestId('file-editor-status')).toHaveText('Saved.', { timeout: 30_000 });
      expect(readFileSync(rig.notes, 'utf8')).toBe(`edited-${rig.token} # Notes ${rig.token}\n\nfirst line\n`);
      await browser.getByTestId('file-viewer-back').tap();
      await expect.poll(() => shownFolder(browser)).toBe(rig.dir);
      await shoot(phone, 'phone-files-list-landscape.png', testInfo);
    } catch (error) {
      console.log(`[mobile viewer] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });

  test('a save after the file changed on disk is refused and offers Reload; a draft survives a page reload', async ({ page, browser: pw, baseURL }, testInfo) => {
    const rig = makeFolder();
    await startProgram(page, rig);
    const phone = await openPhone(pw, baseURL);
    try {
      let view = await openTerminal(phone, rig);
      let browser = await openPrinted(phone, view, rig);
      await browser.getByTestId('file-viewer-edit').tap();
      await typeAtStart(phone, browser, `mine-${rig.token} `);
      await expect(browser.getByTestId('file-viewer-dirty')).toBeVisible();

      // ---- the page goes away and comes back: the draft is kept ------------------------------------------
      // The draft is written down shortly after typing stops.
      await expect.poll(() => phone.evaluate(() => localStorage.getItem('beagleterm.mobile.fileDrafts.v1') ?? ''), { timeout: 10_000 })
        .toContain(`mine-${rig.token}`);
      await phone.reload();
      await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      view = await openTerminal(phone, rig);
      await view.getByTestId('terminal-files').tap();
      await phone.getByTestId('mobile-files-sheet').getByTestId('mobile-files-browse').tap();
      browser = phone.getByTestId('mobile-file-browser');
      const draft = browser.getByTestId('file-browser-draft');
      await expect(draft).toContainText(`notes-${rig.token}.md`, { timeout: 30_000 });
      await draft.tap();
      await expect(browser.getByTestId('file-editor-status')).toContainText('Your unsaved changes were kept', { timeout: 30_000 });
      await expect(browser.getByTestId('mobile-code-view')).toContainText(`mine-${rig.token}`);

      // ---- someone else changes the file; the phone's save is refused -----------------------------------
      writeFileSync(rig.notes, `changed at the computer ${rig.token}\n`);
      await browser.getByTestId('file-editor-save').tap();
      const conflict = browser.getByTestId('file-editor-conflict');
      await expect(conflict).toContainText('This file changed on disk since you opened it. Your changes have not been saved.', { timeout: 30_000 });
      expect(readFileSync(rig.notes, 'utf8'), 'the other change was not overwritten').toBe(`changed at the computer ${rig.token}\n`);
      await expect(browser.getByTestId('mobile-code-view')).toContainText(`mine-${rig.token}`);
      await expect(browser.getByTestId('file-editor-save')).toBeDisabled();
      await shoot(phone, 'phone-file-conflict-portrait.png', testInfo);

      // ---- Reload: the file as it is now, the draft gone ---------------------------------------------------
      await conflict.getByTestId('file-editor-reload').tap();
      await expect(conflict).toHaveCount(0, { timeout: 30_000 });
      await expect(browser.getByTestId('mobile-code-view')).toContainText(`changed at the computer ${rig.token}`);
      await expect(browser.getByTestId('file-viewer-edit')).toBeVisible();
      await browser.getByTestId('file-viewer-back').tap();
      await expect(browser.getByTestId('file-browser-drafts')).toHaveCount(0);
    } catch (error) {
      console.log(`[mobile viewer] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });
});
