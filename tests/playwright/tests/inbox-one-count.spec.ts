// e2e: linux
/**
 * What waits for the user is one list, the daemon's: the number on the Inbox tab, the rows under Needs you, Ctrl+Alt+J and the
 * count in the bar at the bottom go by it. Here with a question in a plan, an agent on a desktop that is not open, a posted question,
 * a permission prompt, and a message that asks nothing, which is listed and not counted.
 *
 * Needs only the frontend: the page's socket is answered with a fixed desktop (fixtures/fixed-desktop.ts).
 */
import { test, expect, type Locator, type Page } from '@playwright/test';
import { fixedTerminals, routeFixedHost, type FixedHost } from '../fixtures/fixed-desktop';

test.describe.configure({ timeout: 120_000 });

const MIN = 60_000;
const OUT = process.env.BEAGLE_E2E_UI_SWEEP_OUT;
const HERE = { sessionManagerId: 'host:local', connectionKey: 'local', hostLabel: 'workbench', connectionKind: 'local', epoch: 1 };
const ledger = { key: 'origin:github.com/acme/ledger', project: 'ledger' };

function world(now: number): { host: FixedHost; waits: Array<Record<string, unknown>> } {
  const at = (min: number) => new Date(now - min * MIN).toISOString();
  const post = (id: string, min: number, over: Record<string, unknown>) => ({
    id, projectKey: ledger.key, projectName: 'ledger', kind: 'action', severity: 'info', body: null, actions: [], from: { processId: null, name: 'Nightly checks', agent: 'claude' },
    createdAt: at(min), updatedAt: at(min), readAt: null, cleared: false, state: 'open', answerable: false, ...over
  });
  const posts = [
    post('n-region', 8, { title: 'Which region goes first?', answerable: true,
      question: { options: [{ id: 'eu', label: 'Europe' }, { id: 'us', label: 'United States' }], recommended: ['eu'], multiple: false, freeText: false } }),
    post('n-nightly', 20, { title: 'The nightly run stopped at the import step', severity: 'error',
      // As a live agent posts it: the user could write back, which does not make it a question.
      answerable: true, replyable: true, from: { processId: 't-ask', name: 'Nightly checks', agent: 'claude' } })
  ];
  const waits: Array<Record<string, unknown>> = [
    { kind: 'question', title: 'Keep the old price columns for one more release?', since: now - 95 * MIN, itemId: 'b-prices', ...ledger },
    { kind: 'waiting', title: 'Import the November orders on staging?', since: now - 31 * MIN, key: 'origin:github.com/acme/storefront', project: 'storefront',
      owner: { processId: 'closed-1', name: 'Order import', agent: 'claude' } },
    { kind: 'question', title: 'Which region goes first?', since: now - 8 * MIN, noticeId: 'n-region', ...ledger },
    { kind: 'permission', title: 'Do you want to run the migration on staging?', since: now - 4 * MIN, ...ledger, owner: { processId: 't-ask', name: 'Ship the billing migration', agent: 'claude' } }
  ];
  const host: FixedHost = {
    terminals: fixedTerminals(now).slice(0, 4), seen: [], prefs: { 'sidebar.introSeen': 'true', 'rail.lensIntroSeen': 'true', 'sidebar.width': '320' },
    replies: (type) => (type === 'host:links' ? { links: [HERE] } : type === 'post:list' ? { posts }
      : type === 'plan:attention' ? { hosts: [{ hostKey: 'local', label: 'This computer', kind: 'local', result: { at: Date.now(), daemonInstanceId: 'daemon-1', needsYouTotal: waits.length, needsYou: waits, forAgentsTotal: 0, forAgents: [] } }] }
      : undefined)
  };
  return { host, waits };
}

const rows = (page: Page) => page.getByTestId('inbox-needs').locator('li.card');
const titles = (page: Page) => rows(page).locator('.l1 .t');

for (const colorScheme of ['dark', 'light'] as const) {
  test(`the badge, the rows and the bar say the same, ${colorScheme}`, async ({ browser, baseURL }) => {
    const context = await browser.newContext({ baseURL, colorScheme, viewport: { width: 1400, height: 1000 }, deviceScaleFactor: 2 });
    try {
      const page = await context.newPage();
      const { host, waits } = world(Date.now());
      await routeFixedHost(page, host);
      await page.goto('/');
      const tab = page.locator('nav.sidebar [data-lens="inbox"]');
      await expect(tab.getByTestId('lens-count')).toHaveText('4', { timeout: 60_000 });
      await tab.click();
      await expect(page.getByTestId('inbox-needs-count')).toHaveText('4');
      // Longest waiting first; a row the window has itself keeps its own name. It has that row once its desktop is restored, seconds after the list on a busy runner.
      await expect(titles(page)).toHaveText([
        'Keep the old price columns for one more release?', 'Import the November orders on staging?', 'Which region goes first?', 'Ship the billing migration'
      ], { timeout: 30_000 });
      await expect(page.getByTestId('questions-pill')).toContainText('4 need you');
      // Listed without a post, as by a daemon from before a plan's questions were a round: it opens the item, where the question is shown.
      await expect(rows(page).first().getByTestId('inbox-act')).toHaveText('See the question');
      await expect(rows(page).nth(1).getByTestId('inbox-act')).toHaveText('Open the terminal');
      await expect(rows(page).nth(2).getByTestId('inbox-act')).toHaveText('Answer');
      // One way to one place, and every row can be put away.
      await expect(rows(page).getByTestId('inbox-open')).toHaveCount(0);
      await expect(rows(page).getByTestId('inbox-clear')).toHaveCount(4);
      const font = (l: Locator) => l.evaluate((el) => getComputedStyle(el).fontFamily);
      const own = await font(page.locator('body'));
      for (const b of [rows(page).first().getByTestId('inbox-act'), page.getByTestId('inbox-clear-all'), page.locator('.status-btn').first()]) expect(await font(b)).toBe(own);
      // It asks nothing: listed to be read, and in no count.
      await expect(page.getByTestId('inbox-review')).toContainText('The nightly run stopped at the import step');
      // Pointing at a card lights it up and moves nothing in it.
      const body = rows(page).first().locator('.body');
      const look = () => body.evaluate((el) => { const c = getComputedStyle(el); return { padding: c.paddingRight, back: c.backgroundColor }; });
      const before = await look();
      await body.hover();
      await expect.poll(async () => (await look()).back).not.toBe(before.back);
      expect((await look()).padding).toBe(before.padding);
      await page.mouse.move(1000, 500);
      if (OUT) {
        await page.screenshot({ path: `${OUT}/inbox-window-${colorScheme}.png` });
        await page.locator('nav.sidebar').screenshot({ path: `${OUT}/inbox-${colorScheme}.png` });
      }

      // The plan was answered elsewhere: at the next ask it is gone from all of them.
      waits.shift();
      await host.push!('backlog:changed', {});
      await expect(tab.getByTestId('lens-count')).toHaveText('3', { timeout: 20_000 });
      await expect(rows(page)).toHaveCount(3);
      await expect(page.getByTestId('questions-pill')).toContainText('3 need you');
    } finally {
      await context.close();
    }
  });
}

test('put away with its X, a question leaves the rows, the badge and the bar at once', async ({ browser, baseURL }) => {
  const context = await browser.newContext({ baseURL, viewport: { width: 1400, height: 1000 } });
  try {
    const page = await context.newPage();
    const { host } = world(Date.now());
    const replies = host.replies!;
    // The host takes it and says nothing more: its last list still has the question.
    host.replies = (type, payload) => (type === 'post:read' ? {} : replies(type, payload));
    await routeFixedHost(page, host);
    await page.goto('/');
    const tab = page.locator('nav.sidebar [data-lens="inbox"]');
    await expect(tab.getByTestId('lens-count')).toHaveText('4', { timeout: 60_000 });
    await tab.click();
    await rows(page).filter({ hasText: 'Which region goes first?' }).getByTestId('inbox-clear').click({ force: true });
    await expect(tab.getByTestId('lens-count')).toHaveText('3');
    await expect(rows(page).filter({ hasText: 'Which region goes first?' })).toHaveCount(0);
    await expect(page.getByTestId('questions-pill')).toContainText('3 need you');
    // Also after the host was asked again and still lists it.
    const asked = host.seen.filter((t) => t === 'plan:attention').length;
    await expect.poll(() => host.seen.filter((t) => t === 'plan:attention').length, { timeout: 30_000 }).toBeGreaterThan(asked);
    await expect(tab.getByTestId('lens-count')).toHaveText('3');
  } finally {
    await context.close();
  }
});

test('a question in a plan is put away here only: nothing is sent, it stays open, and it can be brought back', async ({ browser, baseURL }) => {
  const context = await browser.newContext({ baseURL, viewport: { width: 1400, height: 1000 }, deviceScaleFactor: 2 });
  try {
    const page = await context.newPage();
    const { host } = world(Date.now());
    await routeFixedHost(page, host);
    await page.goto('/');
    const tab = page.locator('nav.sidebar [data-lens="inbox"]');
    await expect(tab.getByTestId('lens-count')).toHaveText('4', { timeout: 60_000 });
    await tab.click();
    // The window's own row stands once its desktop is restored: nothing in the list moves after that.
    await expect(titles(page).last()).toHaveText('Ship the billing migration', { timeout: 30_000 });
    const sent = () => host.seen.filter((t) => /answer|respond|dismiss|post:read|clear/.test(t));
    const before = sent().length;
    for (const said of ['Keep the old price columns', 'Import the November orders']) {
      await rows(page).filter({ hasText: said }).getByTestId('inbox-clear').click({ force: true });
      // The rows below slide up as it goes: a press on one of them meanwhile can miss its ×.
      await expect(titles(page).filter({ hasText: said })).toHaveCount(0);
    }
    await expect(tab.getByTestId('lens-count')).toHaveText('2');
    await expect(page.getByTestId('questions-pill')).toContainText('2 need you');
    await expect(page.getByTestId('inbox-hidden')).toContainText('2 hidden here, still open.');
    // The rows themselves are gone too, once they have slid shut.
    await expect(titles(page)).toHaveText(['Which region goes first?', 'Ship the billing migration']);
    expect(sent().length).toBe(before);
    if (OUT) await page.locator('nav.sidebar').screenshot({ path: `${OUT}/inbox-hidden.png` });
    await page.getByTestId('inbox-show-hidden').click();
    await expect(tab.getByTestId('lens-count')).toHaveText('4');
    await expect(rows(page)).toHaveCount(4);
  } finally {
    await context.close();
  }
});
