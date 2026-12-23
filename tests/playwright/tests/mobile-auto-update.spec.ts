// e2e: windows: local shell or ConPTY terminal
/**
 * The phone app keeps itself current (docs/design/web-client/DESIGN.md, "Updates"; `src/mobile/app-update.ts`): when
 * the host serves a newer build, an open page moves onto it by itself, with no prompt, at a moment that cannot cost
 * the user anything; a draft holds it off and is not lost; a reload that lands on the old build again does not loop.
 *
 * **The host's build is faked.** E2E drives the dev server, which has no built bundle to swap. Two seams stand in
 * for "the host now serves build B": the page's own build is `window.__beagleMobileBuild` (honoured in the dev server
 * only), set at every load by an init script from localStorage — so "the next load gets bundle B" is one
 * localStorage write — and `/m/version` is answered by `context.route` with whatever the test says the host serves.
 * Everything between — the reconnect, the check, the idle rule, the reload, the "Updated" chip — is the real page
 * against the real dev backend. The host half (`MobileBuild`, `/m/version`, the socket's `web:hello`) is covered by
 * `MobileBuildTests` / `WebHostHttpTests` / `DeviceSocketHubWatchTests`.
 *
 * The reconnect is a real one: the page's socket is closed under it (`messageBridge`'s own), exactly what a web host
 * restarted by a deploy does to it.
 */

import { test, expect, devices, type Page, type Browser, type BrowserContext } from '@playwright/test';
import { mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const A = '/assets/mobile-AAAA1111.js';
const B = '/assets/mobile-BBBB2222.js';
const BUILD_KEY = 'e2e.mobileBuild';
const COMMIT_KEY = 'e2e.mobileCommit';
const sha = (c: string) => c.repeat(40);
/** The host's changelog: build A is commit a…, build B is commit c…, and PRs #2 and #3 landed between them. */
const CHANGELOG = {
  head: sha('c'),
  entries: [
    { c: sha('c'), d: '2026-12-11T12:00:00Z', t: 'feat(mobile): what changed, after an update', pr: 3 },
    { c: sha('b'), d: '2026-12-11T11:00:00Z', t: 'test(e2e): a steadier spec', pr: 2 },
    { c: sha('a'), d: '2026-12-10T10:00:00Z', t: 'fix: something already on the phone', pr: 1 }
  ]
};
const MOCK = resolve(__dirname, '../fixtures/mock-agent-prompt.js');

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

interface FakeHost {
  phone: Page;
  context: BrowserContext;
  /** Every dialog the page raised (an update must raise none). */
  dialogs(): string[];
  /** What `/m/version` says from now on. */
  serve(build: string): void;
  /** How many times the page asked `/m/version`. */
  asked(): number;
  /** The next page load is this build (its bundle, as far as the page can tell). */
  nextLoadIs(build: string): Promise<void>;
  /** Marks this page load; false once the page has reloaded. */
  mark(): Promise<void>;
  sameLoad(): Promise<boolean>;
  /** Drops the page's socket the way a restarted web host does. */
  dropSocket(): Promise<void>;
}

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<FakeHost> {
  const context = await browser.newContext({ ...iphone, baseURL });
  let served = A;
  let asked = 0;
  await context.route('**/m/version*', (route) => {
    asked++;
    return route.fulfill({
      status: 200,
      contentType: 'application/json',
      headers: { 'cache-control': 'no-store' },
      body: JSON.stringify({ build: served, builtAt: new Date().toISOString() })
    });
  });
  await context.route('**/changelog.json*', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(CHANGELOG) }));
  await context.addInitScript(({ key, first, commitKey, firstCommit }) => {
    const w = window as unknown as { __beagleMobileBuild: string; __beagleMobileCommit: string };
    w.__beagleMobileBuild = localStorage.getItem(key) || first;
    w.__beagleMobileCommit = localStorage.getItem(commitKey) || firstCommit;
  }, { key: BUILD_KEY, first: A, commitKey: COMMIT_KEY, firstCommit: sha('a') });
  const phone = await context.newPage();
  // An automatic update never asks: any dialog is a failure (checked when the phone closes).
  const dialogs: string[] = [];
  phone.on('dialog', (d) => {
    dialogs.push(`${d.type()}: ${d.message()}`);
    void d.dismiss();
  });
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  // The first connect's check has happened and found nothing newer.
  await expect.poll(() => asked, { timeout: 15_000 }).toBeGreaterThan(0);
  return {
    phone,
    context,
    dialogs: () => dialogs,
    serve: (build) => void (served = build),
    asked: () => asked,
    nextLoadIs: (build) =>
      phone.evaluate(([k, b, ck, c]) => {
        localStorage.setItem(k, b);
        localStorage.setItem(ck, c);
      }, [BUILD_KEY, build, COMMIT_KEY, build === B ? sha('c') : sha('a')] as const),
    mark: () => phone.evaluate(() => void ((window as unknown as { __e2eLoad: number }).__e2eLoad = 1)),
    sameLoad: () => phone.evaluate(() => (window as unknown as { __e2eLoad?: number }).__e2eLoad === 1),
    dropSocket: () =>
      phone.evaluate(async () => {
        const m = (await import(/* @vite-ignore */ '/src/lib/stores/messages.ts' as string)) as { messageBridge: unknown };
        const ws = (m.messageBridge as unknown as { ws: WebSocket | null }).ws;
        if (!ws) throw new Error('the page has no socket to drop');
        ws.close();
      })
  };
}

/** A launcher named `claude` that runs the mock agent (as in mobile-terminal.spec.ts): an agent gets a composer. */
function writeLauncher(token: string): string {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-update-${token}-`));
  if (isWindows) {
    const path = join(dir, 'claude.cmd');
    writeFileSync(path, `@node "${MOCK}" ${token}\r\n`);
    return path;
  }
  const path = join(dir, 'claude');
  writeFileSync(path, `#!/bin/sh\nexec node '${MOCK}' ${token}\n`);
  chmodSync(path, 0o755);
  return path;
}

async function ownBuildInSettings(phone: Page): Promise<string> {
  await phone.getByTestId('mobile-menu').tap();
  const own = (await phone.getByTestId('mobile-build-own').textContent()) ?? '';
  await phone.getByTestId('mobile-drawer-close').tap();
  return own;
}

test.describe('mobile auto-update', () => {
  test.setTimeout(180_000);

  test('a deploy (a reconnect to a host serving build B) moves an idle phone onto B by itself, with no prompt', async ({ browser, baseURL }, testInfo) => {
    const host = await openPhone(browser, baseURL);
    const { phone } = host;
    try {
      expect(await ownBuildInSettings(phone)).toBe('AAAA1111');
      await host.mark();

      // The deploy: the host now serves B, and the web host's restart drops the socket.
      host.serve(B);
      await host.nextLoadIs(B);
      const before = host.asked();
      await host.dropSocket();

      await expect.poll(() => host.sameLoad().catch(() => false), {
        timeout: 45_000, message: 'the page never reloaded onto the new build'
      }).toBe(false);
      expect(host.asked(), 'the reload was not the reconnect’s check').toBeGreaterThan(before);
      await expect(phone.getByTestId('mobile-updated')).toBeVisible({ timeout: 15_000 });
      await expect(phone.getByTestId('mobile-update-pending')).toHaveCount(0);
      await phone.screenshot({ path: testInfo.outputPath('mobile-updated.png') });
      await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      expect(await ownBuildInSettings(phone)).toBe('BBBB2222');
      expect(host.dialogs(), 'the update prompted').toEqual([]);
      // "Updated" is a moment, not a fixture.
      await expect(phone.getByTestId('mobile-updated')).toHaveCount(0, { timeout: 15_000 });
    } finally {
      await host.context.close();
    }
  });

  test('after an update, the "Updated" chip opens What\'s new: the changes between the two builds, and the dot goes', async ({ browser, baseURL }, testInfo) => {
    const host = await openPhone(browser, baseURL);
    const { phone } = host;
    try {
      await expect(phone.getByTestId('mobile-news-dot')).toHaveCount(0);
      await host.mark();
      host.serve(B);
      await host.nextLoadIs(B);
      await host.dropSocket();
      await expect.poll(() => host.sameLoad().catch(() => false), { timeout: 45_000 }).toBe(false);

      // Nothing opens by itself: a chip and a dot.
      await expect(phone.getByTestId('mobile-whats-new')).toHaveCount(0);
      await expect(phone.getByTestId('mobile-news-dot')).toBeVisible({ timeout: 15_000 });
      await phone.getByTestId('mobile-updated').tap();
      const sheet = phone.getByTestId('mobile-whats-new');
      await expect(sheet).toBeVisible();
      await expect(sheet.getByTestId('mobile-whats-new-feat')).toContainText('what changed, after an update');
      await expect(sheet.getByTestId('mobile-whats-new-feat')).toContainText('#3');
      await expect(sheet.getByTestId('mobile-whats-new-other')).toContainText('a steadier spec');
      await expect(sheet.getByTestId('mobile-whats-new-other')).not.toBeVisible(); // folded
      // The change the phone already had is not news.
      await expect(sheet).not.toContainText('something already on the phone');
      await expect(sheet.getByTestId('mobile-whats-new-note')).toHaveCount(0);
      await phone.screenshot({ path: testInfo.outputPath('mobile-whats-new.png') });
      await phone.keyboard.press('Escape');
      await expect(sheet).toHaveCount(0);
      await expect(phone.getByTestId('mobile-news-dot')).toHaveCount(0);

      // Still there in Settings, beside the build.
      await phone.getByTestId('mobile-menu').tap();
      await expect(phone.getByTestId('mobile-build-own')).toHaveText('BBBB2222');
      await phone.getByTestId('mobile-whats-new-open').tap();
      await expect(phone.getByTestId('mobile-whats-new-feat')).toContainText('what changed, after an update');
    } finally {
      await host.context.close();
    }
  });

  test('a reload that lands on the old build again does not loop: "Update pending", and Refresh tries again', async ({ browser, baseURL }) => {
    const host = await openPhone(browser, baseURL);
    const { phone } = host;
    try {
      // The host serves B, but every load still gets A (a stale cache between).
      host.serve(B);
      await host.mark();
      await host.dropSocket();
      await expect.poll(() => host.sameLoad().catch(() => false), { timeout: 45_000 }).toBe(false);
      await expect(phone.getByTestId('mobile-update-pending')).toBeVisible({ timeout: 30_000 });

      // It stays put through another reconnect: no loop.
      await host.mark();
      const before = host.asked();
      await host.dropSocket();
      await expect.poll(() => host.asked(), { timeout: 30_000 }).toBeGreaterThan(before);
      await phone.waitForTimeout(2000);
      expect(await host.sameLoad(), 'the page reloaded again inside the cooldown').toBe(true);
      await expect(phone.getByTestId('mobile-update-pending')).toBeVisible();

      // Refresh is the user asking: it reloads past every cache (a fresh URL), and the new page drops the marker.
      await host.nextLoadIs(B);
      await phone.getByTestId('mobile-refresh').tap();
      await expect.poll(() => host.sameLoad().catch(() => false), { timeout: 30_000 }).toBe(false);
      await expect(phone.getByTestId('mobile-updated')).toBeVisible({ timeout: 15_000 });
      expect(new URL(phone.url()).searchParams.has('v'), 'the cache-busting query stayed in the address').toBe(false);
    } finally {
      await host.context.close();
    }
  });

  test('a draft in the terminal composer holds the update off and is not lost; the update lands once it is gone', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `/x ${writeLauncher(token).replace(/\\/g, '/')}`);

    const host = await openPhone(browser, baseURL);
    const { phone } = host;
    try {
      const row = phone.locator('[data-testid="mobile-row"][data-row-key^="term:"]').filter({ hasText: /claude/i }).first();
      await expect(row, 'the agent’s terminal never reached the phone’s inbox').toBeVisible({ timeout: 45_000 });
      await row.getByTestId('mobile-open-terminal').tap();
      const view = phone.getByTestId('terminal-view');
      await expect(view.getByTestId('watch-screen')).toContainText('Do you want to proceed?', { timeout: 30_000 });

      const compose = view.getByTestId('terminal-compose');
      const draft = `half a thought ${token}`;
      await compose.fill(draft);
      // Not even focused: typed text alone holds it.
      await compose.evaluate((el) => (el as HTMLTextAreaElement).blur());

      await host.mark();
      host.serve(B);
      await host.nextLoadIs(B);
      const before = host.asked();
      await host.dropSocket();
      await expect.poll(() => host.asked(), { timeout: 30_000, message: 'the reconnect never asked the host' }).toBeGreaterThan(before);
      await expect(phone.getByTestId('mobile-refresh')).toHaveAttribute('data-update', 'ready', { timeout: 15_000 });
      await phone.waitForTimeout(3000);
      expect(await host.sameLoad(), 'the page reloaded under a draft').toBe(true);
      await expect(compose).toHaveValue(draft);
      await phone.screenshot({ path: testInfo.outputPath('mobile-update-waiting.png') });

      // The user deletes it and leaves the field: nothing is left to lose, and the update lands.
      await compose.fill('');
      await compose.evaluate((el) => (el as HTMLTextAreaElement).blur());
      await expect.poll(() => host.sameLoad().catch(() => false), {
        timeout: 30_000, message: 'the update never landed after the draft was sent'
      }).toBe(false);
      await expect(phone.getByTestId('mobile-updated')).toBeVisible({ timeout: 15_000 });
      // Back where it was: the same terminal's view.
      await expect(phone.getByTestId('terminal-view'), 'the open terminal was not kept across the update').toBeVisible({ timeout: 45_000 });
      await expect(phone.getByTestId('terminal-view').getByTestId('watch-screen')).toContainText('Do you want to proceed?', { timeout: 30_000 });
      expect(host.dialogs(), 'the update prompted').toEqual([]);
    } catch (error) {
      console.log(`[mobile auto-update] terminal view:\n${(await phone.getByTestId('terminal-view').innerText().catch(() => '(none)')).slice(0, 2000)}`);
      console.log(`[mobile auto-update] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(0, 2000)}`);
      throw error;
    } finally {
      await host.context.close();
      await closeAllSessions();
    }
  });
});
