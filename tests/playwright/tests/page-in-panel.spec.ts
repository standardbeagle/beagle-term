// e2e: linux
/**
 * A report or a design page is read in the panel, with the question about it beside it (docs/features/surfaces.md, Pages):
 * a file larger than one request, with a picture beside it on disk, sent by an agent's one command. No server and no address
 * is involved. Read in the window (its own colours, find, text size, the whole window, a picture enlarged), closed and
 * reopened, read after a reload, and answered from the phone, where the same page shows.
 */
import { test, expect, devices, type FrameLocator, type Page } from '@playwright/test';
import { existsSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { randomBytes, randomUUID } from 'node:crypto';
import { crc32, deflateSync } from 'node:zlib';
import { closeAllSessions, textarea } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { openFromMarker, putAllAway } from '../fixtures/questions';
import { testTempDir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const read = (path: string) => (existsSync(path) ? readFileSync(path, 'utf8').replace(/^\uFEFF/, '') : '');
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

/** A picture that does not compress, so the page is as large as a real one with screenshots. */
function noisePng(width: number, height: number): Buffer {
  const chunk = (type: string, data: Buffer) => {
    const body = Buffer.concat([Buffer.from(type), data]);
    const out = Buffer.alloc(body.length + 8);
    out.writeUInt32BE(data.length, 0);
    body.copy(out, 4);
    out.writeUInt32BE(crc32(body), body.length + 4);
    return out;
  };
  const head = Buffer.alloc(13);
  head.writeUInt32BE(width, 0);
  head.writeUInt32BE(height, 4);
  head.set([8, 2], 8); // eight bits, red green blue
  const rows = randomBytes(height * (width * 3 + 1));
  for (let y = 0; y < height; y++) rows[y * (width * 3 + 1)] = 0;
  return Buffer.concat([Buffer.from('89504e470d0a1a0a', 'hex'), chunk('IHDR', head), chunk('IDAT', deflateSync(rows)), chunk('IEND', Buffer.alloc(0))]);
}

/** Written the way agents write them: unquoted attributes, no head or body tag, one inline style, light and dark by the system's setting. */
const report = (token: string) => `<!doctype html><meta charset=utf-8><meta name=viewport content="width=device-width"><title>Report ${token}</title>
<style>:root{color-scheme:light dark}body{font:16px/1.5 system-ui;max-width:60rem;margin:auto;padding:1rem}h1{font-size:2rem}img{max-width:100%}
@media (prefers-color-scheme:dark){.note{background:#234}}@media (prefers-color-scheme:light){.note{background:#def}}</style>
<h1 id=top>Two layouts ${token}</h1><p class=note>Read this, then choose.<img src=shot.png alt="The board" width=600>
${Array.from({ length: 60 }, (_, i) => `<h2>Step ${i + 1}</h2><p>What step ${i + 1} changes, and why it is worth it.`).join('\n')}
<p id=last>The needle is at the end. <a href=ftp://example.com/spec>The spec</a> <a href=#top>Back to the top</a> <a href=http://localhost:5999/${token}>The preview</a>`;

const colours = (page: FrameLocator) => page.locator('html').evaluate((root) => {
  const parse = (c: string) => (c.match(/[\d.]+/g) ?? []).map(Number);
  const probe = document.createElement('i');
  probe.style.backgroundColor = 'Canvas';
  document.body.append(probe);
  const canvas = getComputedStyle(probe).backgroundColor;
  probe.remove();
  const own = [getComputedStyle(document.body).backgroundColor, getComputedStyle(root).backgroundColor].find((c) => (parse(c)[3] ?? 1) > 0);
  const light = (c: string) => { const [r, g, b] = parse(c); return (0.299 * r + 0.587 * g + 0.114 * b) / 255; };
  return { text: light(getComputedStyle(document.body).color), back: light(own ?? canvas) };
});

test('a large page is read in the panel with its question, in the window and on the phone', async ({ page, browser, baseURL }, testInfo) => {
  test.setTimeout(300_000);
  const token = randomUUID().slice(0, 8);
  const dir = testTempDir('page-in-panel');
  const bctl = psQuote(buildBctl());
  const shoot = (p: Page, name: string) => p.screenshot({ path: testInfo.outputPath(`${name}.png`) });
  const [file, out, done] = [dir.file('report.html'), dir.file('answer.txt'), dir.file('answer.done')];
  writeFileSync(file, report(token));
  writeFileSync(dir.file('shot.png'), noisePng(800, 600));
  expect(statSync(dir.file('shot.png')).size, 'larger than a surface or a notice takes in one request').toBeGreaterThan(1024 * 1024);

  await page.setViewportSize({ width: 1500, height: 950 });
  await page.emulateMedia({ colorScheme: 'light' });
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  const context = await browser.newContext({ ...iphone, baseURL, colorScheme: 'dark' });

  const column = page.locator(`[data-testid="notice-column"]`);
  const frame = column.getByTestId('post-page').frameLocator('iframe');
  /** The box that scrolls the page, and how far down the page it is. */
  const pageTop = (to?: number) => column.locator('[data-testid="post-page"] iframe').evaluate((el, down) => {
    let box = el.parentElement!;
    while (!/auto|scroll/.test(getComputedStyle(box).overflowY)) box = box.parentElement!;
    const start = el.getBoundingClientRect().top - box.getBoundingClientRect().top + box.scrollTop;
    if (down !== undefined) box.scrollTop = start + down;
    return Math.round(box.scrollTop - start);
  }, to);
  const open = async () => {
    await openFromMarker(page, page.locator(`${active} [data-testid="post-marker"]:visible`).last());
    await expect(frame.getByRole('heading', { name: `Two layouts ${token}` })).toBeVisible({ timeout: 20_000 });
  };

  try {
    const script = `$bc = ${bctl}; $id = & $bc notice post --title 'Which layout, ${token}?' --html-file ${psQuote(file)} --option 'board=Board' --option 'list=List' --recommend board; ` +
      `& $bc notice wait $id --free-text --timeout 250s | Set-Content ${psQuote(out)}; 'done' | Set-Content ${psQuote(done)}`;
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
    await open();

    // The page whole, with the picture from beside it, the question in the same panel, and no address.
    await expect.poll(() => frame.getByRole('button', { name: /The board/ }).evaluate((i) => (i as HTMLImageElement).naturalWidth)).toBe(800);
    await expect(column.getByTestId('post-card').getByRole('button', { name: /Board/ }).first()).toBeVisible();
    await expect(page.locator('body')).not.toContainText('127.0.0.1');
    await expect(page.getByTestId('browser-panel')).toHaveCount(0);
    for (const scheme of ['light', 'dark'] as const) {
      await page.emulateMedia({ colorScheme: scheme });
      const seen = await colours(frame);
      expect(Math.abs(seen.text - seen.back), `readable where the system is ${scheme}`).toBeGreaterThan(0.6);
      await shoot(page, `window-${scheme}`);
    }

    // The whole window, find, text size, a picture enlarged; Escape gives each back.
    await column.getByTestId('page-full').click();
    const box = (await column.locator('[data-testid="post-page"] iframe').boundingBox())!;
    expect([box.width, box.height].map(Math.round)[0]).toBeGreaterThan(1400);
    const zoomOf = () => frame.getByRole('button', { name: /The board/ }).evaluate(() => Number(document.documentElement.style.zoom) || 1);
    const plain = await zoomOf();
    await column.getByRole('button', { name: 'Larger text' }).click();
    await expect.poll(zoomOf, 'the text is not larger').toBeGreaterThan(plain);
    await column.getByRole('button', { name: 'Find', exact: true }).click();
    await column.getByTestId('page-find').fill('needle');
    await expect.poll(() => pageTop()).toBeGreaterThan(500);
    await column.getByTestId('page-find').fill('no such words');
    await expect(column.getByText('Not found')).toBeVisible();
    await column.getByRole('button', { name: 'Done' }).click();
    await shoot(page, 'window-full');
    await frame.getByRole('link', { name: 'The spec' }).click();
    await expect(column.getByTestId('frame-link')).toContainText('Not opened: ftp://example.com/spec');
    await frame.getByRole('link', { name: 'Back to the top' }).click();
    await expect.poll(() => pageTop(), 'its #top is the heading, a little down the page').toBeLessThan(60);
    await frame.getByRole('button', { name: /The board/ }).click();
    await expect(frame.getByRole('dialog', { name: 'The board' })).toBeVisible();
    // At once, one after the other: the second one counts too.
    await page.keyboard.press('Escape');
    await page.keyboard.press('Escape');
    await expect(frame.getByRole('dialog')).toHaveCount(0);
    await expect(column.getByTestId('page-full')).toHaveText('Full size');

    // Closed with one press: nothing is answered, and it opens again where the reader was, after a reload too.
    await pageTop(700);
    await page.waitForTimeout(600); // the place is written a moment after the last scroll
    await column.getByTestId('notice-column-close').click();
    await expect(column).toHaveCount(0);
    expect(read(done)).toBe('');
    await open();
    await expect.poll(async () => Math.abs((await pageTop()) - 700)).toBeLessThanOrEqual(1);
    await page.reload();
    if (!(await column.isVisible().catch(() => false))) await open();
    await expect.poll(async () => Math.abs((await pageTop()) - 700), { timeout: 20_000 }).toBeLessThanOrEqual(1);

    // The phone: the same page, whole screen, then back to the question, answered in the user's own words.
    const phone = await context.newPage();
    await phone.goto('/m/');
    const row = phone.getByTestId('mobile-section-needs').getByTestId('mobile-row').filter({ hasText: `Which layout, ${token}?` });
    await expect(row).toBeVisible({ timeout: 45_000 });
    await shoot(phone, 'phone-question');
    await row.getByTestId('mobile-open-page').tap();
    const small = phone.getByTestId('page-reader').frameLocator('iframe');
    await expect(small.getByRole('heading', { name: `Two layouts ${token}` })).toBeVisible({ timeout: 20_000 });
    const dark = await colours(small);
    expect(dark.text - dark.back, 'light on dark on a dark phone').toBeGreaterThan(0.6);
    expect(await small.locator('html').evaluate((r) => r.scrollWidth - innerWidth), 'nothing scrolls sideways').toBeLessThanOrEqual(0);
    for (const b of await phone.getByTestId('page-reader').getByRole('toolbar').getByRole('button').all()) expect((await b.boundingBox())!.height).toBeGreaterThanOrEqual(44);
    // A page on the computer itself: the link sheet comes over the page, and the page is still there after it.
    await small.getByRole('link', { name: 'The preview' }).tap();
    const sheet = phone.getByTestId('link-sheet');
    await expect(sheet.getByTestId('path-sheet-path')).toHaveText(`http://localhost:5999/${token}`);
    await expect(sheet.locator('.action')).toHaveText(['Open on the computer', 'Copy link']);
    await expect(phone.getByTestId('frame-link')).toHaveCount(0);
    await shoot(phone, 'phone-page-link');
    await phone.getByTestId('link-sheet-close').tap(); // refused by Playwright if anything lies over it
    await expect(sheet).toHaveCount(0);
    await expect(phone.getByTestId('page-reader')).toBeVisible();
    const under = phone.getByTestId('page-below');
    await under.getByRole('radio', { name: /List/ }).tap();
    const [pageBox, underBox] = [await phone.getByTestId('page-room').boundingBox(), await under.boundingBox()];
    expect(pageBox!.height, 'the page keeps most of the screen').toBeGreaterThan(underBox!.height);
    const [wordsBox, sendBox] = [await under.locator('textarea').boundingBox(), await under.getByRole('button', { name: 'Send' }).boundingBox()];
    expect(sendBox!.y - (wordsBox!.y + wordsBox!.height), 'Send keeps its distance from the text field').toBeGreaterThanOrEqual(8);
    await shoot(phone, 'phone-page-dark');
    await phone.getByTestId('page-full').tap();
    await expect(phone.getByTestId('page-reader')).toHaveCount(0);
    await expect(row.getByRole('radio', { name: /List/ }), 'what was chosen under the page is kept').toHaveAttribute('aria-checked', 'true');
    await row.locator('textarea').first().fill('with the filters on top');
    await row.getByRole('button', { name: /^(Answer|Send)/ }).tap();
    await expect.poll(() => read(done).trim(), { timeout: 30_000, message: 'the agent heard no answer' }).toBe('done');
    expect(read(out).trim().split(/\r?\n/)).toEqual(['list', 'with the filters on top']);
  } finally {
    await shoot(page, 'window-last').catch(() => {});
    await context.close();
    await page.emulateMedia({ colorScheme: null }).catch(() => {});
    await page.setViewportSize({ width: 1280, height: 720 }).catch(() => {});
    // What was answered stays to be read, and the panel with it would take its room from the next spec's terminals.
    await putAllAway(page).catch(() => {});
    await closeAllSessions().catch(() => {});
    dir.dispose();
  }
});
