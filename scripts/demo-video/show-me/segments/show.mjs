// "Much faster" turned into numbers: the assistant measures the old and the new search, draws them in a chart beside its text
// while it measures, finds that it was wrong, and measures its repair in the same chart. It is lib/fake-agent.sh (role
// `measure`), but every number is measured during the take (lib/measure-search.mjs), which ends the take when they tell another story.
import {installCursor, openApp, runCommand, waitForPty, clickOn, dragBy, glide, focusPty, typeSlow, moveIn, spotlight, waitAnyPty, sel, spotlightRows, voice} from '../../lib/beagle.mjs';
import {cue} from '../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  const v = voice(d, import.meta.url);
  const column = page.getByTestId('notice-column');
  const chart = page.locator('[data-testid="surface-speed"]:visible').first();
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await runCommand(page, 'claude --role measure "Is the new search really faster?"', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await waitAnyPty(page, /it is much faster/, 30_000);
  await d.sleep(600);

  await page.getByTestId('rail-collapse').evaluate((e) => e.click());           // the room goes to the terminal and the chart
  await d.sleep(600);
  const box = await page.locator(sel.activePty).last().boundingBox();
  await d.mark('go');
  const n1 = v.say('n1');
  const out = await moveIn(page, {x: box.x + 200, y: box.y + 60}, {scale: 1.6, ms: 4500, ease: 'linear'});
  await n1;
  await out();
  const n2 = v.say('n2');
  await focusPty(page);
  await v.until('n2', 'I type two words', 300);
  await typeSlow(page, 'Show me.', {delay: 90});
  await n2;                                             // the measuring starts with the line that tells of it
  await page.keyboard.press('Enter');
  const n3 = v.say('n3');
  await chart.waitFor({state: 'visible', timeout: 60_000});
  await d.mark('chart');
  await clickOn(page, page.locator('[data-testid="pane-tab"][data-tab-kind="surface"] [data-testid="pane-tab-peel"]:visible').first());
  await clickOn(page, page.getByTestId('pane-tab-peel-pane-right'));
  await d.sleep(900);
  const divider = page.locator('[data-testid="split-handle"]:visible').first();
  const [panes, line] = [await page.locator('.split-handle:visible').first().evaluate((e) => e.parentElement.getBoundingClientRect().toJSON()),
    await divider.boundingBox()];
  await dragBy(page, divider, panes.x + panes.width / 2 - (line.x + line.width / 2));   // half each: both can be read
  await glide(page, panes.x + panes.width * 0.75, panes.y + panes.height * 0.8);        // below the chart, on nothing
  await d.sleep(600);
  const [text, drawn] = [await page.locator('.xterm:visible').first().boundingBox(), await chart.boundingBox()];
  if (!text || !drawn || text.x + text.width > drawn.x + 1) throw new Error('the chart is not beside the terminal');
  await d.mark('beside');
  await n3;
  const table = await waitAnyPty(page, /Measuring both[\s\S]*\s30,000\s+old [\d,.]+\s+new [\d,]+/, 60_000);
  for (const n of ['10', '30', '100', '300', '1,000', '3,000', '10,000', '30,000']) {
    if (!new RegExp(`\\s${n}\\s+old `).test(table[0])) throw new Error(`the terminal lost the row of ${n} entries:\n${table[0]}`);
  }
  const r = await page.locator(sel.activePty).last().boundingBox();
  const firstOut = await moveIn(page, {x: r.x, y: r.y}, {scale: 1.5, ms: 900});                 // the rows, large enough to read
  await d.sleep(950);
  const n4 = v.say('n4');
  await spotlightRows(page, /\s10\s+old /, /\s30,000\s+old /, {ms: 3000});                     // slower at every size: the rows say it, the chart cannot
  await d.sleep(500);
  await d.mark('rows');
  await v.until('n4', 'more than twice', 500);
  await firstOut();
  const c = await chart.boundingBox();
  const chartOut = await moveIn(page, {x: c.x + c.width, y: c.y}, {scale: 1.45, ms: 1200});
  await d.sleep(1300);
  await d.mark('slower');
  await v.until('n4', 'Claude writes', 900);
  await chartOut();
  await cue('verdict');
  await waitAnyPty(page, /I was wrong/, 15_000);
  await d.mark('wrong');
  await n4;
  await cue('plan');

  await column.getByTestId('surface-plan').waitFor({state: 'visible', timeout: 30_000});
  await d.mark('plan');
  const n5 = v.say('n5');
  await v.until('n5', 'I press Approve');
  await clickOn(page, column.getByRole('button', {name: /^Approve$/}).first(), {position: {x: 6, y: 15}});   // its edge: the word can be read
  await waitAnyPty(page, /Plan: /);
  await d.mark('approved');
  await d.sleep(900);
  await clickOn(page, page.getByTestId('notice-column-close'));
  const open = await chart.boundingBox();
  await glide(page, open.x + open.width / 2, open.y + open.height * 0.8);        // below the chart, on nothing
  await n5;
  await waitAnyPty(page, /the chart shows it/, 90_000);
  await chart.getByText('kept index').first().waitFor({state: 'visible', timeout: 10_000});
  await d.mark('again');
  const n6 = v.say('n6');
  const t = await page.locator(sel.activePty).last().boundingBox();
  const rowsOut = await moveIn(page, {x: t.x, y: t.y + t.height}, {scale: 1.5, ms: 1100});      // the last row: old, new, kept
  await d.sleep(1200);
  await spotlightRows(page, /30,000\s+old .*kept/, /30,000\s+old .*kept/, {ms: 6000});
  await d.sleep(500);
  await d.mark('numbers');
  await v.until('n6', 'it hugs the bottom', 1900);
  await rowsOut();
  const e = await chart.boundingBox();
  await moveIn(page, {x: e.x + e.width, y: e.y}, {scale: 1.45, ms: 1100});                      // and the line along the bottom
  await d.sleep(1200);
  if (!(await spotlight(page, chart.locator('path[fill="none"]').nth(2), {ms: 4000, pad: 7}))) throw new Error('the chart has no line for the kept index');
  await d.sleep(400);
  await d.mark('end');
  await n6;
};
