// e2e: windows: not yet tried on Linux
/**
 * Shell-style history on the command bar, end to end against a real session (bash mode, the default):
 * Ctrl+R finds and runs, `!!` expands and shows what ran, Up with text typed searches by prefix, a block's Rerun runs
 * its line again, and Ctrl+C / Esc clear a typed line. The entries come from the session's host (ps-bash's
 * HistorySearch over the session's history), so these assert exact lines rather than "something was recalled".
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand } from '../fixtures';
import type { Page } from '@playwright/test';

test.describe.configure({ mode: 'serial' });

const active = '.desktop-content:not(.hidden) ';

test.beforeEach(async ({ localPage }) => {
  await localPage.keyboard.press('Escape');
  await resetAppState(localPage);
});

function blocks(page: Page) {
  return page.locator(`${active}.execution-block`);
}

function lastBlock(page: Page) {
  return blocks(page).last();
}

/** A per-test marker so entries from earlier runs on the same host cannot satisfy an assertion. */
function marker(tag: string) {
  return `${tag}${Date.now().toString(36)}`;
}

test('Ctrl+R finds a command by a fragment and Enter runs it', async ({ localPage: page }) => {
  const m = marker('rsearch');
  await runCommand(page, `echo ${m}-first`);
  await runCommand(page, 'echo unrelated');
  const before = await blocks(page).count();

  const ta = textarea(page);
  await ta.fill('');
  await ta.press('Control+r');
  await expect(page.locator(`${active}[data-testid="reverse-search"]`)).toBeVisible();
  await ta.pressSequentially(`${m}-fi`);
  await expect(page.locator(`${active}[data-testid="reverse-search-query"]`)).toHaveText(`${m}-fi`);
  await expect(ta).toHaveValue(`echo ${m}-first`);

  await ta.press('Enter');
  await expect(page.locator(`${active}[data-testid="reverse-search"]`)).toHaveCount(0);
  await expect(blocks(page)).toHaveCount(before + 1);
  await expect(lastBlock(page)).toContainText(`${m}-first`);
});

test('Ctrl+R then Esc puts the line back as it was', async ({ localPage: page }) => {
  const m = marker('rcancel');
  await runCommand(page, `echo ${m}`);
  const ta = textarea(page);
  await ta.fill('half typed');
  await ta.press('Control+r');
  await ta.pressSequentially(m);
  await expect(ta).toHaveValue(`echo ${m}`);
  await ta.press('Escape');
  await expect(ta).toHaveValue('half typed');
  await expect(page.locator(`${active}[data-testid="reverse-search"]`)).toHaveCount(0);
});

test('!! runs the previous command, and the block shows the line that ran', async ({ localPage: page }) => {
  const m = marker('bang');
  await runCommand(page, `echo ${m}`);
  await runCommand(page, '!!');
  const block = lastBlock(page);
  await expect(block.locator('.command-text')).toHaveText(`echo ${m}`);
  await expect(block).toContainText(m);
  await expect(block).not.toContainText('not on PATH');

  // And ↑ recalls what ran, not the reference.
  const ta = textarea(page);
  await ta.fill('');
  await ta.press('ArrowUp');
  await expect(ta).toHaveValue(`echo ${m}`);
});

test('!$ takes the previous line\'s last word', async ({ localPage: page }) => {
  const m = marker('lastarg');
  await runCommand(page, `echo one ${m}`);
  await runCommand(page, 'echo !$');
  await expect(lastBlock(page).locator('.command-text')).toHaveText(`echo ${m}`);
});

test('Up with text typed recalls the newest entry starting with it', async ({ localPage: page }) => {
  const m = marker('prefix');
  await runCommand(page, `echo ${m}-alpha`);
  await runCommand(page, 'echo something-else');
  await runCommand(page, `echo ${m}-beta`);
  await runCommand(page, 'echo latest');

  const ta = textarea(page);
  await ta.fill(`echo ${m}`);
  await ta.press('ArrowUp');
  await expect(ta).toHaveValue(`echo ${m}-beta`);
  await ta.press('ArrowUp');
  await expect(ta).toHaveValue(`echo ${m}-alpha`);
  await ta.press('ArrowDown');
  await expect(ta).toHaveValue(`echo ${m}-beta`);
  await ta.press('ArrowDown');
  await expect(ta).toHaveValue(`echo ${m}`);

  // With an empty line ↑ is plain recall: the newest command, whatever it starts with.
  await ta.fill('');
  await ta.press('ArrowUp');
  await expect(ta).toHaveValue('echo latest');
});

test('a finished block\'s Rerun runs its line again', async ({ localPage: page }) => {
  const m = marker('rerun');
  await runCommand(page, `echo ${m}`);
  const before = await blocks(page).count();
  await lastBlock(page).locator('[data-testid="execution-rerun"]').click();
  await expect(blocks(page)).toHaveCount(before + 1);
  await expect(lastBlock(page).locator('.command-text')).toHaveText(`echo ${m}`);
  await expect(lastBlock(page)).toContainText(m);
});

test('history prints the numbered history', async ({ localPage: page }) => {
  const m = marker('listed');
  await runCommand(page, `echo ${m}`);
  await runCommand(page, 'history 3');
  await expect(lastBlock(page)).toContainText(`echo ${m}`);
  await expect(lastBlock(page)).toContainText(/\d+\s+history 3/);
});

test('Ctrl+C on a typed line clears it, and ↑ brings it back', async ({ localPage: page }) => {
  const ta = textarea(page);
  await ta.fill('not finished yet');
  await ta.press('Control+c');
  await expect(ta).toHaveValue('');
  await ta.press('ArrowUp');
  await expect(ta).toHaveValue('not finished yet');
  await ta.press('Escape');
  await expect(ta).toHaveValue('');
});
