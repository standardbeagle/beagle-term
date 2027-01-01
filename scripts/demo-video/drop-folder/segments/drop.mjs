// A real folder from this machine's disk, dropped on a listing of build-server, and a folder brought back beside one of the same
// name. The take stops if the server's files differ in size or the folder in Downloads was touched.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {clickOn, installCursor, moveIn, openApp, runCommand, say, sel, spotlight, statusMenu, waitReady} from '../../lib/beagle.mjs';
import {dropFiles} from '../../lib/drop.mjs';
import {connectHost, onHost, useDemoKey} from '../../lib/remote.mjs';
import {stackSh} from '../../lib/stack.mjs';

const HOST = 'build-server';

export default async (d) => {
  const {page} = d;
  const desk = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-drop-'));
  const files = {'logo.svg': 1840, 'photos/teal-mug.jpg': 482_113, 'photos/orange-mug.jpg': 517_904, 'fonts/shop.woff2': 38_220};
  for (const [name, size] of Object.entries(files)) {
    const file = path.join(desk, 'site-assets', name);
    fs.mkdirSync(path.dirname(file), {recursive: true});
    fs.writeFileSync(file, Buffer.alloc(size, name));
  }
  try {
    await stackSh('mkdir -p ~/Downloads/public && echo mine > ~/Downloads/public/notes.txt');
    await useDemoKey();
    await installCursor(page);
    await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
    await connectHost(page, HOST);
    await runCommand(page, 'cd ~/shop', {delay: 0, jitter: 0});
    await runCommand(page, 'Clear-Host', {delay: 0, jitter: 0, wait: false});
    await waitReady(page);

    const bar = await page.locator(sel.textarea).boundingBox();
    d.mark('go');
    const moveOut = await moveIn(page, {x: bar.x, y: bar.y + bar.height}, {scale: 1.8, ms: 3000, ease: 'ease-in-out'});   // to the server's name on the command bar
    await say(d, 'n1');
    await moveOut();
    const n2 = say(d, 'n2', {wait: false});
    await runCommand(page, 'ls');
    const listing = page.locator(sel.block).getByTestId('file-listing').first();
    await listing.waitFor({timeout: 20_000});
    d.mark('listing');
    await n2;

    const n3 = say(d, 'n3', {wait: false});
    await dropFiles(page, listing, [path.join(desk, 'site-assets')], {label: 'site-assets'});
    d.mark('dropped');
    await n3;
    const n4 = say(d, 'n4', {wait: false});
    const item = page.getByTestId('transfers-tray-item').filter({hasText: 'site-assets'}).first();
    await item.waitFor({timeout: 20_000});
    await spotlight(page, item, {ms: 2200});
    await listing.getByText('site-assets').first().waitFor({timeout: 30_000});
    d.mark('landed');
    await n4;

    const n5 = say(d, 'n5', {wait: false});
    await runCommand(page, 'ls -R site-assets');
    await page.locator(sel.block).last().getByText('teal-mug.jpg').first().waitFor({timeout: 20_000});
    for (const [name, size] of Object.entries(files)) {
      const there = Number(await onHost(HOST, `stat -c %s ~/shop/site-assets/${name}`));
      if (there !== size) throw new Error(`${name} is ${there} bytes on the server, not ${size}`);
    }
    d.mark('proof');
    await n5;
    await say(d, 'n6');

    const n7 = say(d, 'n7', {wait: false});
    await statusMenu(page, 'filetree');
    const row = page.getByTestId('filetree-row').filter({hasText: 'public'}).first();
    await row.waitFor({timeout: 20_000});
    await clickOn(page, row, {button: 'right'});
    await clickOn(page, page.getByTestId('filetree-download-folder').first());
    const back = page.getByTestId('transfers-tray-item').filter({hasText: 'public'}).first();
    await back.waitFor({timeout: 20_000});
    await spotlight(page, back, {ms: 2200});
    for (let i = 0; !(await stackSh('ls ~/Downloads')).includes('public (2)'); i++) {
      if (i > 40) throw new Error('no "public (2)" in Downloads');
      await d.sleep(500);
    }
    if ((await stackSh('ls ~/Downloads/public')).trim() !== 'notes.txt') throw new Error('the folder that was in Downloads was touched');
    d.mark('back');
    await n7;
    await say(d, 'n8');
    d.mark('end');
  } finally {
    fs.rmSync(desk, {recursive: true, force: true});
  }
};
