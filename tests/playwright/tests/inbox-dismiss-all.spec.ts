// e2e: linux
/**
 * "Dismiss all" in the Inbox and in the panel beside the terminals: one press takes the listed notices that only want to be read;
 * the questions stay, and nothing is sent while it can be undone.
 *
 * Needs only the frontend: the page's socket is answered with a fixed desktop (fixtures/fixed-desktop.ts).
 */
import { test, expect, type Page } from '@playwright/test';
import { fixedTerminals, routeFixedHost, type FixedHost } from '../fixtures/fixed-desktop';

test.describe.configure({ timeout: 120_000 });

const OUT = process.env.BEAGLE_E2E_UI_SWEEP_OUT;
const HERE = { sessionManagerId: 'host:local', connectionKey: 'local', hostLabel: 'workbench', connectionKind: 'local', epoch: 1 };

function world(now: number): FixedHost {
  const at = (min: number) => new Date(now - min * 60_000).toISOString();
  const post = (id: string, min: number, title: string, over: Record<string, unknown> = {}) => ({
    id, title, projectKey: 'host:', projectName: 'workbench', kind: 'update', severity: 'error', demand: 'outcome', body: 'It was not added with bctl. If that was not you, remove it.', actions: [],
    from: { processId: null, name: 'BeagleTerm', agent: null }, createdAt: at(min), updatedAt: at(min), postedAt: at(min), readAt: null, cleared: false, state: 'open', answerable: false, waits: 'none', ...over
  });
  const question = (id: string, min: number, title: string) => post(id, min, title, { kind: 'action', severity: 'info', demand: null, projectKey: 'origin:github.com/acme/ledger', projectName: 'ledger', body: null,
    answerable: true, waits: 'new', from: { processId: null, name: 'Nightly checks', agent: 'claude' }, question: { options: [{ id: 'eu', label: 'Europe' }, { id: 'us', label: 'United States' }], recommended: ['eu'], multiple: false, freeText: false } });
  const questions = [question('q-region', 30, 'Which region goes first?'), question('q-keep', 22, 'Keep the old columns?'), question('q-when', 11, 'Deploy tonight or on Monday?')];
  const posts = [...questions, ...Array.from({ length: 15 }, (_, i) => post(`svc-${i}`, 40 + i, `The service worker-${i + 1} was added or changed in services.kdl`))];
  return {
    terminals: fixedTerminals(now).slice(0, 2), seen: [], sent: [], prefs: { 'sidebar.introSeen': 'true', 'rail.lensIntroSeen': 'true', 'sidebar.width': '320' },
    replies: (type) => (type === 'host:links' ? { links: [HERE] } : type === 'post:list' ? { posts } : type === 'post:dismiss' || type === 'post:read' ? {}
      : type === 'plan:attention' ? { hosts: [{ hostKey: 'local', label: 'This computer', kind: 'local', result: { at: Date.now(), daemonInstanceId: 'daemon-1', needsYouTotal: 3, forAgentsTotal: 0, forAgents: [],
        needsYou: questions.map((q) => ({ kind: 'question', title: q.title, since: Date.parse(q.createdAt), noticeId: q.id, key: q.projectKey, project: q.projectName })) } }] }
      : undefined)
  };
}

const review = (page: Page) => page.getByTestId('inbox-review').locator('[data-inbox-key^="project-notice:svc"]');
const dismissals = (host: FixedHost) => host.sent!.filter((m) => m.type === 'post:dismiss').map((m) => m.payload.ids as string[]);

test('one press in the Inbox takes the 15 notices, Undo brings them back, and in the panel the question stays', async ({ browser, baseURL }) => {
  const context = await browser.newContext({ baseURL, viewport: { width: 1400, height: 1000 }, deviceScaleFactor: 2 });
  try {
    const page = await context.newPage();
    const host = world(Date.now());
    await routeFixedHost(page, host);
    await page.goto('/');
    await page.locator('nav.sidebar [data-lens="inbox"]').click({ timeout: 60_000 });
    await expect(review(page)).toHaveCount(15, { timeout: 30_000 });
    const all = page.getByTestId('inbox-dismiss-all');
    await expect(all).toHaveText('Dismiss all 15');
    if (OUT) await page.screenshot({ path: `${OUT}/inbox-dismiss-all.png` });

    await all.press('Enter');
    await expect(review(page)).toHaveCount(0);
    await expect(page.getByTestId('inbox-needs').locator('li.card')).toHaveCount(3);
    const said = page.getByTestId('dismissed-all');
    await expect(said).toContainText('15 notices dismissed.');
    if (OUT) await page.screenshot({ path: `${OUT}/inbox-dismissed.png` });
    await said.getByRole('button', { name: 'Undo' }).click();
    await expect(review(page)).toHaveCount(15);
    expect(dismissals(host)).toEqual([]);

    // The panel, on one of the notices: it goes on to a question.
    await review(page).first().click();
    const panel = page.getByTestId('notice-column');
    const inPanel = panel.getByTestId('notice-column-dismiss-all');
    await expect(inPanel).toHaveText('Dismiss all 15');
    if (OUT) await page.screenshot({ path: `${OUT}/panel-dismiss-all.png` });
    await inPanel.click();
    await expect(panel).toHaveAttribute('data-notice-id', /^q-/);
    await expect(inPanel).toHaveCount(0);
    await expect(said).toBeVisible();
    // The line with Undo covers none of the question's buttons.
    if (OUT) await page.screenshot({ path: `${OUT}/panel-dismissed.png` });
    await expect.poll(async () => {
      const [line, acts] = await Promise.all([said.boundingBox(), panel.getByTestId('panel-acts').boundingBox()]);
      return line!.y + line!.height <= acts!.y + 1 || line!.x >= acts!.x + acts!.width;
    }).toBe(true);
    await expect.poll(() => dismissals(host).flat().length, { timeout: 15_000 }).toBe(15);
    expect(dismissals(host)).toHaveLength(1);
    expect(dismissals(host)[0].every((id) => id.startsWith('svc-'))).toBe(true);
    await expect(said).toHaveCount(0);
  } finally {
    await context.close();
  }
});
