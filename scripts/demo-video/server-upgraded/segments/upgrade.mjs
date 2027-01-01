// The session server is replaced live under htop and a counting build, and neither is another process afterwards.
// upgradeDaemon() makes the running server hand its terminals to a new server process, as an update does.
// The take stops if the server is the same process, if htop is not, or if the window shows any sign of a restart.
import {installCursor, openApp, runCommand, waitForPty, newDesktop, selectDesktop, clickOn, spotlight, sel, allPtyText, say, openOn} from '../../lib/beagle.mjs';
import {waitStepAbove, lastStep} from '../../lib/build-steps.mjs';
import {stackSh, terminals, upgradeDaemon} from '../../lib/stack.mjs';
import {note} from '../../lib/slate.mjs';

const HTOP = 0, BUILD = 1;
const pidOf = async (name) => (await stackSh(`pgrep -x ${name}`)).trim();

/** The session server's process ID, by the name it gives itself on Linux. */
const serverPid = async () => (await stackSh('pgrep -o -x beagle-sessiond || true')).trim();

export default async (d, {labels}) => {
  const {page} = d;
  const show = (index) => selectDesktop(page, index, {ready: false, timeout: 60_000});
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'htop', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await newDesktop(page, {name: 'build'});
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await runCommand(page, 'npm run build', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await waitStepAbove(page, 20, 30_000);
  const htop = await pidOf('htop'), build = await pidOf('build.sh');
  await show(HTOP);

  d.mark('go');
  const moveOut = await openOn(page, page.locator('.desktop-content:not(.hidden) .execution-block').last(), {top: true, scale: 1.35, ms: 3000});
  await say(d, 'n1');
  await moveOut();
  const oldServer = await serverPid();
  if (!oldServer) throw new Error('the session server process was not found');
  const unBoth = await note(page, `${labels.htop} ${htop} · ${labels.server_old} ${oldServer}`);
  await say(d, 'n2');
  await show(BUILD);
  d.mark('before');
  const n3 = say(d, 'n3', {wait: false});
  await d.sleep(1500);
  const stepBefore = await lastStep(page);
  const line = await upgradeDaemon();
  const m = line.match(/BEAGLE_UPGRADE=OK pid=(\d+) moved=(\d+)/);
  if (!m) throw new Error(`the upgrade did not succeed: ${line}`);
  if (m[1] === oldServer) throw new Error('the session server is the same process');
  await n3;
  await unBoth();
  const unServer = await note(page, `${labels.server_old} ${oldServer} · ${labels.server_new} ${m[1]}`);
  d.mark('upgraded');
  await say(d, 'n4');
  await waitStepAbove(page, stepBefore + 5);
  await unServer();
  const n5 = say(d, 'n5', {wait: false});
  await d.sleep(1500);
  await show(HTOP);
  const now = {htop: await pidOf('htop'), build: await pidOf('build.sh')};
  if (now.htop !== htop || now.build !== build) throw new Error(`not the same processes: ${JSON.stringify({htop, build, now})}`);
  const unSame = await note(page, `${labels.htop} ${now.htop}`);
  d.mark('same');
  await n5;
  await unSame();
  const n6 = say(d, 'n6', {wait: false});
  await clickOn(page, page.locator(sel.anyPty).last(), {position: {x: 700, y: 400}});   // below the process list: the block's header covers the top
  const before = await allPtyText(page);
  await page.keyboard.press('F6');
  await d.sleep(900);
  for (let i = 0; i < 3; i++) { await page.keyboard.press('ArrowDown'); await d.sleep(450); }
  if (await allPtyText(page) === before) throw new Error('htop did not answer the keyboard');
  d.mark('alive');
  await n6;
  await page.keyboard.press('Escape');
  await say(d, 'n7');
  const marks = await page.evaluate(() => ['pane-interruption', 'ended-process-bar', 'restart-interruption'].filter((t) => document.querySelector(`[data-testid="${t}"]`)));
  if (marks.length) throw new Error(`the window shows a restart: ${marks}`);
  await show(BUILD);
  console.log(`  upgrade: ${line}; build step ${stepBefore} before, ${await lastStep(page)} after; ${(await terminals()).length} terminals`);
  await say(d, 'n8');
  d.mark('end');
};
