// Beats the shorter films share: a real shell in a tab, typing in it, and a page of the settings.
import {appMenu, clickOn, focusPty, moveIn, runCommand, say, sel, spotlight, typeSlow, waitForPty} from './beagle.mjs';
import {stackSh} from './stack.mjs';

/** A bash of the user's own in this tab, in the demo project. */
export async function shell(page, {dir = '~/beagle-demo'} = {}) {
  await runCommand(page, '/x bash', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await page.waitForTimeout(1200);
  await line(page, `cd ${dir}; clear`, {delay: 0});
}

/** Types one line into the shell and presses Enter. */
export async function line(page, text, {delay = 45, after = 500} = {}) {
  // No click while the terminal has the keyboard: zoomed in, the place to click can be outside the window.
  const focused = await page.locator(sel.activePty).last().evaluate((e) => e.contains(document.activeElement)).catch(() => false);
  if (!focused) await focusPty(page);
  await typeSlow(page, text, {delay});
  await page.waitForTimeout(delay ? 350 : 0);
  await page.keyboard.press('Enter');
  await page.waitForTimeout(after);
}

/** What the shell in the active tab shows, as one text. */
export const shown = (page) => page.locator(sel.activePty).last().innerText();

export async function waitShown(page, re, timeout = 20_000) {
  const until = Date.now() + timeout;
  while (Date.now() < until) {
    if (re.test(await shown(page))) return;
    await page.waitForTimeout(150);
  }
  throw new Error(`the terminal never showed ${re}:\n${(await shown(page)).slice(-600)}`);
}

/** Opens Settings from the ≡ menu, on the category of that name. */
export async function settings(page, category) {
  await appMenu(page, 'settings');
  const item = page.locator('nav[aria-label="Settings categories"] .nav-item').filter({hasText: category}).first();
  await item.waitFor();
  await page.waitForTimeout(350);
  await clickOn(page, item);
  await page.waitForTimeout(500);
}

export async function closeSettings(page) {
  await clickOn(page, page.getByRole('button', {name: 'Close settings'}));
  await page.waitForTimeout(400);
}

/** Brings a control into the middle of a form that scrolls: a click goes where the control is drawn, visible or not. */
export async function see(page, loc) {
  await loc.evaluate((e) => e.scrollIntoView({block: 'center', behavior: 'smooth'}));
  await page.waitForTimeout(450);
}

/** Types into a form field, as a person does. */
export async function fill(page, field, text, {delay = 45} = {}) {
  await clickOn(page, field);
  await field.fill('');
  await field.pressSequentially(text, {delay});
}

/** The yellow or blue mark on a tab's row in the sidebar: 'has-news', 'needs-input' or null. */
export async function rowMark(page, index) {
  const cls = (await page.locator(sel.tabs).nth(index).getAttribute('class')) || '';
  return /\bneeds-input\b/.test(cls) ? 'needs-input' : /\bhas-news\b/.test(cls) ? 'has-news' : null;
}

export async function waitMark(page, index, want, timeout = 30_000) {
  const until = Date.now() + timeout;
  while (Date.now() < until) {
    if (await rowMark(page, index) === want) return;
    await page.waitForTimeout(100);
  }
  throw new Error(`tab ${index} has the mark ${await rowMark(page, index)}, not ${want}`);
}

/**
 * Bring a terminal's lines up close: its left edge goes to the window's, so that a long line still fits.
 * Resolves, once the picture stands, to the function that moves it back out.
 */
export async function closeUp(page, {scale = 1.7, ms = 900} = {}) {
  const box = await page.locator(sel.activePty).last().boundingBox();
  const out = await moveIn(page, {x: (box.x * scale - 16) / (scale - 1), y: box.y}, {scale, ms});
  await page.waitForTimeout(ms);
  return out;
}

/** Ring a row of the sidebar and move in on it, so that its small mark can be seen. Resolves to the way out. */
export async function closeUpRow(page, index, {scale = 2, ms = 900, ring = 3000} = {}) {
  const row = page.locator(sel.tabs).nth(index);
  const box = await row.boundingBox();
  await spotlight(page, row, {ms: ring});
  return moveIn(page, {x: 0, y: box.y + box.height / 2}, {scale, ms});
}

/**
 * Fills the terminal with an earlier build's lines, and resolves to the point at the bottom left to open on:
 * moving in on an empty dark terminal is no movement to the pacing check, nor to a viewer.
 */
export async function lived(page) {
  await stackSh(`for i in $(seq 40); do printf "[%2d/40] compiled  src/parts/part%02d.ts  ->  dist/parts/part%02d.js   %3d ms   %2d.4 kB\\n" $i $i $i $((i * 37 % 90 + 11)) $((i * 7 % 19 + 1)); done > ~/last-build.log; echo "build done" >> ~/last-build.log`);
  await line(page, 'clear; cat ~/last-build.log', {delay: 0});
  await waitShown(page, /build done/);
  const box = await page.locator(sel.activePty).last().boundingBox();
  return {x: box.x, y: box.y + box.height};
}

/**
 * Says a line while the next steps run, and resolves (when called) once both are done. A slow machine is still at
 * work when the voice has ended: the marks `<id>-over` and `<id>-on` are that wait, which `keep` in demo.json cuts
 * out. When the steps were quicker than the voice, the two marks fall together and nothing is cut.
 * `.line` is the voice alone. `.skip(steps)` runs steps nobody needs to watch (typing a form) between the marks
 * `<id>-skip` and `<id>-back`, for `keep` to cut; the voice runs on over what follows, so the line waits that much longer.
 */
export function during(d, id) {
  let owed = 0, skipping = Promise.resolve();
  const line = (async () => {
    await say(d, id);
    const spoken = Date.now();
    for (let left = 0; await skipping, (left = spoken + owed - Date.now()) > 0;) await d.sleep(left);
    d.mark(`${id}-over`);
  })();
  line.catch(() => {});   // a take that throws closes the page under the line; its own error is the one to show
  const both = async () => { await line; d.mark(`${id}-on`); };
  both.line = line;
  both.skip = (steps) => {
    const from = Date.now();
    d.mark(`${id}-skip`);
    const done = (async () => { await steps(); d.mark(`${id}-back`); owed += Date.now() - from; })();
    skipping = done.catch(() => {});
    return done;
  };
  return both;
}
