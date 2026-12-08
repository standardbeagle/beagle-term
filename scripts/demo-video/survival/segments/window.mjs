// Kill the window mid-build, reopen it: the build never stopped and its screen comes back.
// "The window" is the backend process (the GUI); killWindow() SIGKILLs it and starts a new one,
// exactly what a force-quit and relaunch does. The daemon and its terminals are untouched.
import {installCursor, openApp, runCommand, waitForPty, newDesktop, selectDesktop} from '../../lib/beagle.mjs';
import {lastStep, waitStepAbove} from '../../lib/build-steps.mjs';
import {killWindow} from '../../lib/stack.mjs';
import {slate} from '../../lib/slate.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  // A second desktop with htop, so "everything" is more than one terminal.
  await newDesktop(page);
  await runCommand(page, 'htop', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await selectDesktop(page, 0);
  d.mark('ready');
  await d.sleep(400);
  await runCommand(page, './build.sh', {wait: 'started'});
  await waitForPty(page);
  await waitStepAbove(page, 20, 20_000);
  d.mark('running');
  await d.sleep(2500);
  const before = await lastStep(page);
  d.mark('kill');
  await killWindow();
  await d.sleep(2200);            // the page loses its connection: that is what a dead window looks like
  d.mark('dead');
  await slate(page, 'The window is gone', `build.sh was at step ${before}. Nothing is showing it now.`);
  d.mark('closed');
  await d.sleep(4500);
  await openApp(page, d.env.UPSTREAM_URL, {ready: false});
  await waitForPty(page);
  await waitStepAbove(page, before + 10);
  d.mark('reopened');
  console.log(`  window: step ${before} before the kill, ${await lastStep(page)} after reopening`);
  await d.sleep(4000);
  await selectDesktop(page, 1).catch(() => {});
  d.mark('htop');
  await d.sleep(3000);
  await selectDesktop(page, 0).catch(() => {});
  await d.sleep(800);
};
