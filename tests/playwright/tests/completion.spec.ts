import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, phantomText, completionDropdown } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('phantom text or dropdown appears after Tab on partial command', async ({ localPage: page }) => {
  // Write-Output is commonly unambiguous but we accept either outcome
  await textarea(page).fill('Write-Out');
  await textarea(page).press('Tab');

  // Either the phantom text span is visible OR the dropdown appeared
  await expect(phantomText(page).or(completionDropdown(page))).toBeVisible({ timeout: 10_000 });
});

test('dropdown appears for Get-ChildItem - with multiple parameter completions', async ({ localPage: page }) => {
  await textarea(page).fill('Get-ChildItem -');
  await textarea(page).press('Tab');

  // Parameter completions are cached metadata — dropdown must appear quickly
  await expect(completionDropdown(page)).toBeVisible({ timeout: 10_000 });
});

test('a blur just before Tab does not close the dropdown Tab opened', async ({ localPage: page }) => {
  // Blur starts a 150ms grace timer that hides the dropdown. It used to outlive a refocus, so a
  // blur-refocus-Tab inside that window opened the dropdown and then closed it: phantom text
  // with no list. resetAppState blurs the input on its way out, which made the test above fail
  // about one run in six.
  const ta = textarea(page);
  await ta.fill('Get-ChildItem -');
  await ta.evaluate((el: HTMLTextAreaElement) => { el.blur(); el.focus(); });
  await ta.press('Tab');

  await expect(completionDropdown(page)).toBeVisible({ timeout: 10_000 });
  // Past the grace period, it is still open.
  await page.waitForTimeout(400);
  await expect(completionDropdown(page)).toBeVisible();
});

test('Escape dismisses dropdown and preserves textarea content', async ({ localPage: page }) => {
  await textarea(page).fill('Get-ChildItem -');
  await textarea(page).press('Tab');

  // Wait for dropdown to appear before pressing Escape
  await expect(completionDropdown(page)).toBeVisible({ timeout: 10_000 });

  await textarea(page).press('Escape');

  await expect(completionDropdown(page)).not.toBeVisible({ timeout: 2_000 });
  // The typed text must still be in the textarea
  await expect(textarea(page)).toHaveValue('Get-ChildItem -');
});
