// e2e: windows: drives WSL
import { test, expect, type Page } from '@playwright/test';
import {
  closeAllSessions, waitForSession, runCommand, addDesktop, tabs,
  checkWslFixture, checkWslSessionServer, getDefaultWslDistro, foregroundHostLabel } from '../fixtures';

/**
 * Attaching a discovered PowerShell session adopts THAT shell (B07).
 *
 * The attach dialog used to verify the picked session and then open a tab that connected under
 * its own new process id. The daemon indexes session managers by key, so that connect built a
 * FRESH runspace: a prompt named after the shell the user picked, with none of its variables or
 * cwd. Now the attach hands the manager over (`sm.attach`) and the tab connects — and, after a
 * reload, restores — under the key the daemon published that manager under.
 *
 * The flow: one page sets a marker in a WSL shell and leaves; a second page finds the shell in the
 * attach dialog, attaches it to a desktop of its own, reads the marker, reloads, reads it again.
 */

const isWindows = process.platform === 'win32';
const active = '.desktop-content:not(.hidden) ';

const lastBlock = (page: Page) => page.locator(`${active}.execution-block`).last();

test.describe('attaching a discovered PowerShell session', () => {
  let distro: string | null = null;
  let available = false;

  test.beforeAll(async () => {
    if (!isWindows) return;
    if (!(await checkWslFixture())) return;
    if (!(await checkWslSessionServer())) return;
    distro = await getDefaultWslDistro();
    available = distro != null;
  });

  test('adopts the existing shell, and a reload reconnects to it', async ({ browser }) => {
    test.skip(!isWindows, 'WSL only available on Windows');
    test.skip(!available, 'WSL fixture/session-server not available');
    test.setTimeout(300_000);

    const tag = `beagle-attach-${Date.now().toString(36)}`;
    const marker = `marker-${Math.random().toString(36).slice(2, 10)}`;
    const wslUri = `wsl://${distro}`;

    await closeAllSessions();
    try {
      // --- The original window: a WSL shell with a marker and a recognisable cwd. ---
      const first = await browser.newContext();
      const original = await first.newPage();
      try {
        await waitForSession(original, `/?auto-session=${encodeURIComponent(wslUri)}`);
        await runCommand(original,
          `New-Item -ItemType Directory -Force -Path /tmp/${tag} | Out-Null; Set-Location /tmp/${tag}; ` +
          `$global:beagleAttachMarker = '${marker}'`);
        await runCommand(original, 'Write-Output "original=$global:beagleAttachMarker"');
        await expect(lastBlock(original)).toContainText(`original=${marker}`);
      } finally {
        // It leaves. The shell lives on in the daemon.
        await first.close();
      }

      // --- A second window discovers the shell and attaches it to a desktop of its own. ---
      const second = await browser.newContext();
      const page = await second.newPage();
      try {
        // The restored layout reconnects the host, which is what the dialog lists sessions on.
        await waitForSession(page, '/');
        await expect(page.locator('.tab-bar .tab .connection-badge').first()).toHaveText(/\S/, { timeout: 120_000 });

        // A local desktop to attach into: nothing on it could already be the original shell.
        const adoptIdx = await tabs(page).count();
        await addDesktop(page);
        await tabs(page).nth(adoptIdx).click({ button: 'right' });
        await page.locator('.context-menu .context-menu-item', { hasText: 'Attach Session' }).click();
        const dialog = page.getByRole('dialog', { name: 'Attach remote session' });
        await expect(dialog).toBeVisible({ timeout: 5_000 });
        const connections = (await dialog.locator('.item-btn').allInnerTexts()).map((t) => t.replace(/\s+/g, ' ').trim());
        // The dialog lists every connected host, and an earlier spec can leave an SSH host connected
        // ahead of the distro (it did: "127.0.0.1" first), so the distro is picked by name.
        await dialog.locator('.item-btn', { hasText: distro! }).click();
        // The shell is recognisable by its cwd.
        const entry = dialog.locator('.item-btn', { hasText: tag });
        try {
          await expect(entry).toHaveCount(1, { timeout: 30_000 });
        } catch (e) {
          const shown = (await dialog.innerText().catch(() => '<dialog gone>')).replace(/\s+/g, ' ').trim();
          throw new Error(`the original shell was not listed. Connections offered: ${JSON.stringify(connections)}; dialog now shows: ${shown}`, { cause: e });
        }
        await expect(entry).toContainText('PowerShell');
        await entry.click();
        await expect(dialog).toHaveCount(0, { timeout: 60_000 });

        // The adopted tab is the desktop's foreground, on the WSL host (`<computer> (WSL <distro>)`).
        const connLabel = foregroundHostLabel(page);
        await expect(connLabel).toContainText(distro!, { timeout: 90_000 });
        await expect(page.locator(`${active}.command-input textarea`))
          .toHaveAttribute('placeholder', /Enter command/, { timeout: 90_000 });

        await runCommand(page, 'Write-Output "adopted=$global:beagleAttachMarker cwd=$((Get-Location).Path)"');
        // Waited for: the shell's earlier commands are replayed into the tab, and runCommand can take one for its own.
        await expect(lastBlock(page), 'the attached tab is not the original shell (a fresh runspace)')
          .toContainText(`adopted=${marker} cwd=/tmp/${tag}`, { timeout: 30_000 });

        // --- Reload: the restore reconnects the adopted tab to the same shell. ---
        await page.goto('/');
        await expect(tabs(page)).toHaveCount(adoptIdx + 1, { timeout: 60_000 });
        await tabs(page).nth(adoptIdx).click();
        await expect(tabs(page).nth(adoptIdx)).toHaveClass(/active/, { timeout: 5_000 });
        await expect(connLabel).toContainText(distro!, { timeout: 120_000 });
        await expect(page.locator(`${active}.command-input textarea`))
          .toHaveAttribute('placeholder', /Enter command/, { timeout: 120_000 });

        await runCommand(page, 'Write-Output "reloaded=$global:beagleAttachMarker"');
        await expect(lastBlock(page), 'the restore reconnected the attached tab to a fresh runspace')
          .toContainText(`reloaded=${marker}`, { timeout: 30_000 });

        await runCommand(page, `Set-Location /tmp; Remove-Item -Recurse -Force /tmp/${tag} -ErrorAction SilentlyContinue`)
          .catch(() => {});
      } finally {
        await second.close();
      }
    } finally {
      // Leave no WSL desktop in the E2E instance: a later page would restore and reconnect it.
      await closeAllSessions();
    }
  });
});
