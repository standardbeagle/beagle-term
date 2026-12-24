// e2e: linux
/**
 * What the window itself writes, for a person who is not in the host's zone and does not write numbers the US way: a
 * folder listing's dates and sizes in India, and the clock chosen in Settings applied to what is already on screen.
 * `formats.test.ts` pins every form; only this proves that a listing made on a host is said the reader's way.
 */
import { test, expect } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, gotoApp, openSettings, runCommand } from '../fixtures';

test.use({ locale: 'en-IN', timezoneId: 'Asia/Kolkata' });

test('a listing says its dates and sizes the way the person looking does, and follows a changed clock', async ({ page }) => {
  test.setTimeout(120_000);
  await gotoApp(page);
  await runCommand(page, [
    `$d = Join-Path ([IO.Path]::GetTempPath()) "wformats_${randomUUID().slice(0, 8)}"`,
    'New-Item -ItemType Directory -Path $d -Force | Out-Null',
    '[IO.File]::WriteAllBytes((Join-Path $d "report.bin"), [byte[]]::new(1234567))',
    '[IO.File]::SetLastWriteTimeUtc((Join-Path $d "report.bin"), [DateTime]::new(2026, 12, 21, 19, 55, 0, [DateTimeKind]::Utc))',
    'Get-ChildItem $d -File',
  ].join('; '));
  const listing = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) [data-testid="file-listing"]').last();
  await expect(listing).toBeVisible({ timeout: 30_000 });

  // 19:55 UTC on the 21st is the 22nd in India.
  const date = listing.locator('[title*="2026"]').filter({ hasText: /^22 Dec/ }).first();
  await expect(date).toBeVisible();
  await expect(date).toHaveAttribute('title', /22 Dec,? 2026.*1:25\s?am.*(IST|GMT\+5:30)/i);

  // The columns view's details pane says the exact size.
  await listing.locator('[data-file-mode-button="columns"]').click();
  await listing.locator('.pitem', { hasText: 'report.bin' }).click();
  await expect(listing.locator('.fl-pane.details')).toContainText('12,34,567 bytes');
  await listing.locator('[data-file-mode-button="long"]').click();

  await openSettings(page);
  await page.getByRole('button', { name: /General/ }).click();
  await page.getByRole('radiogroup', { name: 'Clock' }).getByRole('radio', { name: '24-hour' }).click();
  await page.keyboard.press('Escape');
  await expect(date).toHaveAttribute('title', /22 Dec,? 2026.*01:25.*(IST|GMT\+5:30)/i);
});

test.afterEach(async ({ page }) => {
  // The choice is kept by the backend, which the next spec shares.
  await page.evaluate(async () => {
    const m = await import(/* @vite-ignore */ '/src/lib/stores/viewer-formats.svelte.ts' as string);
    m.formatClock.reset();
  });
  await closeAllSessions();
});
