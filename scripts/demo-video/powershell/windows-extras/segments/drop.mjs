// Drag and drop: a folder dropped on a directory listing lands in THAT directory; a file dropped
// on the terminal lands in the session's working directory. (The OS drag is drawn: see
// lib/ps.mjs dropPaths — the File objects carry the real paths WebView2 hands the app.)
import {start, lastBlock, runCommand, frame, dropPaths, ACTIVE} from '../../lib/ps.mjs';
import {stackSh} from '../../../lib/stack.mjs';

const SEED = [
  'mkdir -p ~/Desktop/site-assets/css ~/Desktop/site-assets/img',
  "printf '<!doctype html>\\n<title>Launch</title>\\n<link rel=stylesheet href=css/site.css>\\n' > ~/Desktop/site-assets/index.html",
  "printf 'body { font-family: system-ui; }\\n' > ~/Desktop/site-assets/css/site.css",
  'cp ~/beagle-demo/logo.png ~/Desktop/site-assets/img/logo.png',
  "printf 'region,units\\nnorth,120\\nsouth,95\\n' > ~/Desktop/q4-report.csv",
].join(' && ');

export default async (d) => {
  const {page} = d;
  await stackSh(SEED);
  const home = (await stackSh('printf %s "$HOME"')).trim();
  await start(d);
  await d.mark('ready');
  await d.sleep(400);

  let vo = d.say('n1', {wait: false});
  await runCommand(page, 'Get-ChildItem');
  const listing = lastBlock(page).locator('[data-testid="file-listing"]').first();
  await frame(listing);
  await d.sleep(1200);
  await dropPaths(page, listing, [{name: 'site-assets', path: `${home}/Desktop/site-assets`, dir: true}]);
  await d.mark('dropped-folder');
  await d.sleep(2600);
  await runCommand(page, 'Get-ChildItem site-assets -Recurse -File | Select-Object Name, Length, Directory');
  await d.mark('landed');
  await d.sleep(1800);

  await vo;
  vo = d.say('n2', {wait: false});
  await dropPaths(page, page.locator(`${ACTIVE}.terminal`).first(),
    [{name: 'q4-report.csv', path: `${home}/Desktop/q4-report.csv`}]);
  await d.mark('dropped-file');
  await d.sleep(2600);
  await runCommand(page, 'Import-Csv q4-report.csv');
  await d.mark('csv');
  await vo;
  await d.sleep(1200);
};
