// Beat 2 — sixel and iTerm2 images inline, and still there after a reload.
// show-images stays open (until q), so the reload restores a LIVE terminal: the daemon repaints
// its screen, images included.
import {installCursor, openApp, runCommand, reload, waitForPty} from '../../lib/beagle.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL);
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await d.mark('ready');
  await d.sleep(500);
  await runCommand(page, 'show-images', {wait: 'started'});
  await waitForPty(page);
  await d.sleep(3500);
  await d.mark('images');
  await reload(page, {ready: false});
  await waitForPty(page);
  await d.sleep(3500);
  await d.mark('restored');
};
