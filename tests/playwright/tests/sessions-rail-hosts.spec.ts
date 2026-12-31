// e2e: windows: local shell or ConPTY terminal
/**
 * The Desktops rail names a host by its alias and its rows by their project (docs/design/terminal-names.md,
 * Decision 3).
 *
 * The rail printed the host's system name (`uname -n`) as a chip under the desktop and on every row under it, with
 * the project after it, if at all. Now a desktop's tag says its alias (the name the user connected by), the system
 * name is only in the tag's tooltip, and a row on the desktop's own host carries no host chip: its second line is its
 * project. The SSH fixture is reached by the alias `beagle-test-ssh`, and its daemon reports the container's own
 * hostname, so the two differ exactly as an SSH-config alias and a machine's hostname do.
 */

import { execFileSync } from 'node:child_process';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { expect } from '@playwright/test';
import type { BrowserContext, Page } from '@playwright/test';
import { test } from '../fixtures/shared';
import { addDesktop, checkSshFixture, checkWorkspaceServer, closeAllSessions, closeDockedProcesses, desktopSidebar, resetAppState, runCommand, runProgram, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const SSH_URI = 'workspace://testuser@beagle-test-ssh';
const ALIAS = 'beagle-test-ssh';

/** Expands every desktop on the Desktops rail, so its terminals are listed under it. */
async function expandAll(page: Page): Promise<void> {
  const closed = desktopSidebar(page).locator('.chev[title="Show what runs here"]');
  for (let i = await closed.count(); i > 0; i--) await closed.first().dispatchEvent('mousedown');
}

async function openSessions(page: Page): Promise<void> {
  const tab = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="sessions"]');
  if (await tab.isVisible().catch(() => false)) {
    if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
    await expect(tab).toHaveAttribute('aria-selected', 'true');
  }
}

/** The system name the fixture's daemon reported for its key, if it differs from the alias. */
async function systemNameOf(page: Page): Promise<string | null> {
  return page.evaluate(async (alias) => {
    const m = (await import('/src/lib/stores/host-identity.svelte.ts' as string)) as {
      knownComputers(): ReadonlyArray<readonly [string, string]>;
    };
    const hit = m.knownComputers().find(([k]) => k.includes(`@${alias}:`) || k.endsWith(`@${alias}`));
    return hit && hit[1].toLowerCase() !== alias.toLowerCase() ? hit[1] : null;
  }, ALIAS);
}

test('a terminal started in a repository on this computer shows its project, and no host chip', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  await resetAppState(page);
  await closeDockedProcesses(page);
  const token = randomUUID().slice(0, 8);
  const project = `railproj-${token}`;
  const repo = join(e2eTmpdir(), project);
  mkdirSync(repo, { recursive: true });
  execFileSync('git', ['init', '-q', '-b', 'main', repo]);
  try {
    await runCommand(page, `Set-Location -LiteralPath '${repo.replace(/'/g, "''")}'`);
    // The console alone: its own row says its machine (processLine), the desktop's row the project it is in (its
    // runspace location, from sm:complete's place).
    await openSessions(page);
    const desktop = desktopSidebar(page).locator('[role="treeitem"][aria-level="1"]').filter({ hasText: project });
    await expect(desktop, 'the desktop does not show the project its console is in').toHaveCount(1, { timeout: 60_000 });
    await runCommand(page, '/x pwsh -NoLogo -NoProfile -Command Start-Sleep 600');
    await expandAll(page);
    const row = desktopSidebar(page).locator('[role="treeitem"][aria-level="2"]').filter({ hasText: project });
    await expect(row.first(), 'the Desktops rail never showed the terminal\'s project').toBeVisible({ timeout: 60_000 });
    // The silent `/x pwsh`, announced by the daemon for its place though it never prints.
    await expect(row).toHaveCount(1);
    await expect(row.first().locator('.connection-badge')).toHaveCount(0);
    const system = await page.evaluate(async () => {
      const m = (await import('/src/lib/stores/host-identity.svelte.ts' as string)) as { computerNameOf(k: string): string | undefined };
      return m.computerNameOf('local') ?? null;
    });
    if (system) await expect(row.first()).not.toContainText(system);
  } finally {
    await closeDockedProcesses(page);
  }
});

test.describe('Desktops rail host labels', () => {
  let sshReady = false;
  let ctx: BrowserContext | undefined;

  test.beforeAll(async () => {
    sshReady = (await checkSshFixture()) && (await checkWorkspaceServer());
  });

  test.afterAll(async () => {
    await ctx?.close().catch(() => {});
    await closeAllSessions().catch(() => {});
  });

  test('a desktop on an SSH host shows its alias, and its rows show their project, never the system name', async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(240_000);
    ctx = await browser.newContext();
    const page = await ctx.newPage();
    // A desktop of its own on the SSH host. `?auto-session=` puts the SSH tab on the window's restored Desktop 1,
    // beside the local tab the test above (or any earlier spec) left there. A desktop split one-to-one is at home on
    // its first process's computer (desktopHomeHost), here this one, so its SSH rows rightly carry a host chip.
    await waitForSession(page, '/');
    await addDesktop(page, SSH_URI, 120_000);

    const token = randomUUID().slice(0, 8);
    const project = `railhost-${token}`;
    await runProgram(page, `git init -q "$HOME/${project}"`);
    await runCommand(page, `Set-Location "$HOME/${project}"`);
    await runCommand(page, '/x sleep 600');

    await openSessions(page);
    await expandAll(page);

    // The terminal's row: its project on the line under its name, and no host chip — it is on its desktop's host.
    const row = desktopSidebar(page).locator('[role="treeitem"][aria-level="2"]').filter({ hasText: project });
    await expect(row.first(), 'the Desktops rail never showed the terminal\'s project').toBeVisible({ timeout: 60_000 });
    await expect(row.first().locator('.connection-badge')).toHaveCount(0);

    const system = await systemNameOf(page);
    const rail = desktopSidebar(page).locator('[role="tree"]').first();
    await expect(rail).toContainText(project);
    if (system) {
      // The alias, never the machine's own hostname, wherever the rail names the host; the hostname is the tooltip's.
      await expect(rail).not.toContainText(system);
      const tag = rail.locator('.connection-badge').first();
      await expect(tag).toHaveAttribute('title', new RegExp(system.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')));
    }
  });
});
