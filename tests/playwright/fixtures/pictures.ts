/** Pictures for people to look at, in `test-results/start-page/`. */
import type { Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { hostname, userInfo } from 'node:os';
import { join, resolve } from 'node:path';

const SHOTS = resolve(__dirname, '../../../test-results/start-page');

/** Swaps the machine's and the user's names out of the picture, then takes it. */
export async function shoot(page: Page, name: string): Promise<void> {
  mkdirSync(SHOTS, { recursive: true });
  const names = [[hostname().split('.')[0], 'devbox'], [userInfo().username, 'user']];
  await page.evaluate((names) => {
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let n = walker.nextNode() as Text | null; n; n = walker.nextNode() as Text | null)
      for (const [from, to] of names) if (from && n.data.includes(from)) n.data = n.data.split(from).join(to);
  }, names);
  await page.screenshot({ path: join(SHOTS, `${name}.png`) });
}
