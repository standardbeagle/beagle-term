// e2e: linux
/**
 * Usage statistics consent (docs/privacy/telemetry.md): the card appears after the first task, shows the exact
 * payload, and a "No thanks" is remembered across a reload — the card does not come back, and
 * Settings › Privacy says the statistics are off. Its X closes it for good and is no answer.
 *
 * The E2E backend is a development build, so statistics are off and the card never shows on its own.
 * The spec asks the backend's E2E hook (`telemetry:e2eReset`, BEAGLE_E2E_TELEMETRY_HOOK) to forget the
 * answer (and the first task) and run in dry-run, which runs the whole consent flow and never touches the network.
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { addDesktop, openSettings, resetAppState } from '../fixtures';
import { shoot } from '../fixtures/pictures';

test.describe.configure({ mode: 'serial' });

async function rpc(page: Page, method: string, payload: Record<string, unknown> = {}): Promise<{ ok: boolean; value?: any; error?: string }> {
  return page.evaluate(async ({ method, payload }) => {
    const m = (await import('/src/lib/stores/rpc.ts' as string)) as {
      tryRequest(m: string, p: Record<string, unknown>, o?: { timeoutMs?: number }): Promise<
        { ok: true; value: unknown } | { ok: false; error: { message: string } }>;
    };
    const r = await m.tryRequest(method, payload, { timeoutMs: 30_000 });
    return r.ok ? { ok: true, value: r.value } : { ok: false, error: r.error.message };
  }, { method, payload });
}

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// Whatever happened, leave the instance answered: a card left asking would sit in the corner of every later spec.
test.afterAll(async ({ localPage }) => {
  await rpc(localPage, 'telemetry:decide', { allow: false });
});

test('the card appears once, after the first command has finished, previews the exact payload, and No thanks is remembered', async ({ localPage: page }, testInfo) => {
  const reset = await rpc(page, 'telemetry:e2eReset');
  test.skip(!reset.ok, `this backend has no telemetry E2E hook: ${reset.error}`);
  expect(reset.value.mode).toBe('ask');
  expect(reset.value.dryRun).toBe(true);

  const card = page.getByTestId('telemetry-consent');
  await addDesktop(page);
  await expect(page.locator('.desktop-content:not(.hidden) [data-testid="start-page"]')).toBeVisible();
  await page.waitForTimeout(1_000);
  await expect(card, 'the question shows before anything was run').toHaveCount(0);

  // A command that failed is not the first task, and neither is one that has printed and still runs.
  const input = page.locator('.desktop-content:not(.hidden) .command-input textarea').first();
  const output = page.locator('.desktop-content:not(.hidden) .output-block');
  await input.fill('Write-Error did-not-work');
  await input.press('Enter');
  await expect(page.locator('.desktop-content:not(.hidden)').getByTestId('command-failed')).toBeVisible({ timeout: 15_000 });
  await input.fill("Write-Output still-running; Start-Sleep -Seconds 3; Write-Output now-done");
  await input.press('Enter');
  await expect(output.getByText('still-running', { exact: true })).toBeVisible({ timeout: 15_000 });
  await page.waitForTimeout(1_000);
  await expect(card, 'the question shows while the first command still runs').toHaveCount(0);
  await expect(output.getByText('now-done', { exact: true })).toBeVisible({ timeout: 15_000 });
  await expect(card).toBeVisible({ timeout: 10_000 });
  await expect(card.getByRole('heading', { name: 'Help improve BeagleTerm?' })).toBeVisible();
  await expect(card.getByTestId('telemetry-never-list')).toContainText('File names');
  await page.screenshot({ path: testInfo.outputPath('telemetry-card.png') });

  // The preview is the real payload: it parses, and it is the schema's shape with nothing else in it.
  await card.getByTestId('telemetry-preview-toggle').click();
  const pre = card.getByTestId('telemetry-preview');
  await expect(pre).toBeVisible();
  const payload = JSON.parse((await pre.textContent()) ?? '');
  expect(payload.schema).toBe(1);
  expect(payload.installId).toMatch(/^[0-9a-f]{32}$/);
  expect(payload.day).toMatch(/^\d{4}-\d{2}-\d{2}$/);
  expect(Object.keys(payload.app).sort()).toEqual(['arch', 'channel', 'install', 'os', 'osVersion', 'version']);
  for (const key of Object.keys(payload)) expect(['schema', 'installId', 'day', 'app', 'features', 'perf', 'errors']).toContain(key);
  // However short the window, the answers stay on screen: the text scrolls, the buttons do not.
  await expect(card.getByTestId('telemetry-allow')).toBeInViewport();
  await expect(card.getByTestId('telemetry-decline')).toBeInViewport();
  await page.screenshot({ path: testInfo.outputPath('telemetry-card-preview.png') });

  await card.getByTestId('telemetry-decline').click();
  await expect(card).toHaveCount(0);

  // Remembered: a reload asks the backend again, and it says off.
  await page.reload();
  await expect(page.locator('textarea').first()).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  const status = await rpc(page, 'telemetry:status');
  expect(status.ok).toBe(true);
  expect(status.value.mode).toBe('off');
  expect(status.value.installId).toBeNull();          // no id is ever made for a no
  await page.waitForTimeout(1_000);
  await expect(page.getByTestId('telemetry-consent')).toHaveCount(0);

  // Settings › Privacy shows it off, and the switch can change it.
  await openSettings(page);
  await page.getByRole('navigation', { name: 'Settings categories' }).getByRole('button', { name: /Privacy/ }).click();
  const row = page.getByRole('switch', { name: 'Send usage statistics' });
  await expect(row).toHaveAttribute('aria-checked', 'false');
  await page.screenshot({ path: testInfo.outputPath('telemetry-settings.png') });
  await page.getByRole('button', { name: 'Close settings' }).click();
});

test('the X closes the card in one press, is no answer, and Settings still takes a yes', async ({ localPage: page }) => {
  const reset = await rpc(page, 'telemetry:e2eReset');
  test.skip(!reset.ok, `this backend has no telemetry E2E hook: ${reset.error}`);
  const card = page.getByTestId('telemetry-consent');
  await addDesktop(page);
  const input = page.locator('.desktop-content:not(.hidden) .command-input textarea').first();
  await input.fill('Write-Output first-task');
  await input.press('Enter');
  await expect(card).toBeVisible({ timeout: 15_000 });
  await shoot(page, 'statistics-card');
  const x = card.getByRole('button', { name: 'Close', exact: true });
  await expect(x).toHaveAttribute('data-panel-close', '');
  await x.click();
  await expect(card).toHaveCount(0);

  // Neither a yes nor a no, and nothing was sent or made to send with.
  const closed = await rpc(page, 'telemetry:status');
  expect(closed.value).toMatchObject({ mode: 'ask', closed: true, askNow: false, installId: null, decidedAt: null, queued: 0 });
  expect((await rpc(page, 'telemetry:log')).value.entries).toEqual([]);

  // It does not come back: not after another task, and not after a reload.
  await input.fill('Write-Output second-task');
  await input.press('Enter');
  await expect(page.locator('.desktop-content:not(.hidden) .output-block').getByText('second-task', { exact: true })).toBeVisible({ timeout: 15_000 });
  await page.reload();
  await expect(page.locator('textarea').first()).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await page.waitForTimeout(1_000);
  await expect(card).toHaveCount(0);

  // Settings shows it off, and takes a yes and then a no.
  await openSettings(page);
  await page.getByRole('navigation', { name: 'Settings categories' }).getByRole('button', { name: /Privacy/ }).click();
  const row = page.getByRole('switch', { name: 'Send usage statistics' });
  await expect(row).toHaveAttribute('aria-checked', 'false');
  for (const [checked, mode] of [['true', 'on'], ['false', 'off']]) {
    await row.click();
    await expect(row).toHaveAttribute('aria-checked', checked);
    expect((await rpc(page, 'telemetry:status')).value.mode).toBe(mode);
  }
  await page.getByRole('button', { name: 'Close settings' }).click();
});

test('the card covers no part of the command bar, at any width, and takes no room from it', async ({ localPage: page }) => {
  const reset = await rpc(page, 'telemetry:e2eReset');
  test.skip(!reset.ok, `this backend has no telemetry E2E hook: ${reset.error}`);
  const card = page.getByTestId('telemetry-consent');
  const bar = page.locator('.desktop-content:not(.hidden) .command-input');
  await addDesktop(page);
  const input = bar.locator('textarea').first();
  await input.fill('Write-Output first-task');
  await input.press('Enter');
  await expect(card).toBeVisible({ timeout: 15_000 });

  /** Both on screen, no pixel shared, and the whole card inside the window. */
  const expectClear = (when: string) => expect.poll(async () => {
    const [b, c] = [await bar.boundingBox(), await card.boundingBox()];
    if (!b || !c) return 'not drawn';
    const { width, height } = page.viewportSize()!;
    if (c.x < 0 || c.y < 0 || c.x + c.width > width || c.y + c.height > height) return `leaves the window: ${JSON.stringify(c)}`;
    const across = Math.min(b.x + b.width, c.x + c.width) - Math.max(b.x, c.x);
    const down = Math.min(b.y + b.height, c.y + c.height) - Math.max(b.y, c.y);
    return across > 0 && down > 0 ? `covers ${Math.round(across)} x ${Math.round(down)} px` : 'clear';
  }, { message: when, timeout: 5_000 }).toBe('clear');
  const inputPosition = (at: 'top' | 'bottom') => page.evaluate(async (at) => {
    const m = (await import('/src/lib/stores/settings.svelte.ts' as string)) as { settingsStore: { setInputPosition(p: string): void } };
    m.settingsStore.setInputPosition(at);
  }, at);

  const before = page.viewportSize()!;
  try {
    for (const [width, height] of [[1280, 720], [1024, 768], [390, 844]]) {
      await page.setViewportSize({ width, height });
      for (const at of ['top', 'bottom'] as const) {
        await inputPosition(at);
        await expectClear(`${width} px wide, bar at the ${at}`);
        await input.fill('1\n2\n3\n4\n5\n6');
        await expectClear(`${width} px wide, bar at the ${at}, a command of six lines`);
        await input.fill('');
        await card.getByTestId('telemetry-preview-toggle').click();
        await expect(card.getByTestId('telemetry-preview')).toBeVisible();
        await expectClear(`${width} px wide, bar at the ${at}, with the preview open`);
        await expect(card.getByTestId('telemetry-allow')).toBeInViewport({ ratio: 1 });
        await card.getByTestId('telemetry-preview-toggle').click();
      }
      await expectClear(`${width} px wide`);
      await shoot(page, `statistics-card-${width}`);
    }
    // At 390 px the text is longer than its room: it fades out at the lower edge until the keyboard has scrolled to its end.
    const text = card.getByTestId('telemetry-text');
    const fades = () => card.locator('.actions').evaluate((el) => getComputedStyle(el, '::before').content !== 'none');
    const hidden = () => text.evaluate((el) => Math.round(el.scrollHeight - el.clientHeight - el.scrollTop));
    expect(await hidden(), 'text below the edge').toBeGreaterThan(1);
    expect(await fades(), 'the text fades out while there is more').toBe(true);
    await card.getByRole('button', { name: 'Close', exact: true }).focus();
    await page.keyboard.press('Tab');
    await expect(text).toBeFocused();
    await page.keyboard.press('End');
    await expect.poll(hidden, { message: 'End scrolls to the last line' }).toBeLessThanOrEqual(1);
    await expect.poll(fades, { message: 'nothing fades at the end' }).toBe(false);
    // It lies over the page and is no row between the output and the bar: the bar stays where it is without it.
    await page.setViewportSize({ width: 1280, height: 720 });
    // The left column widens again over a moment, and the bar moves with it: measured once it has come to rest.
    let withCard = await bar.boundingBox();
    await expect.poll(async () => {
      const earlier = withCard;
      await page.waitForTimeout(300);
      withCard = await bar.boundingBox();
      return JSON.stringify(withCard) === JSON.stringify(earlier);
    }, { message: 'the bar comes to rest at 1280 px' }).toBe(true);
    await expectClear('back at 1280 px');
    await card.getByRole('button', { name: 'Close', exact: true }).click();
    await expect(card).toHaveCount(0);
    expect(await bar.boundingBox()).toEqual(withCard);
  } finally {
    await inputPosition('bottom');
    await page.setViewportSize(before);
  }
});

test('Send feedback opens from Settings, shows the message it would send, and Cancel sends nothing', async ({ localPage: page }, testInfo) => {
  await openSettings(page);
  await page.getByRole('navigation', { name: 'Settings categories' }).getByRole('button', { name: /General/ }).click();
  await page.getByTestId('settings-send-feedback').click();
  const dialog = page.getByTestId('feedback-dialog');
  await expect(dialog).toBeVisible({ timeout: 10_000 });

  await dialog.getByTestId('feedback-text').fill('The tab bar could show the host name.');
  await dialog.getByTestId('feedback-diagnostics').check();
  // The preview is the reviewed message: the user's words and the diagnostics, nothing else.
  await expect.poll(async () => (await dialog.getByTestId('feedback-preview').textContent()) ?? '', { timeout: 10_000 })
    .toContain('The tab bar could show the host name.');
  const message = JSON.parse((await dialog.getByTestId('feedback-preview').textContent()) ?? '');
  expect(Object.keys(message.diagnostics.app).sort()).toEqual(['arch', 'channel', 'install', 'os', 'osVersion', 'version']);
  expect(message.installId).toBeUndefined();
  await expect(dialog.getByTestId('feedback-send')).toBeInViewport();
  await page.screenshot({ path: testInfo.outputPath('feedback-dialog.png') });

  await dialog.getByRole('button', { name: 'Cancel' }).click();
  await expect(dialog).toHaveCount(0);
});
