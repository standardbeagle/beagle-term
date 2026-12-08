// Local and SSH side by side: a second desktop on an SSH host (its session server deployed on
// first connect), PowerShell objects from the remote machine, and a folder dropped on a REMOTE
// listing — streamed to the host over the session's own SSH connection.
import {guardSay, installCursor, openApp, clickOn, waitReady, sel, lastBlock, runCommand, frame, dropPaths} from '../../lib/ps.mjs';
import {stackSh} from '../../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  guardSay(d);
  const home = (await stackSh('printf %s "$HOME"')).trim();
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL);
  // The SSH config's hosts become profiles in the "+ New" picker.
  await page.evaluate(async () => {
    const m = await import('/src/lib/stores/session.svelte.ts');
    await m.sessionStore.importSshConfig();
  });
  await d.mark('ready');
  await d.sleep(400);

  let vo = d.say('n3', {wait: false});
  const before = await page.locator(sel.tabs).count();
  await clickOn(page, sel.newDesktop);
  const picker = page.locator('.picker-popover');
  await picker.waitFor({state: 'visible', timeout: 10_000});
  await d.sleep(900);
  await clickOn(page, picker.locator('.picker-item', {hasText: 'build-server'}).first());
  await d.mark('connecting');
  await page.waitForFunction(([s, n]) => document.querySelectorAll(s).length > n, [sel.tabs, before], {timeout: 15_000});
  await waitReady(page, 240_000);
  await page.locator('.desktop-content:not(.hidden) .connection-badge, .connection-badge').first()
    .waitFor({state: 'visible', timeout: 60_000}).catch(() => {});
  await d.mark('connected');
  await d.sleep(1200);

  await runCommand(page, 'Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 5 Name, Id, WorkingSet64');
  await frame(lastBlock(page));
  await d.mark('remote-objects');
  await d.sleep(1600);

  await vo;
  vo = d.say('n4', {wait: false});
  await runCommand(page, 'Get-ChildItem');
  const listing = lastBlock(page).locator('[data-testid="file-listing"]').first();
  await frame(listing);
  await dropPaths(page, listing, [{name: 'site-assets', path: `${home}/Desktop/site-assets`, dir: true}]);
  await d.mark('remote-drop');
  await d.sleep(3000);
  await runCommand(page, 'Get-ChildItem site-assets -Recurse -File | Select-Object Name, Length');
  await d.mark('remote-landed');
  await d.sleep(1200);

  // Back to the local desktop: both live, side by side in the rail.
  await clickOn(page, page.locator(sel.tabs).first());
  await d.sleep(1600);
  await clickOn(page, page.locator(sel.tabs).nth(before));
  await d.mark('switch');
  await vo;
  await d.sleep(800);
};
