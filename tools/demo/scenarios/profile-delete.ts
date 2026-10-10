import type { Page } from '@playwright/test';
import { createProfile, deleteProfilesNamed, listProfiles } from '../lib/backend';
import type { Demo, Scenario } from '../lib/types';
import { blocks, echoMarker, IDLE, stamp, toasts } from './_shared';

// Selectors from session-profiles.spec.ts (ConnectionEditor.svelte / ConnectionPicker.svelte):
const dialog = (page: Page) => page.locator('.overlay[role="dialog"]');
const profileItem = (page: Page, name: string) => page.locator('.profile-list-item', { hasText: name });
const popover = (page: Page) => page.locator('.picker-popover');
// ConnectionPicker.svelte: a profile row is `[data-testid="connection-picker-item"]`.
const pickerProfile = (page: Page, name: string) =>
  popover(page).locator('[data-testid="connection-picker-item"]', { hasText: name });

/** "+ New" → picker → "Manage Connections..." (the picker only exists once a profile does). */
async function openEditor(demo: Demo): Promise<void> {
  const { page, fx, expect } = demo;
  await fx.newTabButton(page).click();
  await expect(popover(page), '"+ New" did not open the connection picker').toBeVisible({ timeout: 5_000 });
  await popover(page).locator('.picker-item.manage-item').click();
  await expect(dialog(page)).toBeVisible({ timeout: 5_000 });
  await expect(dialog(page).locator('.editor-header h2')).toHaveText('Manage Connections');
}

async function closeEditor(demo: Demo): Promise<void> {
  await dialog(demo.page).locator('.close-btn').click();
  await demo.expect(dialog(demo.page)).toBeHidden({ timeout: 5_000 });
}

/** Dismisses the picker by clicking its backdrop, far from the popover (anchored at "+ New"). */
async function closePicker(demo: Demo): Promise<void> {
  const size = demo.page.viewportSize() ?? { width: 1280, height: 720 };
  await demo.page.locator('.picker-backdrop').click({ position: { x: size.width - 40, y: size.height - 40 } });
  await demo.expect(popover(demo.page)).toHaveCount(0, { timeout: 5_000 });
}

/**
 * The fix: session.svelte.ts `deleteProfile` is a correlated request. It used to remove the row
 * optimistically, then listen for ANY `profile:error` for five seconds and roll back on it — so
 * an unrelated failure resurrected a deleted profile, and a real failure after the window left
 * the UI claiming success.
 */
export const profileDelete: Scenario = {
  id: 'profile-delete',
  title: 'A connection profile can be created, used and deleted — and stays deleted',
  summary:
    'A profile is created in Manage Connections, used to open a connection where the ' +
    'environment allows (WSL), then deleted. It must disappear from the editor and the picker, ' +
    'the backend must confirm the delete, and no error toast may appear.',
  claim:
    'Deleting a connection profile removes it for good: the backend acknowledges the delete, the ' +
    'profile does not come back, and no error is shown.',
  requires: ['local'],
  optional: ['wsl'],
  timeoutMs: 8 * 60_000,

  async run(demo) {
    const { page, fx, expect, env } = demo;
    const id = stamp();
    const useWsl = env.wsl.available && !!env.wsl.distro;
    const name = useWsl ? `Demo WSL ${id}` : `Demo SSH ${id}`;
    const seedName = `demo-seed ${id}`;

    // Whatever happens, leave no demo profile behind in the instance's database.
    demo.onCleanup(async () => { await deleteProfilesNamed((n) => n.includes(id)); });

    // "Manage Connections..." is only reachable through the picker, and "+ New" only opens the
    // picker when a profile exists. On an empty database one is seeded so the editor can be
    // reached the way a user reaches it; the profile under test is still created in the UI.
    if ((await listProfiles()).length === 0) {
      await createProfile({ name: seedName, transportKind: 'ssh', hostname: 'seed.example.invalid', port: 22 });
      demo.note(`The profile list was empty, so "${seedName}" was seeded over the backend socket to make the picker (and so Manage Connections) reachable. It is removed afterwards.`);
    }

    await demo.step('Open Manage Connections', async () => {
      await demo.openLocal();
      await openEditor(demo);
      await demo.caption('Manage Connections, opened from "+ New".');
      await demo.pause(1000);
    });

    await demo.step(`Create the profile "${name}"`, async () => {
      await page.locator('.profile-list-actions .action-btn', { hasText: '+ Add' }).click();
      await page.locator('#ce-name').fill(name);
      if (useWsl) {
        await page.locator('#ce-kind').selectOption('wsl');
        // ConnectionEditor.svelte renders #ce-distro as a <select> when distros were detected,
        // otherwise as a text input.
        const distro = page.locator('#ce-distro');
        await expect(distro).toBeVisible({ timeout: 5_000 });
        if ((await distro.evaluate((el) => el.tagName)) === 'SELECT') await distro.selectOption(env.wsl.distro!);
        else await distro.fill(env.wsl.distro!);
      } else {
        await expect(page.locator('#ce-kind')).toHaveValue('ssh');
        await page.locator('#ce-hostname').fill(`demo-${id}.example.invalid`);
      }
      await page.locator('.action-btn.primary', { hasText: 'Save' }).click();
      await expect(page.locator('.test-result.ok')).toContainText('Saved', { timeout: 5_000 });
      await expect(profileItem(page, name)).toBeVisible({ timeout: 5_000 });
      await demo.caption(`Profile "${name}" saved.`);
      await demo.pause(1200);
      await closeEditor(demo);
    }, { note: useWsl ? `WSL profile for distro ${env.wsl.distro}` : 'SSH profile for a host that does not exist (never connected)' });

    if (useWsl) {
      await demo.step('Connect once using the profile', async () => {
        const before = await fx.tabs(page).count();
        await fx.newTabButton(page).click();
        await expect(pickerProfile(page, name)).toBeVisible({ timeout: 5_000 });
        await demo.caption('Connecting with the new profile…');
        await pickerProfile(page, name).click();
        await expect(fx.tabs(page)).toHaveCount(before + 1, { timeout: 15_000 });
        // Ready means BOUND to the remote host, not "the textarea says Enter command" (AGENTS.md):
        // the connection badge only renders once the tab is on a non-local session manager.
        await expect(
          page.locator('.tab-bar .tab.active .connection-badge'),
          'the profile\'s tab never bound to the WSL host'
        ).toHaveText(/\S/, { timeout: 180_000 });
        await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE, { timeout: 60_000 });
        const probe = echoMarker('profile-connected', id);
        await fx.runCommand(page, probe.command);
        await expect(blocks(page).last()).toContainText(probe.marker, { timeout: 30_000 });
        await demo.caption('Connected through the profile; a command ran on the WSL host.');
        await demo.pause(1500);
      });
    } else {
      demo.skipStep('Connect once using the profile', `${env.wsl.reason ?? 'WSL unavailable'} — create and delete are still shown, on a profile that was never connected`);
    }

    await demo.step('Delete the profile (Delete, then Confirm Delete)', async () => {
      await openEditor(demo);
      await profileItem(page, name).click();
      const deleteBtn = page.locator('.delete-btn');
      await expect(deleteBtn).toContainText('Delete');
      await deleteBtn.click();
      await expect(deleteBtn).toContainText('Confirm Delete');
      await demo.pause(700);
      const mark = demo.ws.mark();
      await deleteBtn.click();
      await expect(profileItem(page, name)).toHaveCount(0, { timeout: 5_000 });
      // The row vanishing is optimistic. This is the backend's own confirmation — or its refusal.
      const reply = await demo.ws.waitFor(
        (m) => m.type === 'profile:deleted' || m.type === 'profile:error',
        { dir: 'received', since: mark, timeoutMs: 15_000 }
      );
      expect(reply.type, `the backend refused the delete: ${JSON.stringify(reply.payload)}`).toBe('profile:deleted');
      await demo.caption('Deleted — and the backend confirmed it.');
      await demo.pause(1500);
    });

    await demo.step('It is gone from the editor and the picker, with no error toast', async () => {
      await expect(profileItem(page, name), 'the deleted profile came back in the editor (rolled back)').toHaveCount(0);
      await expect(toasts(page).filter({ hasText: /profile|delet/i })).toHaveCount(0);
      await closeEditor(demo);

      const remaining = (await listProfiles()).filter((p) => p.name === name);
      expect(remaining, 'the backend still lists the deleted profile').toHaveLength(0);

      if ((await listProfiles()).length > 0) {
        await fx.newTabButton(page).click();
        await expect(popover(page)).toBeVisible({ timeout: 5_000 });
        await expect(pickerProfile(page, name)).toHaveCount(0);
        await demo.caption('The picker no longer offers the deleted profile.');
        await demo.pause(1500);
        await closePicker(demo);
      }
      await expect(toasts(page).filter({ hasText: /profile|delet/i })).toHaveCount(0);
    });
  },
};
