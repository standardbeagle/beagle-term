// The same tests pass here and fail on the server; one command bar asks three machines for their Node version. The take stops if a
// result comes from another machine than the line says.
import {ACTIVE, clickOn, installCursor, keycap, moveIn, openApp, runCommand, say, sel, spotlight, waitReady} from '../../lib/beagle.mjs';
import {connectHost, seedShop, targetIs, useDemoKey} from '../../lib/remote.mjs';

const target = (page) => page.locator(`${ACTIVE}[data-testid="console-target"]`);
const lastSays = (page, re) => page.locator(sel.block).last().filter({hasText: re}).waitFor({timeout: 30_000});

export default async (d) => {
  const {page} = d;
  await useDemoKey();
  await seedShop();
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  // Both servers have their helper and a shell in this console before the film starts.
  for (const host of ['build-server', 'staging']) {
    await connectHost(page, host);
    await runCommand(page, 'cd ~/shop', {delay: 0, jitter: 0});
  }
  await page.keyboard.press('Control+Alt+1');
  await targetIs(page, 'devbox', 20_000);
  await runCommand(page, 'cd ~/shop', {delay: 0, jitter: 0});
  await runCommand(page, 'Clear-Host', {delay: 0, jitter: 0, wait: false});
  await d.sleep(800);
  await waitReady(page);

  const bar = await page.locator(sel.textarea).boundingBox();
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  const moveOut = await moveIn(page, {x: bar.x, y: bar.y + bar.height}, {scale: 1.9, ms: 2400});
  await runCommand(page, 'npm test', {focus: false});
  await d.sleep(600);
  await moveOut(900);   // the result comes at the top, away from the command bar
  await lastSays(page, /2 passed/);
  d.mark('passes');
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  await spotlight(page, target(page), {ms: 2600});
  await d.sleep(2600);
  const keys = keycap(page, 'Ctrl + Alt + H');
  await page.keyboard.press('Control+Alt+h');
  const dialog = page.getByTestId('console-target-dialog');
  await dialog.waitFor({timeout: 10_000});
  d.mark('dialog');
  await d.sleep(1200);
  await clickOn(page, dialog.getByTestId('console-machine-row').filter({hasText: 'build-server'}));
  await targetIs(page, 'build-server', 20_000);
  await keys;
  d.mark('there');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await runCommand(page, 'npm test');
  await lastSays(page, /findLast is not a function/);
  d.mark('fails');
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await runCommand(page, 'node --version');
  await lastSays(page, /v12\./);
  d.mark('old');
  await n4;
  const n5 = say(d, 'n5', {wait: false});
  await runCommand(page, '@devbox node --version');
  await lastSays(page, /v2\d\./);
  d.mark('new');
  await n5;
  await say(d, 'n6');
  const n7 = say(d, 'n7', {wait: false});
  await runCommand(page, '@staging node --version');
  await lastSays(page, /v12\./);
  d.mark('staging');
  await n7;

  const n8 = say(d, 'n8', {wait: false});
  const home = keycap(page, 'Ctrl + Alt + 1');
  await page.keyboard.press('Control+Alt+1');
  await targetIs(page, 'devbox', 20_000);
  await home;
  await runCommand(page, 'pwd');
  await lastSays(page, /\/home\/demo\/shop/);
  d.mark('home');
  await n8;
  await say(d, 'n9');
  d.mark('end');
};
