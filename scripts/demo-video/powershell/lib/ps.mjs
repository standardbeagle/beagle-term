// Helpers shared by the PowerShell / Windows demo videos (scripts/demo-video/powershell/*).
// Builds on the harness's lib/beagle.mjs; everything here is specific to these videos:
// the last result block, keyboard-chord badges, a drag ghost for the drop beat, and the
// Vite-dev-server preference hooks the E2E specs use to set Strata styles.
import {ACTIVE, sel, clickOn, glide, runCommand, openApp, installCursor, waitReady} from '../../lib/beagle.mjs';

export {ACTIVE, sel, clickOn, glide, runCommand, openApp, installCursor, waitReady};

/**
 * Open Settings the way a user does now: the ≡ app menu at the top left of the rail, then Settings…
 * (the status bar's ⚙ button is gone). Resolves once the dialog is up.
 */
export async function openSettings(page) {
  const list = page.getByTestId('app-menu-list');
  if (!(await list.isVisible().catch(() => false))) await clickOn(page, page.getByTestId('app-menu').first());
  await list.waitFor({timeout: 5_000});
  await clickOn(page, list.getByTestId('app-menu-settings'));
  await page.getByRole('dialog', {name: /Settings/i}).waitFor({timeout: 10_000});
}

/**
 * Put the active desktop's console back on its home machine (this computer) when another machine is
 * its target: the target button, then the home row of its dialog. A no-op when it already is.
 */
export async function targetHome(page, {pause = 0} = {}) {
  const target = page.locator(`${ACTIVE}[data-testid="console-target"]`);
  if (!(await target.isVisible().catch(() => false))) return;
  if (!(await target.evaluate((e) => e.classList.contains('other')).catch(() => false))) return;
  const dialog = page.getByTestId('console-target-dialog');
  if (!(await dialog.isVisible().catch(() => false))) await clickOn(page, target);
  await dialog.waitFor({state: 'visible', timeout: 10_000});
  if (pause) await page.waitForTimeout(pause);
  await clickOn(page, dialog.getByTestId('console-machine-row').filter({hasText: 'home'}).first().getByRole('gridcell').first());
  await page.locator(`${ACTIVE}[data-testid="console-target"]:not(.other)`).waitFor({timeout: 15_000});
  await waitReady(page, 30_000);
}

/** The newest execution block on the active desktop. */
export const lastBlock = (page) => page.locator(sel.block).last();

/** Mark every narration promise handled, so a beat that throws reports its own error. */
export function guardSay(d) {
  if (d.__sayGuarded) return;
  const say = d.say.bind(d);
  d.say = (...a) => { const p = say(...a); p?.catch?.(() => {}); return p; };
  d.__sayGuarded = true;
}

/**
 * Start a video's first segment: open the app with a fresh local session, `cd` into the seeded
 * project off camera (keep cuts at mark 'ready'), and clear the screen of that line.
 */
export async function start(d, {autoSession = true, cwd = '~/beagle-demo', setup = []} = {}) {
  const {page} = d;
  // A line said with {wait: false} is awaited later; if the beat throws first, the engine closes
  // the browser, that pending say rejects unhandled and node dies printing IT — the beat's own
  // error is never shown. Mark every say promise handled (awaiting it still sees the rejection).
  guardSay(d);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + (autoSession ? '?auto-session' : ''));
  for (const c of [`cd ${cwd}`, ...setup]) await runCommand(page, c, {delay: 0, jitter: 0});
  await clearScreen(page);
}

/** `Clear-Host` without showing it: the blocks of setup commands go away before 'ready'. */
// Clear-Host removes the blocks rather than adding one, so runCommand's "a new block appeared"
// wait does not apply: send it, then wait for the desktop to be empty and ready again.
export async function clearScreen(page) {
  await runCommand(page, 'Clear-Host', {delay: 0, jitter: 0, wait: false});
  await page.waitForFunction((s) => document.querySelectorAll(s).length === 0, sel.block, {timeout: 15_000}).catch(() => {});
  await waitReady(page, 30_000);
}

// --- a key-chord badge ---------------------------------------------------------------------
// A viewer cannot see a keyboard. Show the chord being pressed as a badge, bottom-centre above
// the captions, for as long as the beat needs.
export async function showKeys(page, label, ms = 1600) {
  await page.evaluate(([text, dur]) => {
    let b = document.getElementById('__demo_keys');
    if (!b) {
      b = document.createElement('div');
      b.id = '__demo_keys';
      b.style.cssText = 'position:fixed;left:50%;bottom:150px;transform:translateX(-50%);z-index:2147483646;'
        + 'padding:10px 18px;border-radius:10px;background:rgba(15,17,23,.92);color:#e6e9ef;'
        + 'font:600 22px/1.2 system-ui,sans-serif;border:1px solid rgba(255,255,255,.25);'
        + 'box-shadow:0 6px 24px rgba(0,0,0,.5);pointer-events:none;transition:opacity .2s';
      document.body.appendChild(b);
    }
    b.textContent = text;
    b.style.opacity = '1';
    clearTimeout(window.__demoKeysT);
    window.__demoKeysT = setTimeout(() => { b.style.opacity = '0'; }, dur);
  }, [label, ms]);
}

/** Press a chord with its badge on screen. */
export async function chord(page, keys, label = keys.replace(/\+/g, ' + ')) {
  await showKeys(page, label);
  await page.waitForTimeout(250);
  await page.keyboard.press(keys);
}

/** Type into the command bar without running (for hints, help, Ctrl+Shift+F). */
export async function typeLine(page, text, {delay = 60} = {}) {
  await page.locator(sel.textarea).click();
  for (const ch of text) {
    await page.keyboard.type(ch);
    await page.waitForTimeout(delay + Math.round((Math.random() - 0.5) * 40));
  }
}

/** Clear the command bar. */
export async function clearLine(page) {
  await page.locator(sel.textarea).fill('');
}

/** Hover an element with the visible pointer (and leave it there). */
export async function hoverOn(page, locator) {
  const loc = typeof locator === 'string' ? page.locator(locator) : locator;
  await loc.waitFor({state: 'visible', timeout: 15_000});
  const box = await loc.boundingBox();
  await glide(page, box.x + box.width / 2, box.y + box.height / 2);
}

/** Scroll an element into view so the shot frames it. */
export async function frame(locator) {
  await locator.scrollIntoViewIfNeeded().catch(() => {});
}

// --- preferences (Vite dev server only) ----------------------------------------------------
// The same hook ps-assist.spec.ts uses: the dev server serves the store modules by path.
export async function setObjectPrefs(page, {stylesheet, defaultView} = {}) {
  await page.evaluate(async ([css, view]) => {
    const m = await import('/src/lib/stores/object-preferences.svelte.ts');
    if (css !== undefined) m.objectStylesheet.set(css);
    if (view !== undefined) m.defaultObjectView.set(view);
  }, [stylesheet, defaultView]);
}

// --- the drop beat -------------------------------------------------------------------------
// A real OS drag cannot be synthesized in a browser. WebView2 hands the page a File whose `path`
// is the real OS path; that File is what the app's drop handlers read (utils/drop-upload.ts), so
// the beat builds exactly that File, draws a drag ghost along the pointer's path, and dispatches
// dragenter/dragover/drop on the target. Everything after the drop is the app's own code path:
// transfer:uploadTree, the transport's copy, the progress widget, the listing refresh.
export async function dropPaths(page, target, items, {from = {x: 1300, y: 820}} = {}) {
  const loc = typeof target === 'string' ? page.locator(target) : target;
  await loc.waitFor({state: 'visible', timeout: 15_000});
  const box = await loc.boundingBox();
  const to = {x: box.x + box.width / 2, y: box.y + Math.min(box.height / 2, 160)};
  const label = items.map((i) => i.name + (i.dir ? '/' : '')).join(', ');
  await page.evaluate(([lbl, at]) => {
    const g = document.createElement('div');
    g.id = '__demo_ghost';
    g.textContent = (lbl.includes('/') ? '\u{1F4C1} ' : '\u{1F4C4} ') + lbl;
    g.style.cssText = 'position:fixed;z-index:2147483645;pointer-events:none;padding:8px 14px;border-radius:8px;'
      + 'background:rgba(79,140,255,.9);color:#fff;font:600 16px system-ui,sans-serif;'
      + 'box-shadow:0 6px 20px rgba(0,0,0,.45);transform:translate(14px,14px)';
    g.style.left = at.x + 'px'; g.style.top = at.y + 'px';
    document.body.appendChild(g);
    addEventListener('mousemove', (e) => { g.style.left = e.clientX + 'px'; g.style.top = e.clientY + 'px'; }, true);
  }, [label, from]);
  await glide(page, from.x, from.y, {steps: 1});
  const fire = (type) => loc.evaluate((el, [t, its]) => {
    const files = its.map((i) => {
      const f = new File([i.dir ? '' : 'x'], i.name);
      Object.defineProperty(f, 'path', {value: i.path});
      return f;
    });
    const dt = {
      types: ['Files'], files, dropEffect: 'copy', effectAllowed: 'all',
      items: its.map((i) => ({kind: 'file', webkitGetAsEntry: () => ({isDirectory: !!i.dir, isFile: !i.dir})})),
      getData: () => '', setData: () => {},
    };
    const e = new Event(t, {bubbles: true, cancelable: true});
    Object.defineProperty(e, 'dataTransfer', {value: dt});
    const r = el.getBoundingClientRect();
    Object.defineProperty(e, 'clientX', {value: r.x + r.width / 2});
    Object.defineProperty(e, 'clientY', {value: r.y + 40});
    el.dispatchEvent(e);
  }, [type, items]);
  // Glide in; enter the zone two thirds of the way, hover, drop.
  const mid = {x: from.x + (to.x - from.x) * 0.66, y: from.y + (to.y - from.y) * 0.66};
  await glide(page, mid.x, mid.y, {steps: 24});
  await fire('dragenter');
  await fire('dragover');
  await glide(page, to.x, to.y, {steps: 14});
  await fire('dragover');
  await page.waitForTimeout(900);
  await fire('drop');
  await page.evaluate(() => document.getElementById('__demo_ghost')?.remove());
}
