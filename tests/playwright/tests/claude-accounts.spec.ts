// e2e: linux and windows: starts a .cmd program there
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';
import { textarea, addDesktop } from '../fixtures';

/**
 * Claude accounts, end to end (docs/features/claude-accounts.md), against a FAKE claude, ai-usage and browser
 * (fixtures/fake-claude-accounts): no account, no network and no real browser profile is touched. The fake claude really opens a
 * callback port and hands its link to $BROWSER; the fake browser returns to it as whoever the spec says its profile is
 * signed in as, in the user's place. So the whole road is the product's: usage → card → login → link → profile → read back → resume.
 */
const instance = process.env.BEAGLE_E2E_INSTANCE ?? 'e2e';
const dir = path.resolve(__dirname, '..', '.fake-claude', instance);
const fixtures = path.resolve(__dirname, '..', 'fixtures', 'fake-claude-accounts');
/** With forward slashes: the command line takes a backslash as an escape. */
const fakeClaude = path.join(fixtures, process.platform === 'win32' ? 'claude.cmd' : 'claude').replace(/\\/g, '/');
/** The config folder the session in the test runs with, as claude.mjs names it: the run may have one of its own (run-e2e-linux.ps1). */
const folder = process.env.CLAUDE_CONFIG_DIR ?? 'default';
const SHOTS = process.env.BEAGLE_E2E_SHOTS;
const OLD = 'work@example.com', NEXT = 'ai@example.com', THIRD = 'side@example.com';
const HOUR = 3_600_000;

const write = (name: string, value: unknown) => fs.writeFileSync(path.join(dir, name), JSON.stringify(value));
const opened = () => { try { return fs.readFileSync(path.join(dir, 'opened.log'), 'utf8').split('\n').filter(Boolean); } catch { return []; } };
const signedIn = () => (JSON.parse(fs.readFileSync(path.join(dir, 'signed-in.json'), 'utf8')) as Record<string, string>)[folder];

function usage(percent: number) {
  const at = Date.now();
  const account = (id: string, label: string, usedPct: number, roomPct: number, days: number) => ({
    id, tool: 'claude', label, hosts: ['e2e'], state: usedPct > 90 ? 'over' : 'under', roomPct, blocked: usedPct >= 100,
    windows: [{ name: 'week', usedPct, resetsAt: at + days * 24 * HOUR }, { name: '5h', usedPct: usedPct / 3, resetsAt: at + 2 * HOUR }]
  });
  write('usage.json', { at, pick: 'claude:2', overPace: false,
    accounts: [account('claude:1', OLD, percent, 0, 2), account('claude:2', NEXT, 12, 31, 3), account('claude:3', THIRD, 40, 6, 5)] });
}

async function openSettings(page: Page) {
  await page.getByTestId('app-menu').click();
  await page.getByTestId('app-menu-settings').click();
  await page.getByRole('navigation', { name: 'Settings categories' }).getByRole('button', { name: 'Claude accounts' }).click();
  await expect(page.getByTestId('claude-account-row').first()).toBeVisible({ timeout: 60_000 });
}
const card = (page: Page) => page.getByTestId('claude-account-card');
const rowOf = (page: Page, email: string) => page.getByTestId('claude-account-row').filter({ hasText: email });
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: path.join(SHOTS, `${name}.png`) }); };

test.describe('Claude accounts', () => {
  test.use({ viewport: { width: 1360, height: 860 } });
  test.beforeEach(() => {
    fs.mkdirSync(path.join(dir, 'chrome-data'), { recursive: true });
    // What claude.cmd runs there: the daemon knows an agent by its program's name, and there it is all it has.
    const exe = path.join(dir, 'claude.exe');
    if (process.platform === 'win32' && !fs.existsSync(exe)) fs.copyFileSync(process.execPath, exe);
    for (const f of ['opened.log', 'profiles.json', 'usage.json']) fs.rmSync(path.join(dir, f), { force: true });
    write('signed-in.json', { [folder]: OLD });
    write('chrome-data/Local State', { profile: { info_cache: { Default: { name: 'Main', user_name: 'secret@example.com' }, 'Profile 1': { name: 'ai' }, 'Profile 2': { name: 'side' } } } });
    usage(99.4);
  });
  test.afterAll(() => { fs.rmSync(path.join(dir, 'usage.json'), { force: true }); });

  test('set up once, then one press and one Authorize move a stopped session to the next account', async ({ localPage: page }) => {
    test.setTimeout(180_000);
    await addDesktop(page);
    await textarea(page).fill(`/x ${fakeClaude}`);
    await textarea(page).press('Enter');
    const screen = page.locator('.desktop-content:not(.hidden) .xterm-rows').last();
    await expect(screen).toContainText("You've hit your weekly limit", { timeout: 60_000 });

    await openSettings(page);
    await expect(rowOf(page, OLD)).toContainText('99% of its weekly limit used');
    await expect(page.locator('body')).not.toContainText('secret@example.com');
    await rowOf(page, NEXT).getByLabel('Browser profile').selectOption({ label: 'Chrome: ai' });
    await rowOf(page, NEXT).getByRole('button', { name: 'Open claude.ai there' }).click();
    await expect.poll(opened).toEqual(['Profile 1 https://claude.ai/']);
    await expect(rowOf(page, NEXT)).toContainText('At 99% used');
    await expect(page.getByRole('dialog', { name: 'Settings' })).not.toContainText(/undefined|NaN/);
    await expect(page.getByRole('switch', { name: 'Open the sign-in page by itself' })).toHaveAttribute('aria-checked', 'false');
    await shot(page, 'settings');
    await page.getByRole('button', { name: 'Close settings' }).click();

    await expect(card(page)).toContainText(`${OLD} has reached a limit`);
    await expect(card(page)).toContainText(/“.+” has stopped\./);
    await shot(page, 'card');
    // Nobody has pressed Authorize yet: the page is open in the right profile, and the card waits.
    await page.getByTestId('claude-account-main').click();
    await expect.poll(opened).toEqual(['Profile 1 https://claude.ai/', 'Profile 1 https://claude.ai/oauth/authorize']);
    await expect(card(page)).toContainText(`the page in profile “ai” shows ${NEXT}`);
    await shot(page, 'card-waiting');
    expect(signedIn()).toBe(OLD);
    write('profiles.json', { 'Profile 1': NEXT });
    await card(page).getByRole('button', { name: 'Open the page again' }).click();

    await expect(card(page)).toContainText(`Switched to ${NEXT}`, { timeout: 60_000 });
    expect(signedIn()).toBe(NEXT);
    // The stopped session is untouched until the user says so.
    await expect(screen).toContainText("You've hit your weekly limit");
    await shot(page, 'card-done');
    await page.getByRole('button', { name: /^Resume “/ }).click();
    await expect(screen).toContainText(`Working again on ${NEXT}`, { timeout: 30_000 });
    await page.getByRole('button', { name: 'Done' }).click();
    await expect(card(page)).toHaveCount(0);
  });

  test('a profile signed in as somebody else is named, and nothing is resumed', async ({ localPage: page }) => {
    test.setTimeout(180_000);
    await addDesktop(page);
    await textarea(page).fill(`/x ${fakeClaude}`);
    await textarea(page).press('Enter');
    const screen = page.locator('.desktop-content:not(.hidden) .xterm-rows').last();
    await expect(screen).toContainText("You've hit your weekly limit", { timeout: 60_000 });
    usage(100);
    write('profiles.json', { 'Profile 2': THIRD });
    await openSettings(page);
    await rowOf(page, NEXT).getByLabel('Browser profile').selectOption({ label: 'Chrome: side' });
    await page.getByRole('button', { name: 'Close settings' }).click();
    await expect(card(page)).toContainText(`${OLD} has reached a limit`);
    await page.getByTestId('claude-account-main').click();
    await expect(card(page)).toContainText(`Now on ${THIRD}, not ${NEXT}`, { timeout: 60_000 });
    await expect(page.getByRole('button', { name: /^Resume/ })).toHaveCount(0);
    await expect(screen).toContainText("You've hit your weekly limit");
    await shot(page, 'card-wrong-account');
    await card(page).getByRole('button', { name: 'Keep this account' }).click();
    await expect(card(page)).toHaveCount(0);
  });
});
