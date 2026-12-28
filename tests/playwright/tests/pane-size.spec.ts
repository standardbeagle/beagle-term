// e2e: linux
/**
 * A terminal in a pane, the program in it and the pane itself have one size, after every change of the pane.
 *
 * The program is a few lines of sh on ANOTHER host that prints its size when it is told of a new one, shown in a pane the
 * way an agent's `tmux split-window` there opens it: the page is told of a running program it did not start. Its attach
 * named that host and its resizes did not, so they went to this computer's daemon, which does not know the program: the
 * terminal took the pane's size and the program kept drawing for the one it was attached with.
 *
 * The host has no tmux shim in a Linux build, so the daemon's `process:paneOpened` is handed to the page here. All that
 * follows (the attach, the resizes, the program's own report) is the product's.
 */
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import { addDesktop, checkSshFixture, checkWorkspaceServer, closeAllSessions, sshFixtureSkipReason, tabs, textarea, waitForSession } from '../fixtures';
import { installBackendSocketSeam } from '../fixtures/layout-signals';

const HOST = 'workspace://testuser@beagle-test-ssh';

let page: Page | undefined;
test.afterEach(async () => {
  await page?.context().close();
  page = undefined;
  await closeAllSessions();
});

/** Sends `type` on the page's own bus and answers with the reply that echoes its correlation id. */
const ask = (page: Page, type: string, reply: string, payload: Record<string, unknown>) =>
  page.evaluate(async ({ type, reply, payload }) => {
    const bus = (await import('/src/lib/stores/messages.ts' as string)) as {
      send: (t: string, p: unknown) => void;
      on: (t: string, h: (p: Record<string, unknown>) => void) => () => void;
    };
    return new Promise<Record<string, unknown>>((resolve, reject) => {
      const correlationId = crypto.randomUUID();
      const timer = setTimeout(() => { off(); reject(new Error(`${reply} never came`)); }, 60_000);
      const off = bus.on(reply, (p) => {
        if (p.correlationId !== correlationId) return;
        clearTimeout(timer);
        off();
        resolve(p);
      });
      bus.send(type, { ...payload, correlationId });
    });
  }, { type, reply, payload });

interface Sizes { program: string; terminal: string; fits: boolean }

/** The size the program last reported, the emulator's, and whether that is what the pane holds. */
const sizes = (page: Page, token: string) => page.evaluate((token) => {
  type Xterm = { cols: number; rows: number; buffer: { active: { length: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } };
  for (const el of document.querySelectorAll<HTMLElement & { __beagleXterm?: Xterm }>('.desktop-content:not(.hidden) .inline-pty .xterm')) {
    const term = el.__beagleXterm;
    if (!term) continue;
    const buffer = term.buffer.active;
    let text = '';
    for (let i = 0; i < buffer.length; i++) text += `${buffer.getLine(i)?.translateToString(true) ?? ''}\n`;
    const told = [...text.matchAll(new RegExp(`${token} (\\d+) (\\d+)`, 'g'))].at(-1);
    if (!told) continue;
    const box = el.parentElement!.getBoundingClientRect();
    const drawn = el.querySelector('.xterm-screen')!.getBoundingClientRect();
    const cell = drawn.width / term.cols;
    return {
      program: `${told[2]}x${told[1]}`, terminal: `${term.cols}x${term.rows}`,
      // No wider than its box, and less than three cells short of it (the scrollbar's room).
      fits: box.width > 100 && drawn.width <= box.width + 1 && drawn.width > box.width - 3 * cell - 20,
    };
  }
  return null;
}, token) as Promise<Sizes | null>;

/** Pane, terminal and program agree, and on a size other than `before`. */
async function agree(page: Page, token: string, when: string, before?: string): Promise<string> {
  let last: Sizes | null = null;
  await expect.poll(async () => {
    last = await sizes(page, token);
    return !!last && last.fits && last.program === last.terminal && last.terminal !== before;
  }, { timeout: 10_000, message: `${when}: pane, terminal and program never agreed` }).toBe(true)
    .catch((error: Error) => { throw new Error(`${error.message}\nlast seen: ${JSON.stringify(last)}, before: ${before}`); });
  return last!.terminal;
}

test('a program on another host, in a pane this page did not start, follows every size of its pane', async ({ browser }) => {
  test.skip(!(await checkSshFixture()) || !(await checkWorkspaceServer()), sshFixtureSkipReason());
  test.setTimeout(300_000);
  await closeAllSessions();
  page = await (await browser.newContext({ viewport: { width: 1600, height: 900 } })).newPage();
  await installBackendSocketSeam(page);
  await waitForSession(page, '/?auto-session');
  await addDesktop(page, HOST, 120_000);
  await expect(tabs(page).nth(1)).toHaveClass(/active/);

  // The terminal that splits: a shell on the host.
  const leader = page.evaluate(async () => {
    const bus = (await import('/src/lib/stores/messages.ts' as string)) as { on: (t: string, h: (p: { processId: string }) => void) => () => void };
    return new Promise<string>((resolve) => { const off = bus.on('process:spawned', (p) => { off(); resolve(p.processId); }); });
  });
  await textarea(page).fill('/x sh');
  await textarea(page).press('Enter');
  const sourceProcessId = await leader;
  await expect(page.locator('.desktop-content:not(.hidden) .inline-pty .xterm')).toHaveCount(1, { timeout: 30_000 });

  // The program, started on the host by something else than this page's stores.
  const token = `SIZE-${randomUUID().slice(0, 8)}`;
  const connected = await ask(page, 'sm:connect', 'sm:connected', { connectionKind: 'ssh', connectionUri: HOST, sessionKey: randomUUID() });
  const sessionManagerId = String(connected.sessionManagerId);
  const script = `say() { echo "${token} $(stty size)"; }; trap say WINCH; say; while :; do sleep 0.1; done`;
  const spawned = await ask(page, 'process:spawn', 'process:spawned',
    { sessionManagerId, command: 'sh', args: ['-c', script], cols: 80, rows: 24, usePty: true });
  const processId = String(spawned.processId);

  await page.evaluate(({ pane, sourceProcessId }) => {
    const socket = (window as unknown as { __beagleBackendSocket: WebSocket }).__beagleBackendSocket;
    socket.dispatchEvent(new MessageEvent('message', { data: JSON.stringify({
      type: 'process:paneOpened', payload: { pane, sourceProcessId, split: { dir: 'h' } },
    }) }));
  }, { pane: { processId, paneId: '%901', windowId: '@901', sessionManagerId, command: 'sh', args: ['-c', script] }, sourceProcessId });
  await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '2', { timeout: 30_000 });

  const share = (ratio: number) => page!.evaluate(async (ratio) => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop: { id: string }; setSplitRatio(desktopId: string, ratio: number): void };
    };
    desktopStore.setSplitRatio(desktopStore.activeDesktop.id, ratio);
  }, ratio);

  // Too narrow to be drawn live: a strip, its terminal mounted and out of sight.
  await share(0.75);
  await expect(page.getByTestId('pane-glance')).toContainText(token, { timeout: 30_000 });
  // Drawn live, and moved again while its terminal is still attaching.
  await share(0.5);
  await expect.poll(() => sizes(page!, token), { timeout: 30_000, message: 'the program never came on screen' }).not.toBeNull();
  await share(0.4);
  const first = await agree(page, token, 'a strip drawn live, and moved at once');
  await share(0.25);
  const wide = await agree(page, token, 'the pane widened', first);
  await share(0.5);
  const middle = await agree(page, token, 'the pane narrowed', wide);
  await page.setViewportSize({ width: 1300, height: 760 });
  const small = await agree(page, token, 'the window shrank', middle);

  // Out of sight while the window changes, then shown again.
  await tabs(page).nth(0).click();
  await page.setViewportSize({ width: 1700, height: 900 });
  await tabs(page).nth(1).click();
  await agree(page, token, 'its desktop was shown again', small);
});
