// Beat 1 — a terminal that renders objects, runs full-screen programs inline, and holds desktops.
import {installCursor, openApp, runCommand, waitForPty, newDesktop} from '../../lib/beagle.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await d.mark('ready');
  await d.sleep(600);
  await runCommand(page, 'Get-ChildItem');
  await d.sleep(2200);
  await d.mark('gci');
  await runCommand(page, 'Get-Process | Sort-Object CPU -Descending | Select-Object -First 5');
  await d.sleep(2600);
  await d.mark('gps');
  await runCommand(page, 'htop', {wait: 'started'});
  await waitForPty(page);
  await d.sleep(4200);
  await d.mark('htop');
  await page.keyboard.press('q');
  await d.sleep(1200);
  await newDesktop(page);
  await d.sleep(1500);
  await d.mark('desktop2');
};
