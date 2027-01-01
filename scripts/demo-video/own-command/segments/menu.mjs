// A line typed for years becomes an entry in the folder menu, then a second one that opens its result
// in a terminal, then the question before one is kept. The take stops if a menu lacks the entry, the
// count is not what grep says, or the kept one is not on the list.
import {installCursor, openApp, clickOn, moveIn, openMoreMenu, runCommand, spotlight, say, sel, typeSlow} from '../../lib/beagle.mjs';
import {closeUp, during, line, lived, shell, shown, waitShown} from '../../lib/beats.mjs';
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

  const at = await lived(page);
  d.mark('go');
  const out = await moveIn(page, {x: (at.x * 1.7 - 16) / 0.7, y: at.y}, {ms: 2600, scale: 1.7});   // the terminal's left edge to the window's: the whole line fits
  const n1 = during(d, 'n1');
  await line(page, 'grep -rI TODO src | wc -l');
  await waitShown(page, /\n3\s*\n/);
  d.mark('typed');
  await n1();
  await out();
  const n2 = during(d, 'n2');
  await line(page, 'clear; echo', {delay: 0});
  const fromFirst = await closeUp(page);
  await typeSlow(page, 'bctl action register count-todos ', {delay: 45});
  await n2.skip(async () => {   // a long line: its typing is cut, and it stands there whole
    await line(page, `--title "Count TODOs" --target folder -- ${COUNT}`, {delay: 0});
    await waitShown(page, /registered count-todos/);
  });
  d.mark('registered');
  await n2();
  await fromFirst();
  const n3 = during(d, 'n3');
  await menu('Count TODOs');
  d.mark('menu');
  await spotlight(page, entry('Count TODOs'), {ms: 2200});
  await n3();
  const n4 = during(d, 'n4');
  await clickOn(page, entry('Count TODOs'));
  const toast = page.locator('.toast[role="alert"]').filter({hasText: '3 TODO lines in src'});
  await toast.waitFor({timeout: 10_000});
  d.mark('toast');
  await spotlight(page, toast, {ms: 2800});
  const view = page.viewportSize();
  const fromToast = await moveIn(page, {x: view.width, y: view.height}, {scale: 1.8, ms: 900});
  await n4();
  await fromToast();

  const n5 = during(d, 'n5');
  await line(page, 'clear; echo', {delay: 0});
  const fromSecond = await closeUp(page);
  await typeSlow(page, 'bctl action register show-todos ', {delay: 45});
  await n5.skip(async () => {
    await line(page, `--title "Show TODOs" --target folder -- ${SHOW}`, {delay: 0});
    await waitShown(page, /registered show-todos/);
  });
  await n5();
  await fromSecond();
  const n7first = await shown(page);
  if (!/show-todos/.test(n7first)) throw new Error('the second command is not on the screen');

  const n6 = during(d, 'n6');
  await menu('Show TODOs');
  await clickOn(page, entry('Show TODOs'));
  await waitShown(page, /server\.ts:\d+:\/\/ TODO: log slow requests/);
  d.mark('lines');
  const fromLines = await closeUp(page);
  await n6.line;
  await fromLines();
  await page.keyboard.press('q');          // less ends; its pane is closed, so the next line is typed in the shell
  await d.sleep(600);
  const ended = page.getByTestId('process-row').filter({hasText: 'TODOs'});
  await ended.hover();
  await clickOn(page, ended.locator('.row-actions button').last());
  await ended.waitFor({state: 'detached', timeout: 10_000});
  await page.locator(sel.anyPty).last().waitFor({state: 'visible', timeout: 10_000});
  d.mark('closed');
  await n6();

  const n7 = during(d, 'n7');
  await line(page, 'clear; echo', {delay: 0});
  const ask = page.getByTestId('consent-dialog');
  await typeSlow(page, 'bctl action register count-todos --install ', {delay: 45});
  await n7.skip(async () => {
    await line(page, `--title "Count TODOs" --target folder -- ${COUNT}`, {delay: 0});
    await ask.waitFor({timeout: 10_000});
  });
  d.mark('asked');
  await n7();
  const n8 = during(d, 'n8');
  await d.sleep(700);
  await clickOn(page, page.getByTestId('consent-allow'));
  await ask.waitFor({state: 'detached'});
  if (!/count-todos[^\n]*\binstalled\b/.test(await stackSh('bctl action list'))) throw new Error('the kept command is not on the list');
  d.mark('kept');
  await n8();
  const n9 = during(d, 'n9');
  await menu('Count TODOs');
  await clickOn(page, entry('Count TODOs').first());
  await toast.last().waitFor({timeout: 10_000});
  await n9();
  await d.sleep(300);   // the message of the last run stays in the picture, however late it came
  d.mark('end');
};
