/**
 * Driving the leader menu (docs/features/leader-key.md). Which key a command is on depends on what the
 * user has used, so a spec reads it from the menu instead of assuming it.
 */
import { expect, type Page } from '@playwright/test';

export const LEADER = "Control+'";

export const leaderMenu = (page: Page) => page.getByTestId('leader-menu');
const entry = (page: Page, id: string) => leaderMenu(page).locator(`[data-testid="leader-entry"][data-id="${id}"]`);

/** The keys that run `id` in `group`: its own single key at the top level, else the group's then its own. */
export async function leaderKeys(page: Page, group: string, id: string): Promise<string[]> {
  await page.keyboard.press(LEADER);
  await expect(leaderMenu(page)).toBeVisible({ timeout: 5_000 });
  const keys: string[] = [];
  if (await entry(page, id).count() === 0) {
    const groupKey = await entry(page, `+${group}`).getAttribute('data-key');
    keys.push(groupKey!);
    await page.keyboard.press(groupKey!);
    await expect(entry(page, id)).toBeVisible({ timeout: 5_000 });
  }
  keys.push((await entry(page, id).getAttribute('data-key'))!);
  await page.keyboard.press('Escape');
  await expect(leaderMenu(page)).toHaveCount(0);
  return keys;
}

/** The leader, then the keys, as typed from memory. */
export async function typeLeader(page: Page, keys: string[]): Promise<void> {
  await page.keyboard.press(LEADER);
  for (const key of keys) await page.keyboard.press(key);
}

export async function runLeader(page: Page, group: string, id: string): Promise<void> {
  await typeLeader(page, await leaderKeys(page, group, id));
}
