// `git status` opens a panel, and the commit is made in it: read a change, stage two files, leave the debug log out. The
// take stops if the commit holds anything else, or the typed command after it does not answer in plain text.
import {ACTIVE, installCursor, openApp, runCommand, clickOn, glide, spotlight, openMoving, closeUp, keycap, typeSlow, frontConsole, sel, say} from '../../lib/beagle.mjs';
import {clearScreen} from '../../powershell/lib/ps.mjs';
import {stackSh} from '../../lib/stack.mjs';

const MESSAGE = 'Listen on PORT when it is set';

export default async (d) => {
  const {page} = d;
  await stackSh(`cd ~/beagle-demo && git stash list >/dev/null; git add -A && (git diff --cached --quiet || git commit -qm 'Add the build script')
cat > src/server.ts <<'T'
export function start(port = Number(process.env.PORT ?? 8080)) {
  console.log(\`listening on \${port}\`);
}
T
printf '\nSet PORT to change the port.\n' >> README.md
printf 'port=8080\nport=9090\n' > debug.log`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await clearScreen(page);

  // It opens on the result: the command is typed already, Enter is the first thing that happens.
  await page.locator(sel.textarea).fill('git status');
  const out = await openMoving(page);
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await d.sleep(2200);   // the prompt is seen, and the panel's loading falls after the film's first two seconds
  await page.locator(sel.textarea).press('Enter');
  const panel = page.locator(`${ACTIVE}.git-status-card`).last();
  await panel.getByText('debug.log').first().waitFor({timeout: 20_000});
  d.mark('panel');
  await n1;
  await out();

  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(1500);
  await clickOn(page, panel.locator('.unstaged-zone .file-name', {hasText: 'src/server.ts'}));
  await panel.getByText('process.env.PORT').first().waitFor({timeout: 10_000});
  d.mark('diff');
  const change = panel.getByText('process.env.PORT').first(), at = await change.boundingBox();
  await glide(page, at.x + 460, at.y + 50);   // off the file rows: one of them lights up under it
  const back2 = await closeUp(page, change, {scale: 1.5});
  await n2;
  await back2();

  const n3 = say(d, 'n3', {wait: false});
  for (const f of ['src/server.ts', 'README.md']) {
    await panel.locator('.unstaged-zone .file-row', {hasText: f}).hover();
    await spotlight(page, panel.getByRole('button', {name: `Stage ${f}`}), {ms: 1000});
    await d.sleep(900);
    await clickOn(page, panel.getByRole('button', {name: `Stage ${f}`}));
    await panel.locator('.staged-zone .file-row', {hasText: f}).waitFor({timeout: 10_000});
  }
  d.mark('staged');
  const back3 = await closeUp(page, panel.locator('.staged-zone'), {scale: 1.6});
  await n3;
  await back3();

  const n4 = say(d, 'n4', {wait: false});
  await clickOn(page, panel.getByLabel('Commit message'));
  const back4 = await closeUp(page, panel.getByLabel('Commit message'), {scale: 1.5, ms: 700});
  await typeSlow(page, MESSAGE, {delay: 60});
  await d.sleep(500);
  await back4();
  await clickOn(page, panel.getByRole('button', {name: /^Commit/}).last());
  await panel.locator('.staged-zone .staged-badge').filter({hasText: /^0$/}).waitFor({timeout: 15_000});
  const files = (await stackSh('cd ~/beagle-demo && git show --name-only --format=%s HEAD')).trim().split(/\s*\n+/);
  if (files.join() !== `${MESSAGE},README.md,src/server.ts`) throw new Error(`the commit holds: ${files}`);
  d.mark('committed');
  const out4 = await closeUp(page, panel.locator('.staged-zone'), {scale: 1.5, ms: 800});
  await n4;
  await out4();

  const n5 = say(d, 'n5', {wait: false});
  await clickOn(page, panel.locator('.tab-btn', {hasText: /^\s*Log\s*$/}));
  await panel.getByText(MESSAGE).first().waitFor({timeout: 10_000});
  const top = await panel.getByText(MESSAGE).first().boundingBox(), older = await panel.getByText('Add the build script').first().boundingBox();
  if (top.y >= older.y) throw new Error('the new commit is not the top row');
  d.mark('log');
  const back5 = await closeUp(page, panel.getByText(MESSAGE).first(), {scale: 1.5});
  await n5;
  await back5();

  const n6 = say(d, 'n6', {wait: false});
  await frontConsole(page);
  await page.locator(sel.textarea).click();
  await typeSlow(page, 'git status', {delay: 60});
  await keycap(page, 'Ctrl + Enter');
  await page.keyboard.press('Control+Enter');
  await page.waitForFunction((s) => /Untracked files:[\s\S]*debug\.log/.test([...document.querySelectorAll(s)].at(-1)?.textContent ?? ''), sel.block, {timeout: 15_000});
  d.mark('plain');
  await closeUp(page, page.locator(sel.block).last(), {scale: 1.5, ms: 1200});
  await n6;
  d.mark('end');
};
