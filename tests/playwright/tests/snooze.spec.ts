// e2e: linux
/**
 * Putting a question off (docs/features/surfaces.md): from the panel and from the phone, off every list and count at once, found
 * under Snoozed with the time it comes back, woken early, answered all the same, and back by itself when its time is up. Over a
 * daemon restart: tests/Statewalk/models/snoozed-comes-back.kdl.
 */
import { test, expect, devices, type BrowserContext, type Page } from '@playwright/test';
import { existsSync, readFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, desktopSidebar, textarea } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { testTempDir } from '../fixtures/temp';
import { clearQuestions, putAllAway, showQuestion } from '../fixtures/questions';

const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const token = randomUUID().slice(0, 6);
const LATER = `Which database keeps the orders? ${token}`;
const OTHER = `Ship the build today? ${token}`;

let contexts: BrowserContext[] = [];
let page: Page;
let phone: Page;
const dir = testTempDir('snooze');
const panel = () => page.getByTestId('notice-column');
const card = () => panel().getByTestId('post-card');
async function shoot(p: Page, name: string) {
  for (const scheme of ['light', 'dark'] as const) {
    await p.emulateMedia({ colorScheme: scheme });
    await p.screenshot({ path: test.info().outputPath(`${name}-${scheme}.png`) });
  }
  await p.emulateMedia({ colorScheme: null });
}
/** The phone says for some seconds that a question changed when another device took it away. It lies over the buttons. */
const phoneSaysNothing = () => expect(phone.getByTestId('question-changed')).toHaveText('', { timeout: 15_000 });
const windowNeeds = () => desktopSidebar(page).getByTestId('inbox-needs');
const windowSnoozed = () => desktopSidebar(page).getByTestId('inbox-snoozed-item').filter({ hasText: LATER });
const onPhone = (section: 'needs' | 'snoozed') => phone.getByTestId(`mobile-section-${section}`).getByTestId('mobile-row').filter({ hasText: LATER });

async function openInbox() {
  const lens = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]');
  if ((await lens.getAttribute('aria-selected')) !== 'true') await lens.click();
}
const closePanel = async () => {
  if (await panel().isVisible()) await panel().getByTestId('notice-column-close').click();
  await expect(panel()).toBeHidden();
};
const load = async () => {
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
};

test.beforeAll(async ({ browser, baseURL }) => {
  test.setTimeout(240_000);
  const desktop = await browser.newContext({ baseURL, viewport: { width: 1500, height: 950 } });
  contexts = [desktop, await browser.newContext({ ...iphone, baseURL })];
  page = await desktop.newPage();
  phone = await contexts[1].newPage();
  await closeAllSessions();
  await load();
  await clearQuestions(page);
  const bc = `& ${psQuote(buildBctl())}`;
  const ask = (title: string) => `notice post --kind action --title ${psQuote(title)} --option 'yes=Yes' --option 'no=No' --recommend yes`;
  const script = [
    `${bc} ${ask(OTHER)}`,
    `$id = ${bc} ${ask(LATER)}`,
    `${bc} notice wait $id --timeout 10m > ${psQuote(dir.file('answer'))}`
  ].join('; ');
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
  await textarea(page).press('Enter');
  await openInbox();
  await expect(windowNeeds()).toContainText(LATER, { timeout: 90_000 });
  await phone.goto('/m/');
  await expect(onPhone('needs')).toBeVisible({ timeout: 45_000 });
});

test.afterAll(async () => {
  // The other question is still open, and the panel with it: the next spec's window would open narrowed by it.
  if (page) await putAllAway(page).catch((e) => console.log(`[snooze] not put away: ${e}`));
  for (const c of contexts) await c.close();
  await closeAllSessions().catch(() => {});
  dir.dispose();
});

// One story: each part goes on from where the one before it left the question.
test('a question put off leaves every list and comes back: by the user, by its time, and with its answer', async () => {
  test.setTimeout(420_000);
  await showQuestion(page, LATER);
  await card().getByTestId('snooze').click();
  const choices = card().getByTestId('snooze-choices');
  await expect(choices.getByTestId('snooze-choice').first()).toBeFocused();
  await shoot(page, 'window-choices');
  // Esc closes the choices, not the panel.
  await page.keyboard.press('Escape');
  await expect(choices).toHaveCount(0);
  await expect(card()).toContainText(LATER);
  await expect(card().getByTestId('snooze')).toBeFocused();

  await card().getByTestId('snooze').click();
  const hour = choices.locator('[data-choice="hour"]');
  // The time of day alone: past midnight the phone writes the date with it, and the choice only the weekday.
  const when = /\d{1,2}:\d{2}(\s?[AP]M)?/.exec(await hour.locator('.when').innerText())![0];
  await hour.click();
  // The panel goes on to the next question.
  await expect(card()).toContainText(OTHER);
  await expect(panel().getByTestId('notice-column-row').filter({ hasText: LATER })).toHaveCount(0);
  await expect(windowSnoozed()).toContainText(when);
  await expect(page.locator('[data-testid="post-marker"]').first()).toHaveAttribute('data-count', '1');
  await expect(windowNeeds()).not.toContainText(LATER);
  await expect(page.getByTestId('questions-pill').locator('.count')).toHaveText(/^1\b/);
  await expect(onPhone('needs')).toHaveCount(0, { timeout: 20_000 });
  await expect(onPhone('snoozed').getByTestId('snoozed-until')).toContainText(when);
  await shoot(page, 'window-snoozed');
  await phoneSaysNothing();
  await onPhone('snoozed').getByTestId('snooze-wake').scrollIntoViewIfNeeded();
  const [wake, change] = await Promise.all(['snooze-wake', 'snooze'].map((id) => onPhone('snoozed').getByTestId(id).boundingBox()));
  expect(change!.y).toBe(wake!.y);
  await shoot(phone, 'phone-snoozed');

  // Read again, the window has the asking terminal in front, so the command bar takes no command: its panel says that it is ready.
  await page.goto('/?auto-session');
  await expect(card()).toContainText(OTHER, { timeout: 30_000 });
  await openInbox();
  await expect(windowSnoozed()).toContainText(when, { timeout: 30_000 });
  await expect(windowNeeds()).not.toContainText(LATER);

  // Woken on the phone it is back on both, and the window does not open by itself.
  await closePanel();
  await phoneSaysNothing();
  await onPhone('snoozed').getByTestId('snooze-wake').tap();
  await expect(onPhone('needs')).toBeVisible({ timeout: 20_000 });
  await expect(windowNeeds()).toContainText(LATER, { timeout: 20_000 });
  await expect(windowSnoozed()).toHaveCount(0);
  await expect(panel()).toBeHidden();

  // At a time picked on the phone it comes back by itself, everywhere, and the window opens on it.
  await closePanel();
  await onPhone('needs').getByTestId('snooze').tap();
  await onPhone('needs').getByTestId('snooze-pick-set').scrollIntoViewIfNeeded();
  // It came back by the user's own press on this phone: no warning that something changed by itself.
  expect(await phone.getByTestId('question-changed').innerText()).toBe('');
  await shoot(phone, 'phone-choices');
  for (const b of await onPhone('needs').getByTestId('snooze-choices').getByRole('button').all())
    expect((await b.boundingBox())!.height).toBeGreaterThanOrEqual(44);
  // The next minute that is at least a moment ahead, on the reader's own clock (the field's own earliest time is now).
  const pick = onPhone('needs').getByTestId('snooze-pick');
  const minutes = new Date().getSeconds() > 45 ? 2 : 1;
  const next = new Date(Date.parse(`${await pick.getAttribute('min')}:00Z`) + minutes * 60_000).toISOString().slice(0, 16);
  await pick.fill(next);
  await onPhone('needs').getByTestId('snooze-pick-set').tap();
  await expect(onPhone('snoozed')).toBeVisible({ timeout: 20_000 });
  await expect(windowSnoozed()).toHaveCount(1, { timeout: 20_000 });
  // Gone first: a list that has not caught up yet would pass for its return.
  await expect(windowNeeds()).not.toContainText(LATER);

  await expect(windowNeeds()).toContainText(LATER, { timeout: 150_000 });
  await expect(windowSnoozed()).toHaveCount(0);
  await expect(onPhone('needs')).toBeVisible({ timeout: 20_000 });
  await expect(card()).toContainText(LATER, { timeout: 20_000 });

  // A snoozed question still takes its answer, and its terminal gets it.
  await showQuestion(page, LATER);
  await card().getByTestId('snooze').click();
  await card().locator('[data-choice="morning"]').click();
  await expect(onPhone('snoozed')).toBeVisible({ timeout: 20_000 });
  await onPhone('snoozed').getByRole('radio', { name: /^No\b/ }).tap();
  await phoneSaysNothing();
  await shoot(phone, 'phone-answers-snoozed');
  await onPhone('snoozed').getByTestId('mobile-round-send').tap({ timeout: 15_000 });
  await expect.poll(() => (existsSync(dir.file('answer')) ? readFileSync(dir.file('answer'), 'utf8') : ''), { timeout: 30_000 }).toMatch(/\bno\b/i);
  await expect(windowSnoozed()).toHaveCount(0);
});
