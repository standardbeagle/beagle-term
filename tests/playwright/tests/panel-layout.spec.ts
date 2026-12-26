// e2e: linux
/**
 * How the window's one panel lays out what an agent posted (docs/features/surfaces.md): a page with a button that its terminal
 * waits on and posts again, and a question beside it. Measured in the running window beside the terminals, as a sheet over them in a
 * narrow window, popped out, and on the phone. One case for each way it was wrong.
 */
import { test, expect, devices, type Browser, type BrowserContext, type Locator, type Page } from '@playwright/test';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, desktopSidebar, textarea } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { testTempDir } from '../fixtures/temp';
import { clearQuestions } from '../fixtures/questions';

const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const token = randomUUID().slice(0, 6);
const TITLE = `Setting up the build machine ${token}`;
const QUESTION = `Which database keeps the orders? ${token}`;
const BUTTON = 'It is signed in, get the file ready';
const report = `<!doctype html><title>Setup</title><style>:root{color-scheme:light dark}body{font:15px/1.6 system-ui;padding:16px}</style>
<h1>${TITLE}</h1><p>Five things only you can do. After that we work from here.</p>
${Array.from({ length: 30 }, (_, i) => `<h2>${i + 1}. Step</h2><p>What it does, and how you see that it worked.</p>`).join('\n')}`;

let context: BrowserContext;
let page: Page;
const dir = testTempDir('panel-layout');
const panel = () => page.getByTestId('notice-column');
const row = (text: string) => panel().getByTestId('notice-column-row').filter({ hasText: text });
const box = async (l: Locator) => (await l.boundingBox())!;
const shoot = (p: Page, name: string) => p.screenshot({ path: test.info().outputPath(`${name}.png`) });

async function show(text: string) {
  if (!(await panel().isVisible())) await page.getByTestId('questions-queue-open').click();
  const fold = panel().getByTestId('notice-column-fold');
  if (!(await row(text).isVisible()) && (await fold.isVisible())) await fold.click();
  await row(text).click();
  // Where the list is one line it folds again, and the row goes with it.
  await expect(panel().getByTestId('post-card')).toContainText(text);
}
const pageFrame = () => panel().getByTestId('page-reader').locator('iframe');
async function showPage() {
  await show(TITLE);
  await expect(pageFrame().contentFrame().getByRole('heading', { name: TITLE })).toBeVisible({ timeout: 20_000 });
}

/** The panel's three places. */
const places: Array<[string, () => Promise<void>]> = [
  ['beside the terminals', async () => { await page.setViewportSize({ width: 1500, height: 950 }); await expect(panel()).toHaveAttribute('data-placement', 'side'); }],
  ['over them in a narrow window', async () => { await page.setViewportSize({ width: 700, height: 1100 }); await expect(panel()).toHaveAttribute('data-placement', 'sheet'); }]
];

test.beforeAll(async ({ browser, baseURL }: { browser: Browser; baseURL?: string }) => {
  test.setTimeout(240_000);
  context = await browser.newContext({ baseURL, viewport: { width: 1500, height: 950 } });
  page = await context.newPage();
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await clearQuestions(page);
  const [html, corrected, posted] = [dir.file('setup.html'), dir.file('corrected.html'), dir.file('posted')];
  writeFileSync(html, report);
  writeFileSync(corrected, report.replace('Five things', 'Four things'));
  const bc = `& ${psQuote(buildBctl())}`;
  const actions = JSON.stringify([{ id: 'ready', label: BUTTON, style: 'primary', effect: { type: 'event' } }]);
  const post = (file: string) => `${bc} surface post setup-${token} --title ${psQuote(TITLE)} --html-file ${psQuote(file)} --actions $a`;
  // What waits on the page is what makes it something to answer; the terminal then corrects the page while it waits.
  const script = [
    `$a = ${psQuote(actions)}`, post(html),
    `$w = Start-Process -PassThru -FilePath ${psQuote(buildBctl())} -ArgumentList 'surface','wait','setup-${token}','--wait','600' -RedirectStandardOutput ${psQuote(dir.file('pressed'))}`,
    'Start-Sleep -Seconds 3', post(corrected),
    `${bc} notice post --kind action --title ${psQuote(QUESTION)} --option 'pg=PostgreSQL' --option 'lite=SQLite' --recommend pg`,
    `"exit $LASTEXITCODE" | Set-Content ${psQuote(posted)}`
  ].join('; ');
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
  await textarea(page).press('Enter');
  await expect.poll(() => (existsSync(posted) ? readFileSync(posted, 'utf8').trim() : ''), { timeout: 90_000 }).toMatch(/exit 0$/);
  await expect(row(TITLE)).toHaveCount(1, { timeout: 20_000 });
  await expect(row(QUESTION)).toHaveCount(1, { timeout: 20_000 });
});

test.afterAll(async () => {
  await context?.close();
  await closeAllSessions().catch(() => {});
  dir.dispose();
});

test('a page an agent posted is on screen once, in the panel; its terminal has a button in its title bar and no row above it, panel open or closed', async () => {
  await places[0][1]();
  await showPage();
  await expect(page.locator('iframe:visible')).toHaveCount(1);
  const marker = page.locator('.desktop-content:not(.hidden)').getByTestId('post-marker');
  const terminal = page.locator('.desktop-content:not(.hidden) .xterm:visible').first();
  const top = async () => Math.round((await box(terminal)).y);
  await expect(marker).toHaveCount(1);
  await expect(marker).toBeVisible();
  const beside = await top();
  const button = await box(marker);
  expect(button.y + button.height, 'the button is not in a line above the terminal').toBeLessThanOrEqual(beside);
  await shoot(page, 'title-button-open');
  await panel().getByTestId('notice-column-close').click();
  await expect(panel()).toHaveCount(0);
  await expect(marker).toBeVisible();
  await expect.poll(top, { message: 'a row came above the terminal when the panel closed' }).toBe(beside);
  await shoot(page, 'title-button-closed');
  await marker.click();
  await expect(panel()).toBeVisible();
  await showPage();
  await expect(page.locator('.desktop-content:not(.hidden)').getByTestId('page-reader')).toHaveCount(0);
  await shoot(page, 'window-wide');
});

for (const [where, place] of places) {
  test(`the page uses the panel's whole height, ${where}`, async () => {
    await place();
    await showPage();
    // The page is as high as its content: what shows it is the panel's scrolling part, right above the buttons.
    const scroller = panel().getByTestId('post-card').locator('> .scroll');
    const [frame, view, acts, whole] = [await box(pageFrame()), await box(scroller), await box(panel().getByTestId('panel-acts')), await box(panel())];
    expect(acts.y - (view.y + view.height), 'an empty strip between the page and the buttons').toBeLessThanOrEqual(16);
    expect(acts.y - (view.y + view.height), 'the page runs under the buttons').toBeGreaterThanOrEqual(-1);
    expect(whole.y + whole.height - (acts.y + acts.height), 'the buttons are not at the bottom').toBeLessThanOrEqual(2);
    expect(view.height / whole.height, 'the page has less than most of the panel').toBeGreaterThan(0.6);
    expect(frame.height, 'the page is not as high as its content').toBeGreaterThan(view.height);
    expect(await pageFrame().contentFrame().locator('html').evaluate((el) => el.scrollHeight - innerHeight), 'a second scrollbar, in the page').toBeLessThanOrEqual(1);
    await shoot(page, `height-${where.split(' ')[0]}`);
  });

  test(`the buttons are one row in view, ${where}`, async () => {
    await place();
    await showPage();
    await panel().getByTestId('post-card').locator('> .scroll').evaluate((el) => (el.scrollTop = 1e6));
    const acts = panel().getByTestId('panel-acts');
    const buttons = [acts.getByRole('button', { name: BUTTON }), acts.getByRole('button', { name: 'Mark read' }), acts.getByRole('button', { name: 'Dismiss' })];
    const drawn = [];
    for (const b of buttons) {
      await expect(b).toBeInViewport({ ratio: 1 });
      drawn.push(await box(b));
    }
    expect(Math.max(...drawn.map((d) => d.y)) - Math.min(...drawn.map((d) => d.y)), 'not in one row').toBeLessThanOrEqual(1);
    for (const [i, d] of drawn.entries()) {
      expect(d.height).toBeGreaterThanOrEqual(28);
      if (i) expect(d.x - (drawn[i - 1].x + drawn[i - 1].width), 'far apart, or touching').toBeGreaterThan(3);
      if (i) expect(d.x - (drawn[i - 1].x + drawn[i - 1].width), 'far apart, or touching').toBeLessThan(24);
    }
    await expect(panel().getByRole('button', { name: BUTTON })).toHaveCount(1);
  });
}

test('in a low panel the page keeps a readable height', async () => {
  const size = page.viewportSize()!;
  await page.setViewportSize({ width: 640, height: 520 });
  try {
    await showPage();
    expect((await box(pageFrame())).height, 'the page is a strip').toBeGreaterThanOrEqual(200);
    await expect(panel().getByTestId('panel-acts').getByRole('button', { name: 'Dismiss' }), 'its buttons cannot be reached').toBeVisible();
  } finally {
    await page.setViewportSize(size);
  }
});

test('the title and who asked are said once', async () => {
  await places[0][1]();
  await showPage();
  const card = panel().getByTestId('post-card');
  const heading = card.getByRole('heading', { name: TITLE });
  await expect(heading, 'a screen reader has no title').toHaveCount(1);
  expect((await box(heading)).height, 'the title is drawn above a page that begins with it').toBeLessThanOrEqual(1);
  const who = (await card.getByTestId('post-asker').locator('.who').innerText()).trim();
  expect(who.length).toBeGreaterThan(0);
  expect((await card.innerText()).split(who).length - 1, 'who asked, more than once').toBe(1);
  await expect(row(TITLE).locator('.detail'), 'the row of what is on screen says who asked once more').not.toContainText(who);
  // A question without a page keeps its title: nothing else says it.
  await show(QUESTION);
  await expect(card.getByRole('heading', { name: QUESTION })).toBeVisible();
  expect((await box(card.getByRole('heading', { name: QUESTION }))).height).toBeGreaterThan(10);
});

test('the age, "(updated)" and the state have spaces between them', async () => {
  await showPage();
  const asker = panel().getByTestId('post-asker');
  await expect(asker.locator('.where')).toHaveText(/\S · \S/);
  const line = asker.locator('.when');
  await expect(line).toHaveText(/^ ?· \S.* \(updated\)( · \S.*)?$/);
  await expect(line).not.toHaveText(/\S\(updated\)|\)·|\S· |· {2}/);
  // One line, whatever the panel's width: the name gives way, the time and the state do not.
  const oneLine = async () => {
    expect((await box(asker)).height, 'who asked takes more than one line').toBeLessThan(34);
    expect(await line.evaluate((el) => el.scrollWidth <= el.clientWidth + 1), 'the time is cut off').toBe(true);
  };
  await oneLine();
  const size = page.viewportSize()!;
  await page.setViewportSize({ width: 560, height: size.height });
  await oneLine();
  await page.setViewportSize(size);
});

test('one count, wherever it is shown', async ({ browser, baseURL }) => {
  test.setTimeout(120_000);
  await places[0][1]();
  const lens = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]');
  if ((await lens.getAttribute('aria-selected')) !== 'true') await lens.click();
  const phoneContext = await browser.newContext({ ...iphone, baseURL });
  try {
    const phone = await phoneContext.newPage();
    await phone.goto('/m/');
    const everywhere = async () => [
      Number((await page.getByTestId('questions-pill').locator('.count').innerText()).match(/\d+/)?.[0]),
      Number((await panel().getByTestId('notice-column-heading').innerText()).match(/\d+/)?.[0]),
      Number(await desktopSidebar(page).locator('[data-testid="inbox-needs"] h3 .n').innerText()),
      Number(await phone.getByTestId('mobile-tab-inbox').locator('.count').innerText())
    ];
    // Both were opened above, and an opened question still waits.
    await expect.poll(everywhere, { timeout: 45_000 }).toEqual([2, 2, 2, 2]);
    await shoot(page, 'counts');
    await show(QUESTION);
    await panel().getByTestId('post-mark-read').click();
    await expect.poll(everywhere, { timeout: 20_000 }).toEqual([1, 1, 1, 1]);
  } finally {
    await phoneContext.close();
  }
});

test('on the phone the page is there once, over the whole screen, with its button in view', async ({ browser, baseURL }) => {
  test.setTimeout(120_000);
  const phoneContext = await browser.newContext({ ...iphone, baseURL });
  try {
    const phone = await phoneContext.newPage();
    await phone.goto('/m/');
    const card = phone.getByTestId('mobile-section-needs').getByTestId('mobile-row').filter({ hasText: TITLE });
    await expect(card).toBeVisible({ timeout: 45_000 });
    expect((await card.innerText()).split(TITLE).length - 1).toBe(1);
    await shoot(phone, 'phone-list');
    await card.getByTestId('mobile-open-page').tap();
    const reader = phone.getByTestId('page-reader');
    await expect(reader.locator('iframe').contentFrame().getByRole('heading', { name: TITLE })).toBeVisible({ timeout: 20_000 });
    await expect(phone.locator('iframe:visible')).toHaveCount(1);
    const screen = phone.viewportSize()!;
    const [whole, frame, below] = [await box(reader), await box(reader.getByTestId('page-room')), await box(phone.getByTestId('page-below'))];
    expect([whole.width, whole.height]).toEqual([screen.width, screen.height]);
    expect(below.y - (frame.y + frame.height), 'an empty strip under the page').toBeLessThanOrEqual(2);
    expect(frame.height / screen.height).toBeGreaterThan(0.5);
    const button = phone.getByTestId('page-below').getByRole('button', { name: BUTTON });
    await expect(button).toBeInViewport({ ratio: 1 });
    expect((await box(button)).height).toBeGreaterThanOrEqual(44);
    await shoot(phone, 'phone-page');
  } finally {
    await phoneContext.close();
  }
});

test('the button in the row answers the page', async () => {
  await places[0][1]();
  await showPage();
  await panel().getByTestId('panel-acts').getByRole('button', { name: BUTTON }).click();
  await expect.poll(() => (existsSync(dir.file('pressed')) ? readFileSync(dir.file('pressed'), 'utf8') : ''), { timeout: 30_000 }).toContain('ready');
  await expect(panel().getByRole('button', { name: BUTTON })).toHaveCount(0);
});
