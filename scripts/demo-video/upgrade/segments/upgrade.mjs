// Live daemon upgrade (Linux): a shell, htop and a counter run in three panes of one desktop; the
// shell runs `upgrade-session-server`, the daemon hands every terminal to its successor and exits,
// and none of the three notices. Panes come from the built-in tmux (`tmux split-window`), which
// opens each as a tile in the window.
import {installCursor, openApp, runCommand, waitForPty, focusPty, typeSlow, sel} from '../../lib/beagle.mjs';

/** Every terminal's text on the active desktop, joined. */
const allText = (page) => page.evaluate((s) => [...document.querySelectorAll(s)].map((e) => {
  const t = e.__beagleXterm;
  if (!t) return e.textContent;
  const b = t.buffer.active; const out = [];
  for (let i = 0; i < b.length; i++) out.push(b.getLine(i)?.translateToString(true) ?? '');
  return out.join('\n');
}).join('\n'), 'body .xterm');

const waitAll = async (page, re, timeout = 30_000) => {
  const end = Date.now() + timeout;
  for (;;) {
    const t = await allText(page);
    const m = t.match(re);
    if (m) return m;
    if (Date.now() > end) throw new Error(`never saw ${re}`);
    await page.waitForTimeout(200);
  }
};
const lastTick = async (page) => Math.max(0, ...[...(await allText(page)).matchAll(/tick\s+(\d+)/g)].map((m) => +m[1]));

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, '/x bash', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await focusPty(page);
  await waitAll(page, /demo@devbox/);
  await typeSlow(page, 'tmux split-window -h htop\n', {delay: 0});
  await page.waitForFunction((s) => document.querySelectorAll(s).length >= 2, 'body .xterm', {timeout: 30_000});
  await focusPty(page).catch(() => {});
  await d.sleep(800);
  await typeSlow(page, 'tmux split-window -v count\n', {delay: 0});
  await waitAll(page, /counter running as pid (\d+)/);
  await d.sleep(500);
  d.mark('ready');
  await d.sleep(3500);

  // The shell says who it is, then upgrades the server it runs under.
  const shell = page.locator('body .xterm').first();
  await shell.click({position: {x: 30, y: 12}});
  await typeSlow(page, 'echo "this shell is pid $$"\n');
  const [, pidBefore] = await waitAll(page, /this shell is pid (\d+)/);
  const [, countPid] = await waitAll(page, /counter running as pid (\d+)/);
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
  console.log(`  upgrade: counter at ${await lastTick(page)} ticks after`);
  await d.sleep(5000);
};
