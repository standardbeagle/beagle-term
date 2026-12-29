// e2e: linux
import { test, expect, type Page, type WebSocketRoute } from '@playwright/test';
import { addDesktop, textarea, waitForSession } from '../fixtures';

/**
 * The page loses its link to the BeagleTerm backend. The link is cut at the page's own socket, so the backend, its
 * daemon and every other spec's session are untouched. While it is down nothing may look healthy, a submitted line
 * stays with the user, and nothing runs by itself afterwards: BeagleTerm cannot know that it did not run before.
 */
async function cuttableLink(page: Page) {
  const live = new Map<WebSocketRoute, WebSocketRoute>();
  const sent: string[] = [];
  let down = false;
  await page.routeWebSocket(/\/ws$/, (ws) => {
    if (down) { void ws.close(); return; }
    const server = ws.connectToServer();
    live.set(ws, server);
    ws.onMessage((message) => { sent.push(String(message)); server.send(message); });
    server.onMessage((message) => ws.send(message));
    ws.onClose(() => { live.delete(ws); void server.close(); });
  });
  return {
    /** Commands that left the page and hold `text`. */
    execs: (text: string) => sent.filter((m) => m.includes('"type":"sm:exec"') && m.includes(text)).length,
    async cut() {
      down = true;
      // Both ends, as when the backend goes: closing the page's end alone leaves the backend talking to a dead page.
      for (const [ws, server] of [...live]) { live.delete(ws); await ws.close(); await server.close(); }
    },
    restore() { down = false; }
  };
}

/**
 * In a narrow pane too, what the bar says about the link (and Run) is whole inside it, the entry keeps its room, and
 * nothing lies over the note or Run, with the keyboard in the entry or out of it. `line` is what the entry holds.
 */
async function noteFitsNarrowPanes(page: Page, at: string, line: string) {
  const entryBox = textarea(page);
  const active = '.desktop-content:not(.hidden)';
  const style = await page.addStyleTag({ content: '/* the pane width, set below */' });
  try {
    for (const width of [900, 700, 600, 340, 150]) {
      await style.evaluate((el, css) => { el.textContent = css; }, `${active} { max-width: ${width}px !important; }`);
      await page.evaluate(() => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))));
      const bar = page.locator(`${active} .command-input`);
      const height = async () => Math.round((await bar.boundingBox())!.height);
      if (!line) {
        const empty = await height();
        // `@1 ` names this machine: the button beside the entry says `once`.
        for (const typed of ['x', '@1', '@1 ']) {
          await entryBox.fill(typed);
          expect(await height(), `the bar moved at "${typed}": ${at}, a pane of ${width} px`).toBe(empty);
        }
        await entryBox.fill('');
        expect(await height(), `the bar moved as the line was cleared: ${at}, a pane of ${width} px`).toBe(empty);
      }
      for (const inEntry of [true, false]) {
        await entryBox.evaluate((el, on) => { if (on) el.focus(); else (el as HTMLElement).blur(); }, inEntry);
        await page.evaluate(() => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))));
        const covered = await bar.evaluate((el) => [...el.querySelectorAll('.link-note, .connect-retry')].filter((part) => {
          const r = part.getBoundingClientRect();
          return [r.left + 3, (r.left + r.right) / 2, r.right - 3].some((x) => !part.contains(document.elementFromPoint(x, (r.top + r.bottom) / 2)));
        }).map((part) => part.className));
        expect(covered, `covered ${at}, a pane of ${width} px, keyboard ${inEntry ? 'in' : 'out of'} the entry`).toEqual([]);
      }
      const seen = await bar.evaluate((bar) => {
        const box = bar.getBoundingClientRect();
        const entry = bar.querySelector('textarea')!.getBoundingClientRect();
        const parts = [...bar.querySelectorAll('.link-note, .connect-retry')].map((el) => ({ el, r: el.getBoundingClientRect() }));
        return {
          barWidth: box.width,
          entryWidth: entry.width,
          cut: parts.filter(({ el, r }) => r.left < box.left || r.right > box.right || r.bottom > box.bottom || el.scrollWidth > el.clientWidth + 1).map(({ el }) => el.className),
          overEntry: parts.filter(({ r }) => r.left < entry.right - 0.5 && r.right > entry.left + 0.5 && r.top < entry.bottom - 0.5 && r.bottom > entry.top + 0.5).map(({ el }) => el.className)
        };
      });
      expect(seen.barWidth, `${at}, a pane of ${width} px`).toBeLessThanOrEqual(width);
      expect(seen, `${at}, a pane of ${width} px`).toMatchObject({ cut: [], overEntry: [] });
      expect(seen.entryWidth, `no room to type: ${at}, a pane of ${width} px`).toBeGreaterThan(80);
    }
  } finally {
    await style.evaluate((el) => (el as HTMLElement).remove());
  }
}

// Every console draws its own note, those of the desktops out of sight too.
const onScreen = (page: Page, testId: string) => page.locator('.desktop-content:not(.hidden)').getByTestId(testId);
const blocks = (page: Page) => page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');

test('a lost backend is said, keeps the typed command, and never runs it by itself', async ({ browser }) => {
  test.setTimeout(120_000);
  const context = await browser.newContext();
  const page = await context.newPage();
  const link = await cuttableLink(page);
  const activeDesktop = () => page.evaluate(async () =>
    ((await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string } }).desktopStore.activeDesktopId);
  const opened: string[] = [];
  try {
    await waitForSession(page, '/?auto-session');
    opened.push(await activeDesktop());
    // A second desktop, so that the first one's console, out of sight, has a note of its own too.
    await addDesktop(page);
    opened.push(await activeDesktop());
    const input = textarea(page);
    const strip = page.getByTestId('connection-strip');
    const before = await blocks(page).count();

    await link.cut();
    // No healthy sign about a host this window cannot see.
    await expect(strip).toContainText('reconnecting', { timeout: 15_000 });
    await expect(strip).not.toContainText(/\bconnected\b/);

    await noteFitsNarrowPanes(page, 'while the link is down and nothing is typed', '');
    const line = "Write-Output ('lost-' + 'backend')";
    await input.fill(line);
    await input.press('Enter');
    await expect(onScreen(page, 'link-note')).toContainText('Not run');
    await expect(input).toHaveValue(line);
    await expect(blocks(page)).toHaveCount(before);
    // The other key keeps it as well: it empties the entry before it asks the host what the line opens.
    await input.press('Control+Enter');
    await expect(onScreen(page, 'link-note')).toContainText('Not run');
    await expect(input).toHaveValue(line);
    await expect(blocks(page)).toHaveCount(before);
    await noteFitsNarrowPanes(page, 'while the link is down', line);
    // Only the user's words: no message names, no exception text.
    await expect(page.locator('body')).not.toContainText(/desktop:console|sm:exec|not sent:/);

    link.restore();
    await expect(onScreen(page, 'link-run-again')).toBeVisible({ timeout: 40_000 });
    await expect(strip).not.toContainText('reconnecting');
    await expect(input).toHaveValue(line);
    expect(link.execs('lost-'), 'the line ran by itself after the reconnect').toBe(0);

    await noteFitsNarrowPanes(page, 'once it is back', line);
    await onScreen(page, 'link-run-again').click();
    await expect(blocks(page).filter({ hasText: 'lost-backend' })).toHaveCount(1, { timeout: 30_000 });
    expect(link.execs('lost-')).toBe(1);
    await expect(input).toHaveValue('');
    await expect(onScreen(page, 'link-note')).toHaveCount(0);
  } finally {
    // A step that failed while the link was cut must not leave the clean-up waiting for it.
    link.restore();
    await expect(page.getByTestId('connection-strip')).not.toContainText('reconnecting', { timeout: 20_000 }).catch(() => undefined);
    await Promise.race([
      page.evaluate(async (ids) => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
          desktopStore: { shutdownDesktop(id: string, options?: { force?: boolean }): Promise<unknown> };
        };
        for (const id of ids) await ds.desktopStore.shutdownDesktop(id, { force: true });
      }, opened).catch(() => undefined),
      page.waitForTimeout(15_000).catch(() => undefined)
    ]);
    await context.close();
  }
});
