// e2e: linux
/**
 * Links in a page a program posted (docs/features/surfaces.md, "Links"): one the user follows opens in their browser and the
 * page stays; one that cannot be opened says why; `#part` scrolls; the page's own script opens nothing and goes nowhere.
 * In the window, and in one as wide as a phone. No browser is launched: `browser:openExternal` is answered here.
 */
import { test, expect, type Page } from '@playwright/test';
import { writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

const HTML = `<h1>Report</h1>
<p><a href="https://example.com/one">The first page</a></p>
<p><a href="https://example.com/two" target="_blank">The second page</a></p>
<p><a href="ftp://example.com/file">A file server</a></p>
<p><a href="more.html">Read more</a></p>
<p><a href="https://example.com/three" onclick="event.stopPropagation()">The third page</a></p>
<p><a href="https://example.com/four" onclick="event.stopPropagation(); event.preventDefault()">The page's own</a></p>
<p><a href="javascript:void(document.querySelector('h1').textContent = 'Report, read')">Mark read</a></p>
<p><a href="javascript:void(0)" onclick="document.querySelector('h1').textContent = 'Report, marked'">Tick it off</a></p>
<p><a href="#end">To the end</a></p>
<p><button id="by-script">Script</button></p>
<div style="height:3000px"></div><h2 id="end">The end</h2>
<script>
  document.getElementById('by-script').addEventListener('mouseover', () => {
    const a = document.createElement('a');
    a.href = 'https://example.com/by-script';
    document.body.append(a);
    a.click();
    a.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    window.open('https://example.com/by-script');
  });
</script>`;

let dir: TestTempDir | undefined;
test.afterEach(async () => {
  await closeAllSessions().catch(() => {});
  dir?.dispose();
});

/** The addresses the window asked the user's browser to open. */
async function openedOutside(page: Page): Promise<string[]> {
  const opened: string[] = [];
  await page.routeWebSocket(/\/ws$/, (ws) => {
    const server = ws.connectToServer();
    server.onMessage((m) => ws.send(m));
    ws.onMessage((m) => {
      const msg = (() => { try { return JSON.parse(String(m)) as { type?: string; payload?: { url?: string; correlationId?: string } }; } catch { return {}; } })();
      if (msg.type !== 'browser:openExternal') return server.send(m);
      opened.push(String(msg.payload?.url));
      ws.send(JSON.stringify({ type: 'browser:openExternal:result', payload: msg.payload }));
    });
  });
  return opened;
}

for (const [name, viewport] of [['window', { width: 1280, height: 800 }], ['phone', { width: 390, height: 844 }]] as const) {
  test(`a followed link opens outside and the page stays (${name} width)`, async ({ page, context }) => {
    test.setTimeout(240_000);
    const id = `links-${randomUUID().slice(0, 8)}`;
    dir = testTempDir('frame-links');
    const data = dir.file('page.json');
    writeFileSync(data, JSON.stringify({ html: HTML }));
    const opened = await openedOutside(page);
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    const script = `Get-Content -Raw ${psQuote(data)} | & ${psQuote(buildBctl())} surface post ${id} --kind frame --placement panel --title Report --data -`;
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
    const card = page.locator(`${active} [data-testid="surface-${id}"]`);
    await expect(card, 'the page never reached the window').toBeVisible({ timeout: 60_000 });
    await page.setViewportSize(viewport);
    const posted = card.frameLocator('iframe');
    const said = card.getByTestId('frame-link');
    const link = (text: string) => posted.getByRole('link', { name: text });
    await expect(posted.getByRole('heading', { name: 'Report' })).toBeVisible();

    await link('The first page').click();
    await expect.poll(() => opened, { message: 'the click opened nothing' }).toEqual(['https://example.com/one']);
    await expect(said).toContainText('Opened https://example.com/one');
    await page.screenshot({ path: test.info().outputPath(`links-${name}-opened.png`) });
    await link('The second page').click({ button: 'middle' });
    await expect.poll(() => opened.length).toBe(2);
    await link('The first page').focus();
    await page.keyboard.press('Enter');
    await expect.poll(() => opened).toEqual(['https://example.com/one', 'https://example.com/two', 'https://example.com/one']);

    await link('A file server').click();
    await expect(said).toContainText('Not opened: ftp://example.com/file. Links that start with "ftp:"');
    await page.waitForTimeout(1500); // the page's allowance of messages refills
    await link('Read more').click();
    await expect(said).toContainText('Not opened: more.html. It is not a full web address');
    await page.screenshot({ path: test.info().outputPath(`links-${name}-refused.png`) });

    await link('The third page').click();
    await expect.poll(() => opened.length, { message: 'a link whose click the page stops opened nothing' }).toBe(4);
    await link("The page's own").click();

    // The pointer passes over it, so the page's script acts without the user having followed anything.
    await posted.getByRole('button', { name: 'Script' }).hover();
    await link('To the end').click();
    await expect(posted.getByRole('heading', { name: 'The end' })).toBeInViewport();
    expect(opened).toHaveLength(4);
    expect(context.pages()).toHaveLength(1);
    await expect(card.getByTestId('frame-left')).toHaveCount(0);
    await expect(posted.getByRole('heading', { name: 'Report' })).toBeAttached();
    // A script in a link does not run in here, and that is said; a link with a click handler of its own is the page's button.
    await link('Mark read').click();
    await expect(said).toContainText('Not opened: javascript:');
    await link('Tick it off').click();
    await expect(posted.getByRole('heading', { name: 'Report, marked' })).toBeAttached();
    expect(opened).toHaveLength(4);
  });
}
