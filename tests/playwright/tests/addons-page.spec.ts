// e2e: windows: bctl from a local ConPTY terminal
/**
 * Settings → Add-ons, end to end (docs/features/addons.md, "One page"): the page that lists everything hooked up to
 * BeagleTerm, with a dozen things on it as a real host has — long names and commands, one that keeps crashing, one that is
 * not installed, one that is off, a status-bar command, one started by hand.
 *
 * - Adding one through the form starts it; its switch ends it and starts it again.
 * - One that crashes three times is marked on the status bar and named once in the Inbox, without Settings open; the mark
 *   opens the page at it.
 * - A terminal's `bctl addon add` asks in the window, showing the command, and only Allow adds it.
 * - The phone lists the same and switches one off; it cannot add.
 *
 * The daemon-restart half is addon-startup.spec.ts (opt-in: it kills the shared daemon). Screenshots of the page, the
 * form, the narrow window and the phone go to the test's output directory for a reviewer to look at.
 */

import { test, expect, devices, type Page, type Locator } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, tabs, textarea, waitForSession } from '../fixtures';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;
const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');

interface Outcome<T> { ok: boolean; value?: T; error?: { message: string } }
async function ask<T = unknown>(page: Page, type: string, payload: object): Promise<Outcome<T>> {
  return page.evaluate(async ({ type, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as { tryRequest(t: string, p: object, o?: object): Promise<unknown> };
    return rpc.tryRequest(type, payload, { timeoutMs: 45_000 });
  }, { type, payload }) as Promise<Outcome<T>>;
}

const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${active} .inline-pty .xterm`);

/** A feed as a real one is: a loop that stays up. */
const LOOP = ['-NoLogo', '-NoProfile', '-Command', "Write-Output 'watching, next check in 5 s'; while ($true) { Start-Sleep -Seconds 5 }"];

test.describe('Settings Add-ons', () => {
  test.setTimeout(300_000);

  test('everything hooked up is on one page: added, switched, marked when it dies, asked about, and on the phone', async ({ page, browser, baseURL }, testInfo) => {
    const t = randomUUID().slice(0, 6);
    const names = {
      usage: `ai-usage-every-account-${t}`, crash: `nightly-build-status-feed-for-the-release-br-${t}`.slice(0, 48),
      missing: `subscription-tracker-${t}`, off: `issue-watcher-${t}`, form: `added-by-form-${t}`, asked: `asked-${t}`,
    };
    const extras: Record<string, string> = {
      'log-shipper': 'Sends this machine\'s service logs to the team\'s collector',
      'preview-server-watch': 'Restarts the docs preview when its port stops answering',
      'calendar-to-status-bar': 'Your next meeting and how long until it starts',
      'test-flake-digest': 'Tests that failed and passed on the same commit this week',
      'dependency-alerts': 'New security advisories for the packages your projects use',
    };
    const extra = Object.keys(extras).map((n) => `${n}-${t}`);
    const all = [...Object.values(names), ...extra];
    const row = (name: string): Locator => page.locator(`[data-testid="addon-row"][data-name="${name}"]`);
    const shot = async (name: string, target: Page = page) => {
      const path = testInfo.outputPath(`${name}.png`);
      await target.screenshot({ path });
      await testInfo.attach(name, { path, contentType: 'image/png' });
    };

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    try {
      const add = async (name: string, over: object) => {
        const r = await ask(page, 'addon:add', { name, command: 'pwsh', args: LOOP, service: false, ...over });
        expect(r.ok, r.error?.message).toBe(true);
      };
      await add(names.usage, { about: 'What is left on every AI account you are signed in to, kept up to date on the status bar' });
      await add(names.missing, { command: 'subscription-tracker-cli', args: ['watch', '--every', '15m', '--config', '~/.config/subscription-tracker/accounts.toml'], about: 'Renewal dates and what each subscription costs' });
      await add(names.off, { enabled: false, about: 'New issues in the repositories you follow' });
      for (const n of extra) await add(n, { about: extras[n.slice(0, -7)] });
      await add(names.crash, { args: ['-NoLogo', '-NoProfile', '-Command', "Write-Output 'TypeError: cannot read the release branch: 401 Unauthorized'; exit 3"], about: 'Shows whether last night\'s release build passed' });

      // ---- dead, and seen without opening Settings ---------------------------------------------------------
      const mark = page.locator('[data-testid="status-items"] .status-item', { hasText: names.crash.slice(0, 18) });
      await expect(mark, 'a crashing add-on is not marked on the status bar').toBeVisible({ timeout: 60_000 });
      await expect.poll(async () => (await mark.first().getAttribute('title')) ?? '', { timeout: 90_000, message: 'it was never stopped as a crash loop' })
        .toContain('keeps crashing');
      // The name gives way so that what is wrong stays readable on the bar itself.
      await expect(mark.first()).toContainText('keeps crashing');
      const notices = await ask<{ posts: { title?: string }[] }>(page, 'post:list', {});
      expect((notices.value?.posts ?? []).filter((p) => p.title?.includes(names.crash)), 'named once in the Inbox').toHaveLength(1);
      await shot('1-status-bar-mark');

      // ---- the mark opens the page at it -------------------------------------------------------------------
      await mark.first().click();
      await expect(row(names.crash)).toBeVisible({ timeout: 15_000 });
      await expect(row(names.crash)).toHaveAttribute('data-state', 'crash-loop');
      await expect(row(names.crash).getByTestId('addon-output')).toContainText('401 Unauthorized');
      await expect(row(names.missing).getByTestId('addon-reason')).toContainText('is not on this host');
      await expect(row(names.usage)).toHaveAttribute('data-state', 'running', { timeout: 30_000 });
      expect(await page.getByTestId('addon-row').count()).toBeGreaterThanOrEqual(12);
      // What needs the user is first, and nothing runs out of the page sideways.
      const first2 = await page.getByTestId('addon-row').evaluateAll((els) => els.slice(0, 2).map((e) => (e as HTMLElement).dataset.name));
      expect(first2.sort()).toEqual([names.crash, names.missing].sort());
      const body = page.locator('.content-body');
      expect(await body.evaluate((el) => el.scrollWidth - el.clientWidth), 'the page scrolls sideways').toBeLessThanOrEqual(0);
      await body.evaluate((el) => el.scrollTo(0, 0));
      await shot('2-page-top');
      await body.evaluate((el) => el.scrollTo(0, 520));
      await shot('3-page-middle');

      // ---- added through the form --------------------------------------------------------------------------
      await body.evaluate((el) => el.scrollTo(0, 0));
      await page.getByRole('button', { name: '+ Add add-on' }).click();
      const form = page.locator('[data-sk-editor]');
      await form.getByRole('button', { name: 'Browse programs' }).click();
      await expect(form.locator('[data-name="ai-usage"], [data-absent="ai-usage"]').first(), 'the known add-ons are offered').toBeVisible({ timeout: 15_000 });
      await shot('4-form-browse');
      await form.getByRole('button', { name: 'Hide programs' }).click();
      await form.getByLabel('Name').fill(names.form);
      await form.getByLabel('Command').fill('pwsh -NoLogo -NoProfile -Command "while ($true) { Start-Sleep -Seconds 5 }"');
      await form.getByRole('button', { name: 'Add add-on', exact: true }).click();
      await expect(row(names.form)).toHaveAttribute('data-state', 'running', { timeout: 30_000 });
      await row(names.form).getByRole('switch').click();
      await expect(row(names.form)).toHaveAttribute('data-state', 'disabled', { timeout: 30_000 });
      await row(names.form).getByRole('switch').click();
      await expect(row(names.form)).toHaveAttribute('data-state', 'running', { timeout: 30_000 });
      await row(names.usage).locator('.disclose').click();
      await expect(row(names.usage)).toContainText('watching, next check in 5 s', { timeout: 15_000 });
      await row(names.usage).locator('.disclose').click();
      await row(names.form).locator('.disclose').click();
      await expect(row(names.form)).toContainText('you, in Settings');
      await row(names.form).scrollIntoViewIfNeeded();
      await shot('5-row-open');

      // A narrow window: the same page, nothing cut off.
      const size = page.viewportSize()!;
      // The switches stand in one column, whatever the length of the names.
      const lefts = await page.getByTestId('addon-row').getByRole('switch').evaluateAll((els) => [...new Set(els.map((e) => Math.round(e.getBoundingClientRect().left)))]);
      expect(lefts.length, `switch columns: ${lefts}`).toBe(1);
      await page.setViewportSize({ width: 640, height: 720 });
      await body.evaluate((el) => el.scrollTo(0, 0));
      expect(await body.evaluate((el) => el.scrollWidth - el.clientWidth), 'the narrow page scrolls sideways').toBeLessThanOrEqual(0);
      await shot('6-narrow');
      await page.setViewportSize(size);
      await page.getByRole('button', { name: 'Close settings' }).click();

      // ---- the phone ---------------------------------------------------------------------------------------
      const context = await browser.newContext({ ...iphone, baseURL });
      try {
        const phone = await context.newPage();
        await phone.goto('/m/?scopes=agents');
        await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
        await phone.getByTestId('mobile-tab-settings').click();
        await phone.getByTestId('mobile-open-addons').click();
        const item = (id: string) => phone.locator(`[data-testid="mobile-addon"][data-id="program:${id}"]`);
        await expect(item(names.crash)).toContainText('401 Unauthorized', { timeout: 20_000 });
        await shot('7-phone', phone);
        await item(names.usage).getByRole('switch').click();
        await expect(item(names.usage)).toHaveAttribute('data-state', 'disabled', { timeout: 30_000 });
        await item(names.usage).getByRole('button', { name: new RegExp(names.usage) }).click();
        await item(names.usage).scrollIntoViewIfNeeded();
        await shot('8-phone-open', phone);
      } finally { await context.close(); }

      // ---- a terminal asks, and only Allow adds ------------------------------------------------------------
      const before = await processTabs(page).count();
      const setup = Buffer.from(`$bc = Join-Path ([IO.Path]::GetTempPath()) 'bctl-${t}.exe'; `
        + `Copy-Item (Get-Command tmux -CommandType Application | Select-Object -First 1).Source $bc -Force; Write-Output 'ready-${t}'`, 'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${setup}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000 }).toBeGreaterThan(before);
      await expect.poll(() => screens(page), { timeout: 45_000 }).toContain(`ready-${t}`);
      const term = page.locator(`${active} .inline-pty .xterm`).last();
      const type = async (line: string) => {
        await term.click({ position: { x: 20, y: 6 } });
        await term.locator('.xterm-helper-textarea').focus();
        await page.keyboard.type(line);
        await page.keyboard.press('Enter');
      };
      const command = `& $bc addon add ${names.asked} --direct --about 'Asked for by a terminal' -- pwsh -NoProfile -Command 'Start-Sleep 3600'`;
      const question = page.locator(`${active} [data-testid^="surface-beagle-consent-"], [data-testid="post-card"]`).filter({ hasText: names.asked })
        .filter({ has: page.getByRole('button', { name: 'Allow' }) }).first();
      const listed = async () => (await ask<{ items: { id: string }[] }>(page, 'addon:hooked', {})).value!.items.some((i) => i.id === `program:${names.asked}`);

      await type(`${command}; "first=$LASTEXITCODE"`);
      await expect(question, 'the window did not ask').toBeVisible({ timeout: 30_000 });
      await expect(question).toContainText('Start-Sleep 3600');
      // Drawn, not shown as its source: the command stands in a code block of its own.
      // The renderer is loaded on first use, which a cold dev server takes its time over; the question stays up 60 s.
      await expect(question).not.toContainText('**', { timeout: 40_000 });
      await expect(question.locator('pre code').filter({ hasText: 'Start-Sleep 3600' }).first()).toBeVisible();
      await shot('9-asked');
      await question.getByRole('button', { name: 'Deny' }).click();
      await expect.poll(() => screens(page), { timeout: 30_000 }).toMatch(/first=1/);
      expect(await listed(), 'a declined add-on was added').toBe(false);

      await type(`${command}; "second=$LASTEXITCODE"`);
      await expect(question).toBeVisible({ timeout: 30_000 });
      await question.getByRole('button', { name: 'Allow' }).click();
      await expect.poll(() => screens(page), { timeout: 30_000 }).toMatch(/second=0/);
      expect(await listed()).toBe(true);
      await type(`Remove-Item $bc -ErrorAction SilentlyContinue`);
      expect(await tabs(page).count()).toBeGreaterThan(0);
    } catch (error) {
      console.log(`[addons-page] terminals at failure:\n${(await screens(page).catch(() => '')).slice(-3000)}`);
      throw error;
    } finally {
      for (const name of all) await ask(page, 'addon:remove', { name }).catch(() => {});
      await closeAllSessions().catch(() => {});
    }
  });
});
