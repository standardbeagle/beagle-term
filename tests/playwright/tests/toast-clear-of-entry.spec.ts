// e2e: linux
/**
 * A notification that waits for the user never lies over the command bar.
 *
 * "Connection failed" stays until it is closed. In the window's lower right corner it covered the right end of the
 * command bar, so a press on Cancel in the bar's question ("Last cd failed. Start … anyway?") hit the notification
 * and nothing happened.
 */
import { chmodSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand, closeDockedProcesses } from '../fixtures';
import { LEADER, leaderMenu } from '../fixtures/leader';

const ACTIVE = '.desktop-content:not(.hidden)';
const bar = (page: Page) => page.locator(`${ACTIVE} .command-input`);
const toast = (page: Page) => page.locator('.toast-container .toast');

/** The notification a failed connect leaves, as long as a real one. */
async function connectionFailed(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const m = (await import('/src/lib/stores/notifications.svelte.ts' as string)) as {
      notificationStore: { showToast(title: string, message: string, severity: string, opts: object): void };
    };
    m.notificationStore.showToast('Connection failed',
      'deploy@build-farm-eu-west-1.example.invalid: Connection to build-farm-eu-west-1.example.invalid failed: the name '
      + 'could not be resolved. Check the host name, or add it to your SSH configuration.',
      'error', { demand: 'Decide', groupKey: 'connection:failed' });
  });
  await expect(toast(page)).toBeVisible();
}

async function inputPosition(page: Page, at: 'top' | 'bottom'): Promise<void> {
  await page.evaluate(async (position) => {
    const m = (await import('/src/lib/stores/settings.svelte.ts' as string)) as { settingsStore: { setInputPosition(p: string): void } };
    m.settingsStore.setInputPosition(position);
  }, at);
}

async function dismissAll(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const m = (await import('/src/lib/stores/notifications.svelte.ts' as string)) as { notificationStore: { dismissAll(): void } };
    m.notificationStore.dismissAll();
  });
}

/** The notification and `other` (the bar) share no pixel, once both have come to rest. */
async function expectClear(page: Page, when: string, other: Locator = bar(page)): Promise<void> {
  await expect.poll(async () => {
    const b = await other.boundingBox();
    const t = await toast(page).boundingBox();
    if (!b || !t) return 'not drawn';
    const across = Math.min(b.x + b.width, t.x + t.width) - Math.max(b.x, t.x);
    const down = Math.min(b.y + b.height, t.y + t.height) - Math.max(b.y, t.y);
    return across > 0 && down > 0 ? `covers ${Math.round(down)}px` : 'clear';
  }, { message: when, timeout: 5_000 }).toBe('clear');
}

test.describe('a notification that waits keeps clear of the command bar', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });
  test.afterEach(async ({ localPage: page }) => {
    await dismissAll(page).catch(() => {});
    await inputPosition(page, 'bottom').catch(() => {});
    await page.setViewportSize({ width: 1280, height: 720 });
    await closeDockedProcesses(page).catch(() => {});
  });

  test('Cancel in the launch question can be pressed while it is open', async ({ localPage: page, tempDir }) => {
    test.setTimeout(90_000);
    const program = join(tempDir.path, 'fakeprog');
    writeFileSync(program, '#!/bin/sh\nsleep 600\n');
    chmodSync(program, 0o755);

    await connectionFailed(page);
    await expectClear(page, 'over the idle bar');

    await runCommand(page, 'cd /bt-no-such-folder-toast');
    await expect(bar(page).getByTestId('command-failed')).toBeVisible({ timeout: 10_000 });
    await expectClear(page, "over the bar with a failed command's line");

    await textarea(page).fill(program);
    await textarea(page).press('Enter');
    const question = bar(page).getByTestId('launch-confirm');
    await expect(question).toBeVisible({ timeout: 30_000 });
    await expectClear(page, 'over the bar with its question');

    await question.getByTestId('launch-confirm-cancel').click({ timeout: 5_000 });
    await expect(question).toHaveCount(0, { timeout: 10_000 });
    await expect(toast(page), 'the notification still waits for the user').toBeVisible();
  });

  test('in a narrow and in a short window', async ({ localPage: page }) => {
    await connectionFailed(page);
    for (const [width, height] of [[1280, 720], [640, 900], [900, 420]]) {
      await page.setViewportSize({ width, height });
      await expectClear(page, `${width} x ${height}`);
      await expect(toast(page).getByRole('button', { name: 'Dismiss notification' })).toBeInViewport();
    }
  });

  test('after the bar moves without changing size, as when two panes are swapped', async ({ localPage: page }) => {
    await connectionFailed(page);
    await expectClear(page, 'over the bar');
    const move = (px: number) => bar(page).evaluate((el: HTMLElement, by) => {
      el.style.position = 'relative';
      el.style.bottom = `${by}px`;
    }, px);
    try {
      await move(60);
      await expectClear(page, 'after a move up');
      await move(25);
      await expectClear(page, 'after a move down');
    } finally {
      await bar(page).evaluate((el: HTMLElement) => { el.style.position = ''; el.style.bottom = ''; });
    }
  });

  test("beside the leader's menu, with the command bar at the top", async ({ localPage: page }) => {
    await inputPosition(page, 'top');
    await connectionFailed(page);
    await expectClear(page, 'the bar at the top');

    await textarea(page).focus();
    await page.keyboard.press(LEADER);
    await expect(leaderMenu(page)).toBeVisible({ timeout: 5_000 });
    await expectClear(page, 'the bar, with the menu open');
    await expectClear(page, 'the menu', leaderMenu(page));

    await page.keyboard.press('Escape');
    await expect(leaderMenu(page)).toHaveCount(0);
    await expectClear(page, 'the bar, after the menu');
  });
});
