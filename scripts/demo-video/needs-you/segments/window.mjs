// Two agents work on two desktops while a third is in front. The one that reports nothing rings the bell, the other asks
// for a permission: both tabs say "needs you". The agents are stand-ins; opencode's is a playback of the real program.
// The take stops if a tab asks for the user too early, or not at all.
import {installCursor, openApp, runCommand, waitForPty, newDesktop, selectDesktop, spotlight, moveIn, sel, say} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';

const OPENCODE = 0, SILENT = 1, NOTES = 2;
const DIR = '/opt/beagleterm/scripts/demo-video/needs-you/stand-ins';

export default async (d) => {
  const {page} = d;
  const tab = (i) => page.locator(sel.tabs).nth(i);
  const asks = async (i) => /\bneeds-input\b/.test((await tab(i).getAttribute('class')) ?? '');
  const untilItAsks = async (i) => {
    for (let n = 0; n < 150; n++) { if (await asks(i)) return; await d.sleep(100); }
    throw new Error(`tab ${i} never said that it needs the user`);
  };
  await stackSh('rm -f /tmp/needs-you-ask /tmp/needs-you-ring');
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, `${DIR}/opencode`, {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await newDesktop(page, {name: 'parser'});
  await runCommand(page, `${DIR}/aider`, {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await newDesktop(page, {name: 'notes'});
  await runCommand(page, 'Get-ChildItem', {delay: 0, jitter: 0});
  await d.sleep(8000);      // both agents have been quiet for a while, and nobody is asked for
  if (await asks(OPENCODE) || await asks(SILENT)) throw new Error('a tab asked for the user before its agent did');

  d.mark('go');
  const box = await page.locator('nav.sidebar').boundingBox();
  const out = await moveIn(page, {x: box.x, y: box.y}, {scale: 1.5, ms: 4000});
  await say(d, 'n1');
  const n2 = say(d, 'n2', {wait: false});
  await stackSh('touch /tmp/needs-you-ring');
  await untilItAsks(SILENT);
  d.mark('bell');
  await spotlight(page, tab(SILENT), {ms: 2400});
  await n2;
  const n3 = say(d, 'n3', {wait: false});
  await stackSh('touch /tmp/needs-you-ask');
  await untilItAsks(OPENCODE);
  d.mark('permission');
  await spotlight(page, tab(OPENCODE), {ms: 2400});
  await n3;
  await out();
  const n4 = say(d, 'n4', {wait: false});
  await selectDesktop(page, OPENCODE, {ready: false});
  await d.sleep(600);
  d.mark('dialog');
  await n4;
  await say(d, 'n5');
  d.mark('end');
};
