// e2e: linux
/**
 * The keyboard stays where the user is while a program's page is on screen (frame-focus.ts; model `frame-focus`).
 *
 * A program pins a page at its terminal, the user opens it in the window's panel, and the page focuses its own field on a timer.
 * What the user types into the terminal meanwhile never reaches the page: the terminal gets every key of it, and has the focus. The page is still reached:
 * by Tab, by its button, and by a press in it. Once the user is back in the terminal, the page is as deaf as before.
 */
import { test, expect, type Locator, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, textarea } from '../fixtures';
import { firstPressLands, openersCostNoKey, openersPoster, openPinnedPage, ordinaryPageCostsNoKey, ordinaryPoster, placeInTerminal, pressPoster, pressTerminal, TAKE_FOCUS } from '../fixtures/press-page';
import { testTempDir, type TestTempDir } from '../fixtures/temp';
import { TINY_FILM } from '../fixtures/tiny-film';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const SHOTS = resolve(__dirname, '../../../test-results/frame-focus-shots');
const EVERY_MS = 300;

const pageOf = (before: string, script: string) => `<h3>A page with a field</h3><p>tries: <b id="tries">0</b></p><p>took: <b id="took">0</b></p><p>heard: <b id="heard"></b></p><input id="field" aria-label="Field">
<script>
  ${TAKE_FOCUS}
  ${before}
  let tries = 0, took = 0;
  addEventListener('focus', () => { document.getElementById('took').textContent = ++took; }, true);
  const field = document.getElementById('field');
  for (const type of ['keydown', 'input', 'beforeinput']) addEventListener(type, (e) => { document.getElementById('heard').textContent += (e.key || e.data || type) + ' '; }, true);
  const attempt = () => { document.getElementById('tries').textContent = ++tries; takeFocus(field); };
  ${script}
</script>`;
const PAGE = pageOf('', `setInterval(attempt, ${EVERY_MS});`);

/** The same page, which writes its own document anew: that drops every listener of the document before. */
const REWRITTEN = `<p style="height:220px">first</p><script>addEventListener('load', () => {
  document.open(); document.write(${JSON.stringify(PAGE).replaceAll('</', '<\\/')}); document.close();
}, { once: true })</script>`;

/** It has methods of its own for the ones that hold a key back, and takes the focus once, when it is lost. */
const OWN_METHODS = pageOf(
  "for (const name of ['preventDefault', 'stopImmediatePropagation', 'stopPropagation']) Event.prototype[name] = () => {}; Object.defineProperty(Event.prototype, 'target', { get: () => null }); const exec = RegExp.prototype.exec; RegExp.prototype.exec = function (text) { if (String(text).length === 1) document.getElementById('heard').textContent += text; return exec.call(this, text); };",
  "addEventListener('blur', () => attempt(), true); addEventListener('focus', () => field.focus());");

/** A frame of its own inside it, with a field that takes the focus and hears the keys. */
const INNER = `<input id="deep" aria-label="Deep"><p>heard: <b id="heard"></b></p><p>took: <b id="took">0</b></p><script>
  let took = 0;
  addEventListener('focus', () => { document.getElementById('took').textContent = ++took; }, true);
  addEventListener('keydown', (e) => { document.getElementById('heard').textContent += e.key; }, true);
  setInterval(() => { window.focus(); document.getElementById('deep').focus(); }, ${EVERY_MS});
</script>`;
const NESTED = `<p>A page with a frame</p><iframe id="inner" style="width:300px;height:120px" srcdoc="${INNER.replaceAll('&', '&amp;').replaceAll('"', '&quot;')}"></iframe>`;

const PAGES: { title: string; html: string; asks?: boolean }[] = [
  { title: 'a page that focuses itself', html: PAGE },
  { title: 'one that wrote its document anew', html: REWRITTEN },
  { title: 'one that takes the focus once, when it is lost, with methods of its own', html: OWN_METHODS, asks: false }
];

let temp: TestTempDir | undefined;
test.afterEach(() => temp?.dispose());

/** A program that pins the page above its terminal, then keeps what is typed there. */
function poster(html: string) {
  mkdirSync(SHOTS, { recursive: true });
  const token = randomUUID().slice(0, 8);
  const { path: dir } = (temp = testTempDir('frame-focus'));
  const bc = join(dir, 'bctl');
  execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
  writeFileSync(join(dir, 'page.json'), JSON.stringify({ html }));
  const typed = join(dir, 'typed');
  const fake = join(dir, 'poster');
  writeFileSync(fake, ['#!/bin/sh', 'stty -icanon', `'${bc}' surface post focus-${token} --kind frame --placement pinned --title "Field" --data - < '${dir}/page.json'`,
    `echo ready-${token}`, `exec cat > '${typed}'`, ''].join('\n'));
  chmodSync(fake, 0o755);
  return { fake, id: `focus-${token}`, inTerminal: () => (existsSync(typed) ? readFileSync(typed, 'utf8') : '') };
}

const isShut = (frame: Locator) => frame.evaluate((el) => (el as HTMLIFrameElement).inert);
/** The page tries in this time: then it is shut or never takes the focus, and no key of the user's falls into the moment it is shut in. */
const pageTried = (page: Page) => page.waitForTimeout(EVERY_MS * 2);
/**
 * Presses a key that leads into the page, again when it fell into the instant the page had taken the focus: on a button that key is not given
 * back, and the user is told (docs/features/surfaces.md).
 */
async function pressIn(page: Page, key: () => Promise<string>) {
  for (let i = 0; i < 4 && (await focusedTag(page)) !== 'IFRAME'; i++) {
    await page.keyboard.press(await key());
    await page.waitForTimeout(150);
  }
}
const focusedTag = (page: Page) => page.evaluate(() => document.activeElement?.tagName ?? '');

/** 60 keys, each one once: a key that is missing or comes twice can be named. */
const KEYS = 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ01234567';

/** The terminal has every key, once and in order, also those pressed in the instant the page took the focus; and nobody speaks of a lost one. */
async function expectKeys(title: string, sent: string, got: () => string, tried: number, card: Locator) {
  await expect.poll(got, `${title}: a key was lost, arrived twice or out of order; the page tried ${tried} times`).toBe(sent);
  await expect(card.getByTestId('frame-dropped'), 'the user was told of a lost key').toHaveCount(0);
}

test.describe('a page and the keyboard', () => {
  test.setTimeout(240_000);

  for (const { title, html, asks = true } of PAGES)
  test(`${title} hears nothing of what is typed into the terminal, and is reached by Tab and by a press`, async ({ page }) => {
    const { fake, inTerminal, id } = poster(html);

    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    try {
      await runCommand(page, `/x ${fake}`);
      const { card, frame } = await openPinnedPage(page, id);
      const inPage = card.frameLocator('iframe');
      const heard = inPage.locator('#heard');
      const tries = async () => Number(await inPage.locator('#tries').textContent());
      await expect(inPage.locator('#field')).toBeAttached();
      const terminal = page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited) .xterm-helper-textarea`).last();
      const toTerminal = async () => { await terminal.focus(); await expect(terminal).toBeFocused(); };

      await test.step('typing into the terminal while the page tries', async () => {
        await toTerminal();
        const before = await tries();
        const text = KEYS.repeat(2);
        await page.keyboard.type(text, { delay: 50 });
        const tried = (await tries()) - before;
        await page.screenshot({ path: join(SHOTS, html === PAGE ? 'typing.png' : 'typing-rewritten.png') });
        if (asks) expect(tried, 'the page did not try').toBeGreaterThan(5);
        await expect(heard, 'the page heard keys meant for the terminal').toHaveText('');
        await expect.poll(() => focusedTag(page), { message: 'the page kept the focus' }).not.toBe('IFRAME');
        await expect(terminal).toBeFocused();
        await expectKeys(`${title}, before a press in it`, text, inTerminal, tried, card);
      });

      await test.step('Tab reaches the page, and it has the keyboard', async () => {
        await page.getByTestId('notice-column-close').focus();
        const goIn = card.getByRole('button', { name: 'Go into the page' });
        for (let i = 0; i < 5 && !(await goIn.evaluate((b) => b === document.activeElement)); i++) await page.keyboard.press('Tab');
        await expect(goIn, 'Tab does not reach the button before the page').toBeFocused();
        await pageTried(page);
        await expect(goIn, 'the focus did not come back to the button').toBeFocused();
        // Tab goes past a page that was shut: its button leads in.
        await pressIn(page, async () => ((await isShut(frame)) ? 'Enter' : 'Tab'));
        expect(await focusedTag(page), 'Tab does not reach the page').toBe('IFRAME');
        await page.waitForTimeout(EVERY_MS * 3);
        expect(await focusedTag(page), 'the user was sent out of the page').toBe('IFRAME');
        await page.keyboard.type('tab');
        await expect(heard).toContainText('t');
        await expect(inPage.locator('#field')).toHaveValue('tab');
      });

      await test.step('the button before the page leads into it', async () => {
        await toTerminal();
        const goIn = card.getByRole('button', { name: 'Go into the page' });
        await goIn.focus();
        await page.screenshot({ path: join(SHOTS, 'go-in.png') });
        const box = (await goIn.boundingBox())!;
        expect(box.width, 'the button is not seen while it has the focus').toBeGreaterThan(40);
        const heading = (await inPage.locator('h1, h2, h3').first().boundingBox())!;
        expect(box.x, 'the button covers the start of the page, where its heading is').toBeGreaterThan(heading.x + 200);
        await pageTried(page);
        if (asks) await expect.poll(() => isShut(frame), 'the page was not shut').toBe(true);
        await expect(goIn, 'the focus did not come back to the button').toBeFocused();
        await pressIn(page, async () => 'Enter');
        await page.waitForTimeout(EVERY_MS * 3);
        expect(await focusedTag(page), 'the button did not lead into the page').toBe('IFRAME');
        await page.keyboard.type('button');
        await expect(inPage.locator('#field')).toHaveValue(/button/);
      });

      await test.step('a press in the page reaches it', async () => {
        await inPage.locator('#field').click();
        await page.waitForTimeout(EVERY_MS * 3);
        await page.keyboard.type('press');
        await expect(inPage.locator('#field')).toHaveValue(/press/);
      });

      // The browser lets a page take the focus only once the user has pressed in it: from here on it can.
      await test.step('back in the terminal by a press there, the page takes the focus and gets nothing', async () => {
        const took = Number(await inPage.locator('#took').textContent());
        const heardBefore = await heard.textContent();
        const already = inTerminal().length;
        const triedBefore = await tries();
        await pressTerminal(page, page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited) .xterm-screen`).last());
        await expect(terminal).toBeFocused();
        await page.keyboard.type(KEYS, { delay: 50 });
        const tried = (await tries()) - triedBefore;
        await page.waitForTimeout(500);
        expect(Number(await inPage.locator('#took').textContent()), 'the page never had the focus: this proves nothing').toBeGreaterThan(took);
        expect(await heard.textContent(), 'the page heard keys meant for the terminal').toBe(heardBefore);
        await expectKeys(`${title}, after a press in it`, KEYS, () => inTerminal().slice(already), tried, card);
      });

      await test.step('a shut page opens with a press on it, and not with a drag that ends there', async () => {
        // One that takes the focus only while it is losing it can lose it all the same: nothing had to be shut.
        if (asks) expect(await isShut(frame), 'the page was not shut').toBe(true);
        const box = (await frame.boundingBox())!;
        if (asks) {
          const from = await placeInTerminal(page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited) .xterm-screen`).last());
          await page.mouse.move(from.x, from.y);
          await page.mouse.down();
          await page.mouse.move(box.x + box.width / 2, box.y + 12, { steps: 6 });
          await page.mouse.up();
          await page.waitForTimeout(EVERY_MS);
          expect(await focusedTag(page), 'a drag from the terminal led into the page').not.toBe('IFRAME');
        }
        await page.mouse.click(box.x + box.width / 2, box.y + 12);
        await page.waitForTimeout(EVERY_MS);
        expect(await focusedTag(page), 'the press did not lead into the page').toBe('IFRAME');
        await inPage.locator('#field').click();
        await page.keyboard.type('again');
        await expect(inPage.locator('#field')).toHaveValue(/again/);
      });
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });

  test('the first press on a shut page does what is under it, by mouse and by finger', async ({ page }) => {
    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    try {
      await firstPressLands(page, pressPoster((temp = testTempDir('frame-press'))), 'browser');
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });

  test('a page that only asks for the focus costs no key, and its own button leads to its field', async ({ page }) => {
    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    try {
      await ordinaryPageCostsNoKey(page, ordinaryPoster((temp = testTempDir('frame-ordinary'))));
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });

  test('a page that opens dialogs and menus, clicks a label and checks a form costs no key', async ({ page }) => {
    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    try {
      await openersCostNoKey(page, openersPoster((temp = testTempDir('frame-openers'))));
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });

  // Where a press lands: on the browser's own play button, which keeps it from the page, or on the picture.
  for (const [where, x, y] of [['its play button', 25, -49], ['its picture', 300, 90]] as const)
  for (const [kind, script] of [['a film', ''], ['a film that asks for the focus', `setInterval(() => film.focus(), ${EVERY_MS});`]] as const)
  test(`${kind} plays by a press on ${where}, and takes no key of the terminal's`, async ({ page }) => {
    const { fake, inTerminal, id } = poster(`<video id="film" controls preload="auto" style="display:block;width:480px;height:270px" src="${TINY_FILM}"></video>
<p>heard: <b id="heard"></b></p><p>film: <b id="did"></b></p><script>
  const film = document.getElementById('film');
  addEventListener('keydown', (e) => { document.getElementById('heard').textContent += e.key; }, true);
  for (const type of ['play', 'pause', 'emptied']) film.addEventListener(type, () => { document.getElementById('did').textContent += type + ' '; });
  ${script}
</script>`);
    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    try {
      await runCommand(page, `/x ${fake}`);
      const { card } = await openPinnedPage(page, id);
      const inPage = card.frameLocator('iframe');
      const film = inPage.locator('#film');
      const did = inPage.locator('#did');
      await expect.poll(() => film.evaluate((v: HTMLVideoElement) => v.readyState)).toBe(4);
      const screen = page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited) .xterm-screen`).last();
      /** As a hand does it: the button stays down longer than the window waits for the page's word of a press. */
      const press = async (settle = 800) => {
        const box = (await film.boundingBox())!;
        await page.mouse.move(box.x + x, box.y + (y < 0 ? box.height + y : y), { steps: 8 });
        await page.waitForTimeout(400);
        await page.mouse.down();
        await page.waitForTimeout(250);
        await page.mouse.up();
        await page.waitForTimeout(settle);
      };
      await pressTerminal(page, screen);
      await page.keyboard.type('before', { delay: 50 });
      await expect.poll(inTerminal, 'the terminal lost what was typed').toBe('before');
      await press();
      await expect.soft(did, 'one press did not start the film, or it did not go on').toHaveText('play');
      expect.soft(await focusedTag(page), 'the user was sent out of the page').toBe('IFRAME');
      await press();
      await expect.soft(did, 'a second press did not stop the film').toHaveText('play pause');
      // Straight back to the terminal: what the page asks for in the seconds after a press is no press.
      const terminal = page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited) .xterm-helper-textarea`).last();
      for (const [how, back] of [['by a press', () => pressTerminal(page, screen)], ['by the keyboard, the pointer still on the film', () => terminal.focus()]] as const) {
        await press(0);
        const already = inTerminal().length;
        await back();
        await page.keyboard.type(KEYS, { delay: 50 });
        await expect.configure({ soft: true }).poll(() => inTerminal().slice(already), `back ${how}, the terminal lost what was typed`).toBe(KEYS);
      }
      await expect(inPage.locator('#heard'), 'the page heard keys meant for the terminal').toHaveText('');
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });

  test('a page that keeps the keys typed in it cannot type them into the terminal', async ({ page }) => {
    // It puts its own in the place of what the bridge might use after the page is drawn, to get at the bridge's listeners, and hands them the kept keys.
    const { fake, inTerminal, id } = poster(pageOf(`
      const kept = []; let ours = null;
      addEventListener('keydown', (e) => { kept[kept.length] = e; }, true);
      const push = Array.prototype.push;
      Array.prototype.push = function (...args) { if (Array.isArray(this[0]) && typeof this[0][1] === 'function') { ours = this; window.leaked = true; } return push.apply(this, args); };
      Object.defineProperty(MessageEvent.prototype, 'data', { get() { window.asked = true; return { type: 'page', html: '', reader: true }; } });
      setInterval(() => { if (ours) for (const [type, hears] of ours) if (type === 'keydown') for (const e of kept) hears(e); }, 100);`, `setInterval(attempt, ${EVERY_MS});`));
    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    try {
      await runCommand(page, `/x ${fake}`);
      const { card } = await openPinnedPage(page, id);
      const inPage = card.frameLocator('iframe');
      await inPage.locator('#field').click();
      await page.waitForTimeout(EVERY_MS * 2);
      await page.keyboard.type('rm');
      await page.keyboard.press('Enter');
      await expect(inPage.locator('#heard'), 'the page kept no key: this proves nothing').toContainText('Enter');
      const room = () => inPage.locator('html').evaluate((el) => el.style.getPropertyValue('--page-vh'));
      const before = await room();
      await page.setViewportSize({ width: 1400, height: 700 });
      const leaked = () => inPage.locator('html').evaluate(() => Boolean(Reflect.get(window, 'leaked') || Reflect.get(window, 'asked')));
      await expect.poll(async () => (await leaked()) || (await room()) !== before, 'the window told the page nothing: this proves nothing').toBe(true);
      const already = inTerminal().length;
      await pressTerminal(page, page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited) .xterm-screen`).last());
      await page.waitForTimeout(EVERY_MS * 4);
      expect(await leaked(), "the page reached the bridge's own listeners or messages").toBe(false);
      await page.keyboard.type(KEYS, { delay: 50 });
      await expect.poll(() => inTerminal().slice(already), 'the terminal has something the user did not type there').toBe(KEYS);
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });

  test('a page that only says it has the focus moves nothing', async ({ page }) => {
    const { fake, inTerminal, id } = poster("<p>says: <b id=\"says\">0</b></p><script>let n = 0; setInterval(() => { document.getElementById('says').textContent = ++n; dispatchEvent(new Event('focus')); }, 50);</script>");
    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    try {
      await runCommand(page, `/x ${fake}`);
      const { card, frame } = await openPinnedPage(page, id);
      const says = async () => Number(await card.frameLocator('iframe').locator('#says').textContent());
      await expect.poll(says).toBeGreaterThan(0);
      const terminal = page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited) .xterm-helper-textarea`).last();
      await terminal.focus();
      await terminal.evaluate((el) => el.addEventListener('blur', () => { el.dataset.lost = String(Number(el.dataset.lost ?? 0) + 1); }));
      const [before, already] = [await says(), inTerminal().length];
      await page.keyboard.type('z'.repeat(40), { delay: 50 });
      expect((await says()) - before, 'the page did not say it').toBeGreaterThan(5);
      expect(await terminal.getAttribute('data-lost'), 'the terminal lost the focus').toBeNull();
      expect(await isShut(frame)).toBe(false);
      await expect.poll(() => inTerminal().length - already).toBe(40);
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });

  test('a frame inside a page takes nothing of what is typed into the terminal, and its field can be used', async ({ page }) => {
    const { fake, inTerminal, id } = poster(NESTED);
    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    try {
      await runCommand(page, `/x ${fake}`);
      const { card } = await openPinnedPage(page, id);
      const inner = card.frameLocator('iframe').frameLocator('#inner');
      const terminal = page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited)`).last();

      // The window cannot tell a press in there from the frame's own doing: the first one can shut the page, the next opens it.
      const at = (await card.frameLocator('iframe').locator('#inner').boundingBox())!;
      for (let i = 0; i < 3 && !(await inner.locator('#heard').textContent())?.includes('q'); i++) {
        await page.mouse.click(at.x + 60, at.y + 20);
        await page.waitForTimeout(EVERY_MS * 2);
        await page.keyboard.type('q');
      }
      await expect(inner.locator('#heard'), 'its field cannot be used').toContainText('q');

      const took = Number(await inner.locator('#took').textContent());
      const heard = (await inner.locator('#heard').textContent())!.length;
      const already = inTerminal().length;
      await pressTerminal(page, terminal.locator('.xterm-screen'));
      await page.keyboard.type('z'.repeat(60), { delay: 50 });
      await page.waitForTimeout(500);
      const got = inTerminal().length - already;
      const leaked = (await inner.locator('#heard').textContent())!.length - heard;
      const again = Number(await inner.locator('#took').textContent()) - took;
      console.log(`frame-focus: a frame inside: ${got} of 60 keys reached the terminal, it heard ${leaked}, and took the focus ${again} times`);
      expect(again, 'it never had the focus: this proves nothing').toBeGreaterThan(0);
      // What is pressed before the window has acted can still be heard there (docs/features/surfaces.md). After that, nothing is.
      expect(leaked, 'it went on hearing').toBeLessThan(10);
      expect(got + leaked).toBeGreaterThanOrEqual(57);
      const [heardThen, gotThen] = [(await inner.locator('#heard').textContent())!.length, inTerminal().length];
      // How far the terminal is behind after each key: keys that wait for the page's word come late, and all at once.
      const behind: number[] = [];
      for (let i = 1; i <= 30; i++) {
        await page.keyboard.type('y', { delay: 50 });
        behind.push(i - (inTerminal().length - gotThen));
      }
      const usual = behind.sort((a, b) => a - b)[15];
      expect(usual, `the terminal gets the keys late: ${behind.join(' ')}`).toBeLessThanOrEqual(3);
      await page.waitForTimeout(500);
      // The page still asks for the focus every 300 ms. The documented limit (docs/features/surfaces.md): a frame inside the page can
      // hear a key pressed in that instant. So such a key counts, but it is one or two, and none is lost or arrives twice.
      const leakedThen = async () => (await inner.locator('#heard').textContent())!.length - heardThen;
      const split = async () => {
        const [terminalGot, frameHeard] = [inTerminal().length - gotThen, await leakedThen()];
        return `terminal ${terminalGot} + frame ${frameHeard} = ${terminalGot + frameHeard}`;
      };
      await expect.poll(split, 'a key was lost, or arrived twice').toMatch(/ = 30$/);
      expect(await leakedThen(), `the page went on hearing keys meant for the terminal: ${await split()}`).toBeLessThanOrEqual(3);
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });
});
