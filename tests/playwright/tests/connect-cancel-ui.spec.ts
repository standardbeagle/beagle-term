import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand, assertTextOutput } from '../fixtures';

// A tab stuck on "Connecting..." must be something the user can end, from the tab itself, and
// ending it must clean up: the tab goes at once, nothing comes back when the abandoned connect
// finally fails, and no "Connection failed" toast arrives for a tab the user already closed.
//
// The host is RFC 5737 TEST-NET-2, which no network routes: the connect hangs until its deadline,
// exactly the "Connecting... forever" a real unreachable host produces. No fixture needed.
const UNREACHABLE = 'beagle@198.51.100.42';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('a tab stuck connecting can be cancelled from its menu, and stays gone', async ({ localPage: page }) => {
  test.setTimeout(120_000);

  await textarea(page).fill(`/workspace ${UNREACHABLE}`);
  await textarea(page).press('Enter');

  const tab = page.locator('.process-taskbar .process-tab', { hasText: '198.51.100.42' });
  await expect(tab, 'the connecting tab never appeared').toHaveCount(1, { timeout: 10_000 });

  await tab.click({ button: 'right' });
  const cancel = page.locator('.context-menu .context-menu-item', { hasText: 'Cancel connection and close' });
  await expect(cancel, 'a connecting tab offers no way to cancel it').toBeVisible({ timeout: 5_000 });
  await cancel.click();

  await expect(tab, 'Cancel did not close the connecting tab').toHaveCount(0, { timeout: 5_000 });

  // Outlive the abandoned connect's own deadline: it must neither resurrect the tab nor report a
  // failure the user did not ask about.
  await page.waitForTimeout(40_000);
  await expect(tab).toHaveCount(0);
  await expect(page.getByText('Connection failed')).toHaveCount(0);

  // And the desktop is usable: the local session is in front and takes commands.
  await runCommand(page, 'Write-Output "after-connect-cancel"');
  await assertTextOutput(page, 'after-connect-cancel');
});

test('every tab offers Close from its menu', async ({ localPage: page }) => {
  // Two processes so the taskbar shows; the second is local and connects at once.
  await textarea(page).fill('/workspace beagle@198.51.100.43');
  await textarea(page).press('Enter');
  const local = page.locator('.process-taskbar .process-tab').first();
  await expect(local).toBeVisible({ timeout: 10_000 });
  await local.click({ button: 'right' });
  await expect(page.locator('.context-menu .context-menu-item', { hasText: /^(Close|Cancel connection and close)$/ }))
    .toBeVisible({ timeout: 5_000 });
  await page.locator('.context-menu-backdrop').click({ position: { x: 2, y: 2 } });

  // Leave nothing connecting behind for the next spec.
  const stuck = page.locator('.process-taskbar .process-tab', { hasText: '198.51.100.43' });
  await stuck.click({ button: 'right' });
  await page.locator('.context-menu .context-menu-item', { hasText: 'Cancel connection and close' }).click();
  await expect(stuck).toHaveCount(0, { timeout: 5_000 });
});
