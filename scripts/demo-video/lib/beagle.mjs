// Helpers a BeagleTerm promo segment uses to drive the real UI on camera.
//
// A segment is `export default async (d) => {...}` (agnt demo engine); `d.page` is a Playwright
// page already pointed at the demo stack. Everything here takes the page and moves at a human
// pace: keystrokes are typed one at a time, the pointer travels to what it clicks, and a cursor
// dot is drawn because headless Chromium renders none.
//
// The readiness rules are the E2E fixture's (tests/playwright/fixtures/index.ts): a session is
// ready when the active desktop's command textarea says "Enter command"; a command has finished
// when it says so again after the new execution block appeared. They are copied, not imported,
// so a demo never loads the test tree.

import fs from 'node:fs';

export const ACTIVE = '.desktop-content:not(.hidden) ';
export const sel = {
  textarea: `${ACTIVE}.command-input textarea`,
  block: `${ACTIVE}.execution-block`,
  pendingBlock: `${ACTIVE}.execution-block[data-execution-id^="pending-"]`,
  activePty: `${ACTIVE}.inline-pty:not(.exited) .xterm`,
  anyPty: `${ACTIVE}.inline-pty .xterm`,
  tabs: 'nav.sidebar #rail-panel-sessions .tab-bar .tab',
  newDesktop: '.tab-new',
};

const sleep = (page, ms) => page.waitForTimeout(ms);

// --- the visible pointer -------------------------------------------------------------------
// A dot that follows real mouse events and pulses on click. Installed as an init script so it
// survives the reloads a take does on purpose.
const CURSOR_SCRIPT = `(() => {
  if (window.__demoCursor) return; window.__demoCursor = true;
  const mount = () => {
    if (!document.body) return requestAnimationFrame(mount);
    const s = document.createElement('style');
    s.textContent = '#__demo_cursor{position:fixed;left:0;top:0;width:22px;height:22px;margin:-11px 0 0 -11px;' +
      'border-radius:50%;background:rgba(255,255,255,.22);border:2px solid rgba(255,255,255,.9);' +
      'box-shadow:0 0 0 1px rgba(0,0,0,.5),0 2px 8px rgba(0,0,0,.5);pointer-events:none;z-index:2147483647;' +
      'transition:transform .12s ease,background .12s ease;opacity:0}' +
      '#__demo_cursor.down{transform:scale(.7);background:rgba(79,140,255,.55)}';
    document.head.appendChild(s);
    const c = document.createElement('div'); c.id = '__demo_cursor';
    document.documentElement.appendChild(c);     // beside body, not in it: moveIn scales body, and the pointer must stay true
    const at = (e) => { c.style.opacity = '1'; c.style.left = e.clientX + 'px'; c.style.top = e.clientY + 'px'; };
    addEventListener('mousemove', at, true);
    addEventListener('mousedown', (e) => { at(e); c.classList.add('down'); }, true);
    addEventListener('mouseup', () => c.classList.remove('down'), true);
    // One pointer at a time: a page in a panel (an iframe) draws its own, so this one hides while the pointer is in there.
    const hide = () => { c.style.opacity = '0'; };
    addEventListener('mouseover', (e) => { if (e.target.tagName === 'IFRAME') hide(); }, true);
    document.documentElement.addEventListener('mouseleave', hide);
    if (window.__demoCursorAt) at(window.__demoCursorAt);
  };
  mount();
})();`;

let lastPointer = {x: 720, y: 450};

export async function installCursor(page) {
  await page.context().addInitScript(CURSOR_SCRIPT);
  await page.evaluate(CURSOR_SCRIPT);
  await page.mouse.move(lastPointer.x, lastPointer.y);
}

/** Glide the pointer to a point in `steps` moves (~16ms apart), like a hand would. */
export async function glide(page, x, y, {steps = 22} = {}) {
  const from = lastPointer;
  const way = Array.from({length: steps}, (_, k) => {
    const t = (k + 1) / steps;
    const e = t < 0.5 ? 2 * t * t : 1 - Math.pow(-2 * t + 2, 2) / 2; // ease in-out
    return [from.x + (x - from.x) * e, from.y + (y - from.y) * e];
  });
  // A page of another origin in a panel draws its own pointer, and the window is not always told that the pointer went in there.
  const inside = await page.evaluate((way) => way.map(([x, y]) => document.elementFromPoint(x, y)?.tagName === 'IFRAME'), way);
  for (const [i, [px, py]] of way.entries()) {
    await page.mouse.move(px, py);
    if (inside[i] && !inside[i - 1]) await page.evaluate(() => { const c = document.getElementById('__demo_cursor'); if (c) c.style.opacity = '0'; });
    await sleep(page, 14);
  }
  lastPointer = {x, y};
}

/** Takes every `spotlight` ring away: the picture under it is about to change. */
const ringsOff = (page) => page.evaluate(() => document.querySelectorAll('.__demo_spot').forEach((r) => r.remove()));

/** Move to an element's centre (or `position` within it) and click it. */
export async function clickOn(page, locator, {position, pause = 220, button = 'left'} = {}) {
  const loc = typeof locator === 'string' ? page.locator(locator) : locator;
  await loc.waitFor({state: 'visible', timeout: 15_000});
  await ringsOff(page);
  const target = async () => {
    const box = await loc.boundingBox();
    return {x: box.x + (position ? position.x : box.width / 2), y: box.y + (position ? position.y : box.height / 2)};
  };
  let at = await target();
  await glide(page, at.x, at.y);
  await sleep(page, pause);
  // The page may have scrolled under the pointer on its way: follow, instead of clicking where it was.
  for (let i = 0; i < 3; i++) {
    const now = await target();
    if (Math.hypot(now.x - at.x, now.y - at.y) < 3) break;
    at = now;
    await glide(page, at.x, at.y);
    await sleep(page, pause);
  }
  await page.mouse.down({button});
  await sleep(page, 90);
  await page.mouse.up({button});
  await sleep(page, 160);
}

/** Drag an element's centre by `dx`, `dy` pixels, as a hand does. */
export async function dragBy(page, locator, dx, dy = 0) {
  await locator.waitFor({state: 'visible', timeout: 15_000});
  const box = await locator.boundingBox();
  const x = box.x + box.width / 2, y = box.y + box.height / 2;
  await glide(page, x, y);
  await page.mouse.down();
  await glide(page, x + dx, y + dy);
  await page.mouse.up();
  await sleep(page, 160);
}

// --- sessions ------------------------------------------------------------------------------

/** Wait until the active desktop has a session ready for a command. */
export async function waitReady(page, timeout = 90_000) {
  await page.locator(sel.textarea).and(page.locator('[placeholder*="Enter command"]'))
    .waitFor({state: 'visible', timeout});
}

/**
 * Settings → Appearance → Motion → Always animate. On Auto the window stops all motion while its computer is overloaded,
 * and a build runner often is: the camera then jumped to its target, and every indicator stood still.
 */
async function keepMotion(page) {
  await page.evaluate(async () => {
    const {settingsStore} = await import('/src/lib/stores/settings.svelte.ts');
    while (!settingsStore.loaded) await new Promise((r) => setTimeout(r, 50));   // a change before that is refused
    if (settingsStore.motionPreference !== 'always') settingsStore.setMotionPreference('always');
  });
  await page.waitForFunction(() => document.documentElement.dataset.motion === 'full', null, {timeout: 30_000});
}

/**
 * Open the app (a reload, or the first visit) and wait for a ready session. If the auto-session
 * did not fire (a connection picker instead of a command bar), navigate once more, as the E2E
 * fixture does.
 */
async function openWindow(page, url, {timeout = 90_000, ready = true, colorScheme = 'dark'} = {}) {
  // The app follows the OS appearance, and the recording browser reports light unless told.
  await page.emulateMedia({colorScheme});
  // A cold Vite (fresh node_modules) pre-bundles every dependency on the first load: minutes on a
  // busy runner, not the default 30 s.
  await load(page, url, {waitUntil: 'load', timeout: 180_000});
  await keepMotion(page);
  if (ready === 'app') {
    // The restored desktop may have a terminal in front, which hides the command bar: the app is up
    // when the desktops list is (its + New), whatever is in front.
    await page.locator(sel.newDesktop).first().waitFor({state: 'visible', timeout});
    return;
  }
  if (!ready) {
    // The restored desktop is mid-command (its bar says "Running..."): the app is up when the bar is.
    await page.locator(sel.textarea).waitFor({state: 'visible', timeout});
    return;
  }
  try {
    await waitReady(page, Math.min(timeout, 30_000));
  } catch {
    await load(page, url, {waitUntil: 'load'});
    await waitReady(page, timeout);
  }
}

/**
 * Opens the app with Motion on "Always animate": on Auto it turns every transition off while the machine is busy,
 * and a runner that records is. `moveIn` would then jump, which the pacing check calls a still picture.
 */
export async function openApp(page, url, options) {
  await openWindow(page, url, options);
  await page.evaluate(async () => {
    const {settingsStore} = await import('/src/lib/stores/settings.svelte.ts');
    settingsStore.setMotionPreference('always');
  });
  await page.waitForFunction(() => document.documentElement.dataset.motion === 'full', null, {timeout: 15_000});
}

/**
 * page.goto that loads again when the runner's network changed under it: a container that starts or stops there adds
 * or removes an interface, and Chromium then ends every load, one from 127.0.0.1 too.
 */
export async function load(page, url, options = {}) {
  for (let left = 5; ; left--) {
    try { return await page.goto(url, options); }
    catch (e) {
      if (left === 0 || !/ERR_NETWORK_CHANGED/.test(e.message)) throw e;
      await page.waitForTimeout(1000);
    }
  }
}

/** Reload the page in place and wait for the session to come back. */
// It drops the query: `?auto-session` ADDS a new shell to the active desktop on every load, so a
// reload with it would bury the restored terminal under a fresh empty one.
// `ready: false` when the active desktop is mid-command: its bar says "Running...", not
// "Enter command", so wait for what the segment shows instead. `ready: 'app'` when a terminal is in front, which hides
// the bar.
export async function reload(page, {timeout = 90_000, ready = true} = {}) {
  await load(page, page.url().split('?')[0], {waitUntil: 'load'});
  if (ready === 'app') {
    await page.locator(sel.newDesktop).first().waitFor({state: 'visible', timeout});
    return;
  }
  if (!ready) {
    await page.locator(sel.textarea).waitFor({state: 'visible', timeout});
    return;
  }
  await waitReady(page, timeout);
}

/**
 * Type a command into the command bar at a visible pace and run it.
 *   wait: 'done'    — until the session is idle again (default)
 *         'started' — until the daemon has started it (a PTY program you will drive next)
 *         false     — return right after Enter
 */
export async function runCommand(page, command, {delay = 55, wait = 'done', timeout = 60_000, jitter = 25, focus = true} = {}) {
  const ta = page.locator(sel.textarea);
  if (focus) await ta.click();     // false: it has the focus, and a click would wait for a moving picture to stand still
  const blocksBefore = await page.locator(sel.block).count();
  const pendingBefore = await page.locator(sel.pendingBlock).count();
  for (const ch of command) {
    await page.keyboard.type(ch);
    await sleep(page, delay + Math.round((Math.random() - 0.5) * 2 * jitter));
  }
  await sleep(page, 350);
  await page.keyboard.press('Enter');
  if (!wait) return;
  await page.waitForFunction(([s, n]) => document.querySelectorAll(s).length > n,
    [sel.block, blocksBefore], {timeout: 15_000});
  await page.waitForFunction(([s, n]) => document.querySelectorAll(s).length <= n,
    [sel.pendingBlock, pendingBefore], {timeout});
  if (wait === 'done') {
    await page.locator(sel.textarea).and(page.locator('[placeholder*="Enter command"]'))
      .waitFor({state: 'visible', timeout});
  }
}

/** Wait for a running inline PTY in the active desktop. */
export async function waitForPty(page, timeout = 30_000) {
  await page.locator(sel.activePty).last().waitFor({state: 'visible', timeout});
}

/** Type into whatever has keyboard focus, at a visible pace (a PTY, an editor). */
export async function typeSlow(page, text, {delay = 60} = {}) {
  for (const ch of text) {
    await page.keyboard.type(ch);
    await sleep(page, delay);
  }
}

// --- desktops ------------------------------------------------------------------------------

export async function desktopCount(page) {
  return page.locator(sel.tabs).count();
}

/** The window's desktops as the store holds them: ids in order, and the active one. */
export function desktopState(page) {
  return page.evaluate(async () => {
    const {desktopStore} = await import('/src/lib/stores/desktop.svelte.ts');
    return {ids: desktopStore.desktops.map((d) => d.id), names: desktopStore.desktops.map((d) => d.name),
      active: desktopStore.activeDesktopId};
  });
}

/**
 * Show desktop `id` and wait until the store says it is the active one. Clicks its row in the
 * sidebar when one is visible (so the take shows the switch), then makes sure through the store:
 * a session-ready check alone is not proof, since the PREVIOUS desktop's command bar also says
 * "Enter command" — recording 7 ran three segments on a desktop nobody could see that way.
 */
export async function showDesktop(page, id, {timeout = 30_000} = {}) {
  const {ids, names, active} = await desktopState(page);
  if (active === id) return;
  const name = names[ids.indexOf(id)];
  const row = page.locator('nav.sidebar [role="treeitem"]:visible', {hasText: name}).first();
  if (name && await row.isVisible({timeout: 500}).catch(() => false)) await clickOn(page, row).catch(() => {});
  if ((await desktopState(page)).active !== id) {
    await page.evaluate(async (id) => {
      const {desktopStore} = await import('/src/lib/stores/desktop.svelte.ts');
      desktopStore.setActiveDesktop(id);
    }, id);
  }
  const t0 = Date.now();
  while ((await desktopState(page)).active !== id) {
    if (Date.now() - t0 > timeout) throw new Error(`desktop ${id} (${name}) never became active`);
    await page.waitForTimeout(150);
  }
}

/**
 * A new desktop is EMPTY: it shows the start page over its command bar and opens no session until one is
 * picked; the down arrow opens the list of connections. Pick Local PowerShell on the desktop in
 * front. Scoped to it on purpose: every other empty desktop (a fresh stack's Desktop 1) has a
 * hidden picker of its own, and an unscoped locator matched both, so isVisible threw a strict-mode
 * violation that read as "no picker" — nothing was picked and the bar never said "Enter command".
 */
async function pickLocalTarget(page, {timeout = 5000} = {}) {
  // A desktop made by today's + already has its console starting on this computer (its target button
  // shows): nothing to pick, and waiting out the picker's timeout would hold the take for nothing.
  const ac = page.locator(`${ACTIVE}.autocomplete-input`);
  const target = page.locator(`${ACTIVE}[data-testid="console-target"]`);
  await ac.or(target).first().waitFor({state: 'visible', timeout}).catch(() => {});
  if (!(await ac.isVisible().catch(() => false))) return;
  await ac.press('ArrowDown');
  const local = page.locator(`${ACTIVE}.autocomplete-item`, {hasText: 'Local PowerShell'}).first();
  if (await local.waitFor({state: 'visible', timeout}).then(() => true, () => false)) {
    await clickOn(page, local);
  } else {
    await ac.fill('local');
    await ac.press('Enter');
  }
}

/**
 * "+ New" a local desktop (naming it `name`, else keeping the default name the prompt offers), switch
 * the view to it, check the store says it is active, and wait for its session. Resolves to its id.
 */
export async function newDesktop(page, {timeout = 60_000, name, settle = 1500} = {}) {     // settle: less is enough when the window has been up a while
  // After a load the + is up before the restore has filled the store: a snapshot taken then misses
  // the restored desktops, and the first of them was taken for the new one (exited ran on Desktop 1
  // while the desktop it made sat empty). Wait until the store's desktops have stopped changing.
  let last = '', since = Date.now();
  const s0 = Date.now();
  for (;;) {
    const {ids} = await desktopState(page);
    const key = ids.join(',');
    if (key !== last || ids.length === 0) { last = key; since = Date.now(); }
    else if (Date.now() - since >= settle) break;
    if (Date.now() - s0 > 30_000) break;
    await page.waitForTimeout(150);
  }
  const before = new Set((await desktopState(page)).ids);
  await clickOn(page, sel.newDesktop);
  // The rail's + makes the desktop at once (its console starting on this computer) and asks only for
  // its name: type `name` and Enter, or Esc to keep the default. Older builds opened a picker instead.
  const prompt = page.getByTestId('new-desktop-prompt');
  const popover = page.locator('.picker-popover');
  await prompt.or(popover).first().waitFor({state: 'visible', timeout: 3000}).catch(() => {});
  if (await prompt.isVisible().catch(() => false)) {
    if (name) {
      await typeSlow(page, name, {delay: 45});
      await page.waitForTimeout(300);
      await page.keyboard.press('Enter');
    } else {
      await page.keyboard.press('Escape');
    }
    await prompt.waitFor({state: 'hidden', timeout: 5000}).catch(() => {});
  } else if (await popover.isVisible().catch(() => false)) {
    await clickOn(page, popover.locator('.picker-item', {hasText: 'Local Terminal'}).first());
  }
  let id;
  const t0 = Date.now();
  const fresh = ({ids, active}) => { const n = ids.filter((x) => !before.has(x)); return n.includes(active) ? active : n[n.length - 1]; };
  while (!(id = fresh(await desktopState(page)))) {
    if (Date.now() - t0 > 15_000) throw new Error('newDesktop: no new desktop appeared');
    await page.waitForTimeout(150);
  }
  await showDesktop(page, id);
  await pickLocalTarget(page);
  await waitReady(page, timeout);
  // A restore still finishing after a reload can put its own desktop back in front: hold until
  // the new one has stayed active for 2s, re-showing it if it was taken away.
  let steady = Date.now();
  const t1 = Date.now();
  while (Date.now() - steady < 2000) {
    if (Date.now() - t1 > 30_000) throw new Error(`newDesktop: ${id} would not stay active`);
    if ((await desktopState(page)).active !== id) { await showDesktop(page, id); await waitReady(page, timeout); steady = Date.now(); }
    await page.waitForTimeout(200);
  }
  return id;
}

/**
 * Click desktop tab `index` and wait for it to show. `{ready: true}` (default) also waits for an idle
 * command bar ("Enter command"), which a desktop mid-command never shows: pass `ready: false` there,
 * or this waits out its whole timeout. Resolves to the milliseconds from the click until the desktop
 * was showing.
 */
export async function selectDesktop(page, index, {ready = true, timeout = 90_000} = {}) {
  const tab = page.locator(sel.tabs).nth(index);
  await clickOn(page, tab);
  const t0 = Date.now();
  if (ready) await waitReady(page, timeout);
  else {
    await page.waitForFunction(([s, i]) => /\bactive\b/.test(document.querySelectorAll(s)[i]?.className || ''),
      [sel.tabs, index], {timeout});
    await page.locator('.desktop-content:not(.hidden)').first().waitFor({state: 'visible', timeout});
  }
  return Date.now() - t0;
}

/** Click the visible button whose label is exactly `label` (an overlay's Close, Save). */
export async function clickButton(page, label, {last = true} = {}) {
  const b = page.locator('button:visible').filter({hasText: new RegExp(`^\\s*${label}\\s*$`)});
  await clickOn(page, last ? b.last() : b.first());
}

/** Wait until some element's text matches `re` (a rendered result, a restored overlay). */
export async function waitText(page, selector, re, timeout = 30_000) {
  await page.waitForFunction(([s, src]) => [...document.querySelectorAll(s)]
    .some((e) => new RegExp(src).test(e.innerText || e.textContent || '')), [selector, re.source], {timeout});
}

// --- inline terminals ----------------------------------------------------------------------

/** Give keyboard focus to the active desktop's last terminal (after a reload or a click elsewhere). */
export async function focusPty(page) {
  // A small pane that is not in front shows its screen as text; a click makes it a terminal again.
  const glance = page.locator(`${ACTIVE}[data-testid="layout-pane"].glance`).last();
  if (await glance.isVisible() && !await page.locator(`${ACTIVE}.xterm:visible`).count()) await clickOn(page, glance);
  const x = page.locator(`${ACTIVE}.xterm:visible`).last();   // in a block or in a pane; a hidden copy may stay behind
  await x.waitFor({timeout: 30_000});
  await x.click({position: {x: 20, y: 6}});
  await x.locator('.xterm-helper-textarea').focus().catch(() => {});
}

/**
 * The text on the active desktop's last terminal screen, from the xterm instance a dev build hangs
 * on the element (`__beagleXterm`); `{alternate}` says which buffer is showing.
 */
export async function ptyScreen(page) {
  return page.evaluate((s) => {
    const all = [...document.querySelectorAll(s)];
    const shown = all.filter((e) => e.checkVisibility({visibilityProperty: true}));
    const els = shown.length ? shown : all;
    const t = els.length ? els[els.length - 1].__beagleXterm : null;
    if (!t) return {text: els.map((e) => e.textContent).join('\n'), alternate: null};
    const b = t.buffer.active;
    const lines = [];
    for (let i = 0; i < t.rows; i++) lines.push(b.getLine(b.viewportY + i)?.translateToString(true) ?? '');
    return {text: lines.join('\n'), alternate: b.type === 'alternate'};
  }, `${ACTIVE}.xterm`);
}

/** Wait until the active terminal's screen matches `re`. */
export async function waitScreen(page, re, timeout = 30_000) {
  const end = Date.now() + timeout;
  for (;;) {
    const {text} = await ptyScreen(page);
    if (re.test(text)) return text;
    if (Date.now() > end) throw new Error(`terminal never showed ${re}; it shows:\n${text}`);
    await page.waitForTimeout(150);
  }
}

/** Every terminal's whole buffer on the page (all desktops' visible ones, panes, docked minis), joined. */
export async function allPtyText(page) {
  return page.evaluate(() => [...document.querySelectorAll('.xterm')].map((e) => {
    const t = e.__beagleXterm;
    if (!t) return e.textContent;
    const b = t.buffer.active; const out = [];
    for (let i = 0; i < b.length; i++) out.push(b.getLine(i)?.translateToString(true) ?? '');
    return out.join('\n');
  }).concat(
    // A pane too small to draw live shows its daemon screen as text (PaneGlance) instead.
    [...document.querySelectorAll('[data-testid="pane-glance"]')].map((e) => e.textContent),
  ).join('\n'));
}

/** Wait until any terminal on the page matches `re`; resolves to the match. */
export async function waitAnyPty(page, re, timeout = 30_000) {
  const end = Date.now() + timeout;
  for (;;) {
    const m = (await allPtyText(page)).match(re);
    if (m) return m;
    if (Date.now() > end) throw new Error(`no terminal showed ${re}`);
    await page.waitForTimeout(200);
  }
}

/**
 * Speak narration line `id` here and hold the take for it (the engine's `d.say`, which anchors a
 * line with no `at` to this moment). `{wait: false}` returns the hold so the take acts while the
 * line plays. With no voice for the line (narration is optional), a plain pause of `fallbackMs`.
 */
export function say(d, id, {wait = true, fallbackMs = 2500} = {}) {
  let hold;
  try { hold = d.say(id, {wait: false}); } catch { hold = d.sleep(fallbackMs); }
  if (wait) return hold;
  const line = Promise.resolve(hold).then(() => {});
  line.catch(() => {});       // a take that fails closes the page under a playing line: its own error is the one to report
  return line;
}

/**
 * Narration whose words the picture can wait for: a click belongs with the words that name it, and a line is as long as
 * the voice makes it. `voice(d, import.meta.url)` reads the demo.json beside the segment's folder; `say(id)` starts a line
 * and resolves when it ends, `until(id, 'so I click Save', lead)` resolves `lead` ms before the voice reaches those words
 * (their place in the text, times the line's spoken length).
 */
export function voice(d, segmentUrl) {
  const texts = new Map(JSON.parse(fs.readFileSync(new URL('../demo.json', segmentUrl), 'utf8')).narration.segments
    .map((s) => [s.id, s.text.replace(/\s*<#[^#]*#>/g, '')]));
  const started = new Map();
  return {
    say(id) { started.set(id, Date.now()); return say(d, id, {wait: false}); },
    until(id, words, lead = 900) {
      const text = texts.get(id) ?? '', at = text.indexOf(words);
      if (at < 0 || !started.has(id)) throw new Error(`line ${id} ${at < 0 ? `does not say "${words}"` : 'has not started'}`);
      return d.sleep(Math.max(0, started.get(id) + (at / text.length) * d.sayDurs[id] * 1000 - lead - Date.now()));
    },
  };
}

/**
 * Bring the active desktop's PowerShell tab back to the front (its row in the sidebar). A `/tile`
 * puts its new terminal in front, which disables the command bar ("A terminal is in front").
 */
export async function frontConsole(page, {timeout = 15_000} = {}) {
  const ready = page.locator(sel.textarea).and(page.locator(':enabled')).first();
  if (await ready.isVisible().catch(() => false)) return;
  const row = page.locator('[data-testid="process-row"]').filter({hasText: /^\s*PowerShell/}).first();
  if (await row.waitFor({state: 'visible', timeout: 3000}).then(() => true, () => false)) await row.click();
  // The desktop's console (cliRole 'cli') is what a click on its row brings forward; when the row is
  // labelled otherwise or folded away, do what the click does (the E2E fixture's bringConsoleToFront).
  if (!(await ready.waitFor({timeout: 3000}).then(() => true, () => false))) {
    await page.evaluate(async () => {
      const {desktopStore} = await import('/src/lib/stores/desktop.svelte.ts');
      const desk = desktopStore.activeDesktop;
      const cli = desk?.processes.find((p) => p.cliRole === 'cli') ?? desk?.processes.find((p) => p.type === 'powershell');
      if (desk && cli) desktopStore.foregroundProcess(desk.id, cli.id);
    });
  }
  await ready.waitFor({timeout});
}

// Types code a few characters at a time: a long rule keeps up with the voice, and still appears as it is written.
export async function typeCode(page, text, {delay = 45, chunk = 4} = {}) {
  for (let i = 0; i < text.length; i += chunk) {
    await page.keyboard.insertText(text.slice(i, i + chunk));
    await sleep(page, delay);
  }
}
// Brings one part of the window close while the voice talks about it. Returns the way back; nothing may be clicked before.
export async function closeUp(page, locator, {scale = 1.6, ms = 1200, corner = 'left'} = {}) {
  const b = await locator.boundingBox();
  if (!b) throw new Error('nothing on the screen to bring close');
  return moveIn(page, {x: corner === 'right' ? b.x + b.width : b.x, y: b.y}, {scale, ms});
}
/**
 * The picture already moves when the film starts: call it just before `d.mark('go')`. Goes slowly to the first result's
 * corner, or to `at`.
 */
export async function openMoving(page, {at, scale = 1.4, ms = 6500} = {}) {
  const b = at ? null : await page.locator(ACTIVE.trim()).first().boundingBox();
  const out = await moveIn(page, at ?? {x: b.x + 8, y: b.y + 40}, {scale, ms, ease: 'linear'});
  const now = await page.evaluate(async () => {
    const scaled = () => new DOMMatrix(getComputedStyle(document.body).transform).a;
    for (let i = 0; i < 60 && scaled() <= 1; i++) await new Promise(requestAnimationFrame);
    return scaled();
  });
  if (!(now > 1 && now < scale)) throw new Error(`the opening does not move: scale ${now}`);
  return out;
}
/**
 * Move the picture in on a point of the window, so a film opens moving and small text can be read. Resolves
 * once it moves, to a function that moves it back out. While it is in, only what the picture still shows can be clicked.
 */
export async function moveIn(page, {x, y}, {scale = 1.7, ms = 2400, ease = 'cubic-bezier(.3,0,.2,1)'} = {}) {
  // An animation from script: on a busy machine the app is in its static motion tier, where a CSS transition jumps.
  const move = (to, dur) => page.evaluate(({to, dur, x, y, ease}) => {
    const from = new DOMMatrix(getComputedStyle(document.body).transform).a;   // where the picture is now: a move may be left early
    document.body.style.transformOrigin = `${x}px ${y}px`;
    window.__moveIn?.cancel();
    window.__moveIn = document.body.animate([{transform: `scale(${from})`}, {transform: `scale(${to})`}], {duration: dur, easing: ease, fill: 'forwards'});
  }, {to, dur, x, y, ease});
  // The window lays an embedded page over its pane by measuring the pane; measured while enlarged, the page would land
  // beside it. Its place is held until the picture is whole again.
  await page.evaluate(() => {
    if (document.getElementById('demo-hold')) return;
    const rules = [...document.querySelectorAll('.browser-slot[data-placement="pane"]')].map((el, i) => {
      el.dataset.demoHold = i;
      const {left, top, width, height} = el.style;
      return `[data-demo-hold="${i}"]{left:${left}!important;top:${top}!important;width:${width}!important;height:${height}!important}`;
    });
    document.head.append(Object.assign(document.createElement('style'), {id: 'demo-hold', textContent: rules.join('')}));
  });
  await move(scale, ms);
  // A page that takes the focus (a click in a panel) makes the browser scroll the enlarged body: it stays where it is.
  await page.evaluate(() => { window.__demoStill ??= () => window.scrollTo(0, 0); addEventListener('scroll', window.__demoStill); });
  return async (back = 700) => {
    await ringsOff(page);
    await move(1, back);
    await sleep(page, back + 60);
    await page.evaluate(() => {
      window.__moveIn.cancel();
      document.body.style.transformOrigin = '';
      removeEventListener('scroll', window.__demoStill);
      document.getElementById('demo-hold')?.remove();
      window.dispatchEvent(new Event('resize'));
    });
  };
}

/** Open a block that folded when a newer command started, with the arrow in its header, and wait until `shown` inside it is visible. */
export async function unfoldBlock(page, block, shown) {
  const arrow = block.locator('.collapse-toggle').first();
  if (await arrow.getAttribute('aria-expanded') === 'false') await clickOn(page, arrow);
  await shown.waitFor({state: 'visible', timeout: 5_000});
}

/** Open a film on something: the camera moves in on it from the first frame, by default on the command bar. `top` keeps its upper left corner in place, for a terminal. */
export async function openOn(page, locator = page.locator(sel.textarea).first(), {scale = 1.6, ms = 2700, top = false} = {}) {
  const box = await locator.boundingBox();
  return moveIn(page, {x: box.x, y: box.y + (top ? 0 : box.height)}, {scale, ms, ease: 'cubic-bezier(.3,0,.8,.9)'});
}

/**
 * Draw a soft ring around something small the shot is about (a chip, a button) for `ms`, so a
 * viewer's eye finds it at 1440x900. Purely an overlay: it takes no pointer events and is removed.
 */
export async function spotlight(page, locator, {ms = 2200, pad = 6} = {}) {
  const loc = typeof locator === 'string' ? page.locator(locator).first() : locator;
  const box = await loc.boundingBox().catch(() => null);
  if (!box) return false;
  await page.evaluate(({x, y, w, h, ms, pad}) => {
    const r = document.createElement('div');
    r.className = '__demo_spot';
    Object.assign(r.style, {position: 'fixed', left: `${x - pad}px`, top: `${y - pad}px`, width: `${w + pad * 2}px`,
      height: `${h + pad * 2}px`, border: '3px solid #ffcc33', borderRadius: '8px', pointerEvents: 'none',
      boxShadow: '0 0 0 4px rgba(255,204,51,.25), 0 0 18px rgba(255,204,51,.55)', zIndex: 2147483646,
      opacity: '0', transition: 'opacity .25s ease'});
    document.documentElement.appendChild(r);   // not in the body: moveIn scales that, and the ring with it
    requestAnimationFrame(() => { r.style.opacity = '1'; });
    setTimeout(() => { r.style.opacity = '0'; setTimeout(() => r.remove(), 300); }, ms);
  }, {x: box.x, y: box.y, w: box.width, h: box.height, ms, pad});
  return true;
}

/** The ring of `spotlight` around the lines of the last terminal's screen from the one matching `first` to the one matching `last`. */
export async function spotlightRows(page, first, last, {ms = 2200, pad = 4} = {}) {
  const rows = (await ptyScreen(page)).text.split('\n');
  const [a, b] = [rows.findIndex((r) => first.test(r)), rows.findIndex((r) => last.test(r))];
  if (a < 0 || b < a) throw new Error(`the terminal does not show ${first} … ${last}:\n${rows.join('\n')}`);
  const s = await page.locator(sel.anyPty).last().locator('.xterm-screen').boundingBox();
  const h = s.height / rows.length, w = Math.max(...rows.slice(a, b + 1).map((r) => r.length));
  const cols = await page.evaluate((q) => [...document.querySelectorAll(q)].at(-1).__beagleXterm.cols, sel.anyPty);
  const box = {x: s.x, y: s.y + a * h, width: (w / cols) * s.width, height: (b - a + 1) * h};
  return spotlight(page, {boundingBox: async () => box}, {ms, pad});
}

/** Open the status bar's ⋯ menu (if it is not open) and resolve to it. */
export async function openMoreMenu(page, {show = 0} = {}) {
  const menu = page.getByTestId('status-more-menu');
  if (!(await menu.isVisible().catch(() => false))) await clickOn(page, page.getByTestId('status-more'));
  await menu.waitFor({timeout: 5_000});
  if (show) await page.waitForTimeout(show);
  return menu;
}

/**
 * Pick an item of the status bar's ⋯ menu by its testid suffix (`dock`, `background`, `ports`…).
 * Fleet and Projects live in this menu too, under their own ids: `moreMenuItem(page, 'status-fleet')`.
 * Settings and Exit are not here: they are in the rail's ≡ app menu (`appMenu`).
 */
export async function statusMenu(page, item, opts = {}) {
  await moreMenuItem(page, `status-menu-${item}`, opts);
}

/**
 * Let the viewer show pictures. The app serves them on a random loopback port of its own (MediaServer), which the stack's
 * container does not publish; the page's port reaches the same file server, so the picture still comes from its host.
 */
export async function reachMedia(page, pageUrl) {
  await page.route(/^http:\/\/127\.0\.0\.1:\d+\/m\/[0-9a-f]+\/session-file\?/, async (route) => {
    const url = new URL(route.request().url());
    const response = await route.fetch({url: new URL(`/session-file${url.search}`, pageUrl).href, headers: {origin: new URL(pageUrl).origin}});
    if (!response.ok()) throw new Error(`the picture was answered with ${response.status()}`);
    await route.fulfill({response});
  });
}

/** Mark `text` inside `line` with the pointer, as a person does: press before it, drag over it, let go. */
export async function selectText(page, line, text) {
  const box = await line.evaluate((el, text) => {
    const walk = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
    for (let node = walk.nextNode(); node; node = walk.nextNode()) {
      const at = node.data.indexOf(text);
      if (at < 0) continue;
      const range = document.createRange();
      range.setStart(node, at);
      range.setEnd(node, at + text.length);
      const r = range.getBoundingClientRect();
      return {left: r.left, right: r.right, y: r.top + r.height / 2};
    }
    return null;
  }, text);
  if (!box) throw new Error(`no "${text}" in the line`);
  await glide(page, box.left + 1, box.y);
  await page.mouse.down();
  await glide(page, box.right - 1, box.y, {steps: 14});
  await page.mouse.up();
}

/** Pick an item of the status bar's ⋯ menu by its full testid. */
export async function moreMenuItem(page, testId, opts = {}) {
  const menu = await openMoreMenu(page, opts);
  await clickOn(page, menu.getByTestId(testId));
}

/** Show the dock if it is hidden (the ⋯ menu's "Show the dock"; Ctrl+Shift+F is the key). */
export async function showDock(page) {
  if (await page.locator('aside.dock-sidebar.hidden').count()) await statusMenu(page, 'dock');
}

/**
 * Open the ≡ app menu at the top left of the rail (Settings, shortcuts, help, this desktop, the
 * build, Report a problem, Reload / Exit / Close all) and resolve to its list. With `item`, pick
 * that entry by its testid suffix (`settings` -> `app-menu-settings`).
 */
export async function appMenu(page, item, {show = 0} = {}) {
  const list = page.getByTestId('app-menu-list');
  if (!(await list.isVisible().catch(() => false))) await clickOn(page, page.getByTestId('app-menu').first());
  await list.waitFor({timeout: 5_000});
  if (show) await page.waitForTimeout(show);
  if (item) await clickOn(page, list.getByTestId(`app-menu-${item}`));
  return list;
}

/** Show the keys being pressed as a caption over the window (a key press is otherwise invisible). */
export async function keycap(page, text, {ms = 1800} = {}) {
  await page.evaluate(({text, ms}) => {
    const k = document.createElement('div');
    k.textContent = text;
    Object.assign(k.style, {position: 'fixed', left: '50%', bottom: '120px', transform: 'translateX(-50%)',
      padding: '10px 22px', borderRadius: '10px', background: 'rgba(20,24,32,.92)', color: '#fff',
      font: '600 26px system-ui, sans-serif', border: '1px solid rgba(255,255,255,.35)',
      boxShadow: '0 6px 24px rgba(0,0,0,.5)', zIndex: 2147483646, pointerEvents: 'none'});
    document.documentElement.appendChild(k);   // as the ring: moveIn scales the body, and would push it out of the picture
    setTimeout(() => k.remove(), ms);
  }, {text, ms});
}

/**
 * Open a tile on the active desktop running `command args`, started in `cwd` — `/tile`, but with a
 * directory (`/tile` opens in the home directory, so the tile would be named by the home folder
 * rather than its project). Goes through the window's own store (desktopStore.createPtyProcess),
 * so it is exactly the tile /tile makes. `extra`: `{beside, split}` to open it as a pane.
 */
export function openTile(page, command, args, cwd, extra = {}) {
  return page.evaluate(async ([command, args, cwd, extra]) => {
    const {desktopStore} = await import('/src/lib/stores/desktop.svelte.ts');
    return desktopStore.createPtyProcess(desktopStore.activeDesktopId, command, args, undefined, {cwd, ...extra});
  }, [command, args, cwd, extra]);
}
