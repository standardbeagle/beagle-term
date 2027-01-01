// A build over Mosh while the network goes away for real and this computer comes back with another address. The take stops if the
// address is the same, if the kept command did not run after the build, or if the server saw a second sign-in.
import {ACTIVE, clickOn, installCursor, moveIn, openApp, say, sel, spotlight, typeSlow, waitScreen} from '../../lib/beagle.mjs';
import {cutNetwork, joinNetwork, myAddress, onHost, useDemoKey} from '../../lib/remote.mjs';
import {note} from '../../lib/slate.mjs';

const HOST = 'build-server';
const signIns = () => onHost(HOST, 'pgrep -c mosh-server');

export default async (d, {labels}) => {
  const {page} = d;
  await useDemoKey();
  // A build of forty-five seconds: it ends while the network is away.
  await onHost(HOST, "sed -i 's/^n=.*/n=225/' ~/shop/build.sh");
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await clickOn(page, page.locator(`${ACTIVE}[data-testid="console-target"]`));
  await page.getByTestId('console-target-dialog').getByRole('gridcell', {name: 'Connect to another machine…'}).click();
  await page.getByTestId('host-box').fill(`mosh://demo@${HOST}`);
  await page.locator('[data-testid="host-resolved"][data-uri^="mosh://"]').waitFor({timeout: 10_000});
  await page.getByTestId('host-box').press('Enter');
  await waitScreen(page, /demo@build-server:~\$/, 60_000);
  const terminal = page.locator(sel.activePty).last();
  const top = {position: {x: 60, y: 8}};   // it is one line high until something is printed
  await terminal.click(top);
  await page.keyboard.type('cd shop && clear\n');
  await waitScreen(page, /~\/shop\$/);
  const box = await terminal.boundingBox();

  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  const moveOut = await moveIn(page, {x: box.x, y: box.y + 40}, {scale: 1.8, ms: 3400});
  await typeSlow(page, 'npm run build');
  await page.keyboard.press('Enter');
  await waitScreen(page, /\[ *5\/225\]/);
  d.mark('building');
  await n1;
  await moveOut();
  await say(d, 'n2');

  const n3 = say(d, 'n3', {wait: false});
  const before = await myAddress();
  const one = await signIns();
  await cutNetwork();
  const off = await note(page, labels.network_cut);
  d.mark('cut');
  await n3;
  d.mark('waits');   // the film skips the rest of the silence, but for its last second
  await off();
  const strip = page.getByTestId('pty-remote-link');
  await strip.filter({hasText: 'was last heard from at'}).waitFor({timeout: 30_000});
  d.mark('silent');
  const n4 = say(d, 'n4', {wait: false});
  await spotlight(page, strip, {ms: 3000});
  await n4;

  const n5 = say(d, 'n5', {wait: false});
  await terminal.click(top);
  await typeSlow(page, 'du -sh dist');
  await page.keyboard.press('Enter');
  d.mark('typed');
  await n5;
  // The build itself goes on over there; wait for its end behind the cut the edit makes here.
  d.mark('waiting');
  while (await onHost(HOST, 'pgrep -x build.sh || true')) await d.sleep(500);
  d.mark('done-there');

  const n6 = say(d, 'n6', {wait: false});
  const after = await joinNetwork(before);
  if (after === before || await myAddress() !== after) throw new Error(`the address did not change: ${before}`);
  const changed = await note(page, `${labels.old_address} ${before}  →  ${labels.new_address} ${after}`);
  d.mark('back');
  await n6;
  const n7 = say(d, 'n7', {wait: false});
  await strip.waitFor({state: 'detached', timeout: 60_000});
  await waitScreen(page, /build done[\s\S]*du -sh dist\s+[\d.]+K\s+dist/, 30_000);
  if (await signIns() !== one) throw new Error('another mosh-server was started: this is not the same connection');
  d.mark('ran');
  await n7;
  await changed();
  await say(d, 'n8');
  await say(d, 'n9');
  d.mark('end');
};
