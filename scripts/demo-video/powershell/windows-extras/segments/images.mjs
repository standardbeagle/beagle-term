// Inline images: sixel and iTerm2 images draw in the terminal block, and come back after a
// reload — the session server holds the screen, images included.
import {guardSay, installCursor, openApp, clickOn, runCommand, waitReady, sel, targetHome} from '../../lib/ps.mjs';
import {reload, waitForPty} from '../../../lib/beagle.mjs';

export default async (d) => {
  const {page} = d;
  guardSay(d);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL);
  await clickOn(page, page.locator(sel.tabs).first());
  // show-images is on this computer: if the remote beat left build-server as the target, come home.
  await targetHome(page);
  await waitReady(page);
  await d.mark('ready');
  await d.sleep(400);

  const pty = () => page.locator(sel.activePty).last();
  let vo = d.say('n5', {wait: false});
  await runCommand(page, 'show-images', {wait: 'started'});
  await waitForPty(page);
  await d.sleep(1200);
  await pty().scrollIntoViewIfNeeded().catch(() => {});
  await d.sleep(2400);
  await d.mark('images');
  await vo;
  // The reload itself is a blank page while the dev server serves every module again (~20s on a
  // busy runner); demo.json cuts from just after 'reloading' to just before 'restored'.
  await d.mark('reloading');
  await reload(page, {ready: false});
  await waitForPty(page);
  await d.sleep(1500);
  await pty().scrollIntoViewIfNeeded().catch(() => {});
  await d.mark('restored');
  vo = d.say('n6', {wait: false});
  await d.sleep(3600);
  await vo;
  await d.sleep(800);
};
