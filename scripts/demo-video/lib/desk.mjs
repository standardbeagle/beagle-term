// A second, off-camera page on the desktop UI, for setting the scene of a take that records
// something else (the phone, a slate). It shares the take's browser context, so it is the same
// "window"; the engine records only the segment's own page.
import {installCursor, openApp, runCommand, frontConsole} from './beagle.mjs';

export async function openDesk(d, {autoSession = true} = {}) {
  const desk = await d.page.context().newPage();
  await desk.setViewportSize({width: 1440, height: 900});
  await installCursor(desk);
  await openApp(desk, d.env.UPSTREAM_URL + (autoSession ? '?auto-session' : ''));
  return desk;
}

/** Start a command in its own desktop tab (`/tile`), from the desk page's command bar. */
export async function tile(desk, command) {
  await runCommand(desk, `/tile ${command}`, {delay: 0, jitter: 0, wait: false});
  await desk.waitForTimeout(1500);
  await frontConsole(desk);   // the new tile is in front; the next /tile is typed in the console
}
