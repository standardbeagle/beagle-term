// e2e: linux
/**
 * A terminal the computer's window has open refuses what the phone types until the user accepts that. The inbox card and
 * the terminal view say the same and offer the same "Type anyway", accepting in one covers the other, and the words
 * typed on the phone stay until they are in the terminal.
 *
 * Frontend only, as `mobile-card-identity-fixture.spec.ts`: `/ws` is answered in the test, with the web host's memory
 * of the acceptance (`HeldTerminalGrants`) played by `granted`. `mobile-held-consent.spec.ts` drives the real host.
 *
 * Screenshots of both places are written to this test's output directory, taken before the button is looked for, so
 * the same spec run on an older commit shows what that one said.
 */
import { test, expect, devices, type Page, type WebSocketRoute } from '@playwright/test';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const NOW = Date.now();
const iso = (minutesAgo: number) => new Date(NOW - minutesAgo * 60_000).toISOString();
const HOLDER = 'win-1';
const QUESTION = 'Your computer’s window has this terminal open. Type here anyway?';

const terminal = (processId: string, title: string) => ({
  processId, sessionManagerId: 'sm-1', name: 'claude', state: 'needs-input', agent: 'claude', title,
  evidence: 'What should I do next?', startedAt: iso(40), lastOutputAt: iso(1),
  project: { key: 'origin:github.com/acme/web-api', name: 'web-api', branch: 'main' }
});

const LINES = ['● The migration is ready and all tests pass.', '', '  What should I do next?', '', '>'];

/** The host: both terminals are open in the computer's window. Returns every request to type. */
function fakeHost(ws: WebSocketRoute, typed: Array<Record<string, unknown>>): void {
  const granted = new Set<unknown>();
  ws.onMessage((raw) => {
    let msg: { type?: string; payload?: Record<string, unknown> };
    try { msg = JSON.parse(String(raw)); } catch { return; }
    const p = msg.payload ?? {};
    if (!msg.type || typeof p.correlationId !== 'string') return;
    const reply = (suffix: string, payload: Record<string, unknown>) =>
      ws.send(JSON.stringify({ type: `${msg.type}${suffix}`, payload: { ...payload, correlationId: p.correlationId } }));
    switch (msg.type) {
      case 'process:listActivity':
        return reply(':result', { processes: [terminal('p-a', 'Run the migration'), terminal('p-b', 'Write the notes')] });
      case 'post:list':
        return reply(':result', { posts: [] });
      case 'desktop:list':
        return ws.send(JSON.stringify({ type: 'desktop:listed', payload: { status: 'ok', desktops: [], correlationId: p.correlationId } }));
      case 'hosts:list':
        return reply(':result', { hosts: [], scan: { state: 'done', candidates: 0 } });
      case 'process:preview':
        return reply(':result', { previews: {} });
      case 'screen:watch':
        reply(':result', { watchId: `w-${p.processId}` });
        return ws.send(JSON.stringify({ type: 'screen:event', payload: {
          watchId: `w-${p.processId}`,
          event: { type: 'snapshot', seq: 1, cols: 60, rows: 20, lines: LINES, cursor: { row: 4, col: 2, visible: true }, state: 'needs-input' }
        } }));
      case 'msg:send':
        typed.push(p);
        if (p.force === HOLDER) granted.add(p.processId);
        return granted.has(p.processId)
          ? reply(':result', { status: 'delivered', typedWhileHeld: true })
          : reply(':error', { error: 'held', code: 'held', holderClientId: HOLDER });
      default:
        return reply(':result', {});
    }
  });
}

async function openPhone(page: Page, typed: Array<Record<string, unknown>>): Promise<void> {
  await page.routeWebSocket(/\/ws$/, (ws) => fakeHost(ws, typed));
  await page.goto('/m/');
  await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
}

for (const colorScheme of ['light', 'dark'] as const) {
  test(`a terminal open at the computer can be typed into from its card and its view (${colorScheme})`, async ({ browser, baseURL }, testInfo) => {
    const context = await browser.newContext({ ...iphone, baseURL, colorScheme });
    const page = await context.newPage();
    const typed: Array<Record<string, unknown>> = [];
    const shoot = (name: string) => page.screenshot({ path: testInfo.outputPath(`${name}-${colorScheme}.png`) });
    const row = (id: string) => page.locator(`[data-testid="mobile-row"][data-row-key="term:${id}"]`);
    const forces = (id: string) => typed.filter((p) => p.processId === id).map((p) => p.force);
    try {
      await openPhone(page, typed);

      // ---- the terminal's own view: the words stay in the box until they are typed --------------------
      await row('p-b').getByTestId('mobile-open-terminal').tap();
      const box = page.getByTestId('terminal-compose');
      await box.fill('Write the release notes');
      await page.getByTestId('terminal-send').tap();
      await expect(page.getByTestId('terminal-status')).toContainText(QUESTION);
      await shoot('terminal');
      await expect(box).toHaveValue('Write the release notes');
      await page.getByTestId('terminal-type-anyway').tap();
      await expect(box).toHaveValue('');
      expect(forces('p-b')).toEqual([undefined, HOLDER]);
      await page.getByTestId('terminal-back').tap();

      // ---- its card: accepted once, so nothing is asked there -----------------------------------------
      await row('p-b').getByTestId('mobile-quick-reply').first().tap();
      await expect.poll(() => forces('p-b')).toEqual([undefined, HOLDER, undefined]);
      await expect(row('p-b')).not.toContainText(QUESTION);

      // ---- another terminal's card: the same question, with the same button ---------------------------
      await row('p-a').getByTestId('mobile-quick-reply').first().tap();
      await expect(row('p-a')).toContainText(QUESTION);
      await row('p-a').scrollIntoViewIfNeeded();
      await shoot('inbox');
      const accept = row('p-a').getByTestId('terminal-type-anyway');
      expect((await accept.boundingBox())!.height, 'too small for a finger').toBeGreaterThanOrEqual(44);
      await accept.tap();
      await expect(row('p-a')).not.toContainText(QUESTION);
      const [first, again] = typed.filter((p) => p.processId === 'p-a');
      expect(again).toMatchObject({ text: first.text, force: HOLDER });
    } finally {
      await context.close();
    }
  });
}
