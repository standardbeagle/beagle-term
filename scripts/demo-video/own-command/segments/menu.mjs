// A line typed for years becomes an entry in the folder menu, then a second one that opens its result
// in a terminal, then the question before one is kept. The take stops if a menu lacks the entry, the
// count is not what grep says, or the kept one is not on the list.
import {installCursor, openApp, clickOn, moveIn, openMoreMenu, runCommand, spotlight, say, sel, typeSlow} from '../../lib/beagle.mjs';
import {closeUp, line, shell, shown, waitShown} from '../../lib/beats.mjs';
import {stackSh} from '../../lib/stack.mjs';

const COUNT = `sh -c 'n=$(grep -rI TODO . | wc -l); bctl action result --toast "$n TODO lines in \${BEAGLE_ACTION_PATH##*/}"'`;
const SHOW = `sh -c 'bctl action result --open-terminal --cwd "$BEAGLE_ACTION_PATH" --title TODOs -- sh -c "grep -rnI TODO . | less"'`;

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await stackSh(`cd ~/beagle-demo && printf '// TODO: retry a failed payment\\n// TODO: log slow requests\\n' >> src/server.ts && printf '// TODO: ask for a login\\n' >> src/routes.ts`);
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});   // the file tree shows the tab's folder
  await shell(page);
  const more = await openMoreMenu(page);
  await more.getByTestId('status-menu-filetree').click();
  await page.getByTestId('filetree-row').first().waitFor();
  const entry = (title) => page.getByTestId('ui-action-item').filter({hasText: title});
  const menu = async (title) => {
    const folder = page.locator('[data-testid="filetree-row"][data-path$="/src"]').first();
    const b = await folder.boundingBox();
    await page.mouse.move(b.x + 60, b.y + b.height / 2, {steps: 18});
    await d.sleep(250);
    await folder.click({button: 'right', position: {x: 60, y: b.height / 2}});
    await entry(title).waitFor({timeout: 10_000});
    await d.sleep(400);
  };

  const screen = await page.locator(sel.activePty).last().boundingBox();
  d.mark('go');
  const typed = {boundingBox: async () => ({x: screen.x, y: screen.y, width: screen.width * 0.9, height: 40})};
  await spotlight(page, typed, {ms: 4200, pad: 2});
  const out = await moveIn(page, {x: screen.x, y: screen.y}, {ms: 4800, scale: 1.7, ease: 'linear'});
  const n1 = say(d, 'n1', {wait: false});
  await line(page, 'grep -rI TODO src | wc -l');
  await waitShown(page, /\n3\s*\n/);
  d.mark('typed');
  await n1;
  await out();
  const n2 = say(d, 'n2', {wait: false});
  await line(page, 'clear', {delay: 0});
  const fromFirst = await closeUp(page);
  await line(page, `bctl action register count-todos --title "Count TODOs" --target folder -- ${COUNT}`, {delay: 14});
  await waitShown(page, /registered count-todos/);
  d.mark('registered');
  await n2;
  await fromFirst();
  const n3 = say(d, 'n3', {wait: false});
  await menu('Count TODOs');
  d.mark('menu');
  await spotlight(page, entry('Count TODOs'), {ms: 2200});
  await n3;
  const n4 = say(d, 'n4', {wait: false});
  await clickOn(page, entry('Count TODOs'));
  const toast = page.locator('.toast[role="alert"]').filter({hasText: '3 TODO lines in src'});
  await toast.waitFor({timeout: 10_000});
  d.mark('toast');
  await spotlight(page, toast, {ms: 2800});
  const view = page.viewportSize();
  const fromToast = await moveIn(page, {x: view.width, y: view.height}, {scale: 1.8, ms: 900});
  await n4;
  await fromToast();

  const n5 = say(d, 'n5', {wait: false});
  await line(page, 'clear', {delay: 0});
  const fromSecond = await closeUp(page);
  await typeSlow(page, 'bctl action register show-todos ', {delay: 14});
  await line(page, `--title "Show TODOs" --target folder -- ${SHOW}`, {delay: 0});   // the rest at once, as a paste: the line is long
  await waitShown(page, /registered show-todos/);
  await n5;
  await fromSecond();
  const n7first = await shown(page);
  if (!/show-todos/.test(n7first)) throw new Error('the second command is not on the screen');

  const n6 = say(d, 'n6', {wait: false});
  await menu('Show TODOs');
  await clickOn(page, entry('Show TODOs'));
  await waitShown(page, /server\.ts:\d+:\/\/ TODO: log slow requests/);
  d.mark('lines');
  const fromLines = await closeUp(page);
  await n6;
  await fromLines();
  await page.keyboard.press('q');          // less ends; its pane is closed, so the next line is typed in the shell
  await d.sleep(600);
  const ended = page.getByTestId('process-row').filter({hasText: 'TODOs'});
  await ended.hover();
  await clickOn(page, ended.locator('.row-actions button').last());
  await ended.waitFor({state: 'detached', timeout: 10_000});
  await page.locator(sel.anyPty).last().waitFor({state: 'visible', timeout: 10_000});
  d.mark('closed');

  const n7 = say(d, 'n7', {wait: false});
  await line(page, 'clear', {delay: 0});
  await line(page, `bctl action register count-todos --install --title "Count TODOs" --target folder -- ${COUNT}`, {delay: 10});
  const ask = page.getByTestId('consent-dialog');
  await ask.waitFor({timeout: 10_000});
  d.mark('asked');
  await n7;
  const n8 = say(d, 'n8', {wait: false});
  await d.sleep(700);
  await clickOn(page, page.getByTestId('consent-allow'));
  await ask.waitFor({state: 'detached'});
  if (!/count-todos[^\n]*\binstalled\b/.test(await stackSh('bctl action list'))) throw new Error('the kept command is not on the list');
  d.mark('kept');
  await n8;
  const n9 = say(d, 'n9', {wait: false});
  await menu('Count TODOs');
  await clickOn(page, entry('Count TODOs').first());
  await toast.last().waitFor({timeout: 10_000});
  await n9;
  d.mark('end');
};
