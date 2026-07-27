import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  outputBlock,
  tabs,
  newTabButton,
  ptyLayer,
  xtermContainer,
  ptyHeader,
  claudeChat,
  focusXterm,
  readXtermContent,
} from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.describe('PTY sessions survive desktop tab switches', () => {
  test('/x pwsh in Desktop 1 then switch to Desktop 2 and back preserves PTY', async ({ localPage: page }) => {
    // Start /x pwsh on Desktop 1
    await textarea(page).fill('/x pwsh');
    await textarea(page).press('Enter');

    // Verify PTY opened
    await expect(ptyLayer(page)).toBeVisible({ timeout: 20_000 });
    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });

    // Create Desktop 2
    await newTabButton(page).click();
    await expect(tabs(page)).toHaveCount(2);

    // Verify Desktop 2 is now active
    const tab2 = tabs(page).nth(1);
    await expect(tab2).toHaveClass(/active/);

    // On Desktop 2, PTY should NOT be visible (state is per-desktop)
    await expect(ptyLayer(page)).toBeHidden({ timeout: 5_000 });

    // Switch back to Desktop 1
    const tab1 = tabs(page).nth(0);
    await tab1.click();
    await expect(tab1).toHaveClass(/active/);

    // PTY should reappear on Desktop 1
    await expect(ptyLayer(page)).toBeVisible({ timeout: 5_000 });
    await expect(xtermContainer(page)).toBeVisible({ timeout: 5_000 });
    await expect(ptyHeader(page)).toBeVisible({ timeout: 5_000 });
  });

  test('PTY content persists across desktop switches', async ({ localPage: page }) => {
    // Start PTY
    await textarea(page).fill('/x pwsh');
    await textarea(page).press('Enter');

    await expect(ptyLayer(page)).toBeVisible({ timeout: 20_000 });
    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });

    // Wait for PS prompt in xterm
    await expect(xtermContainer(page)).toContainText('PS', { timeout: 15_000 });

    // Create Desktop 2 and switch to it
    await newTabButton(page).click();
    await tabs(page).nth(1).click();

    // Switch back to Desktop 1
    await tabs(page).nth(0).click();

    // PTY should still be visible with content preserved
    await expect(ptyLayer(page)).toBeVisible({ timeout: 5_000 });
    await expect(xtermContainer(page)).toContainText('PS', { timeout: 5_000 });
  });

  // Decisive regression test for the tab-switch reset bug.
  //
  // The weaker 'content persists' test above only checks for a generic 'PS'
  // prompt — which a freshly RESPAWNED pwsh also prints — so it passes even when
  // the PTY is killed on switch-away and respawned on switch-back. The actual
  // bug: every desktop's Terminal read the GLOBAL desktopStore.executions, so
  // switching to another desktop swapped this Terminal's keyed {#each} list,
  // destroyed the live PTY block (killProcess on unmount) and recreated it
  // (spawnProcess) on return. Fix: Terminal renders desktopStore.executionsForDesktop(desktopId),
  // a per-desktop list that is stable across other desktops' switches.
  //
  // A unique marker written into the session's scrollback BEFORE the switch must
  // still be present AFTER — a respawned pwsh would have an empty buffer.
  test('live PTY is NOT respawned on desktop switch (unique marker survives)', async ({ localPage: page }) => {
    const marker = 'beagle-survive-marker-9c2f1';

    await textarea(page).fill('/x pwsh');
    await textarea(page).press('Enter');
    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect(xtermContainer(page)).toContainText('PS', { timeout: 15_000 });

    // Write a unique marker into THIS pwsh session's scrollback.
    await focusXterm(page);
    await page.keyboard.type(`Write-Output "${marker}"`);
    await page.keyboard.press('Enter');
    await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain(marker);

    // Switch to a fresh desktop and back. Use xtermContainer (.inline-pty .xterm)
    // scoped to the active desktop — the live PTY element. On Desktop 2 the
    // active-desktop scope contains no terminal; back on Desktop 1 it must.
    await newTabButton(page).click();
    await expect(tabs(page)).toHaveCount(2);
    await tabs(page).nth(1).click();
    await expect(xtermContainer(page)).toBeHidden({ timeout: 5_000 });
    await tabs(page).nth(0).click();
    await expect(xtermContainer(page)).toBeVisible({ timeout: 5_000 });

    // The marker must STILL be in the buffer. A killed+respawned pwsh would have
    // a fresh, empty buffer (only a new prompt, no marker) — this assertion is
    // what the old generic-'PS' check could not catch.
    await expect.poll(() => readXtermContent(page), { timeout: 10_000 }).toContain(marker);

    // The SAME session must still be live: a follow-up command runs in the
    // existing pwsh and its output joins the original marker in one continuous buffer.
    const liveMarker = 'beagle-alive-after-switch-9c2f1';
    await focusXterm(page);
    await page.keyboard.type(`Write-Output "${liveMarker}"`);
    await page.keyboard.press('Enter');
    await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain(liveMarker);

    const content = await readXtermContent(page);
    expect(content).toContain(marker);
    expect(content).toContain(liveMarker);
  });

  test('/claude session survives desktop switch (mock)', async ({ localPage: page }) => {
    test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'Claude mock not available');

    // Type /claude command
    await textarea(page).fill('/claude Say hello from Desktop 1');
    await textarea(page).press('Enter');

    // Wait for Claude chat to open
    await expect(claudeChat(page)).toBeVisible({ timeout: 15_000 });

    // Create Desktop 2
    await newTabButton(page).click();
    await expect(tabs(page)).toHaveCount(2);

    // Switch to Desktop 2
    const tab2 = tabs(page).nth(1);
    await tab2.click();
    await expect(tab2).toHaveClass(/active/);

    // Claude chat should be hidden on Desktop 2
    await expect(claudeChat(page)).toBeHidden({ timeout: 5_000 });

    // Switch back to Desktop 1
    const tab1 = tabs(page).nth(0);
    await tab1.click();
    await expect(tab1).toHaveClass(/active/);

    // Claude chat should reappear
    await expect(claudeChat(page)).toBeVisible({ timeout: 5_000 });
  });

  test('Closing Desktop 2 while Desktop 1 has active PTY preserves Desktop 1 state', async ({ localPage: page }) => {
    // Start PTY on Desktop 1
    await textarea(page).fill('/x pwsh');
    await textarea(page).press('Enter');

    await expect(ptyLayer(page)).toBeVisible({ timeout: 20_000 });

    // Create and switch to Desktop 2
    await newTabButton(page).click();
    await tabs(page).nth(1).click();

    // Close Desktop 2 (hover and click close button)
    await tabs(page).nth(1).hover();
    await tabs(page).nth(1).locator('.tab-close').click({ force: true });

    // Should return to Desktop 1
    await expect(tabs(page)).toHaveCount(1);
    await expect(tabs(page).nth(0)).toHaveClass(/active/);

    // PTY on Desktop 1 should still be intact
    await expect(ptyLayer(page)).toBeVisible({ timeout: 5_000 });
  });

  test('No duplicate processes created when switching between desktops', async ({ localPage: page }) => {
    // Start PTY on Desktop 1
    await textarea(page).fill('/x pwsh');
    await textarea(page).press('Enter');

    await expect(ptyLayer(page)).toBeVisible({ timeout: 20_000 });

    // Count process entries in taskbar (Desktop 1 should have exactly 2: powershell + pty)
    const taskbar = page.locator('.process-taskbar .process-entry');
    const initialCount = await taskbar.count();

    // Create Desktop 2
    await newTabButton(page).click();
    await tabs(page).nth(1).click();

    // Switch back and forth several times
    for (let i = 0; i < 3; i++) {
      await tabs(page).nth(0).click();
      await page.waitForTimeout(200);
      await tabs(page).nth(1).click();
      await page.waitForTimeout(200);
    }

    // Switch back to Desktop 1 and check process count
    await tabs(page).nth(0).click();
    const finalCount = await taskbar.count();
    expect(finalCount).toBe(initialCount);
  });

  test('PTY in Desktop 1 does not interfere with Desktop 2 empty state', async ({ localPage: page }) => {
    // Start PTY on Desktop 1
    await textarea(page).fill('/x pwsh');
    await textarea(page).press('Enter');

    await expect(ptyLayer(page)).toBeVisible({ timeout: 20_000 });

    // Create Desktop 2
    await newTabButton(page).click();
    await tabs(page).nth(1).click();

    // Desktop 2 should show the empty desktop / connection picker
    await expect(page.locator('.desktop-content:not(.hidden) .autocomplete-input')).toBeVisible({ timeout: 5_000 });
    // PTY layer should NOT be visible on Desktop 2
    await expect(ptyLayer(page)).toBeHidden({ timeout: 3_000 });

    // Switch back to Desktop 1
    await tabs(page).nth(0).click();

    // PTY should still be there
    await expect(ptyLayer(page)).toBeVisible({ timeout: 5_000 });
  });
});
