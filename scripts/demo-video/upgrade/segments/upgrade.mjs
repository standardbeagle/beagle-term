// Live daemon upgrade (Linux): a shell, htop and a counter run in three panes of one desktop; the
// shell runs `upgrade-session-server`, the daemon hands every terminal to its successor and exits,
// and none of the three notices. Panes come from the built-in tmux (`tmux split-window`), which
// opens each as a tile in the window.
import {installCursor, openApp, runCommand, waitForPty, focusPty, typeSlow, allPtyText, waitAnyPty} from '../../lib/beagle.mjs';

const waitAll = waitAnyPty;
const allText = allPtyText;
const lastTick = async (page) => Math.max(0, ...[...(await allText(page)).matchAll(/tick\s+(\d+)/g)].map((m) => +m[1]));

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, '/x bash', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await focusPty(page);
  await waitAll(page, /demo@devbox/);
  await typeSlow(page, 'H=$(tmux split-window -h -P -F "#{pane_id}" htop)\n', {delay: 0});
  await page.waitForFunction((s) => document.querySelectorAll(s).length >= 2, 'body .xterm', {timeout: 30_000});
  await focusPty(page).catch(() => {});
  await d.sleep(800);
  await typeSlow(page, 'C=$(tmux split-window -v -P -F "#{pane_id}" count)\n', {delay: 0});
  await waitAll(page, /counter pid (\d+)/);
  // Big enough that every pane draws live. The window sizes panes by activity and shrinks a pane it
  // reads as idle to a one-line strip — htop and the counter included — so pin the splits with
  // resize-pane (a program-sized split keeps its sizes). Target each pane by id: after split-window
  // the current pane is the newest one, not this shell. 48%, not 50%: a resize to the size the
  // tree already has changes nothing and so pins nothing.
  await typeSlow(page, 'tmux select-layout tiled; tmux resize-pane -t $H -x 48%; tmux resize-pane -t $C -y 34%; clear\n', {delay: 0});
  // htop's pane went from strip to half width, and it stays garbled after (its terminal and its
  // PTY disagree on the width; Ctrl-L alone did not cure it). Zooming the pane and back makes the
  // window size it again, then Ctrl-L repaints at the size it ends at.
  await d.sleep(1500);
  await typeSlow(page, 'tmux resize-pane -Z -t $H; sleep 1; tmux resize-pane -Z -t $H; sleep 1; tmux send-keys -t $H C-l; clear\n', {delay: 0});
  await d.sleep(2500);
  await d.sleep(500);
  d.mark('ready');
  await d.sleep(3500);

  // The shell says who it is, then upgrades the server it runs under.
  const shell = page.locator('body .xterm').first();
  await shell.click({position: {x: 30, y: 12}});
  await typeSlow(page, 'echo "this shell is pid $$"\n');
  const [, pidBefore] = await waitAll(page, /this shell is pid (\d+)/);
  const [, countPid] = await waitAll(page, /counter pid (\d+)/);
  await d.sleep(1200);
  const ticksBefore = await lastTick(page);
  d.mark('upgrade');
  await typeSlow(page, 'upgrade-session-server\n');
  const m = await waitAll(page, /BEAGLE_UPGRADE(?:=OK pid=(\d+) moved=(\d+)|_FAILED=.*|_NONE=.*)/, 120_000);
  d.mark('upgraded');
  console.log(`  upgrade: ${m[0]} (shell ${pidBefore}, counter ${countPid}, ${ticksBefore} ticks before)`);
  if (!m[1]) throw new Error(`upgrade did not succeed: ${m[0]}`);
  await d.sleep(3500);
  await typeSlow(page, 'echo "still pid $$"; ps -o pid,ppid,comm -p $$\n');
  await waitAll(page, new RegExp(`still pid ${pidBefore}`));
  d.mark('same-pid');
  const ticksAfter = await lastTick(page);
  console.log(`  upgrade: counter at ${ticksAfter} ticks after`);
  if (ticksAfter <= ticksBefore) throw new Error(`counter did not advance across the upgrade (${ticksBefore} -> ${ticksAfter})`);
  await d.sleep(5000);
  // A live upgrade is not a crash: no pane marker, no ended bar, no "daemon restarted" anywhere
  // (#111/#112). A take that shows one is a product bug on camera, never a deliverable.
  const crash = await page.evaluate(() => {
    const found = [];
    for (const s of ['[data-testid="pane-interruption"]', '[data-testid="ended-process-bar"]', '[data-testid="restart-interruption"]'])
      if (document.querySelector(s)) found.push(s);
    const m = document.body.innerText.match(/daemon restarted|lost its session|Session daemon restarted/i);
    if (m) found.push(`text "${m[0]}"`);
    return found;
  });
  if (crash.length) throw new Error(`upgrade showed crash markers: ${crash.join(', ')}`);
  console.log('  upgrade: no restart markers or toast');
};
