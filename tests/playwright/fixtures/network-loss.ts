/**
 * Chromium ends each request that is still connecting when a network interface of the computer appears or goes
 * (`net::ERR_NETWORK_CHANGED`), and containers of other runs start and stop on a runner all the time. So a navigation that ended with exactly this error is made again,
 * once, with a line in the log. Every other error is the test's, and so is this one the second time.
 *
 * playwright.config.ts turns it on, which every worker loads, so it also holds for the specs that take `test` from Playwright itself.
 * It covers `page.goto`, `page.reload`, and the first page of a tab that a link or a script opened. A page that came without one of its
 * scripts or stylesheets for the same reason counts as lost too: its navigation succeeds, and the page stays empty.
 */
import { chromium, type BrowserContext, type Page, type Request } from '@playwright/test';

const LOST = 'net::ERR_NETWORK_CHANGED';
/** What Chromium shows in place of a page that did not load. It commits a moment after the error, and would end a navigation begun before. */
const ERROR_PAGE = 'chrome-error://chromewebdata/';

/** What a page does not work without. */
const PARTS = new Set(['script', 'stylesheet']);

const turnedOn = Symbol.for('beagle-e2e-network-loss');

/** From now on every browser this process launches makes a lost navigation again. */
export function repeatLostNavigations(): void {
  const type = chromium as typeof chromium & { [turnedOn]?: true };
  if (type[turnedOn]) return;
  type[turnedOn] = true;
  const launch = type.launch.bind(type);
  type.launch = async (...args) => {
    const browser = await launch(...args);
    browser.on('context', (context) => repeatIn(context));
    return browser;
  };
}

/** The same for one context, from before its first page on. */
export function repeatIn(context: Pick<BrowserContext, 'on'>, log: (line: string) => void = console.warn): void {
  /** Pages that went somewhere, or were sent: a lost request of theirs is not a new tab's first. */
  const begun = new WeakSet<Page>();
  const gotos = new WeakMap<Page, Page['goto']>();
  /** Lost before Playwright had the tab they are of. */
  let early: Request[] = [];

  const again = async (page: Page, what: string) => {
    log(`[network-loss] ${what} ended with ${LOST}: the computer's network changed. Made again, once.`);
    await page.waitForURL(ERROR_PAGE, { waitUntil: 'commit', timeout: 2_000 }).catch(() => {});
  };

  const tabOf = (request: Request): Page | null => {
    try {
      const frame = request.frame();
      return frame.parentFrame() ? null : frame.page();
    } catch {
      early.push(request);
      return null;
    }
  };

  const firstOfTab = async (request: Request) => {
    const page = tabOf(request);
    const goto = page && gotos.get(page);
    if (!goto || begun.has(page)) return;
    begun.add(page);
    await again(page, `a new tab's ${request.url()}`);
    await goto(request.url()).catch((e: Error) => log(`[network-loss] and was lost again: ${e.message.split('\n')[0]}`));
  };

  context.on('page', (page) => {
    if (/^https?:/.test(page.url())) begun.add(page);
    page.on('framenavigated', (frame) => {
      if (frame === page.mainFrame() && /^https?:/.test(frame.url())) begun.add(page);
    });
    const twice = <A extends unknown[], R>(name: string, go: (...args: A) => Promise<R>) => async (...args: A): Promise<R> => {
      begun.add(page);
      let part: string | undefined;
      const partLost = (request: Request) => {
        if (request.failure()?.errorText === LOST && PARTS.has(request.resourceType())) part ??= request.url();
      };
      page.on('requestfailed', partLost);
      try {
        const response = await go(...args);
        if (!part) return response;
        log(`[network-loss] page.${name} came without ${part}, which ended with ${LOST}: the computer's network changed. Made again, once.`);
      } catch (error) {
        if (!(error instanceof Error) || !error.message.includes(LOST)) throw error;
        await again(page, `page.${name}`);
      } finally {
        page.off('requestfailed', partLost);
      }
      return go(...args);
    };
    const goto = page.goto.bind(page);
    gotos.set(page, goto);
    page.goto = twice('goto', goto);
    page.reload = twice('reload', page.reload.bind(page));
    const waiting = early;
    early = [];
    for (const request of waiting) void firstOfTab(request);
  });

  context.on('requestfailed', (request) => {
    if (request.isNavigationRequest() && request.failure()?.errorText === LOST) void firstOfTab(request);
  });
}
