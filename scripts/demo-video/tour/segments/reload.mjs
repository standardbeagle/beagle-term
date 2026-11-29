// Beat 4 — reload in the middle of a running build: the process never noticed.
// ./build.sh is a program, so it runs in a PTY, and the reload repaints it from the daemon's screen.
import {installCursor, openApp, runCommand, reload, waitForPty, sel, newDesktop, selectDesktop} from '../../lib/beagle.mjs';

/** The highest "[ n/600]" the active desktop's terminal shows. */
const lastStep = (page) => page.evaluate((s) => {
  const text = [...document.querySelectorAll(s)].map((e) => e.textContent).join('\n');
  const all = [...text.matchAll(/\[\s*(\d+)\/600\]/g)].map((m) => Number(m[1]));
  return all.length ? Math.max(...all) : 0;
}, sel.anyPty);

const waitStepAbove = (page, n, timeout = 60_000) => page.waitForFunction(([s, k]) => {
  const text = [...document.querySelectorAll(s)].map((e) => e.textContent).join('\n');
  return [...text.matchAll(/\[\s*(\d+)\/600\]/g)].some((m) => Number(m[1]) > k);
}, [sel.anyPty, n], {timeout});

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL, {ready: false});   // the last desktop is still running
  await newDesktop(page);
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await d.mark('ready');
  await d.sleep(500);
  await runCommand(page, './build.sh', {wait: 'started'});
  await waitForPty(page);
  // The step check needs the terminal's text in the DOM; a canvas renderer has none, and then the
  // shot is held by time alone (the screenshots say whether it continued).
  await waitStepAbove(page, 8, 10_000).catch(() => {});
  await d.sleep(3000);
  const before = await lastStep(page);
  await d.mark('before-reload');
  await reload(page, {ready: false});
  await waitForPty(page);
  // The same run, further on: not a restart from step 1.
  if (before) await waitStepAbove(page, before + 10);
  else await d.sleep(2500);
  console.log(`  reload: step ${before} before, ${await lastStep(page)} after`);
  await d.sleep(3000);
  await d.mark('after-reload');
  await selectDesktop(page, 2);
  await d.sleep(2500);
  await d.mark('desktop3');
};
