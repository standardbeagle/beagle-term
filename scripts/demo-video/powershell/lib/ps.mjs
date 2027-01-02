// Helpers shared by the PowerShell / Windows demo videos (scripts/demo-video/powershell/*).
// Builds on the harness's lib/beagle.mjs; everything here is specific to these videos:
// the last result block, Settings, the home machine, and a cleared screen.
import {ACTIVE, sel, clickOn, runCommand, openApp, installCursor, waitReady} from '../../lib/beagle.mjs';

export {ACTIVE, sel, clickOn, runCommand, openApp, installCursor, waitReady};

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

/** Scroll an element into view so the shot frames it. */
export async function frame(locator) {
  await locator.scrollIntoViewIfNeeded().catch(() => {});
}
