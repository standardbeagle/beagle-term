// Beat 3 — beaglectl drives the window: a git panel, an editor an "agent" writes into, a viewer,
// and a folder opened as a listing.
import {installCursor, openApp, runCommand, newDesktop, clickButton, waitText} from '../../lib/beagle.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL, {ready: false});   // the last desktop is still running
  await newDesktop(page);
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await d.mark('ready');
  await d.sleep(500);
  await runCommand(page, 'beaglectl panel open gitStatus');
  await d.sleep(2600);
  await runCommand(page, 'write-notes', {wait: 'started'});
  await waitText(page, '.cm-content', /Sessions survive a reload/, 30_000);
  await d.mark('editor');
  await d.sleep(2200);
  await clickButton(page, 'Close');
  await d.sleep(1200);
  await runCommand(page, 'beaglectl viewer open logo.png');
  await d.sleep(2600);
  await d.mark('viewer');
  await clickButton(page, 'Close');
  await d.sleep(900);
  await runCommand(page, 'beaglectl viewer open src');   // a folder opens as the listing ls draws
  await d.sleep(2600);
  await d.mark('folder');
  await clickButton(page, 'Close');
  await d.sleep(600);
  await d.mark('end');
};
