// e2e: linux
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  sidebarToggleBtn, sidebar, envBtn, envPanel, modBtn, modulesPanel, plgBtn, pluginsPanel,
} from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('BG button toggles background sidebar', async ({ localPage: page }) => {
  const bgBtn = sidebarToggleBtn(page);

  // Initially hidden (no background items present)
  await expect(sidebar(page)).not.toBeVisible();

  // Click once — sidebar opens
  await bgBtn.click();
  await expect(sidebar(page)).toBeVisible();

  // Click again — sidebar closes
  await bgBtn.click();
  await expect(sidebar(page)).not.toBeVisible();
});

test('ENV button toggles env vars panel', async ({ localPage: page }) => {
  // Initially hidden
  await expect(envPanel(page)).not.toBeVisible();

  // Click once — panel opens
  await envBtn(page).click();
  await expect(envPanel(page)).toBeVisible();

  // Click again — panel closes
  await envBtn(page).click();
  await expect(envPanel(page)).not.toBeVisible();
});

test('MOD button toggles modules panel', async ({ localPage: page }) => {
  // Initially hidden
  await expect(modulesPanel(page)).not.toBeVisible();

  // Click once — panel opens
  await modBtn(page).click();
  await expect(modulesPanel(page)).toBeVisible();

  // Click again — panel closes
  await modBtn(page).click();
  await expect(modulesPanel(page)).not.toBeVisible();
});

test('PLG button toggles plugins panel', async ({ localPage: page }) => {
  // Initially hidden
  await expect(pluginsPanel(page)).not.toBeVisible();

  // Click once — panel opens
  await plgBtn(page).click();
  await expect(pluginsPanel(page)).toBeVisible();

  // Click again — panel closes
  await plgBtn(page).click();
  await expect(pluginsPanel(page)).not.toBeVisible();
});
