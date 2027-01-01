// A test fails, and the way from the failure to the line that caused it is a click. The take stops if the chip does not
// count one failure, the editor opens on another line, or the run after the fix is not green.
import {ACTIVE, installCursor, openApp, runCommand, clickOn, openMoving, closeUp, spotlight, sel, say} from '../../lib/beagle.mjs';
import {clearScreen} from '../../powershell/lib/ps.mjs';
import {stackSh} from '../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  await stackSh(`cd ~/beagle-demo && cat > ratings.py <<'P'
def average(ratings):
    """The stars shown beside a product."""
    total = sum(ratings)
    return round(total / len(ratings), 1)
P
cat > test_ratings.py <<'P'
from ratings import average


def test_average_of_three():
    assert average([5, 4, 3]) == 4.0


def test_rounds_to_one_decimal():
    assert average([5, 4, 4]) == 4.3


def test_product_without_ratings():
    assert average([]) == 0
P`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await clearScreen(page);

  // It opens on the result: the command is typed already, Enter is the first thing that happens.
  await page.locator(sel.textarea).fill('pytest -q --tb=short');
  const out = await openMoving(page, {scale: 1.2, ms: 4500});   // no closer: the button at the right has to stay in the picture
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await page.locator(sel.textarea).press('Enter');
  // Short, so that the command's own row, with the button, is still on the screen under it.
  const chip = page.locator(`${ACTIVE}[data-testid="execution-checks-chip"]`).last();
  await chip.filter({hasText: /1 failed/}).waitFor({timeout: 30_000});
  d.mark('failed');
  await n1;
  await out();

  const n2 = say(d, 'n2', {wait: false});
  await spotlight(page, chip, {ms: 2200});
  await d.sleep(2200);
  await clickOn(page, chip);
  const checks = page.getByTestId('checks-widget').last();
  const row = checks.getByTestId('check-row').first();
  await row.getByText('test_product_without_ratings').first().waitFor({timeout: 10_000});
  d.mark('panel');
  const back2 = await closeUp(page, row, {scale: 1.5});
  await n2;
  await back2();

  const n3 = say(d, 'n3', {wait: false});
  await clickOn(page, row.getByTestId('check-diagnostic-location').filter({hasText: 'ratings.py:4'}).first());
  const editor = page.locator(`${ACTIVE}.file-editor`).last();
  const line = editor.locator('.cm-activeLine').first();
  await line.filter({hasText: 'len(ratings)'}).waitFor({timeout: 15_000});
  d.mark('line');
  const back3 = await closeUp(page, editor, {scale: 1.6});
  await n3;

  const n4 = say(d, 'n4', {wait: false});   // still close: the two lines are read as they are typed
  await editor.locator('.cm-content').focus();
  await page.keyboard.press('ArrowUp');
  await page.keyboard.press('End');
  await page.keyboard.press('Enter');
  await page.keyboard.type('if not ratings:', {delay: 45});
  await page.keyboard.press('Enter');
  await page.keyboard.type('return 0', {delay: 45});
  await page.keyboard.press('Control+s');
  await d.sleep(900);
  const saved = await stackSh('cat ~/beagle-demo/ratings.py');
  if (!/    if not ratings:\n        return 0\n    return round/.test(saved)) throw new Error(`the fix was not saved as typed:\n${saved}`);
  d.mark('fixed');
  await n4;
  await back3();

  const n5 = say(d, 'n5', {wait: false});
  await page.keyboard.press('Escape');
  await editor.waitFor({state: 'hidden', timeout: 10_000});
  await spotlight(page, row.getByTestId('check-rerun'), {ms: 1100});
  await d.sleep(900);
  await clickOn(page, row.getByTestId('check-rerun'));
  await row.getByTestId('check-counts').filter({hasText: /3 passed/}).waitFor({timeout: 30_000});
  d.mark('green');
  const back5 = await closeUp(page, row, {scale: 1.5, ms: 1200});
  await n5;
  await back5();

  const n6 = say(d, 'n6', {wait: false});
  await clickOn(page, page.locator(`${ACTIVE}[data-testid="pane-tab"][data-tab-kind="cli"]`));   // back to where the two clicks started
  await chip.waitFor({timeout: 10_000});
  await closeUp(page, page.locator(sel.block).last(), {scale: 1.2, ms: 2500});
  await n6;
  d.mark('end');
};
