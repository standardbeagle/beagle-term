// A build that says when it is done, while another tab is in front; then failing tests that say so
// by themselves; then the sound setting. The take stops if a mark does not appear, appears before
// the command ended, or stays after the tab was opened.
import {installCursor, openApp, newDesktop, selectDesktop, clickOn, moveIn, runCommand, spotlight, say, sel} from '../../lib/beagle.mjs';
import {closeSettings, closeUpRow, line, rowMark, settings, shell, waitMark, waitShown} from '../../lib/beats.mjs';
import {stackSh} from '../../lib/stack.mjs';

const OTHER = 0, BUILD = 1;
const TELL = `tell() {
  bctl activity status working --msg "$*"
  if "$@"; then
    bctl activity status done --msg "$* finished"
  else
    bctl activity status error --msg "$* failed"
  fi
}
`;
const BUILD_SH = `#!/bin/sh
i=1
while [ $i -le 40 ]; do echo "[$i/40] compiling"; i=$((i+1)); sleep 0.25; done
echo "build done"; date +%s%3N > /tmp/build-done
`;
const TEST_SH = `#!/bin/sh
echo "running 142 tests"; sleep 6
echo "FAIL  cart keeps its total"; echo "141 passed, 1 failed"; exit 1
`;

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await stackSh(`cd ~/beagle-demo && cat > build.sh <<'EOS'\n${BUILD_SH}EOS\ncat > test.sh <<'EOS'\n${TEST_SH}EOS\nchmod +x build.sh test.sh
printf '{"name":"beagle-demo","version":"0.1.0","scripts":{"build":"./build.sh","test":"./test.sh"}}' > package.json
cat >> ~/.bashrc <<'EOS'\n${TELL}EOS`);
  await shell(page);
  await newDesktop(page, {name: 'build'});
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await shell(page);
  await line(page, 'npm run build', {delay: 0});
  await waitShown(page, /\[4\/40\]/);

  const screen = await page.locator(sel.activePty).last().boundingBox();
  d.mark('go');
  const out = await moveIn(page, {x: screen.x, y: screen.y + screen.height * 0.4}, {ms: 2600});
  await say(d, 'n1');
  await out();

  const n2 = say(d, 'n2', {wait: false});
  await page.keyboard.press('Control+c');
  await d.sleep(500);
  await line(page, 'clear', {delay: 0});
  await line(page, 'type tell');
  await waitShown(page, /activity status done/);
  d.mark('tell');
  await n2;

  await stackSh('rm -f /tmp/build-done');
  const n3 = say(d, 'n3', {wait: false});
  await line(page, 'tell npm run build');
  await waitShown(page, /\[3\/40\]/);
  await selectDesktop(page, OTHER, {ready: false});
  await line(page, 'git log --oneline --stat | head -20', {delay: 30});
  if (await rowMark(page, BUILD)) throw new Error('the build row has a mark before the build is done');
  d.mark('away');
  await n3;
  const n4 = say(d, 'n4', {wait: false});
  await waitMark(page, BUILD, 'has-news');
  if (!(await stackSh('cat /tmp/build-done')).trim()) throw new Error('the mark came before the build was done');
  d.mark('marked');
  const fromDone = await closeUpRow(page, BUILD);
  await n4;
  await fromDone();

  const n5 = say(d, 'n5', {wait: false});
  await selectDesktop(page, BUILD, {ready: false});
  await waitShown(page, /build done/);
  await waitMark(page, BUILD, null, 5000);
  d.mark('opened');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await runCommand(page, 'npm test', {wait: false});
  await d.sleep(900);
  await selectDesktop(page, OTHER, {ready: false});
  await waitMark(page, BUILD, 'has-news');
  d.mark('failed');
  const fromFailed = await closeUpRow(page, BUILD);
  await n6;
  await fromFailed();
  await say(d, 'n7');

  const n8 = say(d, 'n8', {wait: false});
  await settings(page, 'General');
  const sound = page.getByText('Sound when something needs you').first();
  await sound.scrollIntoViewIfNeeded();
  await spotlight(page, sound, {ms: 2200});
  d.mark('sound');
  await n8;
  await closeSettings(page);
  const n9 = say(d, 'n9', {wait: false});
  await selectDesktop(page, BUILD, {ready: false});
  await n9;
  d.mark('end');
};
