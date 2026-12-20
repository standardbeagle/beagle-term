/**
 * A start-up file that does not arrive must not leave a blank page (docs/features/page-load.md).
 *
 * The browser drops every request in flight when the computer's network changes. Here one module's requests are
 * failed on purpose, in a real browser, because only a real one shows whether asking again for a module works.
 */
import { test, expect, type Page } from '@playwright/test';
import { textarea } from '../fixtures';

const MODULE = /\/src\/lib\/stores\/desktop\.svelte\.ts(\?|$)/;

/** Fails the first `times` requests for `url`; counts them, and the page's loads. */
async function failing(page: Page, url: RegExp, times: number) {
  const seen = { asked: 0, loads: 0, left: times };
  page.on('framenavigated', (f) => { if (f === page.mainFrame()) seen.loads++; });
  await page.route(url, (route) => {
    seen.asked++;
    return seen.left-- > 0 ? route.abort('connectionreset') : route.continue();
  });
  return seen;
}

const ready = (page: Page) => expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

test.describe('a start-up file that does not arrive', () => {
  test('is asked for again, and the page starts without a reload', async ({ page }) => {
    const seen = await failing(page, MODULE, 2);
    await page.goto('/?auto-session');
    await ready(page);
    expect(seen.asked).toBe(3);
    expect(seen.loads).toBe(1);
  });

  test('after the retries the page reloads once', async ({ page }) => {
    const seen = await failing(page, MODULE, 4);
    await page.goto('/?auto-session');
    await ready(page);
    expect(seen.loads).toBe(2);
    await expect(page.locator('#load-guard')).toHaveCount(0);
  });

  test('then the page says so, with a Reload button; it never loops', async ({ page }) => {
    test.setTimeout(90_000);
    const seen = await failing(page, MODULE, Infinity);
    await page.goto('/?auto-session');
    const told = page.locator('#load-guard');
    await expect(told).toContainText('could not load', { timeout: 30_000 });
    expect(seen.loads).toBe(2);
    // Online again: one more reload by itself, and no other after it.
    await page.evaluate(() => { window.dispatchEvent(new Event('online')); });
    await expect.poll(() => seen.loads).toBe(3);
    await expect(told).toBeVisible({ timeout: 30_000 });
    await page.evaluate(() => { window.dispatchEvent(new Event('online')); });
    await page.waitForTimeout(6_000);
    expect(seen.loads).toBe(3);
    // The user's own reload, with the network back.
    seen.left = 0;
    await told.getByRole('button', { name: 'Reload' }).click();
    await ready(page);
  });

  test('on the phone page too', async ({ page }) => {
    const seen = await failing(page, /\/src\/mobile\/MobileApp\.svelte(\?|$)/, 2);
    await page.goto('/m/');
    await expect(page.locator('#app > *').first()).toBeVisible({ timeout: 30_000 });
    expect(seen.loads).toBe(1);
  });

  test('a part loaded later (the editor, Markdown) is asked for again', async ({ page }) => {
    await page.goto('/?auto-session');
    await ready(page);
    for (const [part, loader] of [['FileEditor.svelte', 'loadFileEditor'], ['viewers/MarkdownViewer.svelte', 'loadMarkdownViewer']] as const) {
      const seen = await failing(page, new RegExp(`/src/lib/components/${part.replace('.', '\\.')}(\\?|$)`), 2);
      const loaded = await page.evaluate(async (name) => {
        const url = '/src/lib/components/lazy-components.ts';
        const parts = (await import(url)) as Record<string, () => Promise<{ default: unknown }>>;
        return typeof (await parts[name]()).default;
      }, loader);
      expect(loaded).toBe('function');
      expect(seen.asked).toBe(3);
    }
  });
});
