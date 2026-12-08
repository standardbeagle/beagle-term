// Strata styling: each object result has a Grid / Styled / Text switch; Styled draws it through a
// user stylesheet (Settings > Object styles) where an object is an element named by its type
// (Process) and its properties are attributes ([CPU > 1]). A type can be set to open Styled.
import {start, lastBlock, clickOn, runCommand, frame} from '../../lib/ps.mjs';

const SHEET = [
  'Process[CPU > 1]              { color: red; font-weight: bold; }',
  'Process[ProcessName="dotnet"] Cell.ProcessName { color: cyan; }',
  'Process[ProcessName="bash"]   { color: brightblack; }',
  'Cell.Id                       { color: yellow; }',
];

const view = (block, label) => block.locator('[data-testid="view-switch"] button[role="radio"]', {hasText: label});

export default async (d) => {
  const {page} = d;
  await start(d);
  await d.mark('ready');
  await d.sleep(500);

  let vo = d.say('n1', {wait: false});
  await runCommand(page, 'Get-Process');
  let block = lastBlock(page);
  await frame(block);
  await d.mark('grid');
  await d.sleep(1800);

  await vo;
  vo = d.say('n2', {wait: false});
  // Write the stylesheet: Settings > Object styles. It is checked as you type.
  await clickOn(page, page.locator('button.settings-btn'));
  await clickOn(page, page.locator('nav.nav .nav-item', {hasText: 'Object styles'}));
  const editor = page.locator('[data-testid="stylesheet-editor"]');
  await editor.waitFor({state: 'visible', timeout: 10_000});
  await clickOn(page, editor);
  for (const line of SHEET) {
    await page.keyboard.type(line, {delay: 18});
    await page.keyboard.press('Enter');
  }
  await page.locator('[data-testid="stylesheet-status"]', {hasText: 'No problems'}).waitFor({timeout: 10_000}).catch(() => {});
  await d.mark('sheet');
  await d.sleep(2000);
  await clickOn(page, page.locator('button[aria-label="Close settings"]'));
  await d.sleep(600);

  await vo;
  vo = d.say('n3', {wait: false});
  // The same result, three ways.
  await clickOn(page, view(block, 'Styled'));
  await block.locator('[data-testid="styled-result"] table').waitFor({state: 'visible', timeout: 15_000});
  await d.mark('styled');
  await d.sleep(2600);
  await clickOn(page, view(block, 'Text'));
  await d.mark('text');
  await d.sleep(2000);
  await clickOn(page, view(block, 'Grid'));
  await d.sleep(1400);

  await vo;
  vo = d.say('n4', {wait: false});
  // Remember Styled for this type: every process result now opens styled.
  await clickOn(page, page.locator('button.settings-btn'));
  await clickOn(page, page.locator('nav.nav .nav-item', {hasText: 'Object styles'}));
  const typeName = page.locator('[data-testid="type-view-name"]');
  await typeName.scrollIntoViewIfNeeded();
  await clickOn(page, typeName);
  await page.keyboard.type('System.Diagnostics.Process', {delay: 45});
  await d.sleep(500);
  await clickOn(page, page.getByRole('button', {name: 'Add', exact: true}));
  await d.mark('pertype');
  await d.sleep(1800);
  await clickOn(page, page.locator('button[aria-label="Close settings"]'));
  await d.sleep(500);

  await runCommand(page, 'Get-Process | Sort-Object CPU -Descending');
  block = lastBlock(page);
  await block.locator('[data-testid="styled-result"] table').waitFor({state: 'visible', timeout: 15_000});
  await frame(block);
  await d.mark('remembered');
  await vo;
  await d.sleep(1600);
};
