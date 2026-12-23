// e2e: linux
/**
 * Dates and times as the person looking reads them, end to end: a browser in India (another zone and clock than the
 * host's) reports them on connect, a terminal opened on the host gets them, and a choice made in Settings shows at once
 * and reaches the next terminal.
 *
 * The units pin each seam (formats.test.ts, FormatsRelayTests, ViewerFormatsBookTests). Only this proves that the page's
 * report crosses the backend to the daemon that opens the terminal.
 */
import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, gotoApp, openSettings, textarea } from '../fixtures';

test.use({ locale: 'en-IN', timezoneId: 'Asia/Kolkata' });

/** What the host's program is told, printed by one opened now. */
async function toldTo(page: Page, tag: string): Promise<string> {
  await textarea(page).fill(`/x sh -c 'echo ${tag}=$BEAGLE_LOCALE,$BEAGLE_TIME_ZONE,$BEAGLE_HOUR_CYCLE,TZ:$TZ.; sleep 2'`);
  await textarea(page).press('Enter');
  const read = () => page.evaluate((t) => {
    for (const el of document.querySelectorAll('.desktop-content:not(.hidden) .inline-pty .xterm')) {
      const buffer = (el as HTMLElement & {
        __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } };
      }).__beagleXterm?.buffer.active;
      for (let i = 0; buffer && i < buffer.length; i++) {
        const line = buffer.getLine(i)?.translateToString(true) ?? '';
        if (line.startsWith(`${t}=`)) return line.slice(t.length + 1);
      }
    }
    return '';
  }, tag);
  await expect.poll(read, { timeout: 30_000 }).not.toBe('');
  return read();
}

test('a host writes for the person looking: their zone and clock, and what they choose in Settings', async ({ page }) => {
  test.setTimeout(180_000);
  await gotoApp(page);
  await textarea(page).click();

  await expect.poll(() => toldTo(page, `a${Math.random().toString(36).slice(2, 7)}`), { timeout: 60_000 })
    .toBe('en-IN,Asia/Kolkata,h12,TZ:.');

  await openSettings(page);
  await page.getByRole('button', { name: /General/ }).click();
  const example = page.getByTestId('settings-format-example');
  await expect(example).toContainText(/\b(am|pm)\b.*(IST|GMT\+5:30)/i);

  await page.getByRole('radiogroup', { name: 'Clock' }).getByRole('radio', { name: '24-hour' }).click();
  await expect(example).not.toContainText(/\b(am|pm)\b/i);
  const zone = page.getByTestId('settings-format-zone');
  await zone.fill('Mars/Base');
  await zone.press('Tab');
  await expect(page.getByText('Not a known time zone.')).toBeVisible();
  await expect(example).toContainText(/IST|GMT\+5:30/);
  await zone.fill('Asia/Kathmandu');
  await zone.press('Tab');
  await expect(example).toContainText('GMT+5:45');
  await page.keyboard.press('Escape');
  await expect(page.getByRole('dialog', { name: 'Settings' })).toHaveCount(0);

  await expect.poll(() => toldTo(page, `b${Math.random().toString(36).slice(2, 7)}`), { timeout: 60_000 })
    .toBe('en-IN,Asia/Kathmandu,h23,TZ:.');
});

test.afterEach(async ({ page }) => {
  // The choices are kept by the backend, which the next spec shares.
  await page.evaluate(async () => {
    const m = await import(/* @vite-ignore */ '/src/lib/stores/viewer-formats.svelte.ts' as string);
    m.formatClock.reset();
    m.formatTimeZone.reset();
  });
  await closeAllSessions();
});
