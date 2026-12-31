// e2e: windows: drives an SSH session, which never binds its foreground process on a Linux backend (see ssh-output-routing)
/**
 * A terminal whose host is down keeps its project in the Projects lens, under the name the user
 * knows its host by.
 *
 * The lens read a shell's place only from its LIVE session manager (and a tile's repository only
 * from the page that spawned it), so after a reload with a host unreachable every terminal on it
 * fell to "Unknown repository" — a shell as "unknown folder", a tile as its raw path — and its host
 * chip read as the machine's system name or the address it was reached at. Now the page records
 * each terminal's last place on its layout row (`desktop:updateProcess {place}`), restore reads it
 * back, and the backend's label for a host (an SSH-config alias for an address typed by hand) is
 * remembered per connection key.
 *
 * The host is made unreachable the way a user does it: Disconnect from the connections popover,
 * which refuses every connect until Reconnect — so a reload finds it down. The finally block
 * reconnects it: a disconnect drops the host for every page on the backend.
 */

import { test, expect } from '@playwright/test';
import type { BrowserContext, Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, runProgram, waitForSession, checkSshFixture, checkWorkspaceServer, desktopSidebar } from '../fixtures';
import { installBackendSocketSeam, waitForRestoreSettled } from '../fixtures/layout-signals';

const SSH_URI = 'workspace://testuser@beagle-test-ssh';
const ALIAS = 'beagle-test-ssh';

const popover = (page: Page) => page.locator('[data-testid="connections-popover"]');
const hostRow = (page: Page) => popover(page).locator(`[data-testid="host-row"][data-connection-key*="${ALIAS}"]`);

async function openProjects(page: Page): Promise<void> {
  const tab = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="projects"]');
  await expect(tab).toBeVisible({ timeout: 10_000 });
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
}

async function disconnectHost(page: Page): Promise<void> {
  await page.locator('[data-testid="connection-strip"]').click();
  await expect(popover(page)).toBeVisible({ timeout: 5_000 });
  await expect(hostRow(page)).toHaveAttribute('data-state', 'connected', { timeout: 60_000 });
  page.once('dialog', (d) => void d.accept());
  await hostRow(page).locator('[data-act="disconnect"]').click();
  await expect(hostRow(page)).toHaveAttribute('data-state', /disconnected|failed/, { timeout: 30_000 });
  await page.keyboard.press('Escape');
}

/** The SSH host's connection key, as the backend named it. */
async function hostKey(page: Page): Promise<string> {
  return page.evaluate(async (alias) => {
    const m = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as {
      sessionManagerStore: { sessionManagers: Map<string, { connectionKey?: string }> };
    };
    return [...m.sessionManagerStore.sessionManagers.values()].map((s) => s.connectionKey ?? '').find((k) => k.includes(alias)) ?? '';
  }, ALIAS);
}

/** The system name the fixture's daemon reported for its key, when it differs from the alias. */
async function systemNameOf(page: Page, key: string): Promise<string | null> {
  return page.evaluate(async ({ key, alias }) => {
    const m = (await import('/src/lib/stores/host-identity.svelte.ts' as string)) as { computerNameOf(k: string): string | undefined };
    const name = m.computerNameOf(key);
    return name && name.toLowerCase() !== alias.toLowerCase() ? name : null;
  }, { key, alias: ALIAS });
}

/** Whether any process on the page holds a recorded place in `project`. */
async function placeRecorded(page: Page, project: string): Promise<boolean> {
  return page.evaluate(async (project) => {
    const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { desktops: { processes: { lastPlace?: { cwd?: string; repo?: { state?: string; root?: string; mainRoot?: string; originUrl?: string } } }[] }[] };
    };
    // By the repository the place names: its origin, else its root (the folder is named for the project).
    return m.desktopStore.desktops.some((d) => d.processes.some((p) => {
      const r = p.lastPlace?.repo;
      return r?.state === 'repo' && [r.originUrl, r.root, r.mainRoot].some((v) => v?.includes(project));
    }));
  }, project);
}

/** What every process holds and what its session says: attached to a failure, so a miss says why. */
async function placesDump(page: Page): Promise<string> {
  return page.evaluate(async () => {
    const d = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { desktops: { id: string; processes: { id: string; type: string; sessionManagerId?: string; lastPlace?: unknown }[] }[] };
    };
    const s = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as {
      sessionManagerStore: { getSessionManager(id: string): { cwd?: string; repo?: unknown; connectionKey?: string; state?: string } | undefined };
    };
    return JSON.stringify(d.desktopStore.desktops.map((x) => ({ id: x.id, processes: x.processes.map((p) => {
      const sm = p.sessionManagerId ? s.sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
      return { id: p.id, type: p.type, lastPlace: p.lastPlace, sm: sm && { cwd: sm.cwd, repo: sm.repo, key: sm.connectionKey, state: sm.state } };
    }) })), null, 1);
  }).catch((e) => `dump failed: ${e}`);
}

test.describe('Projects lens with a host down', () => {
  let sshReady = false;
  let ctx: BrowserContext | undefined;

  test.beforeAll(async () => {
    sshReady = (await checkSshFixture()) && (await checkWorkspaceServer());
    // A desktop another spec left on the SSH host would take this one's terminal, and be gone with its host.
    if (sshReady) await closeAllSessions();
  });

  test.afterAll(async () => {
    await closeAllSessions().catch(() => {});
  });

  test("a disconnected host's terminal stays under its project, its host named by its alias", async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(300_000);
    ctx = await browser.newContext();
    const page = await ctx.newPage();
    await installBackendSocketSeam(page);
    await waitForSession(page, `/?auto-session=${encodeURIComponent(SSH_URI)}`);
    await waitForRestoreSettled(page, 60_000);

    const project = `offproj-${randomUUID().slice(0, 8)}`;
    let key = '';
    try {
      await runProgram(page, `git init -q "$HOME/${project}"`);
      await runProgram(page, `git -C "$HOME/${project}" remote add origin https://example.com/acme/${project}.git`);
      await runCommand(page, `Set-Location "$HOME/${project}"`);

      await openProjects(page);
      const projects = desktopSidebar(page).locator('[role="tree"][aria-label="Projects"]');
      const projectRow = projects.locator('[data-kind="project"]').filter({ hasText: project });
      await expect(projectRow, 'the shell was never listed under its project while connected').toBeVisible({ timeout: 60_000 });
      await expect.poll(() => placeRecorded(page, project), { message: 'the shell\'s place was never recorded on its row', timeout: 30_000 }).toBe(true);
      key = await hostKey(page);
      expect(key).not.toBe('');
      const system = await systemNameOf(page, key);

      await disconnectHost(page);

      // A reload with the host down: no session manager can tell the lens where the shell is.
      await page.goto('/');
      await waitForRestoreSettled(page, 60_000);
      await openProjects(page);

      await expect(projectRow, 'the shell left its project when its host went down').toBeVisible({ timeout: 30_000 });
      await expect.poll(() => placeRecorded(page, project), { message: 'restore did not read the recorded place back', timeout: 10_000 }).toBe(true);
      const unknown = desktopSidebar(page).locator('[role="tree"][aria-label="Unknown repository"]');
      await expect(unknown.locator('[data-kind="folder"]').filter({ hasText: 'unknown folder' })).toHaveCount(0);
      // The lens names the host by its alias wherever it names it, never by the machine's own name.
      const lens = desktopSidebar(page);
      if (system) await expect(lens.locator('[role="tree"]')).not.toContainText(system);
      const chips = projects.locator('.connection-badge');
      for (let i = 0; i < (await chips.count()); i++) await expect(chips.nth(i)).toContainText(ALIAS);
    } catch (e) {
      await test.info().attach('places', { body: await placesDump(page), contentType: 'application/json' });
      throw new Error(`${(e as Error).message}\nplaces: ${(await placesDump(page)).slice(0, 4000)}`);
    } finally {
      if (key) {
        await page.evaluate(async (key) => {
          const m = (await import('/src/lib/stores/connection.svelte.ts' as string)) as { connectionStore: { reconnect(k: string): void } };
          m.connectionStore.reconnect(key);
        }, key).catch(() => {});
        await expect.poll(async () => {
          await page.locator('[data-testid="connection-strip"]').click().catch(() => {});
          const state = await hostRow(page).getAttribute('data-state').catch(() => null);
          await page.keyboard.press('Escape').catch(() => {});
          return state;
        }, { timeout: 200_000 }).toBe('connected').catch(() => {});
      }
      await runCommand(page, `Remove-Item -Recurse -Force "$HOME/${project}" -ErrorAction SilentlyContinue`).catch(() => {});
      await ctx.close().catch(() => {});
    }
  });
});
