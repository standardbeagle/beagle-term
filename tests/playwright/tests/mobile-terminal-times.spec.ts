// e2e: linux
/**
 * A phone in India reading a terminal's times: the list says how long, the opened terminal says when, in the phone's own
 * zone, and a tap gives the whole date. Frontend only: `/ws` is answered here, as in `mobile-terminal-sections.spec.ts`.
 */
import { test, expect, devices, type WebSocketRoute } from '@playwright/test';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const FINISHED = Date.now() - 3 * 60_000;
const ROW = { processId: 't-1', sessionManagerId: 'sm-1', name: 'claude', state: 'idle', agent: 'claude', title: 'Docs pass',
  startedAt: new Date(Date.now() - 20 * 60_000).toISOString(), lastOutputAt: new Date(FINISHED - 60_000).toISOString(), folder: 'docs',
  outcome: { at: FINISHED, said: null, kind: 'finished' } };

function fakeHost(ws: WebSocketRoute): void {
  ws.onMessage((raw) => {
    let msg: { type?: string; payload?: Record<string, unknown> };
    try { msg = JSON.parse(String(raw)); } catch { return; }
    const correlationId = msg.payload?.correlationId;
    if (!msg.type || typeof correlationId !== 'string') return;
    const answers: Record<string, Record<string, unknown>> = {
      'process:listActivity': { processes: [ROW] },
      'process:preview': { previews: {} },
      'hosts:list': { hosts: [], scan: { state: 'done', candidates: 0 } },
      'desktop:list': { status: 'ok', desktops: [] },
      'post:list': { posts: [] },
      'screen:watch': { watchId: 'w-1' }
    };
    const type = msg.type === 'desktop:list' ? 'desktop:listed' : `${msg.type}:result`;
    ws.send(JSON.stringify({ type, payload: { ...answers[msg.type], correlationId } }));
  });
}

test('an opened terminal says when in the phone\u2019s zone, and the whole date on a tap', async ({ browser, baseURL }, testInfo) => {
  const context = await browser.newContext({ ...iphone, baseURL, locale: 'en-IN', timezoneId: 'Asia/Kolkata' });
  const page = await context.newPage();
  try {
    await page.routeWebSocket(/\/ws$/, fakeHost);
    await page.goto('/m/');
    await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
    await page.getByTestId('mobile-tab-terminals').tap();
    await page.getByTestId('mobile-terminal-card').tap();

    // The time is when its turn ended, not when this page was opened.
    const line = page.getByTestId('terminal-when');
    await expect(line.locator('time')).toHaveAttribute('datetime', new Date(FINISHED).toISOString());
    const parts = new Intl.DateTimeFormat('en-IN', { timeZone: 'Asia/Kolkata', hour: 'numeric', minute: '2-digit' }).formatToParts(FINISHED);
    const part = (type: string) => parts.find((p) => p.type === type)!.value;
    await expect(line).toHaveText(new RegExp(`^Finished .*${Number(part('hour'))}:${part('minute')}`));

    await line.tap();
    await expect(line).toHaveText(/20\d\d.*(IST|GMT\+5:30)/);
    // The whole date fits the phone.
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
    const files = await page.locator('.files').first().boundingBox();
    expect(files!.x + files!.width).toBeLessThanOrEqual(page.viewportSize()!.width);
    const shot = testInfo.outputPath('phone-terminal-when.png');
    await page.screenshot({ path: shot });
    await testInfo.attach('phone-terminal-when', { path: shot, contentType: 'image/png' });
  } finally {
    await context.close();
  }
});
