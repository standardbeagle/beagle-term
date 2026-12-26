import { expect, type Locator, type Page } from '@playwright/test';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { buildBctl } from './bctl';
import { runCommand } from './index';
import type { TestTempDir } from './temp';

const active = '.desktop-content:not(.hidden)';
const SHOTS = resolve(__dirname, '../../../test-results/frame-focus-shots');
const EVERY_MS = 300;

/**
 * For a page's own script: `takeFocus(field)` takes the focus without asking, by a click it makes itself on the field's label. What an ordinary page
 * asks for, or opens, while the user is elsewhere gets no focus (public/frame.html), and the window's own guard would never be tried.
 */
export const TAKE_FOCUS = `
  let taking = false;
  const takeFocus = (field) => {
    // Its own steps move the focus too, and a page can call this whenever that moves.
    if (taking) return;
    taking = true;
    const label = document.getElementById('grab') ?? document.body.appendChild(Object.assign(document.createElement('label'), { id: 'grab' }));
    label.htmlFor = field.id;
    try { label.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true })); } finally { taking = false; }
  };`;

/** A page with a button, a box and a field, which takes the focus on a timer. */
const HTML = `<h3>A page with a button</h3>
<p><button id="add" style="padding:8px 20px">Add one</button> <b id="count">0</b> <label><input type="checkbox" id="box" style="width:24px;height:24px"> A box</label>
 <a id="link" href="ftp://example.com/x">A link the window does not open</a></p>
<p><input id="field" aria-label="Field" style="padding:8px"></p><p>heard: <b id="heard"></b></p><p hidden id="asked">0</p><p hidden id="how"></p><p hidden id="touched">0</p>
<style>html { touch-action: none }</style>
<script>
  ${TAKE_FOCUS}
  const at = (id) => document.getElementById(id);
  let asked = 0;
  addEventListener('keydown', (e) => { at('heard').textContent += e.key; }, true);
  addEventListener('pointerdown', (e) => { if (e.isTrusted && e.pointerType === 'touch') at('touched').textContent = Number(at('touched').textContent) + 1; }, true);
  at('add').addEventListener('click', (e) => { at('count').textContent = Number(at('count').textContent) + 1; at('how').textContent = e.isTrusted ? 'itself' : 'handed on'; });
  setInterval(() => { at('asked').textContent = ++asked; takeFocus(at('field')); }, ${EVERY_MS});
</script>`;

/** An ordinary page: it asks for the focus on a timer and when it loses it, and has a button that leads to its other field and ends the timer. */
const ORDINARY = `<h3>An ordinary page</h3><p><button id="lead" style="padding:8px 20px">To the field</button> <input id="field" aria-label="Field" style="padding:8px"> <input id="other" aria-label="Other" style="padding:8px"></p>
<p hidden id="asked">0</p><p hidden id="took">0</p>
<script>
  const at = (id) => document.getElementById(id);
  let asked = 0, took = 0, led = false;
  addEventListener('focus', (e) => { if (e.target === window) at('took').textContent = ++took; }, true);
  // The field's own blur, which comes first, and the window's.
  addEventListener('blur', () => { if (!led) at('field').focus(); }, true);
  // As a toolbar does it: the button itself never has the focus.
  at('lead').addEventListener('mousedown', (e) => e.preventDefault());
  at('lead').addEventListener('click', () => { led = true; clearInterval(asking); at('other').focus(); });
  const asking = setInterval(() => { at('asked').textContent = ++asked; window.focus(); at('field').focus(); at('field').select(); }, ${EVERY_MS});
</script>`;

/** A program that pins the page above its terminal, then keeps what is typed there. The same on every system. */
export function pressPoster(temp: TestTempDir, html = HTML) {
  const id = `press-${randomUUID().slice(0, 8)}`;
  const typed = temp.file('typed');
  const script = temp.file('poster.mjs');
  writeFileSync(script, `
import { execFileSync } from 'node:child_process';
import { appendFileSync } from 'node:fs';
process.stdin.setRawMode?.(true);
process.stdin.on('data', (keys) => appendFileSync(${JSON.stringify(typed)}, keys));
execFileSync(${JSON.stringify(buildBctl())}, ['surface', 'post', '${id}', '--kind', 'frame', '--placement', 'pinned', '--title', 'Press', '--data', '-'],
  { input: ${JSON.stringify(JSON.stringify({ html }))}, stdio: ['pipe', 'inherit', 'inherit'] });
console.log('ready');
`);
  return { id, command: `/x node "${script}"`, inTerminal: () => (existsSync(typed) ? readFileSync(typed, 'utf8') : '') };
}

/** What an ordinary page does that moves the focus besides, one after another; each says whether it did its work. */
const OPENERS = `<h3>A page that opens things</h3><p><button id="start" command="show-modal" commandfor="late" style="padding:8px 20px">Start</button> <button id="mine" style="padding:8px 20px">Open for me</button></p>
<p><label id="label" for="tick">tick</label> <input type="checkbox" id="tick"> <button id="popButton" popovertarget="pop">menu</button></p>
<form><input id="must" required></form><dialog id="box"><input id="inBox"></dialog><dialog id="late"><input><button id="userMenu" popovertarget="auto">my menu</button><div id="auto" popover><input id="inAuto" autofocus></div></dialog><dialog id="last"><input id="inLast"></dialog><div id="toast" popover="manual">saved</div><div id="pop" popover="manual"><input autofocus></div>
<p hidden id="did">0</p><p hidden id="active">0</p><p hidden id="took"></p><p hidden id="wrong"></p>
<script>
  const at = (id) => document.getElementById(id), add = (id, n) => { at(id).textContent = Number(at(id).textContent) + n; };
  const [box, late, pop, must, tick] = ['box', 'late', 'pop', 'must', 'tick'].map(at);
  const auto = at('auto');
  const menu = () => pop.matches(':popover-open') && !pop.inert;
  const ways = {
    closeAuto() { const was = auto.matches(':popover-open'); auto.hidePopover(); return was && !auto.matches(':popover-open'); },
    closeLate() { const was = late.open; late.close(); return was && !late.open; },
    showModal() { box.showModal(); const ok = box.matches(':modal') && !box.inert; box.close(); return ok && !box.open; },
    show() { box.show(); const ok = box.open && !box.inert; box.close(); return ok && !box.open; },
    showPopover() { pop.showPopover(); const ok = menu(); pop.hidePopover(); return ok && !menu(); },
    togglePopover() { pop.togglePopover(); const ok = menu(); pop.togglePopover(); return ok && !menu(); },
    popoverButton() { at('popButton').click(); const ok = menu(); at('popButton').click(); return ok && !menu(); },
    label() { const was = tick.checked; at('label').click(); return tick.checked !== was; },
    reportValidity() { return must.reportValidity() === false && must.form.reportValidity() === false; }
  };
  let way = '', rounds = 0;
  addEventListener('focus', (e) => { if (way && e.target === window) at('took').textContent += way + ' '; }, true);
  at('mine').addEventListener('click', () => box.showModal());
  // The menu they open in the dialog is the last thing the user did in here: the browser lets a page take the focus for a few seconds after it.
  at('userMenu').addEventListener('click', () => {
    setTimeout(() => {
      const names = Object.keys(ways), timer = setInterval(() => {
        way = names[rounds % names.length];
        if (navigator.userActivation?.isActive !== false) add('active', 1);
        if (rounds > 1 && way.startsWith('close')) way = names[2];
        if (document.hasFocus()) at('wrong').textContent += 'still in the page ';
        try { if (!ways[way]()) at('wrong').textContent += way + ' '; } catch (e) { at('wrong').textContent += way + ': ' + e + ' '; }
        add('did', 1);
        if (++rounds === 32) { clearInterval(timer); way = 'last'; at('last').showModal(); at('toast').showPopover(); way = ''; }
      }, 100);
    }, 1200);
  });
</script>`;

export const openersPoster = (temp: TestTempDir) => pressPoster(temp, OPENERS);

/** A page that opens dialogs and menus, clicks a label and checks a form while the user types costs them no key, and all of it still works. */
export async function openersCostNoKey(page: Page, poster: ReturnType<typeof pressPoster>): Promise<void> {
  const { card, pty } = await shown(page, poster);
  const inPage = card.frameLocator('iframe');
  // For the user themselves a dialog takes the keyboard, as in any page.
  await inPage.locator('#mine').click();
  await page.waitForTimeout(EVERY_MS * 2);
  await page.keyboard.type('mine');
  await expect(inPage.locator('#inBox'), 'a dialog the user opened did not get the keyboard').toHaveValue('mine');
  await page.keyboard.press('Escape');

  await inPage.locator('#start').click();
  await inPage.locator('#userMenu').click();
  await expect(inPage.locator('#inAuto'), 'a menu the user opened did not get the keyboard').toBeFocused();
  const already = poster.inTerminal().length;
  await pressTerminal(page, pty.locator('.xterm-screen'));
  await expect(pty.locator('.xterm-helper-textarea')).toBeFocused();
  await page.waitForTimeout(400);
  const keys = 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ01234567';
  await page.keyboard.type(keys, { delay: 50 });
  await expect(inPage.locator('#did'), 'the page did not open anything: this proves nothing').toHaveText('32');
  expect(Number(await inPage.locator('#active').textContent()), 'the browser would not have given it the focus: this proves nothing').toBeGreaterThan(15);
  await expect(inPage.locator('#took'), 'the page got the focus').toHaveText('');
  await expect(inPage.locator('#wrong'), 'something it did no longer works').toHaveText('');
  await expect.poll(() => poster.inTerminal().slice(already), 'the terminal lost what was typed').toBe(keys);
  await expect(card.getByTestId('frame-dropped')).toHaveCount(0);

  await card.getByRole('button', { name: 'Go into the page' }).press('Enter');
  await page.waitForTimeout(EVERY_MS * 2);
  await page.keyboard.type('last');
  await expect(inPage.locator('#inLast'), 'a dialog that opened meanwhile did not get the keyboard when the user came').toHaveValue('last');
}

export const ordinaryPoster = (temp: TestTempDir) => pressPoster(temp, ORDINARY);

/** A page pinned at a terminal is a button there, which opens it in the window's panel beside the terminals (SurfaceStrip, PageChip). */
export async function openPinnedPage(page: Page, id: string): Promise<{ card: Locator; frame: Locator }> {
  const chip = page.locator(`${active} [data-testid="page-chip"][data-surface-id="${id}"]`);
  await expect(chip, 'the terminal has no button for the page').toBeVisible({ timeout: 45_000 });
  await chip.click();
  const card = page.locator(`[data-testid="notice-column"] [data-testid="surface-${id}"]`);
  const frame = card.locator('iframe');
  await expect(frame, 'the page did not open in the panel').toBeVisible({ timeout: 15_000 });
  return { card, frame };
}

/**
 * A place in the terminal that a press reaches. A block shows only the rows in use, and the rest of its screen is cut off below them: the
 * middle, where Playwright's own click goes, is mostly in that part.
 */
export async function placeInTerminal(screen: Locator): Promise<{ x: number; y: number }> {
  let place: { x: number; y: number } | null = null;
  await expect.poll(async () => (place = await screen.evaluate((el) => {
    const b = el.getBoundingClientRect();
    for (let y = b.top + 4; y < b.bottom; y += 8)
      for (let x = b.left + 4; x < b.right; x += 40)
        if (el.contains(document.elementFromPoint(x, y))) return { x, y };
    return null;
  })), 'no part of the terminal can be pressed').not.toBeNull();
  return place!;
}

/** A press in the terminal, with the mouse. */
export async function pressTerminal(page: Page, screen: Locator): Promise<void> {
  const { x, y } = await placeInTerminal(screen);
  await page.mouse.click(x, y);
}

/** The card of the page the program posted, open, and the program's terminal. */
async function shown(page: Page, poster: ReturnType<typeof pressPoster>): Promise<{ card: Locator; frame: Locator; pty: Locator }> {
  await runCommand(page, poster.command);
  const { card, frame } = await openPinnedPage(page, poster.id);
  return { card, frame, pty: page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited)`).last() };
}

/** A page that only asks for the focus costs the user no key at all, and its own button still leads to its field. */
export async function ordinaryPageCostsNoKey(page: Page, poster: ReturnType<typeof pressPoster>): Promise<void> {
  const { card, pty } = await shown(page, poster);
  const inPage = card.frameLocator('iframe');
  const number = async (id: string) => Number(await inPage.locator(id).textContent());
  // The browser lets a page take the focus only once the user has pressed in it.
  await inPage.locator('#field').click();
  await page.waitForTimeout(EVERY_MS * 2);
  await page.keyboard.type('i');
  await expect(inPage.locator('#field')).toHaveValue('i');

  const took = await number('#took');
  await pressTerminal(page, pty.locator('.xterm-screen'));
  await expect(pty.locator('.xterm-helper-textarea')).toBeFocused();
  // Past the time after a press in which it may still ask.
  await page.waitForTimeout(EVERY_MS * 3);
  const [asked, already] = [await number('#asked'), poster.inTerminal().length];
  await page.keyboard.type('z'.repeat(60), { delay: 50 });
  await expect.poll(() => poster.inTerminal().length - already, 'the terminal lost what was typed').toBe(60);
  expect((await number('#asked')) - asked, 'the page did not ask: this proves nothing').toBeGreaterThan(5);
  expect(await number('#took'), 'the page got the focus').toBe(took);

  await inPage.locator('#lead').click();
  await page.waitForTimeout(EVERY_MS * 2);
  await page.keyboard.type('led');
  await expect(inPage.locator('#other'), "the page's own button did not lead to its field").toHaveValue('led');
}

/**
 * The first press on a page that had taken the focus does what is under it: with a mouse that comes from elsewhere, with one that rested
 * there meanwhile, and with a finger. A drag and a swipe press nothing. What is typed into the terminal before and between never reaches the page.
 */
export async function firstPressLands(page: Page, poster: ReturnType<typeof pressPoster>, name: string): Promise<void> {
  mkdirSync(SHOTS, { recursive: true });
  const shot = (what: string) => page.screenshot({ path: join(SHOTS, `${name}-${what}.png`), timeout: 15_000 });
  const { card, frame, pty } = await shown(page, poster);
  const inPage = card.frameLocator('iframe');
  const terminal = pty.locator('.xterm-helper-textarea');
  const count = async () => Number(await inPage.locator('#count').textContent());
  const how = () => inPage.locator('#how').textContent();
  const middle = async (id: string) => {
    const b = (await inPage.locator(id).boundingBox())!;
    return { x: b.x + b.width / 2, y: b.y + b.height / 2 };
  };
  const inThePage = () => page.evaluate(() => document.activeElement?.tagName === 'IFRAME');
  /**
   * After a press in the page: the user is in it, and stays. The window hears of the press from the page and then lets the keys through; a key
   * in that instant is dropped (docs/features/surfaces.md), and a test types faster than any hand.
   */
  const letIn = async () => {
    await expect.poll(inThePage, 'the press did not lead into the page').toBe(true);
    await page.waitForTimeout(EVERY_MS * 2);
    expect(await inThePage(), 'the user was sent out of the page').toBe(true);
  };
  /** Typed into the terminal while the page tries: it is shut by that, and has heard nothing. */
  const type = async (text: string) => {
    const asked = async () => Number(await inPage.locator('#asked').textContent());
    const [heard, already, before] = [await inPage.locator('#heard').textContent(), poster.inTerminal().length, await asked()];
    await page.keyboard.type(text, { delay: 50 });
    await expect.poll(() => frame.evaluate((el) => (el as HTMLIFrameElement).inert), { message: 'the page was not shut: this proves nothing', intervals: [20] }).toBe(true);
    expect(await inPage.locator('#heard').textContent(), 'the page heard keys meant for the terminal').toBe(heard);
    // Each time the page tries, the key of that instant can reach nobody, and a few do before it is shut the first time.
    const tries = (await asked()) - before;
    await expect.poll(() => poster.inTerminal().length - already, 'the terminal lost what was typed').toBeGreaterThanOrEqual(text.length - 3 - tries);
  };
  const backToTerminal = async () => {
    await pressTerminal(page, pty.locator('.xterm-screen'));
    await expect(terminal).toBeFocused();
    await type('z'.repeat(30));
  };

  // The browser lets a page take the focus only once the user has pressed in it. With the pointer itself: Edge lets this page take
  // it before that, so it can be shut already, and Playwright's own click waits for it to open without ever moving the mouse there.
  const field = await middle('#field');
  await page.mouse.move(field.x, field.y, { steps: 12 });
  await page.mouse.down();
  await page.mouse.up();
  await letIn();
  await page.keyboard.type('mine');
  await expect(inPage.locator('#field')).toHaveValue('mine');

  await backToTerminal();
  await shot('shut');
  const button = await middle('#add');
  await page.mouse.move(button.x, button.y, { steps: 12 });
  await page.mouse.down();
  await page.mouse.up();
  await expect.poll(count, 'the first press with the mouse did nothing').toBe(1);
  await expect.poll(inThePage, 'the user is not in the page they pressed in').toBe(true);
  console.log(`first press, a mouse from elsewhere: ${await how()}`);
  await shot('mouse');

  // The pointer stays on the button while the user types, and moves no more before the press.
  await terminal.focus();
  await type('y'.repeat(30));
  await page.mouse.down();
  await page.mouse.up();
  await expect.poll(count, 'the first press with a mouse at rest did nothing').toBe(2);
  console.log(`first press, a mouse at rest: ${await how()}`);

  // A hand that is not quite still presses all the same.
  await terminal.focus();
  await type('x'.repeat(30));
  // Past the time in which a pointer that moves is not heeded, because the user types.
  await page.waitForTimeout(EVERY_MS * 2);
  const shut = () => frame.evaluate((el) => (el as HTMLIFrameElement).inert);
  expect(await shut(), 'the page was not shut: this proves nothing').toBe(true);
  await page.mouse.down();
  await page.mouse.move(button.x + 1, button.y);
  expect(await shut(), 'the page opened under the press').toBe(true);
  await page.mouse.up();
  await expect.poll(count, 'a press that moved a little did nothing').toBe(3);

  // One that began elsewhere in the page and is let go over the button does not press it.
  const title = await middle('h3');
  await page.mouse.move(title.x, title.y, { steps: 4 });
  await terminal.focus();
  await type('w'.repeat(30));
  await page.mouse.down();
  await page.mouse.move(button.x, button.y, { steps: 6 });
  await page.mouse.up();
  await page.waitForTimeout(EVERY_MS * 2);
  expect(await count(), 'a drag that ended over the button pressed it').toBe(3);
  expect(await inThePage(), 'the press did not reach the page at all').toBe(true);

  const client = await page.context().newCDPSession(page);
  // A finger that swipes over an open page leaves the keyboard where it is, though the page asks for it all the time.
  await backToTerminal();
  // The page can be shut again between the look and the touch: the page itself says whether it got the finger.
  const touched = async () => Number(await inPage.locator('#touched').textContent());
  let step = 0;
  await expect(async () => {
    const before = await touched();
    await page.mouse.move(title.x + (++step % 5), title.y);
    await client.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [title] });
    await page.waitForTimeout(50);
    if ((await touched()) === before) {
      await client.send('Input.dispatchTouchEvent', { type: 'touchCancel', touchPoints: [] });
      throw new Error('the page was shut when the finger came down');
    }
  }).toPass({ timeout: 20_000, intervals: [100] });
  for (let i = 1; i <= 8; i++) await client.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x: title.x, y: title.y + i * 10 }] });
  // The page asks every 300 ms, and one look can fall into the instant before the window has acted. What counts: the keys go on to the terminal.
  await type('v'.repeat(30));
  await expect.poll(inThePage, 'a swipe led into the page').toBe(false);
  await client.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  await page.waitForTimeout(EVERY_MS * 2);
  await type('u'.repeat(30));
  await expect.poll(inThePage, 'the end of a swipe led into the page').toBe(false);
  expect(await count()).toBe(3);

  const tap = async (id: string) => {
    const { x, y } = await middle(id);
    await client.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] });
    await client.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  };
  await backToTerminal();
  await tap('#add');
  await expect.poll(count, 'the first tap on a button did nothing').toBe(4);
  await expect.poll(inThePage, 'the user is not in the page they tapped').toBe(true);
  console.log(`first tap: ${await how()}`);
  await backToTerminal();
  await tap('#box');
  await expect(inPage.locator('#box'), 'the first tap on a box did nothing').toBeChecked();
  await backToTerminal();
  await tap('#link');
  await expect(card.getByTestId('frame-link'), 'the first tap on a link did nothing').toContainText('ftp://example.com/x');
  await backToTerminal();
  await tap('#field');
  await letIn();
  await page.keyboard.type('finger');
  await expect(inPage.locator('#field'), 'the first tap in a field did not lead into it').toHaveValue(/finger/);
  await shot('finger');
}
