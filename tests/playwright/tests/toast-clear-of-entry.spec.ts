// e2e: linux
/**
 * A notification that waits for the user never lies over the command bar.
 *
 * "Connection failed" does not fade by itself. In the window's lower right corner it covered the right end of the
 * command bar, so a press on Cancel in the bar's question ("Last cd failed. Start … anyway?") hit the notification
 * and nothing happened.
 *
 * BEAGLE_TOAST_SHOTS=<folder> saves a picture of every situation.
 */
import { chmodSync, mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState, textarea, runCommand, closeDockedProcesses, acpChat, acpChatHeader, acpChatInput, acpChatMessages,
  claudeChat, chatHeader, chatMessages, xtermContainer, focusXterm, localBashUnavailable, statusMenu,
} from '../fixtures';
import { LEADER, leaderMenu } from '../fixtures/leader';

const ACTIVE = '.desktop-content:not(.hidden)';
const bar = (page: Page) => page.locator(`${ACTIVE} .command-input`);
const toast = (page: Page) => page.locator('.toast-container .toast');
/** Where the user types or answers: nothing may lie over these. */
const ENTRIES = '.command-input, .input-area, .acp-permission, .question-card, .permission-card, [data-testid="clipboard-question"]';
const SHOTS = process.env.BEAGLE_TOAST_SHOTS;

/** The notification a failed connect leaves, as long as a real one, once it has slid in. Another `host` is another one. */
async function connectionFailed(page: Page, host = 'build-farm-eu-west-1'): Promise<void> {
  const before = await toast(page).count();
  await page.evaluate(async (name) => {
    const m = (await import('/src/lib/stores/notifications.svelte.ts' as string)) as {
      notificationStore: { showToast(title: string, message: string, severity: string, opts: object): void };
    };
    m.notificationStore.showToast('Connection failed',
      `deploy@${name}.example.invalid: Connection to ${name}.example.invalid failed: the name `
      + 'could not be resolved. Check the host name, or add it to your SSH configuration.',
      'error', { demand: 'Decide', groupKey: `connection:failed:${name}` });
  }, host);
  await expect(toast(page)).toHaveCount(before + 1);
  await toast(page).evaluateAll((all) => Promise.all(all.flatMap((el) => el.getAnimations().map((a) => a.finished))));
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

/**
 * Buttons sticking out of a chat's question card, or with text cut off, in panes 85 and 200 px wide: past the left
 * edge a button can't be scrolled to.
 */
function cutButtons(card: Locator): Promise<string[]> {
  return card.evaluate((el: HTMLElement) => {
    const overlay = el.parentElement!;
    const cut: string[] = [];
    for (const width of [200, 85]) {
      overlay.style.right = 'auto';
      overlay.style.width = `${width}px`;
      const box = el.getBoundingClientRect();
      for (const button of el.querySelectorAll('button')) {
        const { left, right } = button.getBoundingClientRect();
        if (left < box.left || right > box.right || button.scrollWidth > button.clientWidth) cut.push(`${button.textContent?.trim()} at ${width} px`);
      }
    }
    overlay.style.right = overlay.style.width = '';
    return cut;
  });
}

/** What is wrong, in words: a button under a notification, a notification's × under something else, a shared pixel. */
function covered(entrySelector: string): string[] {
  const wrong: string[] = [];
  const stack = document.querySelector<HTMLElement>('.toast-container');
  if (!stack) return ['no notification'];
  const drawn = (el: Element) => {
    const r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0 && getComputedStyle(el).visibility !== 'hidden';
  };
  const at = (el: Element) => {
    const r = el.getBoundingClientRect();
    return document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
  };
  const name = (el: Element) => el.getAttribute('aria-label') ?? el.getAttribute('data-testid') ?? el.textContent?.trim() ?? el.tagName;

  const s = stack.getBoundingClientRect();
  const entries = [...document.querySelectorAll(entrySelector)].filter(drawn);
  if (!entries.length) wrong.push('no entry on screen');
  for (const entry of entries) {
    const e = entry.getBoundingClientRect();
    if (Math.min(e.right, s.right) - Math.max(e.left, s.left) > 0 && Math.min(e.bottom, s.bottom) - Math.max(e.top, s.top) > 0) {
      wrong.push(`the notifications lie over .${entry.classList[0]}`);
    }
    for (const control of entry.querySelectorAll('button, textarea')) {
      if (drawn(control) && at(control)?.closest('.toast-container')) wrong.push(`a notification is over ${name(control)}`);
    }
  }
  const scrolled = stack.scrollTop;
  for (const close of stack.querySelectorAll('[aria-label="Dismiss notification"]')) {
    close.scrollIntoView({ block: 'nearest' });
    if (!close.contains(at(close))) wrong.push(`${at(close)?.className || 'nothing'} is over a notification's ×`);
  }
  stack.scrollTop = scrolled;
  return wrong;
}

/** Every entry on screen, its buttons and every notification's × can be pressed. `picture` names its file. */
async function expectAllFree(page: Page, when: string, picture: string): Promise<void> {
  await expect.poll(() => page.evaluate(covered, ENTRIES), { message: when, timeout: 5_000 }).toEqual([]);
  if (!SHOTS) return;
  mkdirSync(SHOTS, { recursive: true });
  await page.screenshot({ path: join(SHOTS, `toast-${picture}.png`) });
}

test.describe('a notification that waits keeps clear of the command bar', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
    // The page is shared: a notification that waits stays from an earlier spec.
    await dismissAll(localPage);
    await expect(toast(localPage)).toHaveCount(0);
    // And a cd that failed in an earlier test has the next launch ask first.
    await runCommand(localPage, 'cd ~');
  });
  test.afterEach(async ({ localPage: page }) => {
    await dismissAll(page).catch(() => {});
    await inputPosition(page, 'bottom').catch(() => {});
    await page.setViewportSize({ width: 1280, height: 720 });
    await closeDockedProcesses(page).catch(() => {});
  });

  test('every line of the status bar\'s menu can be pressed beside it', async ({ localPage: page }) => {
    await connectionFailed(page);
    await page.getByTestId('status-more').click();
    const menu = page.getByTestId('status-more-menu');
    await expect(menu).toBeVisible();
    const under = await menu.locator('button').evaluateAll((lines) => lines.flatMap((line) => {
      line.scrollIntoView({ block: 'nearest' });
      const r = line.getBoundingClientRect();
      // Both ends and the middle: a notification is narrower than some lines and wider than others.
      const hit = [r.left + 4, r.left + r.width / 2, r.right - 4].every((x) => line.contains(document.elementFromPoint(x, r.top + r.height / 2)));
      return hit ? [] : [line.dataset.testid ?? line.textContent!.trim()];
    }));
    expect(under, 'these lines lie under the notification').toEqual([]);
    await menu.getByTestId('status-menu-env').click({ timeout: 5_000 });
    await expect(page.locator('.env-panel')).toBeVisible();
    await statusMenu(page, 'env');
    await expect(page.locator('.env-panel')).toHaveCount(0);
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

  test('the entry, its buttons and every × are free, wherever the entry is', async ({ localPage: page }) => {
    await connectionFailed(page);
    await expectAllFree(page, 'the bar at the bottom', 'bar-bottom');
    await inputPosition(page, 'top');
    await expectAllFree(page, 'the bar at the top', 'bar-top');
    await inputPosition(page, 'bottom');

    await page.setViewportSize({ width: 390, height: 844 });
    await expectAllFree(page, 'a window as small as a phone', 'phone');
    await page.setViewportSize({ width: 1280, height: 720 });

    // At the right edge, under the notification.
    const narrow = await page.addStyleTag({ content: `${ACTIVE} { max-width: 150px !important; margin-left: auto !important; }` });
    try {
      await expect.poll(async () => (await bar(page).boundingBox())?.width).toBeLessThanOrEqual(150);
      await expectAllFree(page, 'a pane 150px wide', 'narrow-pane');
    } finally {
      await narrow.evaluate((el) => (el as HTMLStyleElement).remove());
    }

    await connectionFailed(page, 'staging-database-replica-2');
    await connectionFailed(page, 'gpu-node-17');
    await expectAllFree(page, 'three at once', 'three');
    await page.setViewportSize({ width: 390, height: 500 });
    await expectAllFree(page, 'three at once, more than the window holds', 'three-small');
  });

  test('in a split with a chat that asks, both entries and the question are free', async ({ localPage: page }) => {
    test.skip(!process.env.BEAGLE_ACP_COMMAND, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');
    test.setTimeout(120_000);
    await textarea(page).fill('/acp');
    await textarea(page).press('Enter');
    await expect(acpChatHeader(page)).not.toContainText('Starting...', { timeout: 20_000 });
    await expect(acpChatInput(page)).toBeEnabled({ timeout: 10_000 });
    await connectionFailed(page);
    await expectAllFree(page, 'the chat alone', 'chat');

    await acpChatInput(page).fill('/permission');
    await acpChatInput(page).press('Enter');
    const allow = acpChat(page).locator('.acp-option-btn', { hasText: /^\s*Allow/ });
    await expect(allow).toBeVisible({ timeout: 30_000 });
    await expectAllFree(page, 'the chat with its question', 'chat-question');

    // The chat waits for an answer, so it stays drawn beside the shell that has the keyboard.
    await acpChat(page).getByTestId('chat-pane-mode').click();
    await page.locator(`${ACTIVE} [data-testid="layout-pane"]`)
      .filter({ hasNot: page.locator('[data-testid="agent-host"]') }).click();
    await expect(bar(page)).toBeVisible();
    await expect(acpChatInput(page)).toBeVisible();
    await expectAllFree(page, 'the shell and the chat beside each other', 'split');

    await allow.click({ timeout: 5_000 });
    await expect(acpChatMessages(page)).toContainText(/PERMISSION: ok/, { timeout: 30_000 });
    await expect(toast(page), 'the notification still waits for the user').toBeVisible();
  });

  test("Claude's question and its permission prompt can be answered while it is open", async ({ localPage: page }) => {
    test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'BEAGLE_CLAUDE_PATH is not set: start the backend with the mock-claude fixture');
    test.setTimeout(120_000);
    const chat = claudeChat(page);
    const say = async (text: string) => {
      const input = chat.locator('.input-area textarea');
      await expect(input).toBeEnabled({ timeout: 10_000 });
      await input.fill(text);
      await input.press('Enter');
    };
    await textarea(page).fill('/claude');
    await textarea(page).press('Enter');
    await expect(chat).toBeVisible({ timeout: 8_000 });
    await expect(chatHeader(page)).not.toContainText('Starting...', { timeout: 20_000 });
    await connectionFailed(page);
    await expectAllFree(page, 'the chat alone', 'claude');

    // The card lies over the chat's lower edge and moves nothing in it.
    const question = chat.locator('.question-card');
    await say('/ask');
    await expect(question).toBeVisible({ timeout: 15_000 });
    await expectAllFree(page, 'the question', 'claude-question');
    expect(await cutButtons(question), 'buttons cut in a narrow question card').toEqual([]);
    await question.locator('textarea').fill('blue');
    await question.getByRole('button', { name: 'Send' }).click({ timeout: 5_000 });
    await expect(chatMessages(page)).toContainText('ANSWER: blue', { timeout: 15_000 });
    await expectAllFree(page, 'after the answer', 'claude-answered');

    // One longer than the window: its text scrolls, its buttons do not leave.
    await say('/ask long');
    await expect(question).toBeVisible({ timeout: 15_000 });
    await expectAllFree(page, 'a long question', 'claude-question-long');
    // A field dragged to its tallest, in short windows: the text and the field give way, not the buttons.
    await question.locator('textarea').evaluate((el) => { el.style.height = '200px'; });
    for (const height of [420, 360]) {
      await page.setViewportSize({ width: 900, height });
      for (const name of ['Send', 'Cancel']) {
        await expect(question.getByRole('button', { name }), `${name} at ${height} px`).toBeInViewport({ ratio: 1 });
      }
    }
    await page.setViewportSize({ width: 1280, height: 720 });
    await question.getByRole('button', { name: 'Cancel' }).click({ timeout: 5_000 });
    await expect(question).toHaveCount(0);

    const permission = chat.locator('.permission-card');
    await say('/permission long');
    await expect(permission).toBeVisible({ timeout: 15_000 });
    await expectAllFree(page, 'the permission prompt for a long command', 'claude-permission-long');
    await permission.getByRole('button', { name: 'Deny' }).click({ timeout: 5_000 });
    await expect(permission).toHaveCount(0);

    await say('/permission');
    await expect(permission).toBeVisible({ timeout: 15_000 });
    await expectAllFree(page, 'the permission prompt', 'claude-permission');
    expect(await cutButtons(permission), 'buttons cut in a narrow permission card').toEqual([]);
    await permission.getByRole('button', { name: 'Approve' }).click({ timeout: 5_000 });
    await expect(chatMessages(page)).toContainText('PERMISSION: allow', { timeout: 15_000 });
    await expect(toast(page), 'the notification still waits for the user').toBeVisible();
  });

  test('the clipboard question on a terminal can be answered while it is open', async ({ localPage: page }) => {
    const noBash = await localBashUnavailable();
    test.skip(!!noBash, noBash ?? '');
    test.setTimeout(90_000);
    await textarea(page).fill('/x bash');
    await textarea(page).press('Enter');
    await expect(xtermContainer(page)).toContainText('$', { timeout: 45_000 });
    await focusXterm(page);
    await connectionFailed(page);

    await page.keyboard.type(`stty raw -echo; printf '\\033]52;c;?\\007'; IFS= read -r -d '\\' -t 20 r; stty sane; echo "answered"`);
    await page.keyboard.press('Enter');
    const question = page.getByTestId('clipboard-question');
    await expect(question).toBeVisible({ timeout: 10_000 });
    await expectAllFree(page, 'the clipboard question', 'clipboard');
    // As when its terminal is scrolled slowly: a pixel at a time, towards the notification.
    await question.evaluate(async (card: HTMLElement) => {
      const step = document.querySelector('.toast-container')!.getBoundingClientRect().top < card.getBoundingClientRect().top ? -1 : 1;
      for (let i = 1; i <= 14; i++) {
        card.style.marginTop = `${i * step}px`;
        await new Promise((next) => requestAnimationFrame(() => requestAnimationFrame(next)));
      }
      // And twice in two frames, then still: the second comes before the browser has looked at the first.
      for (const at of [26, 38]) {
        card.style.marginTop = `${at * step}px`;
        await new Promise((next) => requestAnimationFrame(next));
      }
    });
    await expectAllFree(page, 'the clipboard question, moved a little', 'clipboard-moved');
    await question.getByRole('button', { name: 'Deny' }).click({ timeout: 5_000 });
    await expect(question).toHaveCount(0);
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
    const view = await leaderMenu(page).locator('[data-id="+view"]').getAttribute('data-key');

    await page.keyboard.press('Escape');
    await expect(leaderMenu(page)).toHaveCount(0);
    await expectClear(page, 'the bar, after the menu');

    // The group's key before the menu shows: it opens on the group's few keys, and Backspace makes it grow.
    await page.keyboard.press(LEADER);
    await page.keyboard.press(view!);
    await expect(leaderMenu(page)).toBeVisible({ timeout: 5_000 });
    await expect(page.getByTestId('leader-crumbs')).toContainText('view');
    await page.keyboard.press('Backspace');
    await expect(page.getByTestId('leader-crumbs')).not.toContainText('view');
    await expectClear(page, 'the menu, grown on the way back from a group', leaderMenu(page));
    await page.keyboard.press('Escape');
  });
});
