// e2e: linux
/**
 * The phone's project Summary leads with what the project waits on the user for: the question in the daemon's words,
 * and one tap to its terminal. Two cards wait, so the longest wait comes first. A question the daemon read whole also
 * has its choices there: a press sends that one, and a question that changed meanwhile says nothing was sent.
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

type Reply = Record<string, unknown> & { error?: string };

function fakeHost(ws: WebSocketRoute, answer: (type: string, payload: Record<string, unknown>) => Reply | null = () => null): void {
  ws.onMessage((raw) => {
    let msg: { type?: string; payload?: Record<string, unknown> };
    try { msg = JSON.parse(String(raw)); } catch { return; }
    const correlationId = msg.payload?.correlationId;
    if (!msg.type || typeof correlationId !== 'string') return;
    const own = answer(msg.type, msg.payload!);
    const payload: Record<string, unknown> =
      own ?? (msg.type === 'process:listActivity' ? { processes: rows }
        : msg.type === 'project:summary' ? summary
          : msg.type === 'process:preview' ? { previews: {} }
            : msg.type === 'hosts:list' ? { hosts: [], scan: { state: 'done', candidates: 0 } }
              : msg.type === 'desktop:list' ? { status: 'ok', desktops: [] }
                : msg.type === 'post:list' ? { posts: [] } : {});
    const type = own?.error ? `${msg.type}:error` : msg.type === 'desktop:list' ? 'desktop:listed' : `${msg.type}:result`;
    ws.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
  });
}

for (const colorScheme of ['light', 'dark'] as const) {
  test(`phone project Summary leads with the question and opens its terminal (${colorScheme})`, async ({ browser, baseURL }, testInfo) => {
    const context = await browser.newContext({ ...iphone, baseURL, colorScheme });
    const page = await context.newPage();
    try {
      await page.routeWebSocket(/\/ws$/, (ws) => fakeHost(ws));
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
      // Read in one go: the pages may still be sliding, and boxes read one after the other are of different moments.
      const { row, mark, ask } = await asks.nth(0).evaluate((el) => {
        const box = (e: Element) => { const { x, width } = e.getBoundingClientRect(); return { x, width }; };
        return { row: box(el), mark: box(el.querySelector('.state-ring')!), ask: box(el.querySelector('.ask')!) };
      });
      expect(mark.width).toBeLessThanOrEqual(24);
      expect(mark.x).toBeGreaterThanOrEqual(row.x);
      expect(mark.x + mark.width).toBeLessThanOrEqual(ask.x);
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

/** Worded as the daemon words it (`ProcessRpcHandler.Prompts.cs`), so what fits here fits a real phone; the path is long enough to wrap. */
const TRUST = {
  id: 'q1', question: 'Trust this folder?', detail: ['/w/clients/northwind/storefront/checkout-web', 'Claude Code can read, edit and run files here.'], choices: [
    { index: 1, label: 'Yes, I trust this folder', title: 'Trust folder',
      effect: 'Claude can read, change and run files in this folder.' },
    { index: 0, label: 'No, exit', title: "Don't trust, stop Claude", effect: 'This session ends and its task does not run. No files change.' }
  ]
};
const PROCEED = {
  id: 'q2', question: 'Do you want to proceed?', detail: ['Bash command', '', '  npm run build', '  Build the project'],
  choices: ['Yes', "Yes, and don't ask again for npm run build", 'No'].map((label, index) => ({ index, label }))
};

for (const colorScheme of ['light', 'dark'] as const) {
  test(`phone project Summary answers with the menu’s own choices (${colorScheme})`, async ({ browser, baseURL }, testInfo) => {
    const context = await browser.newContext({ ...iphone, baseURL, colorScheme });
    const page = await context.newPage();
    const answers: Array<Record<string, unknown>> = [];
    let prompt: unknown = TRUST;
    try {
      await page.routeWebSocket(/\/ws$/, (ws) => {
        const asked = structuredClone(summary) as { hosts: Array<{ summary: { projects: Array<{ terminals: Array<Record<string, unknown>> }> } }> };
        fakeHost(ws, (type, payload) => {
          if (type === 'project:answerPrompt') {
            answers.push(payload);
            if (answers.length > 1) { prompt = null; return { sent: true, confirmed: true }; }
            prompt = PROCEED;
            return { error: 'Nothing was sent. The question changed.' };
          }
          if (type !== 'project:summary') return null;
          asked.hosts[0].summary.projects[0].terminals[1].prompt = prompt;
          return asked;
        });
      });
      await page.goto('/m/');
      await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      await page.getByTestId('mobile-tab-terminals').tap();
      await page.getByTestId('mobile-terminals-by-project').tap();
      await page.getByTestId('mobile-project-open').first().tap();
      const sheet = page.getByTestId('mobile-project-screen');
      await sheet.getByTestId('mobile-project-tabs-tab').filter({ hasText: 'Summary' }).tap();

      const card = sheet.getByTestId('mobile-summary-waiting');
      const choices = card.getByTestId('prompt-choice');
      // Only the terminal whose question was read has buttons; the other keeps the way to its terminal.
      await expect(choices.locator('.title')).toHaveText(['Trust folder', "Don't trust, stop Claude"], { timeout: 15_000 });
      await expect(card.getByTestId('mobile-summary-ask').nth(0)).toContainText('Open its terminal');
      await expect(card.getByTestId('mobile-summary-ask').nth(1)).toContainText('Open its terminal');
      await expect(choices.nth(1)).toBeEnabled();
      const shoot = async (name: string) => {
        const path = testInfo.outputPath(`${name}-${colorScheme}.png`);
        await page.screenshot({ path });
        await testInfo.attach(`${name}-${colorScheme}`, { path, contentType: 'image/png' });
      };
      await shoot('phone-answer-trust');
      // Both choices are on screen without scrolling: one alone would read as the only way on.
      await expect(choices.nth(1)).toBeInViewport({ ratio: 1 });
      expect((await choices.nth(0).boundingBox())!.height).toBeGreaterThanOrEqual(44);
      expect(answers).toEqual([]);

      await choices.nth(1).tap();
      await expect(card.getByTestId('prompt-result').first()).toHaveText('Nothing was sent. The question changed.');
      await expect(choices.locator('.title')).toHaveText(['Yes', "Yes, and don't ask again for npm run build", 'No']);
      await expect(choices.nth(2)).toBeEnabled();
      await shoot('phone-answer-changed');
      await choices.nth(2).tap();
      await expect(card.getByTestId('prompt-result').first()).toHaveText('Sent.');
      await expect(choices).toHaveCount(0);
      expect(answers).toEqual([
        expect.objectContaining({ hostKey: 'local', processId: 't-old', promptId: 'q1', choice: 0, label: 'No, exit' }),
        expect.objectContaining({ hostKey: 'local', processId: 't-old', promptId: 'q2', choice: 2, label: 'No' })
      ]);
    } finally {
      await context.close();
    }
  });
}
