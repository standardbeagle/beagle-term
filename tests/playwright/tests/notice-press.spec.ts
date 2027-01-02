// e2e: linux
/**
 * Pressing Trust on a project's config notice shows that it was accepted: in the desktop window the notice says what was saved
 * and then goes by itself; on the phone the page says it. The notice is the session server's own, about a real checkout.
 *
 * Screenshots of both are written to this test's output directory.
 */
import { execFileSync } from 'node:child_process';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { devices, type Page, type TestInfo } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeDockedProcesses, desktopSidebar, resetAppState } from '../fixtures/index';

const TITLE = "Trust this project's BeagleTerm config?";
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

test.afterEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

/** A checkout that ships a config, with a terminal in it: the session server asks about it. */
async function checkout(page: Page, dir: string): Promise<void> {
  mkdirSync(join(dir, '.beagleterm'), { recursive: true });
  execFileSync('git', ['init', '-q', dir]);
  writeFileSync(join(dir, '.beagleterm', 'demo.kdl'), 'recognizer "demo" {\n  match "demo" "check"\n  kind "test"\n  parser "generic"\n}\n');
  await page.evaluate(async (cwd) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null };
    };
    const rpc = (await import('/src/lib/stores/messages.ts' as string)) as { send: (t: string, p: unknown) => void };
    const sessionManagerId = ds.desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
    if (!sessionManagerId) throw new Error('no session manager on the active desktop');
    rpc.send('process:spawn', { sessionManagerId, command: 'pwsh', args: ['-NoLogo', '-NoProfile'], cwd, cols: 100, rows: 30, correlationId: crypto.randomUUID(), usePty: true });
  }, dir);
}

async function shoot(page: Page, info: TestInfo, name: string): Promise<void> {
  const path = info.outputPath(`${name}.png`);
  await page.screenshot({ path });
  await info.attach(name, { path, contentType: 'image/png' });
}

test('Trust says that it was saved, in the window and on the phone', async ({ localPage: page, tempDir, browser, baseURL }, info) => {
  test.setTimeout(180_000);
  await resetAppState(page);

  await test.step('the window', async () => {
    await checkout(page, tempDir.file('sample-app'));
    const sidebar = desktopSidebar(page);
    await sidebar.locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
    const card = sidebar.getByTestId('inbox-needs').locator('.card').filter({ hasText: TITLE }).filter({ hasText: 'sample-app' });
    await expect(card).toHaveCount(1, { timeout: 60_000 });
    await card.locator('.body').click();
    const column = page.getByTestId('notice-column').filter({ hasText: TITLE });
    await column.getByRole('button', { name: 'Trust', exact: true }).click();
    await expect(column.getByTestId('post-accepted')).toContainText('Trusted: sample-app. This is saved, and its results now show in Checks.');
    // Seen without scrolling, however long the notice's text is.
    await expect(column.getByTestId('post-accepted')).toBeInViewport({ ratio: 1 });
    await expect(column.getByRole('button', { name: 'Trust', exact: true })).toHaveCount(0);
    // Handled: it asks for nobody, and the text that asked is gone.
    await expect(column).not.toContainText('Needs you');
    await expect(column).not.toContainText('ignored until you trust it');
    const listed = sidebar.getByTestId('project-notice').filter({ hasText: TITLE });
    await expect(listed).toHaveCount(1);
    await expect(listed).not.toContainText('Needs you');
    // The list's filter button lies over that corner: neither covers the other.
    const [filter, close] = await Promise.all([sidebar.getByTestId('rail-filter-button').boundingBox(), sidebar.getByRole('button', { name: 'Close notices' }).boundingBox()]);
    expect(close!.x + close!.width).toBeLessThanOrEqual(filter!.x);
    await shoot(page, info, 'trusted-window');
    await expect(column).toHaveCount(0, { timeout: 10_000 });
    await expect(card).toHaveCount(0);
  });

  await test.step('the phone', async () => {
    await checkout(page, tempDir.file('sample-site'));
    const context = await browser.newContext({ ...iphone, baseURL });
    try {
      const phone = await context.newPage();
      await phone.goto('/m/');
      const row = phone.getByTestId('mobile-section-needs').getByTestId('mobile-row').filter({ hasText: TITLE }).filter({ hasText: 'sample-site' });
      await expect(row).toHaveCount(1, { timeout: 60_000 });
      await row.getByRole('button', { name: 'Trust', exact: true }).tap();
      await expect(phone.getByTestId('mobile-accepted')).toContainText('Trusted: sample-site. This is saved');
      await shoot(phone, info, 'trusted-phone');
      await expect(row).toHaveCount(0);
      await expect(phone.getByTestId('mobile-accepted')).toHaveCount(0, { timeout: 10_000 });
    } finally {
      await context.close();
    }
  });
});
