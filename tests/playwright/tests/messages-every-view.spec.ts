// e2e: linux and windows: runs bctl.exe there
/**
 * Messages sent to a terminal show in every view until its agent reads them, and read notices leave the lists.
 *
 * Two tiles on desktop 1 run bctl with their own identity: a sender and a reader. What each runs is dropped into a
 * folder it watches, so the test decides when the agent reads its mailbox — the whole point is that nothing else does.
 *
 *   1. Two messages to the reader: the same mark and count in its pane, its rail row, its desktop's row folded and on
 *      the narrow rail, its dock card, its dock icon, a collapsed dock column, and its card on the phone. The other
 *      desktop and the sender show none.
 *   2. The user opens them by mouse, by keyboard and on the phone: who, and the text. Nothing is consumed: the count
 *      stays, also across a reload, and the agent then receives both.
 *   3. The agent reads: every mark goes, the phone's too.
 *   4. Notices: a read one leaves the list once the column moves on and is behind Earlier; a read question stays until
 *      it is dismissed.
 *
 * bctl is built from source (as in question-advance.spec.ts). Screenshots of each view are attached for review.
 */
import { test, expect, devices, type Page, type Locator } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows, desktopSidebar, addDesktop, tabs, selectSessionsLens, sidebar as dock, unfoldActiveDesktop } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';
import { putAllAway } from '../fixtures/questions';
import { dockOpen } from '../fixtures/dock';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const processRows = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const marks = (scope: Page | Locator) => scope.locator('[data-testid="message-mark"]');
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

/** A tile that runs what is dropped into its folder, one file at a time, as itself. */
class Agent {
  row = '';
  id = '';
  private n = 0;
  constructor(readonly dir: string, readonly title: string) {
    mkdirSync(dir, { recursive: true });
  }

  async start(page: Page): Promise<void> {
    const rows = () => processRows(page).evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')!));
    const before = new Set(await rows());
    // A file, not -EncodedCommand: a command as long as a page pushes its pane's controls out of sight.
    const file = join(this.dir, 'agent.ps1');
    writeFileSync(file, [
      `$d = ${psQuote(this.dir)}`,
      `[IO.File]::WriteAllText("$d/id", $env:BEAGLE_PROCESS_ID)`,
      `Write-Host 'ready'`,
      `while ($true) { foreach ($f in (Get-ChildItem $d -Filter *.do | Sort-Object Name)) {`
        + ` $o = (& ([scriptblock]::Create([IO.File]::ReadAllText($f.FullName))) *>&1 | Out-String);`
        + ` Remove-Item $f.FullName; [IO.File]::WriteAllText($f.FullName + '.tmp', $o); Move-Item ($f.FullName + '.tmp') ($f.FullName + 'ne') };`
        + ` Start-Sleep -Milliseconds 150 }`
    ].join('; '));
    if (!(await textarea(page).isVisible())) await processRows(page).filter({ has: page.getByTestId('console-icon') }).first().click();
    await expect(textarea(page)).toBeVisible({ timeout: 10_000 });
    // Forward slashes: a command line is read bash-style, and a backslash there is an escape.
    await textarea(page).fill(`/tile pwsh -NoProfile -File ${file.replace(/\\/g, '/')}`);
    await textarea(page).press('Enter');
    await expect.poll(async () => (await rows()).filter((r) => !before.has(r)).length, { timeout: 30_000, message: `${this.title} did not open` }).toBe(1);
    this.row = (await rows()).find((r) => !before.has(r))!;
    await expect.poll(() => existsSync(join(this.dir, 'id')), { timeout: 60_000, message: `${this.title} never ran` }).toBe(true);
    this.id = readFileSync(join(this.dir, 'id'), 'utf8').trim();
  }

  async run(line: string): Promise<string> {
    const base = join(this.dir, `${String(++this.n).padStart(3, '0')}.do`);
    writeFileSync(`${base}.new`, line);
    renameSync(`${base}.new`, base);
    await expect.poll(() => existsSync(`${base}ne`), { timeout: 60_000, message: `${this.title} never finished: ${line}` }).toBe(true);
    return readFileSync(`${base}ne`, 'utf8');
  }
}

test.describe('messages in every view', () => {
  test.setTimeout(300_000);

  test('an unread message is marked in every view until its agent reads it, and read notices leave the list', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 6);
    const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-mail-'));
    const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
    const repo = mkdtempSync(join(e2eTmpdir(), `bt-mail-${token}-`));
    execFileSync('git', ['init', '-q', repo]);
    const project = repo.split(/[\\/]/).pop()!;
    const ctl = (...args: string[]) => `& ${psQuote(bc)} ${args.map(psQuote).join(' ')}`;
    const shoot = async (p: Page, name: string, of?: Locator) => {
      const path = testInfo.outputPath(`${name}.png`);
      await (of ?? p).screenshot({ path });
      await testInfo.attach(name, { path, contentType: 'image/png' });
    };
    /** A view in the dark and the light theme. */
    const shootBoth = async (p: Page, name: string, of?: Locator) => {
      for (const colorScheme of ['dark', 'light'] as const) {
        await p.emulateMedia({ colorScheme });
        await expect.poll(() => p.evaluate(() => document.documentElement.dataset.appearance)).toBe(colorScheme);
        await shoot(p, `${name}-${colorScheme}`, of);
      }
      await p.emulateMedia({ colorScheme: 'dark' });
    };

    await closeAllSessions();
    await page.emulateMedia({ colorScheme: 'dark' });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    const sender = new Agent(join(dir, 'sender'), 'the sender');
    const reader = new Agent(join(dir, 'reader'), 'the reader');
    const withdrawQuestions = () => reader.run(['which', 'next']
      .map((key, i) => `${ctl('notice', 'withdraw', '--project', repo, '--key', `${key}-${token}`)}; $e${i} = $LASTEXITCODE`)
      .join('; ') + '; "exits=$e0,$e1"');
    const context = await browser.newContext({ ...iphone, baseURL });
    const phone = await context.newPage();

    const desktopRow = (i: number) => tabs(page).nth(i);
    const rowOf = (a: Agent) => page.locator(`[data-testid="process-row"][data-process-id="${a.row}"]`);
    const cardOf = (a: Agent) => dock(page).locator(`[data-testid="dock-card"][data-process-id="${a.row}"]`);
    const phoneCard = phone.getByTestId('mobile-terminal-card');

    try {
      // The terminals' rows are under the open desktop: unfold it first, so each start adds exactly one.
      await selectSessionsLens(page);
      await unfoldActiveDesktop(page);
      await sender.start(page);
      await reader.start(page);
      // The process's own directory, not only PowerShell's: that is where the daemon sees it working.
      await reader.run(`Set-Location ${psQuote(repo)}; [Environment]::CurrentDirectory = ${psQuote(repo)}`);

      // ---- 4. notices first, from another desktop: nobody is looking at the terminal that posts ------------
      await addDesktop(page);
      await expect(tabs(page)).toHaveCount(2);
      await reader.run(ctl('notice', 'post', '--project', repo, '--title', `News ${token}`, '--body', 'It is done.'));
      await reader.run(ctl('notice', 'post', '--project', repo, '--kind', 'action', '--title', `Which ${token}`, '--key', `which-${token}`, '--option', 'a=Alpha', '--option', 'b=Bravo'));
      const lens = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="projects"]');
      await lens.click();
      const projectRow = page.locator('[data-testid="projects-lens"] [data-prow]')
        .filter({ has: page.getByTestId('project-notice-count') }).filter({ hasText: project.slice(0, 10) }).first();
      await expect(projectRow.getByTestId('project-notice-count')).toHaveText('2', { timeout: 45_000 });
      await projectRow.getByTestId('project-notice-count').click();
      const queue = page.getByTestId('project-notices');
      const notice = (title: string) => queue.getByTestId('project-notice').filter({ hasText: title });
      await expect(queue.getByTestId('project-notice')).toHaveCount(2);
      await notice(`News ${token}`).getByTestId('notice-row').click();
      // Read, and on screen in the column: it stays where it is.
      await expect(notice(`News ${token}`)).not.toHaveClass(/unread/);
      await expect(notice(`News ${token}`)).toBeVisible();
      await notice(`Which ${token}`).getByTestId('notice-row').click();
      await expect(notice(`News ${token}`), 'the read notice stayed after the reader moved on').toHaveCount(0);
      const column = page.getByTestId('notice-column');
      await expect(column).toContainText(`Which ${token}`);
      // The panel's J and K walk what waits and what was looked at since it opened, so the read one is a step away.
      await column.focus();
      await page.keyboard.press('j');
      await expect(column).toContainText(`News ${token}`);
      await page.keyboard.press('k');
      await expect(column).toContainText(`Which ${token}`);
      await expect(notice(`News ${token}`), 'stepping past the read notice brought it back').toHaveCount(0);
      await column.getByTestId('notice-column-close').click();
      await expect(column).toBeHidden();
      await expect(notice(`Which ${token}`), 'a read question must stay until it is settled').toBeVisible();
      await expect(queue).toContainText('all read');
      await queue.getByTestId('notices-earlier').click();
      await expect(notice(`News ${token}`)).toBeVisible();
      await shootBoth(page, 'notices-earlier', queue);

      // Opened and unanswered: still in the window's Inbox. The one that only informs has left it.
      await desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
      const inboxRow = (title: string) => desktopSidebar(page).locator('[data-inbox-key^="project-notice:"]').filter({ hasText: title });
      await expect(inboxRow(`Which ${token}`), 'opening the question took it off the window’s Inbox').toBeVisible();
      await expect(inboxRow(`News ${token}`)).toHaveCount(0);

      // ---- 1. two messages, and the mark in every view ------------------------------------------------------
      await selectSessionsLens(page);
      // From desktop 2: desktop 1 is folded, so its row speaks for its terminals; desktop 2 has nothing.
      const first = desktopRow(0);
      const second = desktopRow(1);
      if ((await first.getAttribute('aria-expanded')) === 'true') await first.locator('.chev').dispatchEvent('mousedown');
      // The reader's folder names the desktop once it is known, which makes the row a line higher by itself.
      await expect(first).toContainText(`bt-mail-${token}`, { timeout: 15_000 });
      const box = (await first.boundingBox())!;
      for (const text of [`first ${token}`, `second ${token}`]) {
        expect(await sender.run(ctl('msg', 'send', reader.id, text)), 'the message was not sent').not.toMatch(/refused|error/i);
      }
      await expect(marks(first)).toHaveAttribute('data-count', '2', { timeout: 10_000 });
      expect((await first.boundingBox())!.height, 'the mark moved the rail').toBe(box.height);
      await expect(first).toHaveAttribute('aria-label', /2 unread messages/);
      await expect(marks(second)).toHaveCount(0);
      await shootBoth(page, 'rail-folded', desktopSidebar(page));

      // The narrow rail.
      await page.getByTestId('rail-collapse').click();
      await expect(marks(first)).toHaveAttribute('data-count', '2');
      await shootBoth(page, 'rail-narrow', desktopSidebar(page));
      await page.getByTestId('rail-collapse').click();

      // Its own row, its pane, and not the sender's.
      await first.click();
      if ((await first.getAttribute('aria-expanded')) !== 'true') await first.locator('.chev').dispatchEvent('mousedown');
      await rowOf(reader).click();
      await expect(marks(rowOf(reader))).toHaveAttribute('data-count', '2');
      await expect(marks(rowOf(sender))).toHaveCount(0);
      await expect(marks(first), 'the desktop repeats what its terminal’s row says').toHaveCount(0);
      const pane = page.locator(`${active} .terminal`);
      // Once: the sender's tile, parked behind it, does not carry the reader's messages.
      await expect(marks(pane)).toHaveCount(1);
      await expect(marks(pane)).toHaveAttribute('data-count', '2');
      await expect(marks(pane)).toBeInViewport({ ratio: 1 });
      await shootBoth(page, 'window-pane-and-rail');

      // The dock: its card, then its icon, then a collapsed column.
      await rowOf(reader).click({ button: 'right' });
      await page.locator('.context-menu-item', { hasText: /Dock to/ }).click();
      await expect(marks(cardOf(reader))).toHaveAttribute('data-count', '2', { timeout: 10_000 });
      await shootBoth(page, 'dock-card', dock(page));
      await cardOf(reader).getByTestId('dock-tile-menu').click();
      await page.getByTestId('dock-move-to-new-compact').click();
      await expect(cardOf(reader)).toHaveAttribute('data-view', 'compact');
      await expect(marks(cardOf(reader))).toHaveAttribute('data-count', '2');
      // The question from step 4 was opened and not answered: it is still counted, on a ring that is lit and still
      // (question-waits.kdl); a new one is counted beside it and moves the ring again.
      const asks = cardOf(reader).getByTestId('dock-icon-asks');
      const ring = cardOf(reader).locator('.state-ring').first();
      await expect(asks, 'a question that was opened and not answered is no longer counted').toHaveAttribute('data-count', '1');
      await expect(ring).toHaveAttribute('data-alert', 'seen');
      await reader.run(ctl('notice', 'post', '--project', repo, '--kind', 'action', '--title', `Next ${token}`, '--key', `next-${token}`, '--option', 'a=Alpha'));
      await expect(asks).toHaveAttribute('data-count', '2', { timeout: 10_000 });
      await expect(ring).toHaveAttribute('data-alert', 'hold');
      // Its CPU, once its host has measured it, apart from what waits: in the icon's name, its details and its menu, and
      // never drawn on the icon, whose lines are the project, what it runs and its state.
      await expect(dockOpen(cardOf(reader))).toHaveAttribute('aria-label', /CPU [\d.]+% of a core/, { timeout: 60_000 });
      await cardOf(reader).getByTestId('dock-tile-menu').click();
      await expect(page.locator('.context-menu-item', { hasText: /CPU [\d.]+% of a core/ })).toBeVisible();
      await page.keyboard.press('Escape');
      await expect(page.locator('.context-menu-item')).toHaveCount(0);
      await expect(cardOf(reader).locator('.icon-badges')).not.toContainText('%');
      await shootBoth(page, 'dock-icon', cardOf(reader));
      await shootBoth(page, 'dock-columns', dock(page));

      // The phone.
      await phone.goto('/m/');
      await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      await phone.getByTestId('mobile-tab-terminals').tap();
      const onPhone = phone.locator(`[data-testid="mobile-terminal-card"][data-process-id="${reader.id}"]`);
      await expect(marks(onPhone)).toHaveAttribute('data-count', '2', { timeout: 30_000 });
      await expect(marks(phoneCard)).toHaveCount(1);
      await onPhone.scrollIntoViewIfNeeded();
      await shootBoth(phone, 'phone-card');

      // ---- 2. looking, by mouse, keyboard and touch, consumes nothing -------------------------------------------
      const popover = page.getByTestId('messages-popover');
      await marks(cardOf(reader)).click();
      await expect(popover.getByTestId('message')).toHaveCount(2);
      await expect(popover).toContainText(`first ${token}`);
      await expect(popover.getByTestId('message-from').first()).not.toBeEmpty();
      await shootBoth(page, 'messages-popover');
      await page.keyboard.press('Escape');
      await expect(popover).toBeHidden();
      await expect(cardOf(reader), 'opening the messages brought the terminal forward').toBeVisible();

      await rowOf(reader).focus();
      await page.keyboard.press('Shift+F10');
      await expect(page.getByTestId('show-messages')).toHaveText('Show 2 unread messages');
      await page.keyboard.press('Enter');
      await expect(popover.getByTestId('message')).toHaveCount(2);
      await page.keyboard.press('Escape');
      await expect(popover).toBeHidden();
      await expect(rowOf(reader)).toBeFocused();

      await marks(onPhone).tap();
      const sheet = phone.getByTestId('mobile-messages');
      await expect(sheet.getByTestId('message')).toHaveCount(2);
      await shoot(phone, 'phone-messages');
      await sheet.getByTestId('mobile-messages-close').tap();

      await page.reload();
      await expect(tabs(page)).toHaveCount(2, { timeout: 45_000 });
      await expect(marks(cardOf(reader)), 'the count was lost with the page').toHaveAttribute('data-count', '2', { timeout: 30_000 });

      // ---- 3. the agent reads: it gets both, and every mark goes ------------------------------------------------
      await marks(cardOf(reader)).click();
      await expect(popover.getByTestId('message')).toHaveCount(2);
      const got = await reader.run(ctl('msg', 'recv'));
      expect(got).toContain(`first ${token}`);
      expect(got).toContain(`second ${token}`);
      // What the user is reading stays, and says the agent has it.
      await expect(popover.getByTestId('message-read')).toHaveCount(2, { timeout: 10_000 });
      await page.keyboard.press('Escape');
      await expect(marks(page)).toHaveCount(0, { timeout: 10_000 });
      await expect(marks(phone)).toHaveCount(0, { timeout: 10_000 });
      await shoot(page, 'all-read');
      // Nothing is left asking: a question outlives its terminal, and the next spec's panel would show it.
      expect(await withdrawQuestions(), 'a question was not withdrawn').toMatch(/exits=0,0/);
    } catch (error) {
      await withdrawQuestions().catch(() => {});
      await shoot(page, 'failure').catch(() => {});
      await shoot(phone, 'failure-phone').catch(() => {});
      throw error;
    } finally {
      await context.close();
      // The window remembers its open panel, a withdrawn question in it too: the next spec's terminals would be narrow.
      await putAllAway(page).catch((e) => console.log(`[messages-every-view] the panel stays: ${e}`));
      await closeAllSessions().catch(() => {});
    }
  });
});
