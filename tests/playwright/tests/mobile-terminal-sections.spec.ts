// e2e: linux
/**
 * The phone's Terminals tab opens by state (`src/mobile/terminal-sections.ts`): Needs you, Working, Idle, Ended, each
 * card in its section with the most recently active first, and a terminal that starts asking moves to the top section.
 *
 * Frontend only: the page's `/ws` is answered in the test (`page.routeWebSocket`), as in
 * `mobile-card-identity-fixture.spec.ts`, and a `process:activity` push is sent from the fake host.
 */
import { test, expect, devices, type Page, type WebSocketRoute } from '@playwright/test';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const NOW = Date.now();
const iso = (minutesAgo: number) => new Date(NOW - minutesAgo * 60_000).toISOString();
const project = (name: string) => ({ key: `origin:github.com/acme/${name}`, name, branch: 'main' });

const ROWS = [
  { processId: 't-idle-old', sessionManagerId: 'sm-1', name: 'bash', state: 'idle', agent: null,
    startedAt: iso(300), lastOutputAt: iso(120), folder: 'scratch' },
  { processId: 't-ask', sessionManagerId: 'sm-1', name: 'claude', state: 'needs-input', agent: 'claude',
    evidence: 'Do you want to make this edit?', title: 'Fix the login flow', startedAt: iso(40), lastOutputAt: iso(1),
    project: project('web') },
  { processId: 't-work-a', sessionManagerId: 'sm-1', name: 'claude', state: 'working', agent: 'claude',
    title: 'Add rate limiting', startedAt: iso(30), lastOutputAt: iso(0), project: project('api') },
  { processId: 't-idle-new', sessionManagerId: 'sm-1', name: 'claude', state: 'idle', agent: 'claude',
    title: 'Docs pass', startedAt: iso(20), lastOutputAt: iso(3), project: project('docs') },
  { processId: 't-work-b', sessionManagerId: 'sm-1', name: 'codex', state: 'working', agent: 'codex',
    title: 'Migrate the schema', startedAt: iso(50), lastOutputAt: iso(0.5), project: project('api') }
];

let socket: WebSocketRoute | null = null;

function fakeHost(ws: WebSocketRoute): void {
  socket = ws;
  ws.onMessage((raw) => {
    let msg: { type?: string; payload?: Record<string, unknown> };
    try { msg = JSON.parse(String(raw)); } catch { return; }
    const correlationId = msg.payload?.correlationId;
    if (!msg.type || typeof correlationId !== 'string') return;
    const payload: Record<string, unknown> =
      msg.type === 'process:listActivity' ? { processes: ROWS }
        : msg.type === 'process:preview' ? { previews: {} }
          : msg.type === 'hosts:list' ? { hosts: [], scan: { state: 'done', candidates: 0 } }
            : msg.type === 'desktop:list' ? { status: 'ok', desktops: [] }
              : msg.type === 'post:list' ? { posts: [] } : {};
    const type = msg.type === 'desktop:list' ? 'desktop:listed' : `${msg.type}:result`;
    ws.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
  });
}

async function openTerminals(page: Page): Promise<void> {
  await page.addInitScript(() => localStorage.removeItem('beagle.mobile.terminalsView'));
  await page.routeWebSocket(/\/ws$/, fakeHost);
  await page.goto('/m/');
  await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  await page.getByTestId('mobile-tab-terminals').tap();
  await expect(page.getByTestId('mobile-terminal-card')).toHaveCount(ROWS.length, { timeout: 15_000 });
}

const section = (page: Page, id: string) => page.locator(`[data-testid="mobile-terminal-section"][data-section="${id}"]`);
const idsIn = (page: Page, id: string) =>
  section(page, id).getByTestId('mobile-terminal-card').evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));

test('phone Terminals tab: sections by state, most recent first, and an asking terminal moves to the top', async ({ browser, baseURL }, testInfo) => {
  const context = await browser.newContext({ ...iphone, baseURL });
  const page = await context.newPage();
  try {
    await openTerminals(page);
    await expect(page.getByTestId('mobile-terminals')).toHaveAttribute('data-view', 'state');

    // Sections in order, empty ones hidden, each with its count.
    const order = await page.getByTestId('mobile-terminal-section').evaluateAll((els) => els.map((e) => e.getAttribute('data-section')));
    expect(order).toEqual(['needs-you', 'working', 'idle']);
    await expect(section(page, 'needs-you').getByTestId('mobile-terminal-section-count')).toHaveText('1');
    await expect(section(page, 'working').getByTestId('mobile-terminal-section-count')).toHaveText('2');
    expect(await idsIn(page, 'needs-you')).toEqual(['t-ask']);
    expect(await idsIn(page, 'working')).toEqual(['t-work-a', 't-work-b']);
    expect(await idsIn(page, 'idle')).toEqual(['t-idle-new', 't-idle-old']);
    const shot = testInfo.outputPath('terminal-sections.png');
    await page.screenshot({ path: shot, fullPage: true });
    await testInfo.attach('terminal-sections', { path: shot, contentType: 'image/png' });

    // A working terminal starts asking: it moves into Needs you.
    socket!.send(JSON.stringify({ type: 'process:activity', payload: {
      ...ROWS[4], state: 'needs-input', evidence: 'Run the migration? [y/n]', lastOutputAt: new Date().toISOString() } }));
    await expect.poll(() => idsIn(page, 'needs-you')).toEqual(['t-work-b', 't-ask']);
    expect(await idsIn(page, 'working')).toEqual(['t-work-a']);

    // A collapsed section keeps its header and count, and stays collapsed across a reload on this device.
    await section(page, 'idle').getByTestId('mobile-terminal-section-toggle').tap();
    await expect(section(page, 'idle').getByTestId('mobile-terminal-card')).toHaveCount(0);
    await expect(section(page, 'idle').getByTestId('mobile-terminal-section-count')).toHaveText('2');
    await page.reload();
    await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
    await page.getByTestId('mobile-tab-terminals').tap();
    await expect(section(page, 'working').getByTestId('mobile-terminal-card').first()).toBeVisible({ timeout: 15_000 });
    await expect(section(page, 'idle').getByTestId('mobile-terminal-section-toggle')).toHaveAttribute('aria-expanded', 'false');

    // By project is still one tap away.
    await page.getByTestId('mobile-terminals-by-project').tap();
    await expect(page.getByTestId('mobile-terminals')).toHaveAttribute('data-view', 'project');
    await expect(page.getByTestId('mobile-project').first()).toBeVisible();
    await expect(page.getByTestId('mobile-terminal-card')).toHaveCount(ROWS.length);
  } finally {
    await context.close();
  }
});
