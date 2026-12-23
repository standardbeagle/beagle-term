// e2e: linux
/**
 * The phone's project Summary leads with what the project waits on the user for: the question in the daemon's words,
 * and one tap to its terminal. Two cards wait, so the longest wait comes first.
 *
 * Frontend only: the page's `/ws` is answered in the test (`page.routeWebSocket`), as in
 * `mobile-terminal-sections.spec.ts`; the words are the ones the daemon's `ActivityWhy` sends.
 */
import { test, expect, devices, type WebSocketRoute } from '@playwright/test';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const NOW = Date.now();
const MIN = 60_000;
const KEY = 'origin:github.com/acme/web';
const ASKS = [
  { id: 't-new', agent: 'codex', ask: 'Run npm test?', since: NOW - 2 * MIN },
  { id: 't-old', agent: 'claude', ask: 'Trust this folder?', since: NOW - 6 * MIN }
];

const rows = ASKS.map((a) => ({
  processId: a.id, sessionManagerId: 'sm-1', name: `${a.agent} in web`, nameSource: 'derived', state: 'needs-input', agent: a.agent, evidence: a.ask,
  startedAt: new Date(NOW - 30 * MIN).toISOString(), lastOutputAt: new Date(a.since).toISOString(), project: { key: KEY, name: 'web', branch: 'main' }
}));

const summary = {
  hosts: [{ hostKey: 'local', label: 'This computer', kind: 'local', error: null, summary: {
    at: NOW, daemonInstanceId: 'd1', promptsShown: true, detail: false, projects: [{
      key: KEY, name: 'web', kind: 'git', state: 'needs-input',
      timing: { activeSinceMs: NOW - 30 * MIN, workingMs: 20 * MIN, needsInputMs: 8 * MIN, idleMs: 2 * MIN, lastNeedsInputAtMs: NOW, needsInputSinceMs: NOW - 6 * MIN },
      counts: { terminals: 2, agents: 2, agentsWorking: 0, agentsNeedsInput: 2, agentsIdle: 0, agentsUnknown: 0, unreadNotices: 0,
        operationsRunning: 0, operationsDone: 0, operationsFailed: 0, operationsCancelled: 0, checksRunning: 0, operationsWithFindings: 0 },
      resources: { measured: true, cpuPercent: 3, rssBytes: 400 * 1024 * 1024, ports: [] },
      terminals: ASKS.map((a) => ({
        processId: a.id, name: `${a.agent} in web`, agent: a.agent, state: 'needs-input', branch: 'main', root: '/w/web', startedAtMs: NOW - 30 * MIN,
        stateSinceMs: a.since, cpuPercent: 1, rssBytes: 200 * 1024 * 1024, procs: 2, ports: [], workingMs: 10 * MIN, needsInputMs: 4 * MIN, idleMs: MIN,
        lastNeedsInputAtMs: NOW, why: { level: 'needs-you', rank: 0, headline: 'Waiting on you', detail: a.ask, ageStyle: 'headline', ageFrom: a.since }
      })),
      checks: { recent: [], trends: [], flaky: [] }, features: [], turns: []
    }]
  } }]
};

function fakeHost(ws: WebSocketRoute): void {
  ws.onMessage((raw) => {
    let msg: { type?: string; payload?: Record<string, unknown> };
    try { msg = JSON.parse(String(raw)); } catch { return; }
    const correlationId = msg.payload?.correlationId;
    if (!msg.type || typeof correlationId !== 'string') return;
    const payload: Record<string, unknown> =
      msg.type === 'process:listActivity' ? { processes: rows }
        : msg.type === 'project:summary' ? summary
          : msg.type === 'process:preview' ? { previews: {} }
            : msg.type === 'hosts:list' ? { hosts: [], scan: { state: 'done', candidates: 0 } }
              : msg.type === 'desktop:list' ? { status: 'ok', desktops: [] }
                : msg.type === 'post:list' ? { posts: [] } : {};
    const type = msg.type === 'desktop:list' ? 'desktop:listed' : `${msg.type}:result`;
    ws.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
  });
}

for (const colorScheme of ['light', 'dark'] as const) {
  test(`phone project Summary leads with the question and opens its terminal (${colorScheme})`, async ({ browser, baseURL }, testInfo) => {
    const context = await browser.newContext({ ...iphone, baseURL, colorScheme });
    const page = await context.newPage();
    try {
      await page.routeWebSocket(/\/ws$/, fakeHost);
      await page.goto('/m/');
      await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      await page.getByTestId('mobile-tab-terminals').tap();
      await page.getByTestId('mobile-terminals-by-project').tap();
      await page.getByTestId('mobile-project-open').first().tap();
      const sheet = page.getByTestId('mobile-project-screen');
      await sheet.getByTestId('mobile-project-tabs-tab').filter({ hasText: 'Summary' }).tap();

      const asks = sheet.getByTestId('mobile-summary-ask');
      await expect(asks).toHaveCount(2, { timeout: 15_000 });
      await expect(asks.nth(0)).toContainText('Trust this folder?');
      await expect(asks.nth(0)).toContainText('waiting 6m');
      await expect(asks.nth(1)).toContainText('Run npm test?');
      const top = async (id: string) => (await sheet.getByTestId(id).boundingBox())!.y;
      expect(await top('mobile-summary-waiting')).toBeLessThan(await top('mobile-summary-timing'));
      // A thumb's target.
      expect((await asks.nth(0).boundingBox())!.height).toBeGreaterThanOrEqual(44);
      // Its mark is drawn in the row, left of the question: it once framed the whole sheet and left that column empty.
      const [row, mark, ask] = await Promise.all([asks.nth(0).boundingBox(),
        asks.nth(0).locator('.state-ring').boundingBox(), asks.nth(0).locator('.ask').boundingBox()]);
      expect(mark!.width).toBeLessThanOrEqual(24);
      expect(mark!.x).toBeGreaterThanOrEqual(row!.x);
      expect(mark!.x + mark!.width).toBeLessThanOrEqual(ask!.x);
      // The pages slide: the Summary has arrived when the whole row is on screen.
      await expect(asks.nth(0)).toBeInViewport({ ratio: 1 });
      const shot = testInfo.outputPath(`phone-summary-${colorScheme}.png`);
      await page.screenshot({ path: shot });
      await testInfo.attach(`phone-summary-${colorScheme}`, { path: shot, contentType: 'image/png' });

      await asks.nth(0).tap();
      await expect(page.locator('[data-testid="terminal-view"][data-process-id="t-old"]')).toBeVisible({ timeout: 15_000 });
    } finally {
      await context.close();
    }
  });
}
