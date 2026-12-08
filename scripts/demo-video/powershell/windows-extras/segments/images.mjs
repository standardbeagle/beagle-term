// Inline images: sixel and iTerm2 images draw in the terminal block, and come back after a
// reload — the session server holds the screen, images included.
import {guardSay, installCursor, openApp, clickOn, runCommand, waitReady, sel} from '../../lib/ps.mjs';
import {reload, waitForPty} from '../../../lib/beagle.mjs';

export default async (d) => {
  const {page} = d;
  guardSay(d);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL);
  await clickOn(page, page.locator(sel.tabs).first());
  await waitReady(page);
  await d.mark('ready');
  await d.sleep(400);

  let vo = d.say('n5', {wait: false});
  await runCommand(page, 'show-images', {wait: 'started'});
  await waitForPty(page);
  await d.sleep(3600);
  await d.mark('images');
  await vo;
  vo = d.say('n6', {wait: false});
  await reload(page, {ready: false});
  await waitForPty(page);
  await d.sleep(3600);
  await d.mark('restored');
  await vo;
  await d.sleep(800);
};
