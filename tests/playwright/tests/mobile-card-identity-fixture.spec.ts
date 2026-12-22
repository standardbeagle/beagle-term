// e2e: linux
/**
 * Every card the phone shows leads with WHO it is — project (and branch), then the agent — so a glance tells two
 * Claude sessions apart (docs/design/web-client/DESIGN.md, "Mobile UI › Cards").
 *
 * This spec needs only the frontend: the page's `/ws` is answered in the test (`page.routeWebSocket`) with a fixed
 * picture of a user's terminals — the shapes `process:listActivity`, `desktop:list`, `post:list` and `hosts:list`
 * answer with — so the screenshots are the same on every run and can be compared before and after a change.
 * `mobile-card-identity.spec.ts` drives the same cards from a real backend with real terminals.
 *
 * Screenshots (iPhone 13 viewport, 390x844, light and dark) of the inbox and the Terminals tab are written to this
 * test's output directory.
 */
import { test, expect, devices, type Page, type WebSocketRoute } from '@playwright/test';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const NOW = Date.now();
const iso = (minutesAgo: number) => new Date(NOW - minutesAgo * 60_000).toISOString();
const REMOTE = 'host:me@buildbox:22';

const project = (name: string, branch: string | null = 'main') => ({ key: `origin:github.com/acme/${name}`, name, branch });

/** This computer's terminals, as its daemon lists them. */
const LOCAL_ROWS = [
  { processId: 'p-a', sessionManagerId: 'sm-1', name: 'claude', state: 'needs-input', agent: 'claude',
    evidence: 'Do you want to make this edit to login.spec.ts?', title: '✳ Fix the flaky login test',
    startedAt: iso(40), lastOutputAt: iso(1), project: project('beagle-term') },
  { processId: 'p-b', sessionManagerId: 'sm-1', name: 'node', state: 'working', agent: 'agy',
    title: 'Redesign the checkout form', startedAt: iso(25), lastOutputAt: iso(0),
    project: project('acme-platform-services-checkout-frontend', 'feat/checkout-redesign') },
  { processId: 'p-c', sessionManagerId: 'sm-1', name: 'claude', state: 'idle', agent: 'claude',
    startedAt: iso(95), lastOutputAt: iso(12), project: project('web-api'),
    outcome: { at: NOW - 12 * 60_000, said: 'All 214 tests pass. Ready for review.', kind: 'finished' } },
  { processId: 'p-d', sessionManagerId: 'sm-1', name: 'claude', state: 'working', agent: 'claude',
    title: 'Add rate limiting', startedAt: iso(30), lastOutputAt: iso(0), project: project('web-api') },
  { processId: 'p-g', sessionManagerId: 'sm-1', name: 'copilot', state: 'idle', agent: 'copilot',
    startedAt: iso(15), lastOutputAt: iso(9), project: project('beagle-term', 'docs/cards') },
  { processId: 'p-e', sessionManagerId: 'sm-1', name: 'bash', state: 'idle', agent: null,
    startedAt: iso(180), lastOutputAt: iso(60), folder: 'scratch/notes' }
];

/** A remote host's terminals. */
const REMOTE_ROWS = [
  { processId: 'r-a', sessionManagerId: 'sm-r', name: 'codex', state: 'needs-input', agent: 'codex',
    evidence: 'Allow command `make test`? [y/n]', startedAt: iso(8), lastOutputAt: iso(2), project: project('web-api') }
];

const DESKTOPS = {
  status: 'ok',
  desktops: [
    { name: 'Work', processes: [
      { id: 'd-a', daemonProcessId: 'p-a', name: 'claude', command: 'claude' },
      { id: 'd-c', daemonProcessId: 'p-c', name: 'claude', command: 'claude' },
      { id: 'd-d', daemonProcessId: 'p-d', name: 'claude', command: 'claude' },
      { id: 'd-e', daemonProcessId: 'p-e', name: 'bash', command: 'bash' }
    ] },
    { name: 'Frontend', processes: [
      { id: 'd-b', daemonProcessId: 'p-b', name: 'node agy', command: 'node agy' },
      { id: 'd-g', daemonProcessId: 'p-g', name: 'Docs pass', command: 'copilot' }
    ] }
  ]
};

const POSTS = [
  { id: 'post-1', projectKey: 'origin:github.com/acme/web-api', projectName: 'web-api', kind: 'answer', state: 'open',
    answerable: true, title: 'Ship the migration to production?',
    question: { options: [{ id: 'yes', label: 'Ship it' }, { id: 'no', label: 'Hold' }] },
    from: { processId: 'p-d', name: 'claude', agent: 'claude' }, createdAt: iso(3), updatedAt: iso(3) }
];

/** What the fake host answers each request with (the reply payload, before its correlation id). */
function answer(type: string, payload: Record<string, unknown>): { type: string; payload: Record<string, unknown> } | null {
  const remote = payload.sessionManagerId === REMOTE;
  switch (type) {
    case 'process:listActivity':
      return { type: `${type}:result`, payload: { processes: remote ? REMOTE_ROWS : LOCAL_ROWS } };
    case 'post:list':
      return { type: `${type}:result`, payload: { posts: remote ? [] : POSTS } };
    case 'desktop:list':
      return { type: 'desktop:listed', payload: DESKTOPS };
    case 'hosts:list':
      return { type: `${type}:result`, payload: {
        hosts: [{ sessionManagerId: REMOTE, connectionKey: 'me@buildbox:22', hostLabel: 'buildbox', state: 'online' }],
        scan: { state: 'done', candidates: 1 } } };
    case 'process:preview':
      return { type: `${type}:result`, payload: { previews: {} } };
    default:
      return { type: `${type}:result`, payload: {} };
  }
}

function fakeHost(ws: WebSocketRoute): void {
  ws.onMessage((raw) => {
    let msg: { type?: string; payload?: Record<string, unknown> };
    try { msg = JSON.parse(String(raw)); } catch { return; }
    const correlationId = msg.payload?.correlationId;
    if (!msg.type || typeof correlationId !== 'string') return;
    const reply = answer(msg.type, msg.payload ?? {});
    if (reply) ws.send(JSON.stringify({ type: reply.type, payload: { ...reply.payload, correlationId } }));
  });
}

async function openPhone(page: Page): Promise<void> {
  await page.routeWebSocket(/\/ws$/, fakeHost);
  await page.goto('/m/');
  await expect(page.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
}

const card = (page: Page, processId: string) =>
  page.locator(`[data-testid="mobile-terminal-card"][data-process-id="${processId}"]`);
const inboxRow = (page: Page, key: string) => page.locator(`[data-testid="mobile-row"][data-row-key="${key}"]`);

for (const colorScheme of ['light', 'dark'] as const) {
  test(`phone cards lead with project and agent (${colorScheme})`, async ({ browser, baseURL }, testInfo) => {
    const context = await browser.newContext({ ...iphone, baseURL, colorScheme });
    const page = await context.newPage();
    const shoot = async (name: string) => {
      const path = testInfo.outputPath(`${name}-${colorScheme}.png`);
      await page.screenshot({ path, fullPage: true });
      await testInfo.attach(`${name}-${colorScheme}`, { path, contentType: 'image/png' });
    };
    try {
      await openPhone(page);
      // ---- the inbox: attention cards, a question, done, working, idle -------------------------------
      await expect(inboxRow(page, 'term:p-a')).toBeVisible({ timeout: 15_000 });
      await expect(inboxRow(page, 'term:r-a')).toBeVisible({ timeout: 15_000 });
      await expect(inboxRow(page, 'post:post-1')).toBeVisible();
      await expect(page.getByTestId('mobile-card-identity').first()).toBeVisible();
      await shoot('inbox');

      // ---- the Terminals tab: every terminal on every host -------------------------------------------
      await page.getByTestId('mobile-tab-terminals').tap();
      await expect(card(page, 'p-e')).toBeVisible({ timeout: 15_000 });
      await expect(card(page, 'r-a')).toBeVisible({ timeout: 15_000 });
      await shoot('terminals');

      // ---- what each card leads with ------------------------------------------------------------------
      const lead = (id: string) => card(page, id).getByTestId('mobile-card-project');
      const agent = (id: string) => card(page, id).getByTestId('mobile-card-agent');
      await expect(lead('p-a')).toHaveText('beagle-term');
      await expect(card(page, 'p-a').getByTestId('mobile-card-branch')).toHaveText('main');
      await expect(agent('p-a')).toHaveText('Claude Code');
      await expect(agent('p-b')).toHaveText('Antigravity');
      await expect(agent('p-g')).toHaveText('Copilot');
      await expect(agent('p-e')).toHaveText('Shell');
      await expect(agent('r-a')).toHaveText('Codex');
      // A long project keeps its distinguishing tail; the full name is its tooltip.
      await expect(lead('p-b')).toHaveText(/…/);
      await expect(lead('p-b')).toHaveText(/^acme-.*….*-frontend$/);
      await expect(lead('p-b')).toHaveAttribute('title', 'acme-platform-services-checkout-frontend');
      // A terminal in no project leads with its folder.
      await expect(lead('p-e')).toHaveText('scratch/notes');
      // By state the tab mixes hosts: the remote card says its host once, as its alias chip; this computer's say none.
      await expect(card(page, 'r-a').getByTestId('mobile-card-host')).toHaveText('buildbox');
      await expect(card(page, 'p-a').getByTestId('mobile-card-host')).toHaveCount(0);
      await expect(card(page, 'p-g').getByTestId('mobile-card-identity')).toContainText('Docs pass');
      await expect(card(page, 'p-g').getByTestId('mobile-card-identity')).toContainText('Frontend');

      // Each card's headline is the terminal's one name (docs/design/terminal-names.md): the user's name, the agent's
      // session title, else "<agent> · <project>" — never the command it was started with.
      const headline = (id: string) => card(page, id).getByTestId('mobile-card-name');
      await expect(headline('p-a')).toHaveText('Fix the flaky login test');
      await expect(headline('p-c')).toHaveText('Claude Code · web-api');
      await expect(headline('p-d')).toHaveText('Add rate limiting');
      await expect(headline('p-g')).toHaveText('Docs pass');
      await expect(headline('p-e')).toHaveText('bash');
      await expect(headline('r-a')).toHaveText('Codex · web-api');

      // Two Claude sessions in web-api on the same desktop read differently by name: neither needs a disambiguator.
      await expect(card(page, 'p-c').getByTestId('mobile-card-tell')).toHaveCount(0);
      await expect(card(page, 'p-d').getByTestId('mobile-card-tell')).toHaveCount(0);
      await expect(card(page, 'p-a').getByTestId('mobile-card-tell')).toHaveCount(0);
      await expect(card(page, 'r-a').getByTestId('mobile-card-tell')).toHaveCount(0);

      // Accessible names read "name, project, agent, state", and no two cards share one.
      await expect(card(page, 'p-a')).toHaveAttribute('aria-label', 'Fix the flaky login test, beagle-term on main, Claude Code, Needs you');
      await expect(card(page, 'p-e')).toHaveAttribute('aria-label', 'bash, scratch/notes, Shell, Idle');
      const names = await page.getByTestId('mobile-terminal-card').evaluateAll((els) => els.map((e) => e.getAttribute('aria-label')));
      expect(names.length).toBe(7);
      expect(new Set(names).size).toBe(names.length);

      // By project, cards sit under their host's heading, so a card there never repeats it.
      await page.getByTestId('mobile-terminals-by-project').tap();
      await expect(card(page, 'r-a')).toBeVisible();
      await expect(card(page, 'r-a').getByTestId('mobile-card-host')).toHaveCount(0);
      await shoot('terminals-by-project');

      // The inbox's cards say the same, the question included (its asker is p-d).
      await page.getByTestId('mobile-tab-inbox').tap();
      await expect(inboxRow(page, 'post:post-1').getByTestId('mobile-card-project')).toHaveText('web-api');
      await expect(inboxRow(page, 'post:post-1').getByTestId('mobile-card-name')).toHaveText('Add rate limiting');
      // The inbox mixes hosts: the remote card says its host once, as a chip; this computer's cards say none.
      await expect(inboxRow(page, 'term:r-a').getByTestId('mobile-card-host')).toHaveText('buildbox');
      await expect(inboxRow(page, 'term:p-a').getByTestId('mobile-card-host')).toHaveCount(0);
      await expect(inboxRow(page, 'term:r-a')).toHaveAttribute('aria-label', 'Codex · web-api, web-api on main, Codex, Waiting for you');
    } finally {
      await context.close();
    }
  });
}

test('a phone on its side shows a question with its first answers above the tabs, without scrolling', async ({ browser, baseURL }) => {
  const context = await browser.newContext({ ...iphone, viewport: { width: 844, height: 390 }, baseURL });
  const page = await context.newPage();
  const long = 'The job reads 2.1 million rows and opens one connection. '.repeat(8);
  const question = { ...POSTS[0], title: 'Which database should the quarterly job read from while the primary is being migrated?', body: long };
  try {
    await page.routeWebSocket(/\/ws$/, (ws) => ws.onMessage((raw) => {
      const msg = JSON.parse(String(raw)) as { type?: string; payload?: Record<string, unknown> };
      const correlationId = msg.payload?.correlationId;
      if (!msg.type || typeof correlationId !== 'string') return;
      const reply = msg.type === 'post:list' && msg.payload?.sessionManagerId !== REMOTE
        ? { type: 'post:list:result', payload: { posts: [question, { ...question, id: 'post-2', createdAt: iso(2), updatedAt: iso(2) }] } }
        : msg.type === 'process:listActivity' ? { type: `${msg.type}:result`, payload: { processes: [] } }
          : answer(msg.type, msg.payload ?? {});
      if (reply) ws.send(JSON.stringify({ type: reply.type, payload: { ...reply.payload, correlationId } }));
    }));
    await page.goto('/m/');
    const card = page.getByTestId('mobile-row').first();
    await expect(card).toContainText('Which database', { timeout: 30_000 });
    const box = async (l: ReturnType<Page['locator']>) => (await l.boundingBox())!;
    const bar = await box(page.locator('header.bar'));
    const heading = await box(page.getByTestId('mobile-needs-next'));
    expect(heading.y, 'the heading row starts under the bar').toBeGreaterThanOrEqual(bar.y + bar.height - 1);
    const dock = await box(page.getByTestId('mobile-dock'));
    for (const label of ['Ship it', 'Hold']) {
      const option = await box(card.getByRole('radio', { name: label }));
      expect(option.y + option.height, `"${label}" is under the tabs`).toBeLessThanOrEqual(dock.y);
      expect(option.height, `"${label}" is too small for a finger`).toBeGreaterThanOrEqual(44);
    }
    await page.screenshot({ path: test.info().outputPath('inbox-landscape.png') });
  } finally {
    await context.close();
  }
});
