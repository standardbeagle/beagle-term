// Three full-screen layers in one terminal — an agent-style UI, a shell it opened, vim in that
// shell — reloaded at every depth, then unwound. The outer UI draws ONCE (lib/agent-console.py),
// so every time it reappears it is the daemon's saved screen, not the program redrawing.
import {installCursor, openApp, runCommand, waitForPty, reload, focusPty, typeSlow, waitScreen} from '../../lib/beagle.mjs';

const reloadAndCheck = async (d, re, mark) => {
  await reload(d.page, {ready: false});
  await waitForPty(d.page);
  await waitScreen(d.page, re);
  d.mark(mark);
  await d.sleep(2600);
  await focusPty(d.page);
};

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  d.mark('ready');
  await d.sleep(400);
  await runCommand(page, 'release-assistant', {wait: 'started'});
  await waitForPty(page);
  await waitScreen(page, /Release assistant/);
  d.mark('outer');
  await d.sleep(3000);

  // Layer 2: a shell on its own screen, opened from inside the assistant.
  await page.keyboard.press('s');
  await waitScreen(page, /shell opened by Release assistant/);
  await d.sleep(900);
  await typeSlow(page, 'git log --oneline\n');
  await waitScreen(page, /Add routes/);
  d.mark('shell');
  await d.sleep(2200);

  // Layer 3: vim inside that shell.
  await typeSlow(page, 'vim src/server.ts\n');
  await waitScreen(page, /export function start/);
  d.mark('vim');
  await d.sleep(2200);

  // Reload at the deepest layer: vim comes back as it was.
  await reloadAndCheck(d, /export function start/, 'vim-reloaded');

  // Unwind: quit vim — the shell's screen returns, with its git log.
  await typeSlow(page, ':q\n');
  await waitScreen(page, /Add routes/);
  d.mark('back-shell');
  await d.sleep(2200);
  await reloadAndCheck(d, /Add routes/, 'shell-reloaded');

  // Leave the shell — the assistant's screen returns, though it never draws again.
  await typeSlow(page, 'exit\n');
  await waitScreen(page, /Release assistant/);
  d.mark('back-outer');
  await d.sleep(2600);
  await reloadAndCheck(d, /Release assistant/, 'outer-reloaded');
  await page.keyboard.press('q');
  await d.sleep(1500);
  d.mark('done');
};
