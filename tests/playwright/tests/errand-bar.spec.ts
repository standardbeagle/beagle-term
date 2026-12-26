// e2e: linux
/**
 * What only the user can do at a place outside BeagleTerm (docs/features/surfaces.md): one line above everything, in the window and on
 * the phone, which covers nothing and stays through reading, a reload and the end of the terminal that posted it, until it is done.
 * Over a daemon restart: tests/Statewalk/models/errand-stands.kdl.
 */
import { test, expect, devices, type BrowserContext, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';

const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const token = randomUUID().slice(0, 6);
const SIGN_IN = `Sign in to the package registry ${token}`;
const APPROVE = `Approve the release of the web app, version 1.4 ${token}`;
const LATE = `Allow the new device ${token}`;
const PLACE = 'https://example.com/sign-in';

let contexts: BrowserContext[] = [];
let page: Page;
let phone: Page;
const bar = (p: Page) => p.getByTestId('errand-bar');
const line = (p: Page, title: string) => bar(p).getByTestId('errand').filter({ hasText: title });

async function shoot(name: string) {
  for (const [p, where] of [[page, 'window'], [phone, 'phone']] as const) {
    for (const colorScheme of ['dark', 'light'] as const) {
      await p.emulateMedia({ colorScheme });
      await p.screenshot({ path: test.info().outputPath(`${name}-${where}-${colorScheme}.png`) });
    }
    await p.emulateMedia({ colorScheme: 'dark' });
  }
}

async function post(...posts: string[]) {
  const bc = `& ${psQuote(buildBctl())}`;
  // The terminal ends at once: what it posted stays.
  const script = posts.map((p) => `${bc} notice post ${p}`).join('; ');
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
  await textarea(page).press('Enter');
}

const load = async () => {
  await page.goto('/?auto-session');
  await expect(textarea(page)).toBeVisible({ timeout: 30_000 });
};

/** Nothing under the line is hidden by it, and it is above the desktops and the command bar. */
async function coversNothing() {
  const box = (await bar(page).boundingBox())!;
  const command = (await textarea(page).boundingBox())!;
  expect(box.y + box.height).toBeLessThanOrEqual(command.y);
  expect(box.height).toBeLessThan(40);
  const onPhone = (await bar(phone).boundingBox())!;
  const list = (await phone.locator('main.scroll').boundingBox())!;
  expect(onPhone.y + onPhone.height).toBeLessThanOrEqual(list.y + 0.5);
}

test.beforeAll(async ({ browser, baseURL }) => {
  test.setTimeout(240_000);
  contexts = [await browser.newContext({ baseURL, viewport: { width: 1500, height: 950 } }), await browser.newContext({ ...iphone, baseURL })];
  page = await contexts[0].newPage();
  phone = await contexts[1].newPage();
  await phone.addInitScript(() => {
    (window as unknown as { opened: string[] }).opened = [];
    window.open = (url) => { (window as unknown as { opened: string[] }).opened.push(String(url)); return null; };
  });
  await closeAllSessions();
  await load();
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
});

test.afterAll(async () => {
  for (const c of contexts) await c.close();
  await closeAllSessions().catch(() => {});
});

test('what only the user can do elsewhere stands in one line until it is done', async () => {
  test.setTimeout(420_000);
  await post(`--title ${psQuote(SIGN_IN)} --errand ${PLACE}`);
  await expect(line(page, SIGN_IN)).toBeVisible({ timeout: 90_000 });
  await expect(line(page, SIGN_IN)).toContainText('since');
  await phone.goto('/m/');
  await expect(line(phone, SIGN_IN)).toBeVisible({ timeout: 45_000 });
  await expect(bar(page).getByTestId('errand-open')).toHaveText('Open example.com');
  await coversNothing();
  await shoot('one');
  // The way there is one tap, and it opens the place itself.
  await line(phone, SIGN_IN).getByTestId('errand-open').tap();
  expect(await phone.evaluate(() => (window as unknown as { opened: string[] }).opened)).toEqual([PLACE]);

  // Over an open terminal too, above its screen.
  await textarea(page).fill(`/tile node -e "setInterval(() => {}, 1000)"`);
  await textarea(page).press('Enter');
  await phone.getByTestId('mobile-tab-terminals').tap();
  await phone.getByTestId('mobile-terminal-card').filter({ hasText: /node/i }).first().tap({ timeout: 45_000 });
  const view = phone.getByTestId('terminal-view');
  await expect(view.getByTestId('errand')).toBeVisible();
  const [above, screen] = [(await bar(phone).boundingBox())!, (await view.getByTestId('watch-screen').boundingBox())!];
  expect(above.y + above.height).toBeLessThanOrEqual(screen.y);
  await shoot('terminal');
  await phone.getByTestId('terminal-back').tap();
  await phone.getByTestId('mobile-tab-inbox').tap();

  // Read again it is still there, on both. The terminal goes to the dock first: in front, it stands where the command line is.
  await page.locator('.desktop-content:not(.hidden)').getByRole('button', { name: 'Close (keeps running on the dock)' }).click();
  await expect(textarea(page)).toBeVisible();
  await phone.getByTestId('mobile-tab-projects').tap();
  await expect(phone.getByTestId('mobile-plan').getByTestId('errand')).toBeVisible({ timeout: 20_000 });
  await shoot('projects');
  await load();
  await phone.reload();
  await expect(line(page, SIGN_IN)).toBeVisible({ timeout: 30_000 });
  await expect(line(phone, SIGN_IN)).toBeVisible({ timeout: 30_000 });

  // Put off on the phone it is gone from both, and woken it is back.
  await phone.getByTestId('errand-unfold').tap();
  await line(phone, SIGN_IN).getByTestId('snooze').tap();
  await shoot('phone-unfolded');
  await line(phone, SIGN_IN).locator('[data-choice="hour"]').tap();
  await expect(bar(phone)).toHaveCount(0, { timeout: 20_000 });
  await expect(bar(page)).toHaveCount(0, { timeout: 20_000 });
  await phone.getByTestId('mobile-section-snoozed').getByTestId('snooze-wake').tap();
  await expect(line(page, SIGN_IN)).toBeVisible({ timeout: 20_000 });

  // Several are one line with their count; one whose time is up says so.
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await post(`--title ${psQuote(APPROVE)} --errand https://example.com/releases/1.4 --until 3h`, `--title ${psQuote(LATE)} --errand https://example.com/devices --until 5s`);
  await expect(page.getByTestId('errand-count')).toHaveText('2 things wait for you, 1 ended without you', { timeout: 150_000 });
  await expect(phone.getByTestId('errand-count')).toHaveText('2 things wait for you, 1 ended without you', { timeout: 20_000 });
  await coversNothing();
  await shoot('several');
  await page.getByTestId('errand-list-toggle').click();
  await phone.getByTestId('errand-list-toggle').tap();
  await expect(line(page, LATE)).toHaveAttribute('data-state', 'ran-out');
  await shoot('several-list');

  await line(page, LATE).getByTestId('errand-dismiss').click();
  await line(page, APPROVE).getByTestId('errand-done').click();
  await expect(line(phone, SIGN_IN)).toBeVisible({ timeout: 20_000 });
  await expect(phone.getByTestId('errand-count')).toHaveCount(0);
  await line(page, SIGN_IN).getByTestId('errand-done').click();
  await expect(bar(page)).toHaveCount(0);
  // Nothing left: no line of the empty bar either.
  await expect(page.getByTestId('action-bar')).toBeHidden();
  await expect(bar(phone)).toHaveCount(0, { timeout: 20_000 });
});
