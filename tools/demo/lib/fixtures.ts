/**
 * The E2E fixtures, re-exported — never copied. Scenarios use the same locators and waits the
 * Playwright specs do (`waitForSession`, `runCommand`, `addDesktop`, `resetAppState`, …), so a
 * selector that changes is fixed in one place and a demo cannot drift from the suite.
 */
export * from '../../../tests/playwright/fixtures';

import type { Page } from '@playwright/test';
import { tabs } from '../../../tests/playwright/fixtures';

/** The active-desktop scope every fixture locator uses (`fixtures/index.ts`). */
export const ACTIVE = '.desktop-content:not(.hidden) ';

/** Activates the desktop tab at `index` — the `switchTo` of desktop-isolation.spec.ts. */
export function switchTo(page: Page, index: number): Promise<void> {
  return tabs(page).nth(index).click();
}
