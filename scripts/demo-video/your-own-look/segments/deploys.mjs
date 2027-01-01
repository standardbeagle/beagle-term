// A deploy report from the user's own script: every row looks alike until four lines of CSS make the failed one stand
// out. The take stops if the object does not reach the stylesheet, or a value is drawn in another colour than it says.
import {installCursor, openApp, runCommand, clickOn, moveIn, openMoving, typeCode, sel, say} from '../../lib/beagle.mjs';
import {clearScreen, openSettings} from '../../powershell/lib/ps.mjs';
import {stackSh} from '../../lib/stack.mjs';

const RED = 'Deploy[Status="failed"] { color: red; font-weight: bold; }';
const REST = 'Deploy[Status="ok"] Cell.Status { color: green; }\nDeploy[Seconds > 60] Cell.Seconds { color: black; background: yellow; }';
const styled = (block) => block.getByTestId('styled-result').locator('tbody tr');
const row = (block, service) => styled(block).filter({hasText: service});

const noProblems = (page) => page.getByTestId('stylesheet-status').filter({hasText: 'No problems.'}).waitFor({timeout: 10_000});

export default async (d) => {
  const {page} = d;
  await stackSh(`cd ~/beagle-demo && cat > deploys.csv <<'C'
Service,Version,Region,Status,Seconds
accounts,4.12.0,eu-west,ok,31
billing,2.8.1,eu-west,ok,28
catalog,7.0.3,us-east,ok,44
gateway,3.3.9,us-east,ok,19
mailer,1.9.0,eu-west,ok,22
payments,5.1.2,us-east,failed,37
reports,2.2.0,eu-west,ok,96
search,6.4.1,us-east,ok,41
sessions,3.0.7,eu-west,ok,25
webhooks,1.4.4,us-east,ok,30
C
cat > deploys.ps1 <<'P'
Import-Csv $PSScriptRoot/deploys.csv | ForEach-Object {
  [pscustomobject]@{
    PSTypeName = 'Deploy'
    Service = $_.Service; Version = $_.Version; Region = $_.Region
    Status = $_.Status; Seconds = [int]$_.Seconds
  }
}
P`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await clearScreen(page);

  // Settings loads its page the first time it opens; that wait is not part of the story.
  await openSettings(page);
  await page.locator('nav.nav .nav-item', {hasText: 'Object styles'}).click();
  await page.getByTestId('stylesheet-editor').waitFor({timeout: 30_000});
  await page.locator('button[aria-label="Close settings"]').click();

  // It opens on the report: the command is typed already, Enter is the first thing that happens.
  await page.locator(sel.textarea).fill('./deploys.ps1');
  const out = await openMoving(page);
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await page.locator(sel.textarea).press('Enter');
  const block = page.locator(sel.block).last();
  const rows = block.locator('.object-grid .row');
  await rows.nth(10).waitFor({timeout: 15_000});   // ten rows under the header
  d.mark('listed');
  await n1;
  await out();

  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(6000);   // it clicks when the voice says so
  await clickOn(page, block.getByTestId('view-switch').getByRole('radio', {name: 'Styled'}));
  await row(block, 'payments').waitFor({timeout: 15_000});
  d.mark('plain');
  await d.sleep(1200);
  await openSettings(page);
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await clickOn(page, page.locator('nav.nav .nav-item', {hasText: 'Object styles'}));
  const editor = page.getByTestId('stylesheet-editor');
  await clickOn(page, editor);
  const near = async () => { const e = await editor.boundingBox(); return moveIn(page, {x: e.x, y: e.y + 20}, {scale: 1.5, ms: 900}); };
  const back = await near();
  await d.sleep(950);
  await typeCode(page, RED);
  await Promise.all([noProblems(page), d.sleep(500).then(() => back(1500))]);   // the picture moves while the rule is read
  d.mark('rule');
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await clickOn(page, page.locator('button[aria-label="Close settings"]'));
  await page.waitForFunction((s) => [...document.querySelectorAll(`${s} [data-testid="styled-result"] tbody tr`)]
    .filter((r) => /--ansi-red/.test(r.getAttribute('style') ?? '')).map((r) => r.cells[0].textContent).join() === 'payments', sel.block, {timeout: 10_000});
  d.mark('red');
  const seen = await block.getByTestId('styled-result').boundingBox();
  const away = await moveIn(page, {x: seen.x, y: seen.y}, {scale: 1.9, ms: 1500});
  await n4;
  await away();

  const n5 = say(d, 'n5', {wait: false});
  await openSettings(page);
  await clickOn(page, page.locator('nav.nav .nav-item', {hasText: 'Object styles'}));
  await editor.click();
  await page.keyboard.press('Control+End');
  const back2 = await near();
  await typeCode(page, `\n${REST}`);
  await Promise.all([noProblems(page), d.sleep(500).then(() => back2(1500))]);
  d.mark('more');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  const name = page.getByTestId('type-view-name');
  await name.scrollIntoViewIfNeeded();
  await clickOn(page, name);
  await page.keyboard.type('Deploy', {delay: 60});
  await clickOn(page, page.getByRole('button', {name: 'Add', exact: true}));
  const saved = page.getByRole('button', {name: 'Remove Deploy'});
  await saved.waitFor({timeout: 5_000});
  d.mark('type');
  const kept = await saved.boundingBox(), left = await name.boundingBox();
  await page.mouse.move(left.x + 60, left.y + left.height + 14, {steps: 12});   // off the Remove button
  const back3 = await moveIn(page, {x: left.x, y: kept.y}, {scale: 1.5, ms: 1200});
  await n6;

  const n7 = say(d, 'n7', {wait: false});
  await back3();
  await clickOn(page, page.locator('button[aria-label="Close settings"]'));
  await clearScreen(page);
  await runCommand(page, './deploys.ps1');
  const again = page.locator(sel.block).last();
  await row(again, 'payments').waitFor({timeout: 15_000});              // it opened Styled by itself
  const slow = await row(again, 'reports').locator('td').last().getAttribute('style');
  if (!/--ansi-yellow/.test(slow ?? '')) throw new Error(`the slow deploy is not marked: ${slow}`);
  const bad = await row(again, 'payments').getAttribute('style');
  if (!/--ansi-red/.test(bad ?? '')) throw new Error(`the failed deploy is not red: ${bad}`);
  const first = await again.getByTestId('styled-result').boundingBox();
  await moveIn(page, {x: first.x, y: first.y}, {scale: 1.9, ms: 2600});
  d.mark('styled');
  await n7;
  await say(d, 'n8');
  d.mark('end');
};
