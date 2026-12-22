// e2e: linux
/**
 * Bash mode: Tab completes paths as bash completes them. The daemon answers a bash-mode path word with ps-bash's
 * readline-style completion (BashModeCompletion), and the bar's Tab acts as readline's: one match goes in, several
 * insert what they share and list. Its own spec because completion.spec.ts runs on Windows only, where `/usr` is missing.
 */
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { resetAppState, textarea, completionDropdown } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function ensureBashMode(page: Page): Promise<void> {
  const toggle = page.locator('.desktop-content:not(.hidden) .mode-toggle').first();
  if (await toggle.count() && !(await toggle.evaluate((el) => el.classList.contains('bash-active')))) await toggle.click();
}

test.describe('bash-mode path completion', () => {
  let dir = '';

  test.beforeAll(() => {
    // Forward slashes on every platform: a bash-mode line spells a path that way.
    dir = fs.mkdtempSync(path.join(os.tmpdir(), 'bt-tab-')).replace(/\\/g, '/');
    fs.mkdirSync(path.join(dir, 'my dir'));
    fs.writeFileSync(path.join(dir, 'my dir', 'notes.txt'), '');
    fs.writeFileSync(path.join(dir, 'alpha.txt'), '');
    fs.writeFileSync(path.join(dir, 'alps.txt'), '');
  });

  test.afterAll(() => {
    if (dir) fs.rmSync(dir, { recursive: true, force: true });
  });

  test('ls /us + Tab gives ls /usr/', async ({ localPage: page }) => {
    test.skip(process.platform === 'win32', 'a Linux/macOS root directory');
    await ensureBashMode(page);
    const ta = textarea(page);
    await ta.fill('ls /us');
    await ta.press('Tab');
    await expect(ta).toHaveValue('ls /usr/', { timeout: 10_000 });
  });

  test('a name with a space is escaped and a directory gets a trailing slash', async ({ localPage: page }) => {
    await ensureBashMode(page);
    const ta = textarea(page);
    await ta.fill(`ls ${dir}/my`);
    await ta.press('Tab');
    await expect(ta).toHaveValue(`ls ${dir}/my\\ dir/`, { timeout: 10_000 });
    // The next Tab goes on inside it; a file is followed by a space.
    await ta.press('Tab');
    await expect(ta).toHaveValue(`ls ${dir}/my\\ dir/notes.txt `, { timeout: 10_000 });
  });

  test('several matches insert what they share and open the list', async ({ localPage: page }) => {
    await ensureBashMode(page);
    const ta = textarea(page);
    await ta.fill(`cat ${dir}/a`);
    await ta.press('Tab');
    await expect(ta).toHaveValue(`cat ${dir}/alp`, { timeout: 10_000 });
    await expect(completionDropdown(page)).toBeVisible();
    await expect(completionDropdown(page)).toContainText('alpha.txt');
    await expect(completionDropdown(page)).toContainText('alps.txt');
  });

  test('a path after a redirect completes too', async ({ localPage: page }) => {
    await ensureBashMode(page);
    const ta = textarea(page);
    await ta.fill(`echo hi >${dir}/alph`);
    await ta.press('Tab');
    await expect(ta).toHaveValue(`echo hi >${dir}/alpha.txt `, { timeout: 10_000 });
  });
});
