/** What typed-in-order.spec.ts and its WSL half type, and how they compare it. */
import type { Page } from '@playwright/test';
import { expect } from './shared';
import { closeAllSessions, readXtermContent, textarea, waitForSession } from './index';

export const PASTED = '<pasted-in-one-piece>';
export const GROUPS = Array.from({ length: 60 }, (_, i) => `${String(i + 1).padStart(3, '0')}-`);
/** A paste after every sixth group. */
export const pasteAfter = (i: number) => i % 6 === 5;
export const EXPECTED = GROUPS.map((g, i) => g + (pasteAfter(i) ? PASTED : '')).join('');

/** Starts `command` and types on without waiting for anything. */
export async function startAndTypeOn(page: Page, command: string): Promise<void> {
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.evaluate((t) => navigator.clipboard.writeText(t), PASTED);
  await textarea(page).fill(command);
  await textarea(page).press('Enter');
  for (const [i, group] of GROUPS.entries()) {
    await page.keyboard.type(group, { delay: 8 });
    if (pasteAfter(i)) await page.keyboard.press('Control+V');
  }
}

/** On a remote host the hand-over takes longer. `cat` there: its terminal echoes what comes, in the order it comes. */
export async function onRemoteHost(page: Page, uri: string): Promise<void> {
  await closeAllSessions();
  await waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`);
  await startAndTypeOn(page, '/tile cat');
  const got = async () => (await readXtermContent(page)).replace(/\s/g, '');
  await expect.poll(async () => (await got()).length, { timeout: 60_000 }).toBeGreaterThanOrEqual(EXPECTED.length).catch(() => {});
  expect(await got()).toBe(EXPECTED);
  await closeAllSessions();
}

