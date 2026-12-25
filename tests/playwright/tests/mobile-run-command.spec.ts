// e2e: linux
/**
 * "Run a command" on the phone: from the Terminals tab, a line runs in a new terminal in the chosen project, and that
 * terminal opens with it typed. Frontend only, as `mobile-held-accept.spec.ts`: `/ws` is answered in the test.
 *
 * Screenshots are written to this test's output directory; the first is taken before the button is looked for, so the
 * same spec run on an older commit shows what that one offered.
 */
import { test, expect, devices, type WebSocketRoute } from '@playwright/test';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const PROJECT = { key: 'origin:github.com/acme/web-api', name: 'web-api', branch: 'main' };

function fakeHost(ws: WebSocketRoute, sent: Array<{ type: string; payload: Record<string, unknown> }>): void {
  ws.onMessage((raw) => {
    const msg = JSON.parse(String(raw)) as { type?: string; payload?: Record<string, unknown> };
    const p = msg.payload ?? {};
    if (!msg.type || typeof p.correlationId !== 'string') return;
    sent.push({ type: msg.type, payload: p });
    const reply = (payload: Record<string, unknown>) =>
      ws.send(JSON.stringify({ type: `${msg.type}:result`, payload: { ...payload, correlationId: p.correlationId } }));
    const screen = (seq: number, lines: string[]) => ws.send(JSON.stringify({ type: 'screen:event', payload: {
      watchId: 'w-1', event: { type: 'snapshot', seq, cols: 60, rows: 20, lines, cursor: { row: 0, col: 0, visible: true }, state: 'idle' }
    } }));
    switch (msg.type) {
      case 'process:listActivity':
        return reply({ processes: [{ processId: 'p-a', sessionManagerId: 'sm-1', name: 'claude', state: 'working', agent: 'claude',
          title: 'Run the migration', startedAt: new Date(Date.now() - 600_000).toISOString(), lastOutputAt: new Date().toISOString(), project: PROJECT }] });
      case 'post:list': return reply({ posts: [] });
      case 'desktop:list':
        return ws.send(JSON.stringify({ type: 'desktop:listed', payload: { status: 'ok', desktops: [], correlationId: p.correlationId } }));
      case 'hosts:list': return reply({ hosts: [], scan: { state: 'done', candidates: 0 } });
      case 'process:preview': return reply({ previews: {} });
      case 'process:spawnInProject': return reply({ processId: 'p-run', sessionManagerId: 'sm-1', name: 'bash' });
      case 'screen:watch':
        reply({ watchId: 'w-1' });
        return screen(1, ['~/web-api $']);
      case 'screen:inputAny':
        reply({});
        return screen(2, ['~/web-api $ npm test', '', '  42 tests passed', '', '~/web-api $']);
      default: return reply({});
    }
  });
}

for (const colorScheme of ['light', 'dark'] as const) {
  test(`a command is run from the Terminals tab, and its terminal opens (${colorScheme})`, async ({ browser, baseURL }, testInfo) => {
    const context = await browser.newContext({ ...iphone, baseURL, colorScheme });
    const page = await context.newPage();
    const sent: Array<{ type: string; payload: Record<string, unknown> }> = [];
    const shoot = (name: string) => page.screenshot({ path: testInfo.outputPath(`${name}-${colorScheme}.png`) });
    try {
      await page.addInitScript(() => localStorage.setItem('beagle.mobile.recentCommands', JSON.stringify(['git status', 'npm test'])));
      await page.routeWebSocket(/\/ws$/, (ws) => fakeHost(ws, sent));
      await page.goto('/m/?scopes=terminal');
      await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      await page.getByTestId('mobile-tab-terminals').tap();
      await expect(page.getByTestId('mobile-terminal-section').first()).toBeVisible();
      await shoot('terminals');

      await page.getByTestId('mobile-run-open').tap();
      await page.getByTestId('mobile-recent-command').filter({ hasText: 'npm test' }).tap();
      await expect(page.getByTestId('mobile-run-line')).toHaveValue('npm test');
      for (const id of ['mobile-run-go', 'mobile-run-line', 'mobile-run-open'])
        expect((await page.getByTestId(id).boundingBox())!.height, `${id} is too small for a finger`).toBeGreaterThanOrEqual(44);
      await shoot('run');
      await page.getByTestId('mobile-run-go').tap();

      await expect(page.getByTestId('terminal-view')).toHaveAttribute('data-process-id', 'p-run');
      await expect(page.getByTestId('watch-screen')).toContainText('42 tests passed');
      await expect(page.getByTestId('terminal-compose')).toHaveValue('');
      await shoot('output');
      const typed = sent.filter((m) => m.type === 'screen:inputAny').map((m) => Buffer.from(String(m.payload.data), 'base64').toString());
      expect(typed).toEqual(['npm test\r']);
      expect(sent.find((m) => m.type === 'screen:inputAny')!.payload.atPrompt).toBe(true);
      const spawned = sent.filter((m) => m.type === 'process:spawnInProject');
      expect(spawned).toHaveLength(1);
      expect(spawned[0].payload).toMatchObject({ project: PROJECT.key });
      expect(JSON.stringify(spawned[0].payload)).not.toContain('npm test');
    } finally {
      await context.close();
    }
  });
}
