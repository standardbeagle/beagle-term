/**
 * Go to and the desktop overview list the agents, not only the shells they were started from: an
 * agent at a PowerShell prompt is found by its title, its project and its computer, and opening its
 * row puts the keyboard in its own terminal. The program here stands in for an agent CLI: it has one's
 * name (which is how the daemon knows an agent), sets a terminal title and says it needs input.
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { chmodSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { hostname } from 'node:os';
import { join, resolve } from 'node:path';
import { addDesktop, closeAllSessions, textarea } from '../fixtures';
import { waitForRestoreSettled } from '../fixtures/layout-signals';
import { runLeader } from '../fixtures/leader';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
let work = '';
let agent = '';

test.beforeAll(() => {
  test.setTimeout(240_000);
  work = mkdtempSync(join(e2eTmpdir(), 'beagle-goto-'));
  const bctl = join(work, 'bctl');
  execFileSync('go', ['build', '-o', bctl, '.'], { cwd: cliDir, timeout: 200_000, stdio: 'pipe' });
  const repo = join(work, 'shop-api');
  mkdirSync(repo);
  execFileSync('git', ['init', '-q', repo]);
  agent = join(work, 'claude');
  writeFileSync(agent, `#!/bin/bash
cd '${repo}'
printf '\\033]7;file://%s\\033\\\\\\033]0;Refund rounding\\007' '${repo}'
"${bctl}" activity report --state needs-input --evidence 'Delete the old branch?' >/dev/null
echo agent-ready
exec sleep 600
`);
  chmodSync(agent, 0o755);
});
test.afterAll(async () => {
  await closeAllSessions().catch(() => {});
  if (work) rmSync(work, { recursive: true, force: true });
});

const palette = (page: Page) => page.getByRole('dialog', { name: 'Go to terminal' });
const rows = (page: Page) => palette(page).getByRole('listbox', { name: 'Terminals' }).getByRole('option');

/** The focused terminal is the agent's own. */
async function expectAgentFocused(page: Page): Promise<void> {
  await expect(page.locator(`${ACTIVE} .execution-block`).filter({ hasText: 'agent-ready' }).locator('.xterm-helper-textarea'))
    .toBeFocused({ timeout: 15_000 });
}

test('an agent started in a shell is found by title, project and host, and opened from either list', async ({ page }) => {
  test.setTimeout(180_000);
  await closeAllSessions();
  await page.goto('/?auto-session');
  await waitForRestoreSettled(page);
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
  await textarea(page).fill(`/x ${agent}`);
  await textarea(page).press('Enter');
  await expect(page.locator(`${ACTIVE} .execution-block`).filter({ hasText: 'agent-ready' })).toBeVisible({ timeout: 60_000 });
  await addDesktop(page);

  await runLeader(page, 'view', 'goto:open');
  const search = palette(page).getByLabel('Search terminals');
  const computer = hostname().split('.')[0];
  for (const words of ['refund', 'shop-api', `rounding ${computer}`]) {
    await search.fill(words);
    await expect(rows(page).first(), words).toContainText('Refund rounding', { timeout: 15_000 });
  }
  await search.press('Enter');
  await expect(palette(page)).toHaveCount(0);
  await expectAgentFocused(page);

  await runLeader(page, 'desktop', 'desktop:overview');
  const row = page.locator('.desktop-card .card-process').filter({ hasText: 'Refund rounding' });
  await expect(row).toContainText('shop-api');
  await expect(row).toContainText('Needs input');
  await row.click();
  await expectAgentFocused(page);
});
