// Kill the window mid-build, reopen it: the build never stopped and its screen comes back.
// "The window" is the backend process (the GUI); killWindow() SIGKILLs it and starts a new one,
// exactly what a force-quit and relaunch does. The daemon and its terminals are untouched.
import {installCursor, openApp, runCommand, waitForPty, newDesktop, selectDesktop, say} from '../../lib/beagle.mjs';
import {lastStep, waitStepAbove} from '../../lib/build-steps.mjs';
import {killWindow, collectDiag} from '../../lib/stack.mjs';
import {slate} from '../../lib/slate.mjs';

// A desktop switch slower than this is evidence, not pacing: the take collects logs and says so.
const SLOW_SWITCH_MS = 5000;

export default async (d) => {
  const {page} = d;
  const consoleLines = [];
  page.on('console', (m) => { consoleLines.push(`${new Date().toISOString()} ${m.type()} ${m.text()}`); if (consoleLines.length > 400) consoleLines.shift(); });
  // Switch desktops (both are mid-command, so no idle prompt to wait for), timing the switch.
  const switchTo = async (index, why) => {
    const ms = await selectDesktop(page, index, {ready: false, timeout: 120_000})
      .catch(async (e) => { await collectDiag(page, `switch-${index}-failed`, {note: `${why}: ${e.message}`, consoleLines}); throw e; });
    console.log(`  window: switch to desktop ${index + 1} (${why}) took ${ms} ms`);
    if (ms > SLOW_SWITCH_MS) await collectDiag(page, `switch-${index}-slow`, {note: `${why}: ${ms} ms from click to showing`, consoleLines});
    return ms;
  };
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  // A second desktop with htop, so "everything" is more than one terminal.
  await newDesktop(page);
  await runCommand(page, 'htop', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await switchTo(0, 'back to the build desktop before the take');
  d.mark('ready');
  const n1 = say(d, 'n1', {wait: false});
  await runCommand(page, './build.sh', {wait: 'started'});
  await waitForPty(page);
  await waitStepAbove(page, 20, 20_000);
  d.mark('running');
  await n1;
  const before = await lastStep(page);
  d.mark('kill');
  const n2 = say(d, 'n2', {wait: false});
  await killWindow();
  await d.sleep(2200);            // the page loses its connection: that is what a dead window looks like
  d.mark('dead');
  await n2;
  await slate(page, 'The window is gone', `build.sh was at step ${before}. Nothing is showing it now.`);
  d.mark('closed');
  await say(d, 'n3');
  await openApp(page, d.env.UPSTREAM_URL, {ready: false});
  await waitForPty(page);
  await waitStepAbove(page, before + 10);
  d.mark('reopened');
  console.log(`  window: step ${before} before the kill, ${await lastStep(page)} after reopening`);
  await say(d, 'n4');
  await switchTo(1, 'to htop after reopening');
  d.mark('htop');
  await say(d, 'n5');
  await d.sleep(800);
  d.mark('end');
  // Back to desktop 1 for the next segment. The earlier take lost 90 s here: the old helper waited
  // for an idle "Enter command" bar, which a desktop running a build never shows. Timed now.
  await switchTo(0, 'back to the build desktop after the take');
  await d.sleep(800);
};
