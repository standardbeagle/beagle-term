// e2e: windows: failed on the Linux tier (run 2026-12-13), cause not yet known; investigate before moving
/**
 * One model of what waits on the user (docs/design/shared-attention.md): a question or a consent prompt is ONE
 * record in the session server, every client renders it, and answering it on any client clears it on every other.
 *
 * Three clients against one backend: two desktop windows (separate browser contexts, so two pages with their own
 * stores — what a second BeagleTerm window is) and a phone (an iPhone 13 viewport on the mobile shell, as in
 * mobile-inbox.spec.ts). The asker is a pwsh tile in window A running bctl with the tile's own identity
 * (`surface ask`, which waits on the answer); a second tile is the terminal a consent is asked about.
 *
 *   1. A question answered in window A: gone from window B and from the phone's Needs you.
 *   2. A question answered on the phone: gone from both windows.
 *   3. A consent prompt (`term send --force user` on a terminal the window holds) allowed in window B: gone from
 *      window A and from the phone, which sees it clear although it may not answer it here.
 *
 * "Gone" is asserted with a short bound (CLEARS_WITHIN): the daemon broadcasts the settled state the moment it is
 * answered, so anything slower is a client that waited for a reconnect or a re-list to find out.
 */

import { test, expect, devices, type Page, type Browser, type Locator } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, existsSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows } from '../fixtures';
import { openFromMarker } from '../fixtures/questions';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);
/** A settled item leaves every other client within this (the broadcast is immediate; the slack is rendering). */
const CLEARS_WITHIN = 1_500;

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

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

const readText = (path: string) => (existsSync(path) ? readFileSync(path, 'utf8').replace(/^\uFEFF/, '').trim() : '');

/** Opens a pwsh tile running `script` and returns it once it printed `ready`. */
async function openTile(page: Page, script: string, ready: string): Promise<Locator> {
  const before = await processTabs(page).count();
  const encoded = Buffer.from(script, 'utf16le').toString('base64');
  // A new tile takes the desktop's focus, which hides the shell's command line: go back to the shell for the next one.
  if (!(await textarea(page).isVisible())) {
    await processTabs(page).filter({ has: page.getByTestId('console-icon') }).first().click();
    await expect(textarea(page)).toBeVisible({ timeout: 10_000 });
  }
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encoded}`);
  await textarea(page).press('Enter');
  await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the tile did not open' })
    .toBeGreaterThan(before);
  await expect.poll(() => screens(page), { timeout: 30_000, message: `the tile never printed ${ready}` }).toContain(ready);
  return terminals(page).last();
}


/** A UI step that races a clear: the question it acts on can go between being seen and being acted on. */
const RACING_ACTION_MS = 1_000;

/**
 * Opens `p`'s questions queue from the pill, or returns null when no pill is shown (nothing asks). The pill can go
 * between being counted and being pressed — that is the very moment a clear is polled for — and an unbounded press
 * then waited for it until the test timed out, so a poll with a 5 s budget failed "waiting on the predicate" in a
 * window that had already cleared (#448). Each press and wait is bounded, and the pill's absence is the answer.
 */
async function openQueue(p: Page): Promise<Locator | null> {
  const pill = p.getByTestId('questions-pill');
  const queue = p.getByTestId('notice-column');
  for (let attempt = 0; attempt < 3; attempt++) {
    if (await queue.isVisible()) return queue;
    if ((await pill.count()) === 0) return null;
    // The queue opens from its ≡ beside the count where the window has one (the count itself then cycles to the next
    // waiting tile), else from the count. A press that could not land means it went (or something covered it): look
    // again at once.
    const opener = p.getByTestId('questions-queue-open');
    const press = (await opener.count()) > 0 ? opener : pill;
    if (!(await press.click({ timeout: RACING_ACTION_MS }).then(() => true, () => false))) continue;
    if (await queue.waitFor({ state: 'visible', timeout: RACING_ACTION_MS }).then(() => true, () => false)) return queue;
  }
  throw new Error('the questions pill is shown, but pressing it does not open the queue');
}

/** Closes the queue if it is still up (it may have closed itself on the last question going). */
async function closeQueue(queue: Locator): Promise<void> {
  if (await queue.isVisible()) await queue.getByTestId('notice-column-close').click({ timeout: RACING_ACTION_MS }).catch(() => {});
}

/**
 * The window's questions queue (the "? N questions" pill): every question waiting on the user, from every terminal,
 * drawn one at a time. A question asked by a pane that is not in front is answered here, as the user would.
 * `find` opens it on the question whose text has `text` and returns the queue, or null (closing it) when none has.
 */
async function findQuestion(p: Page, text: string): Promise<Locator | null> {
  const queue = await openQueue(p);
  if (!queue) return null;
  const card = queue.locator('[data-testid="post-card"], [data-testid="notice-column-surface"]');
  const shows = async () => (await card.innerText({ timeout: RACING_ACTION_MS }).catch(() => '')).includes(text);
  if (await shows()) return queue;
  // Not the one on screen: walk the panel's list, whose rows say only the titles.
  const position = await queue.getByTestId('notice-column-count').innerText({ timeout: RACING_ACTION_MS }).catch(() => '');
  for (let i = 1; i < Number(/of (\d+)/.exec(position)?.[1] ?? '1'); i++) {
    await queue.getByTestId('notice-column-next').click({ timeout: RACING_ACTION_MS }).catch(() => {});
    if (await shows()) return queue;
  }
  await closeQueue(queue);
  return null;
}

/**
 * Brings the held terminal (the first tile) in front in `p`. A consent is asked ON that terminal: the window draws
 * it with the terminal (a marker opening its card), not in the questions queue.
 */
async function showHeld(p: Page): Promise<void> {
  const desk = p.getByRole('treeitem', { name: /(^|, )Desktop 1,/ });
  if ((await desk.getAttribute('aria-expanded')) === 'false') {
    await desk.focus();
    await p.keyboard.press('ArrowRight');
  }
  // The held terminal and the asker are both called PowerShell: it is the first after the console.
  const held = processTabs(p).filter({ hasNot: p.getByTestId('console-icon') }).first();
  await expect(held).toBeVisible({ timeout: 10_000 });
  await held.click();
}

/** Puts off the dialog that asks the same in front of the whole window, to get at the terminal's own card. */
async function putOff(p: Page): Promise<void> {
  await p.getByTestId('consent-later').click({ timeout: 30_000 });
  await expect(p.getByTestId('consent-dialog')).toHaveCount(0);
}

/** The consent card `p` draws for the held terminal: on the pane, or in the post column its marker opens. */
async function consentIn(p: Page): Promise<Locator> {
  const direct = p.locator(`${active} [data-testid^="surface-beagle-consent-"]`);
  const marker = p.locator(`${active} [data-testid="post-marker"]`);
  await expect(direct.or(marker).first()).toBeAttached({ timeout: 30_000 });
  if ((await direct.count()) > 0) return direct.first();
  await openFromMarker(p, marker.first(), 'which you hold');
  const card = p.locator('[data-testid="post-card"]').filter({ hasText: 'which you hold' });
  await expect(card).toBeVisible({ timeout: 10_000 });
  return card;
}

/** Whether `p` still draws a consent for the held terminal (marker or card). */
const consentShown = (p: Page) => p.locator(`${active} [data-testid^="surface-beagle-consent-"], [data-testid="post-card"]:has-text("which you hold")`);

/** Whether `p`'s questions queue holds a question with `text` (it is left closed). */
async function asks(p: Page, text: string): Promise<boolean> {
  // An error is not an answer: it used to read as "not asked", which is what a clear is polled for.
  const q = await findQuestion(p, text);
  if (q) await closeQueue(q);
  return q !== null;
}
const phoneRow = (phone: Page, section: 'needs' | 'done', surfaceId: string) =>
  phone.getByTestId(`mobile-section-${section}`).locator(`[data-testid="mobile-row"][data-surface-id="${surfaceId}"]`);
const phoneConsent = (phone: Page) => phone.locator('[data-testid="mobile-row"][data-kind="consent"]');

test.describe('shared attention', () => {
  test.setTimeout(360_000);

  test('a question or consent answered on one client clears on every other', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-attention-e2e-${token}-`));
    const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });

    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

    // ---- window A: the terminal a consent will be asked about, and the asker -----------------------
    await openTile(page, `Write-Output "held-id=$env:BEAGLE_PROCESS_ID"; Write-Output 'held-${token}'`, `held-${token}`);
    const heldId = /held-id=(\S+)/.exec(await screens(page))?.[1];
    expect(heldId, 'the held tile did not print its process id').toBeTruthy();
    const asker = await openTile(page, `$bc = ${psQuote(bc)}; Write-Output 'asker-${token}'`, `asker-${token}`);

    // ---- window B and the phone ------------------------------------------------------------------
    const windowB = await (await browser.newContext({ baseURL })).newPage();
    // Window B opens on the same desktop, whose terminal tile is in front: its command line says so instead of
    // "Enter command", so waitForSession's check does not apply. The window is up once it draws that desktop.
    await windowB.goto('/');
    await expect(windowB.locator(`${active} .command-input textarea`)).toBeAttached({ timeout: 30_000 });
    const phone = await openPhone(browser, baseURL);
    const shoot = async (p: Page, name: string) => {
      const path = testInfo.outputPath(`${name}.png`);
      await p.screenshot({ path, fullPage: true }).catch(() => {});
      await testInfo.attach(name, { path, contentType: 'image/png' }).catch(() => {});
    };

    try {
      // ---- 1. answered in window A ---------------------------------------------------------------
      const q1 = `sa1-${token}`;
      const out1 = join(dir, 'answer-1.txt');
      await typeIn(page, asker, `& $bc surface ask ${q1} 'Ship the migration ${token}?' --title 'Review ${token}' `
        + `--wait 180 | Set-Content ${psQuote(out1)}`);
      const ask1 = `Ship the migration ${token}?`;
      await expect.poll(() => asks(page, ask1), { timeout: 45_000, message: 'the question was not asked in window A' }).toBe(true);
      await expect.poll(() => asks(windowB, ask1), { timeout: 30_000, message: 'the question never reached window B' }).toBe(true);
      await expect(phoneRow(phone, 'needs', q1), 'the question never reached the phone').toBeVisible({ timeout: 30_000 });
      await shoot(windowB, 'q1-asked-window-b');

      const inA = await findQuestion(page, ask1);
      expect(inA, 'the question is not in window A\'s queue').not.toBeNull();
      await inA!.getByRole('button', { name: 'Approve' }).click();
      // The queue moves on to any other waiting question (it closes only when none is left): close it, or it covers
      // the asker's terminal.
      if (await inA!.isVisible()) await inA!.getByTestId('notice-column-close').click().catch(() => {});
      const answeredAt = Date.now();
      await expect.poll(() => asks(windowB, ask1), { timeout: 20_000, message: 'answered in A, still asked in B' }).toBe(false);
      console.log(`[shared attention] window B cleared ${Date.now() - answeredAt}ms after the answer in A`);
      await expect(phoneRow(phone, 'needs', q1), 'answered in A, still under Needs you on the phone')
        .toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(phoneRow(phone, 'done', q1)).toBeVisible({ timeout: 5_000 });
      await expect(phoneRow(phone, 'done', q1).getByTestId('mobile-answered')).toContainText('Approve');
      await expect.poll(() => readText(out1), { timeout: 60_000, message: 'the answer never reached bctl' }).toBe('approve');

      // ---- 2. answered on the phone ----------------------------------------------------------------
      // Until the terminal no longer counts as asking, what is typed at it is kept back as meant for the question.
      await expect(processTabs(page).filter({ hasText: 'needs you' })).toHaveCount(0, { timeout: 10_000 });
      const q2 = `sa2-${token}`;
      const out2 = join(dir, 'answer-2.txt');
      await typeIn(page, asker, `& $bc surface ask ${q2} 'Rotate the keys ${token}?' --title 'Keys ${token}' `
        + `--wait 180 | Set-Content ${psQuote(out2)}`);
      const ask2 = `Rotate the keys ${token}?`;
      await expect.poll(() => asks(page, ask2), { timeout: 45_000 }).toBe(true);
      await expect.poll(() => asks(windowB, ask2), { timeout: 30_000 }).toBe(true);
      const asking = phoneRow(phone, 'needs', q2);
      await expect(asking).toBeVisible({ timeout: 30_000 });
      await asking.getByRole('button', { name: 'Approve' }).tap();
      await expect.poll(() => asks(page, ask2), { timeout: 5_000, message: 'answered on the phone, still asked in A' }).toBe(false);
      await expect.poll(() => asks(windowB, ask2), { timeout: 5_000, message: 'answered on the phone, still asked in B' }).toBe(false);
      await expect.poll(() => readText(out2), { timeout: 60_000 }).toBe('approve');

      // ---- 3. a consent prompt, allowed in window B ------------------------------------------------
      const consentOut = join(dir, 'consent.txt');
      await typeIn(page, asker, `& $bc term send ${heldId} --force user -- 'echo consented-${token}' 2>&1 `
        + `| Set-Content ${psQuote(consentOut)}`);
      await expect(phoneConsent(phone), 'the consent prompt never reached the phone').toHaveCount(1, { timeout: 45_000 });
      await shoot(phone, 'consent-asked-phone');
      await putOff(page);
      await showHeld(page);
      await consentIn(page);
      await putOff(windowB);
      await showHeld(windowB);
      const inB = await consentIn(windowB);
      await shoot(windowB, 'consent-asked-window-b');

      await inB.getByRole('button', { name: 'Allow' }).click();
      await expect(phoneConsent(phone), 'allowed in B, still asking on the phone').toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(consentShown(page).filter({ has: page.getByRole('button', { name: 'Allow' }) }), 'allowed in B, still asking in A')
        .toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(page.getByTestId('status-consent-waiting'), 'allowed in B, still waiting in A').toHaveCount(0, { timeout: CLEARS_WITHIN });
      // The held tile is in front in window A (showHeld above).
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'the allowed input never reached the held terminal' })
        .toContain(`consented-${token}`);
    } catch (error) {
      console.log(`[shared attention] window A:\n${(await screens(page).catch(() => '')).slice(-2000)}`);
      console.log(`[shared attention] phone:\n${(await phone.locator('main').innerText().catch(() => '')).slice(-2000)}`);
      await shoot(page, 'failure-window-a');
      await shoot(windowB, 'failure-window-b');
      await shoot(phone, 'failure-phone');
      throw error;
    } finally {
      await phone.context().close().catch(() => {});
      await windowB.context().close().catch(() => {});
      await closeAllSessions().catch(() => {});
    }
  });

  /**
   * A PowerShell console command's prompt is one more item of the same model: answerable from the phone once its
   * host notice is up (ConsolePromptBroker.NoticeAfter, 15s), and closed everywhere by the first answer.
   *
   *   4. A Read-Host answered on the phone: the desktop block closes, the command continues with the value.
   *   5. A PromptForChoice answered on the phone with one tap.
   *   6. A Read-Host -AsSecureString: the phone shows a masked field and, on a page that cannot verify the user (the dev
   *      server has no WebAuthn), refuses to send it; answered on the desktop, the phone's card clears at once. The
   *      phone's own verified road (/api/prompt/answer) is covered by WebApprovalsApiTests and ConsolePromptDaemonTests,
   *      with a software authenticator — a loopback page cannot hold a passkey.
   */
  test('a console prompt is answered on the phone, and the first answer clears it everywhere', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const secret = `s3cret-${randomUUID()}`;
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    const context = await browser.newContext({ ...iphone, baseURL });
    const phone = await context.newPage();
    // Full terminal: answering a shell's prompt is typing into it.
    await phone.goto('/m/?scopes=terminal');
    await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });

    const blocks = page.locator(`${active} .exec-slot:not(.parked) .execution-block`);
    const submit = async (script: string) => {
      const before = await blocks.count();
      await textarea(page).fill(script);
      await textarea(page).press('Enter');
      await expect(blocks).toHaveCount(before + 1, { timeout: 15_000 });
      return blocks.nth(before);
    };
    // A card that drew its prompt (data-prompt-id): one the daemon can read back, so open now, never an old run's.
    const phoneCard = phone.getByTestId('mobile-section-needs').locator('[data-testid="mobile-console-prompt"][data-prompt-id]');
    const shoot = async (p: Page, name: string) => {
      const path = testInfo.outputPath(`${name}.png`);
      await p.screenshot({ path, fullPage: true }).catch(() => {});
      await testInfo.attach(name, { path, contentType: 'image/png' }).catch(() => {});
    };

    try {
      // ---- 4. a plain Read-Host, answered on the phone ---------------------------------------------
      const plain = await submit(`$n = Read-Host 'name-${token}'; 'hel' + "lo-$($n.ToUpperInvariant())"`);
      await expect(plain.getByTestId('console-prompt')).toBeVisible({ timeout: 30_000 });
      await expect(phoneCard, 'the prompt never reached the phone').toHaveCount(1, { timeout: 45_000 });
      await expect(phoneCard).toContainText(`name-${token}`);
      await shoot(phone, 'prompt-on-phone');
      await phoneCard.getByTestId('mobile-console-prompt-field').fill('ada');
      await phoneCard.getByTestId('mobile-console-prompt-send').tap();
      await expect(plain.getByTestId('console-prompt-input'), 'answered on the phone, still asking on the desktop')
        .toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(plain).toContainText('hello-ADA', { timeout: 15_000 });
      await expect(phoneCard, 'answered on the phone, still on the phone').toHaveCount(0, { timeout: 5_000 });

      // ---- 5. a choice, one tap on the phone ---------------------------------------------------------
      const choice = await submit(`$c = $Host.UI.PromptForChoice('Deploy-${token}', 'Go ahead?', @('&Yes', '&No'), 1); 'pic' + "ked-$c"`);
      await expect(choice.getByTestId('console-prompt')).toBeVisible({ timeout: 30_000 });
      await expect(phoneCard).toHaveCount(1, { timeout: 45_000 });
      await phoneCard.getByTestId('mobile-console-prompt-choice').filter({ hasText: /^Yes$/ }).tap();
      await expect(choice).toContainText('picked-0', { timeout: 15_000 });
      await expect(phoneCard).toHaveCount(0, { timeout: 5_000 });

      // ---- 6. a secret: masked on the phone, never sent without verification; the desktop's answer clears it --
      const secure = await submit(
        `$t = Read-Host -AsSecureString 'token-${token}'; $p = [Net.NetworkCredential]::new('', $t).Password; 'le' + "n=$($p.Length)"`);
      const secureInput = secure.getByTestId('console-prompt-secure');
      await expect(secureInput).toBeVisible({ timeout: 30_000 });
      await expect(phoneCard).toHaveCount(1, { timeout: 45_000 });
      const masked = phoneCard.getByTestId('mobile-console-prompt-secret');
      await expect(masked).toHaveAttribute('type', 'password');
      await masked.fill('typed-on-the-phone');
      await phoneCard.getByTestId('mobile-console-prompt-send').tap();
      await expect(phone.getByTestId('mobile-section-needs').locator('[role="alert"]')).toContainText(/on your computer/, { timeout: 5_000 });
      await expect(masked, 'a refused secret stays in the field').toHaveValue('');

      await secureInput.fill(secret);
      await secureInput.press('Enter');
      await expect(phoneCard, 'answered on the desktop, still on the phone').toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(secure).toContainText(`len=${secret.length}`, { timeout: 15_000 });
      await expect(secure.getByTestId('console-prompt-display')).toContainText('[hidden input]');
      expect(await page.content()).not.toContain(secret);
      expect(await phone.content()).not.toContain(secret);
      expect(await phone.content()).not.toContain('typed-on-the-phone');
      // Nor in the history a reload rebuilds the console from (without ?auto-session, which would start another).
      await page.goto('/');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      await expect(page.locator(active)).toContainText(`len=${secret.length}`, { timeout: 30_000 });
      expect(await page.content()).not.toContain(secret);
    } catch (error) {
      console.log(`[shared attention] phone:\n${(await phone.locator('main').innerText().catch(() => '')).slice(-2000)}`);
      await shoot(page, 'prompt-failure-desktop');
      await shoot(phone, 'prompt-failure-phone');
      throw error;
    } finally {
      await context.close().catch(() => {});
      await closeAllSessions().catch(() => {});
    }
  });
});
