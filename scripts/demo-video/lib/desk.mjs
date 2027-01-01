// A second, off-camera page on the desktop UI, for setting the scene of a take that records
// something else (the phone, a slate). It shares the take's browser context, so it is the same
// "window"; the engine records only the segment's own page.
import {installCursor, openApp} from './beagle.mjs';

export async function openDesk(d, {autoSession = true} = {}) {
  const desk = await d.page.context().newPage();
  await desk.setViewportSize({width: 1440, height: 900});
  await installCursor(desk);
  await openApp(desk, d.env.UPSTREAM_URL + (autoSession ? '?auto-session' : ''));
  return desk;
}
