// e2e: windows: not yet tried on Linux
/**
 * The phone's "What's new" sheet (`src/mobile/components/WhatsNew.svelte`) reads on a phone: nothing runs off the
 * side, and the text sits inset from the screen's edges, in portrait and in landscape.
 *
 * Frontend only, as `mobile-card-identity-fixture.spec.ts`: the page's `/ws` is answered in the test
 * (`page.routeWebSocket`), `/m/version` and `/changelog.json` by `context.route`. The phone "moved" from commit a… to
 * commit d… (the dev server honours `window.__beagleMobileCommit`), so Settings offers What's new. The changelog
 * carries the titles that broke the sheet: a long sentence, a long unbroken path, and code in backticks.
 *
 * Screenshots (portrait, landscape, and a desktop-sized window) are written to this test's output directory.
 */
import { test, expect, devices, type Browser, type Page, type WebSocketRoute } from '@playwright/test';

const sha = (c: string) => c.repeat(40);
const RAN_KEY = 'beagle.mobile.ran-commit';
/** The least room text may leave between itself and either side of the screen, in CSS px. */
const MIN_INSET = 12;

const CHANGELOG = {
  head: sha('d'),
  entries: [
    { c: sha('d'), d: '2026-12-11T12:00:00Z', pr: 7,
      t: 'feat(mobile): the inbox keeps a question you have not answered at the top, above everything that is only working, so it is the first thing you see when you open the app' },
    { c: sha('c'), d: '2026-12-11T11:00:00Z', pr: 6,
      t: 'fix(web): `bctl msg send --to=agent-with-a-very-long-identifier-that-never-breaks` no longer drops the message' },
    { c: sha('b'), d: '2026-12-10T11:00:00Z', pr: 5,
      t: 'chore: src/BeagleTerm.Frontend/src/mobile/components/AVeryLongComponentNameThatHasNoBreaks.svelte moved' },
    { c: sha('a'), d: '2026-12-10T10:00:00Z', t: 'fix: already on the phone', pr: 1 }
  ]
};

function fakeHost(ws: WebSocketRoute): void {
  ws.onMessage((raw) => {
    let msg: { type?: string; payload?: Record<string, unknown> };
    try { msg = JSON.parse(String(raw)); } catch { return; }
    const correlationId = msg.payload?.correlationId;
    if (!msg.type || typeof correlationId !== 'string') return;
    const payload: Record<string, unknown> =
      msg.type === 'process:listActivity' ? { processes: [] }
        : msg.type === 'post:list' ? { posts: [] }
          : msg.type === 'hosts:list' ? { hosts: [], scan: { state: 'done', candidates: 0 } }
            : msg.type === 'process:preview' ? { previews: {} }
              : {};
    const type = msg.type === 'desktop:list' ? 'desktop:listed' : `${msg.type}:result`;
    const body = msg.type === 'desktop:list' ? { status: 'ok', desktops: [] } : payload;
    ws.send(JSON.stringify({ type, payload: { ...body, correlationId } }));
  });
}

async function openWhatsNew(browser: Browser, baseURL: string | undefined, options: Record<string, unknown>): Promise<{ page: Page; close: () => Promise<void> }> {
  const context = await browser.newContext({ ...options, baseURL });
  await context.route('**/m/version*', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ build: '/assets/mobile-DDDD4444.js', builtAt: '2026-12-11T12:05:00Z' }) }));
  await context.route('**/changelog.json*', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(CHANGELOG) }));
  await context.addInitScript(({ key, from, to }) => {
    if (!localStorage.getItem(key)) localStorage.setItem(key, from);
    (window as unknown as { __beagleMobileCommit: string }).__beagleMobileCommit = to;
  }, { key: RAN_KEY, from: sha('a'), to: sha('d') });
  const page = await context.newPage();
  await page.routeWebSocket(/\/ws$/, fakeHost);
  await page.goto('/m/');
  await expect(page.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  await page.getByTestId('mobile-menu').click();
  await page.getByTestId('mobile-whats-new-open').click();
  const sheet = page.getByTestId('mobile-whats-new');
  // The release leads: the build the phone runs now, then when it was made and how much it brought.
  await expect(sheet.getByTestId('mobile-whats-new-release')).toContainText('Version dddddd');
  await expect(sheet.getByTestId('mobile-whats-new-release')).toContainText('3 changes since aaaaaaa');
  await expect(sheet.getByTestId('mobile-whats-new-feat')).toContainText('the inbox keeps a question');
  await expect(sheet.getByTestId('mobile-whats-new-fix')).toContainText('no longer drops the message');
  // The folded group's items must fit too. Its marker says its state: right while folded, down once open.
  const summary = sheet.locator('details[data-group="other"] summary');
  await expect(sheet.getByTestId('mobile-whats-new-other')).not.toBeVisible();
  await expect.poll(() => marker(page)).toBe('▸');
  await summary.click();
  await expect(sheet.getByTestId('mobile-whats-new-other')).toBeVisible();
  await expect.poll(() => marker(page)).toBe('▾');
  return { page, close: () => context.close() };
}

/** The glyph the "Other" fold's marker draws: ▸ while folded, ▾ while open. */
function marker(page: Page): Promise<string> {
  return page.locator('[data-testid="mobile-whats-new"] details[data-group="other"] summary').evaluate((el) =>
    getComputedStyle(el, '::before').content.replace(/^["']|["']$/g, ''));
}

/** Elements in the sheet wider than their box, and text closer to a screen edge than {@link MIN_INSET}. */
async function layoutFaults(page: Page): Promise<{ overflow: string[]; inset: string[] }> {
  return page.getByTestId('mobile-whats-new').evaluate((sheet, minInset) => {
    const vw = document.documentElement.clientWidth;
    const name = (el: Element) => `${el.tagName.toLowerCase()}${el.className ? '.' + String(el.className).split(' ')[0] : ''} "${(el.textContent ?? '').trim().slice(0, 40)}"`;
    const overflow: string[] = [];
    for (const el of [document.documentElement, sheet, ...sheet.querySelectorAll('*')]) {
      if (el.scrollWidth > el.clientWidth + 1 && getComputedStyle(el).overflowX !== 'auto' && getComputedStyle(el).overflowX !== 'scroll')
        overflow.push(`${name(el)}: scrollWidth ${el.scrollWidth} > clientWidth ${el.clientWidth}`);
    }
    const inset: string[] = [];
    const body = sheet.querySelector('[data-testid="mobile-whats-new-content"]') ?? sheet;
    for (const el of body.querySelectorAll('h3, h4, summary, li, p')) {
      const r = el.getBoundingClientRect();
      if (r.width === 0) continue;
      if (r.left < minInset || vw - r.right < minInset) inset.push(`${name(el)}: left ${Math.round(r.left)}, right gap ${Math.round(vw - r.right)}`);
    }
    return { overflow, inset };
  }, MIN_INSET);
}

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;
const iphoneLandscape: Record<string, unknown> = { ...devices['iPhone 13 landscape'] };
delete iphoneLandscape.defaultBrowserType;

const VIEWPORTS: Array<[string, Record<string, unknown>]> = [
  ['portrait', iphone],
  ['landscape', iphoneLandscape],
  ['desktop', { viewport: { width: 1280, height: 800 } }]
];

for (const [label, options] of VIEWPORTS) {
  test(`What's new fits the screen with its text inset from the edges (${label})`, async ({ browser, baseURL }, testInfo) => {
    const { page, close } = await openWhatsNew(browser, baseURL, options);
    try {
      const path = testInfo.outputPath(`whats-new-${label}.png`);
      await page.screenshot({ path });
      await testInfo.attach(`whats-new-${label}`, { path, contentType: 'image/png' });
      const faults = await layoutFaults(page);
      expect(faults.overflow, 'nothing in the sheet is wider than its box').toEqual([]);
      expect(faults.inset, `text keeps at least ${MIN_INSET}px from the screen's edges`).toEqual([]);
    } finally {
      await close();
    }
  });
}
