// e2e: linux
/**
 * A key the phone sent to a program Ctrl+Z had stopped is refused ("Not sent. This program is stopped …"), and so is a
 * Resume that did not take. Once the program is resumed at the computer the phone says neither any more: what it
 * said is no longer so.
 *
 * Frontend only: the page's `/ws` is answered in the test (`page.routeWebSocket`), as in
 * `mobile-terminal-sections.spec.ts`; the refusal is the session server's own (`ProcessRpcHandler`, `program-stopped`).
 */
import { test, expect, devices, type Page, type WebSocketRoute } from '@playwright/test';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const ID = 't-claude';
const REFUSAL = 'Not sent. This program is stopped and gets no Ctrl+C, Ctrl+\\ or Ctrl+Z until it is resumed';

class Host {
  private ws: WebSocketRoute | null = null;
  private seq = 1;

  /** The daemon as it was when each request came. */
  answer = (ws: WebSocketRoute): void => {
    this.ws = ws;
    ws.onMessage((raw) => {
      let msg: { type?: string; payload?: Record<string, unknown> };
      try { msg = JSON.parse(String(raw)); } catch { return; }
      const correlationId = msg.payload?.correlationId;
      if (!msg.type || typeof correlationId !== 'string') return;
      const reply = (type: string, payload: Record<string, unknown>) =>
        ws.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
      switch (msg.type) {
        case 'process:listActivity':
          return reply('process:listActivity:result', { processes: [{ processId: ID, sessionManagerId: 'sm-1', name: 'claude',
            state: 'working', agent: 'claude', title: 'Add rate limiting', startedAt: new Date().toISOString(),
            lastOutputAt: new Date().toISOString() }] });
        case 'process:preview': return reply('process:preview:result', { previews: {} });
        case 'hosts:list': return reply('hosts:list:result', { hosts: [], scan: { state: 'done', candidates: 0 } });
        case 'desktop:list': return reply('desktop:listed', { status: 'ok', desktops: [] });
        case 'post:list': return reply('post:list:result', { posts: [] });
        case 'screen:watch':
          reply('screen:watch:result', { watchId: 'w-1' });
          return this.push({ type: 'snapshot', cols: 80, rows: 2, lines: ['Working on it', ''], state: 'working' });
        case 'screen:input':
          return reply('screen:input:error', { error: REFUSAL, code: 'program-stopped' });
        case 'screen:resume':
          return reply('screen:resume:result', { suspended: true });
        default: return reply(`${msg.type}:result`, {});
      }
    });
  };

  push(event: Record<string, unknown>): void {
    this.ws!.send(JSON.stringify({ type: 'screen:event', payload: { watchId: 'w-1', event: { seq: this.seq++, ...event } } }));
  }
}

async function openTerminal(page: Page, host: Host): Promise<void> {
  await page.routeWebSocket(/\/ws$/, host.answer);
  await page.goto('/m/');
  await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  await page.getByTestId('mobile-tab-terminals').tap();
  await page.getByTestId('mobile-terminal-card').tap();
  await expect(page.getByTestId('terminal-view')).toContainText('Working on it', { timeout: 15_000 });
}

test('phone terminal: what it said of a stopped program goes when the program is resumed at the computer', async ({ browser, baseURL }) => {
  const context = await browser.newContext({ ...iphone, baseURL });
  const page = await context.newPage();
  const host = new Host();
  try {
    await openTerminal(page, host);

    // Ctrl+C before the phone has heard of the stop.
    await page.locator('[data-testid="terminal-key"][data-key="ctrlC"]').tap();
    await expect(page.getByTestId('terminal-status')).toContainText('Not sent.');
    host.push({ type: 'state', state: 'suspended' });
    await expect(page.getByTestId('terminal-suspended')).toContainText('Not sent.');
    host.push({ type: 'state', state: 'working' }); // resumed at the computer
    await expect(page.getByTestId('terminal-suspended')).toHaveCount(0);
    await expect(page.getByTestId('terminal-status')).toHaveCount(0);

    // Resume on the phone that did not take, then resumed at the computer.
    host.push({ type: 'state', state: 'suspended' });
    await expect(page.getByTestId('terminal-suspended')).toContainText('Paused by Ctrl+Z.');
    await page.getByTestId('terminal-resume').tap();
    await expect(page.getByTestId('terminal-suspended')).toContainText('It is still paused.');
    host.push({ type: 'state', state: 'working' });
    await expect(page.getByTestId('terminal-suspended')).toHaveCount(0);
    await expect(page.getByTestId('terminal-status')).toHaveCount(0);
  } finally {
    await context.close();
  }
});
