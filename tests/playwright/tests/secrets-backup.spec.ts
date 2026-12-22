// e2e: windows: branches on win32
/**
 * Settings › Secrets › Recovery and backups, end to end against the E2E instance's own vault
 * (docs/design/secrets/SPEC.md §4.4, §4.5): set up a recovery key, back up to a folder, run the
 * after-backup hook and see its status, then delete a secret and restore it from the backup file.
 *
 * Everything the spec makes is its own: a uniquely named secret, a temp folder, and the folder and hook
 * settings it clears at the end. The recovery key it sets stays (the instance is `e2e`, never a user's).
 */
import { existsSync, mkdtempSync, readdirSync, readFileSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { appMenu, resetAppState } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

test.describe.configure({ mode: 'serial' });

async function rpc(page: Page, method: string, payload: Record<string, unknown> = {}): Promise<{ ok: boolean; value?: unknown; error?: string }> {
  return page.evaluate(async ({ method, payload }) => {
    const m = (await import('/src/lib/stores/rpc.ts' as string)) as {
      tryRequest(m: string, p: Record<string, unknown>, o?: { timeoutMs?: number }): Promise<
        { ok: true; value: unknown } | { ok: false; error: { message: string } }>;
    };
    const r = await m.tryRequest(method, payload, { timeoutMs: 30_000 });
    return r.ok ? { ok: true, value: r.value } : { ok: false, error: r.error.message };
  }, { method, payload });
}

/**
 * Skips with the reason when this daemon has no vault. On the Windows E2E boxes the backend is started from an
 * SSH session, and DPAPI refuses a key-authenticated SSH logon ("Access is denied": no user credentials to
 * unlock the master key), so the vault cannot open there however the code behaves.
 */
async function requireVault(page: Page): Promise<void> {
  const list = await rpc(page, 'secret:list');
  test.skip(!list.ok, `the secrets vault is not available to this E2E daemon: ${list.error}`);
}

/** Settings is a modal: left open, it covers the tabs the next test's resetAppState clicks. */
async function closeSettings(page: Page): Promise<void> {
  const dialog = page.getByRole('dialog', { name: /Settings/i });
  if (!(await dialog.isVisible().catch(() => false))) return;
  await page.getByRole('button', { name: 'Close settings' }).click();
  const discard = page.getByRole('button', { name: 'Discard changes' });
  if (await discard.isVisible({ timeout: 1_000 }).catch(() => false)) await discard.click();
  await expect(dialog).toHaveCount(0, { timeout: 5_000 });
}

test.afterEach(async ({ localPage: page }) => {
  await closeSettings(page);
});

async function openSecrets(page: Page): Promise<void> {
  await appMenu(page, 'settings');
  const dialog = page.getByRole('dialog', { name: /Settings/i });
  await expect(dialog).toBeVisible({ timeout: 5_000 });
  await dialog.locator('.nav-item', { hasText: 'Secrets' }).click();
  await expect(page.getByTestId('recovery-block')).toBeVisible({ timeout: 15_000 });
}

test('recovery key → backup → hook → restore, all from Settings', async ({ localPage: page }) => {
  test.setTimeout(180_000);
  await resetAppState(page);
  await requireVault(page);
  const token = randomUUID().slice(0, 8).toUpperCase();
  const name = `E2E_BACKUP_${token}`;
  const value = `e2e-backup-value-${token}-x`;
  const folder = mkdtempSync(join(e2eTmpdir(), `beagle-backups-${token}-`));
  const hookOut = join(folder, 'hook-reason.txt');

  const put = await rpc(page, 'secret:put', { name, value, scopes: ['local'] });
  expect(put.ok, put.error).toBe(true);

  try {
    await openSecrets(page);

    // 1. The recovery key: shown once, confirmed by its last group. A vault an earlier run left a key on
    //    makes a new one, which is the path that must warn about old backups.
    if (await page.getByTestId('recovery-replace').isVisible().catch(() => false)) {
      await page.getByTestId('recovery-replace').click();
      await expect(page.getByTestId('recovery-block')).toContainText('keep the old key too');
      await page.getByTestId('recovery-replace-confirm').click();
    } else {
      await expect(page.getByTestId('recovery-missing')).toBeVisible();
      await page.getByTestId('recovery-setup').click();
    }
    const keyEl = page.getByTestId('recovery-key');
    await expect(keyEl).toHaveText(/^([0-9A-Z]{7}-){7}[0-9A-Z]{7}$/, { timeout: 15_000 });
    const recoveryKey = (await keyEl.textContent())!.trim();
    await expect(page.getByTestId('recovery-csv')).toBeVisible();
    await page.getByTestId('recovery-block').screenshot({ path: test.info().outputPath('recovery-key.png') });

    await page.getByTestId('recovery-confirm-input').fill('AAAAAAA');
    await page.getByTestId('recovery-confirm').click();
    await expect(page.getByTestId('recovery-block').getByRole('alert')).toBeVisible();
    await page.getByTestId('recovery-confirm-input').fill(recoveryKey.split('-').at(-1)!.toLowerCase());
    await page.getByTestId('recovery-confirm').click();
    await expect(page.getByTestId('recovery-status')).toBeVisible({ timeout: 15_000 });
    await expect(keyEl).toHaveCount(0); // shown once: gone after confirming

    // 2. The folder: saving it writes the first backup.
    await page.getByTestId('backup-folder').fill(folder);
    await page.getByTestId('backup-folder-save').click();
    await page.getByTestId('backup-now').click();
    await expect(page.getByTestId('backup-status')).toContainText('Last good backup', { timeout: 30_000 });
    const backups = () => readdirSync(folder).filter((f) => f.endsWith('.btbackup'));
    await expect.poll(() => backups().length, { timeout: 15_000 }).toBeGreaterThan(0);
    const file = join(folder, backups().sort().at(-1)!);
    const text = readFileSync(file, 'utf8');
    const header = JSON.parse(text) as { format?: string; instance?: string };
    expect(header.format).toBe('beagleterm-secrets-backup');
    expect(header.instance).toBe(process.env.BEAGLE_E2E_INSTANCE || 'e2e');
    expect(text).not.toContain(value);
    expect(text).not.toContain(name);
    expect(readdirSync(folder).filter((f) => f.endsWith('.tmp'))).toEqual([]);

    // 3. The hook: configure, test, and the status says how it went.
    const command = process.platform === 'win32'
      ? `Set-Content -LiteralPath '${hookOut}' -Value $env:BEAGLE_BACKUP_REASON`
      : `printf %s "$BEAGLE_BACKUP_REASON" > '${hookOut}'`;
    await page.getByTestId('hook-command').fill(command);
    await page.getByTestId('hook-save').click();
    await expect(page.getByTestId('hook-current')).toHaveText(command, { timeout: 15_000 });
    await page.getByTestId('hook-test').click();
    await expect(page.getByTestId('hook-status')).toContainText('Last upload succeeded', { timeout: 60_000 });
    await expect.poll(() => (existsSync(hookOut) ? readFileSync(hookOut, 'utf8').trim() : ''), { timeout: 15_000 }).toBe('test');
    await page.getByTestId('hook-block').screenshot({ path: test.info().outputPath('hook-status.png') });

    // A failing hook is a warning with the exit code, never silence.
    await page.getByTestId('hook-command').fill('exit 7');
    await page.getByTestId('hook-save').click();
    await page.getByTestId('hook-test').click();
    await expect(page.getByTestId('hook-status')).toContainText('Last upload failed', { timeout: 60_000 });
    await expect(page.getByTestId('hook-status')).toContainText('exit 7');
    await expect(page.getByTestId('hook-view-log')).toBeVisible();

    // 4. Lose the secret, then restore it from the file with the key.
    const del = await rpc(page, 'secret:delete', { name });
    expect(del.ok, del.error).toBe(true);
    await page.getByTestId('restore-open').click();
    await page.getByTestId('restore-path').fill(file);
    await page.getByTestId('restore-key').fill(recoveryKey);
    await page.getByTestId('restore-check').click();
    await expect(page.getByTestId('restore-from')).toBeVisible({ timeout: 30_000 });
    await expect(page.getByTestId('restore-item').filter({ hasText: name })).toContainText('new');
    await page.getByTestId('restore-block').screenshot({ path: test.info().outputPath('restore-preview.png') });
    await page.getByTestId('restore-confirm').click();
    await expect(page.getByTestId('restore-done')).toContainText('added', { timeout: 30_000 });

    const list = await rpc(page, 'secret:list');
    expect(list.ok, list.error).toBe(true);
    const names = ((list.value as { secrets: { name: string }[] }).secrets ?? []).map((s) => s.name);
    expect(names).toContain(name);
  } finally {
    await rpc(page, 'secret:backupHookClear').catch(() => undefined);
    await rpc(page, 'secret:backupConfigure', { folder: '' }).catch(() => undefined); // no folder: nothing to fail later
    await rpc(page, 'secret:delete', { name }).catch(() => undefined);
    rmSync(folder, { recursive: true, force: true });
  }
});

test('an edit says whether the value changed, and a paste over the hidden value replaces it', async ({ localPage: page }) => {
  test.setTimeout(90_000);
  await resetAppState(page);
  await requireVault(page);
  const name = `E2E_EDIT_${randomUUID().slice(0, 8).toUpperCase()}`;
  const put = await rpc(page, 'secret:put', { name, value: 'e2e-original-value-123', scopes: ['local'] });
  expect(put.ok, put.error).toBe(true);
  try {
    await openSecrets(page);
    const saved = page.getByTestId('collection-saved');

    // An edit that does not touch the value says so where it can be seen.
    await page.getByRole('button', { name: `Edit ${name}`, exact: true }).click();
    const replace = page.getByTestId('secret-replace-value');
    await expect(replace).toBeVisible();
    await expect(replace).toHaveClass(/sk-btn-primary/);
    await page.locator('[data-sk-editor]').getByLabel('Description').fill('release uploads');
    await page.getByRole('button', { name: 'Save changes' }).click();
    await expect(saved).toHaveText(`${name}: Saved — value unchanged`);
    await page.locator('.collection').first().screenshot({ path: test.info().outputPath('saved-value-unchanged.png') });

    // A paste while the value is hidden opens the field and lands there.
    await page.getByRole('button', { name: `Edit ${name}`, exact: true }).click();
    await expect(saved).toHaveCount(0);
    await replace.focus();
    await replace.evaluate((el) => {
      const data = new DataTransfer();
      data.setData('text/plain', 'e2e-pasted-value-456\n');
      el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
    });
    const newValue = page.locator('[data-sk-editor]').getByLabel('New value');
    await expect(newValue).toBeFocused();
    await expect(newValue).toHaveValue('e2e-pasted-value-456');
    await page.getByRole('button', { name: 'Save changes' }).click();
    await expect(saved).toHaveText(`${name}: Saved — value replaced`);
  } finally {
    await rpc(page, 'secret:delete', { name }).catch(() => undefined);
  }
});
