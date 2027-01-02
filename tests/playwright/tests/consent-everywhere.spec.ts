// e2e: linux
/**
 * What only the user may allow a program is asked wherever the user is in the window (ConsentDialog, docs/features/addons.md):
 * a terminal on ANOTHER desktop, which the user has set to ignore, runs `bctl addon add` three times.
 *
 *   1. Denied from the desktop the user is on: nothing is added, and the command says that they declined.
 *   2. Put off with Later and never answered: a marker stays on the status bar and brings the question back, the asking
 *      terminal shows it as a card too, and when its time is over the command says that nobody answered.
 *   3. Allowed from the desktop the user is on: added.
 *
 * The command says meanwhile that it waits. The time is ten minutes (UserConsentTests); the E2E backends shorten it with
 * BEAGLE_CONSENT_SECONDS.
 */
import { randomUUID } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { addDesktop, resetAppState, tabs, textarea } from '../fixtures/index';
import { buildBctl } from '../fixtures/bctl';

const ACTIVE = '.desktop-content:not(.hidden)';
const quote = (s: string) => `'${s.replaceAll("'", "''")}'`;

async function request<T>(page: Page, type: string, payload: object): Promise<T> {
  const out = await page.evaluate(async ({ type, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as { tryRequest(t: string, p: object, o?: object): Promise<unknown> };
    return rpc.tryRequest(type, payload, { timeoutMs: 45_000 });
  }, { type, payload }) as { ok: boolean; value?: T; error?: { message: string } };
  if (!out.ok) throw new Error(`${type}: ${out.error?.message}`);
  return out.value!;
}

/** What the asker has written, or nothing yet. */
const read = (path: string) => (existsSync(path) ? readFileSync(path, 'utf8').replace(/^\uFEFF/, '').trim() : '');

test('a question from an ignored terminal on another desktop is answered where the user is, and no answer is not a no', async ({ localPage: page, tempDir }, info) => {
  test.setTimeout(300_000);
  await resetAppState(page);
  const token = randomUUID().slice(0, 6);
  const name = (step: string) => `consent-${step}-${token}`;
  const steps = ['deny', 'silence', 'allow'];
  const dir = tempDir.file(`bt-consent-${token}`);
  mkdirSync(dir);
  const shoot = async (label: string) => {
    const path = info.outputPath(`${label}.png`);
    await page.screenshot({ path });
    await info.attach(label, { path, contentType: 'image/png' });
  };

  // The asker: at each `<step>.go` it asks, and leaves what the command said and its exit code.
  const script = [
    `Set-Location ${quote(dir)}`,
    'Set-Content id.txt $env:BEAGLE_PROCESS_ID',
    `foreach ($step in ${steps.map(quote).join(',')}) {`,
    '  while (-not (Test-Path "$step.go")) { Start-Sleep -Milliseconds 200 }',
    `  & ${quote(buildBctl())} addon add "consent-$step-${token}" --direct --about 'Asked for on another desktop' -- pwsh -NoProfile -Command 'Start-Sleep 3600' *> "$step.said"`,
    '  Set-Content "$step.exit" $LASTEXITCODE',
    '}'
  ].join('\n');
  const go = (step: string) => writeFileSync(join(dir, `${step}.go`), '');
  const exitOf = (step: string) => read(join(dir, `${step}.exit`));
  const said = (step: string) => read(join(dir, `${step}.said`));
  const listed = async (step: string) =>
    (await request<{ items: { id: string }[] }>(page, 'addon:hooked', {})).items.some((i) => i.id === `program:${name(step)}`);

  const dialog = page.getByTestId('consent-dialog');
  const marker = page.getByTestId('status-consent-waiting');

  try {
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
    await expect.poll(() => read(join(dir, 'id.txt')), { timeout: 60_000, message: 'the asking terminal never started' }).not.toBe('');
    const processId = read(join(dir, 'id.txt'));
    const sessionManagerId = await page.evaluate(async () => {
      const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
        desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null } };
      return m.desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
    });
    await request(page, 'process:set-attention', { sessionManagerId, processId, ignored: true });
    await addDesktop(page);

    // ---- 1. Deny, from this desktop -----------------------------------------------------------------------------
    go('deny');
    await expect(dialog, 'the question is not shown on this desktop').toBeVisible({ timeout: 45_000 });
    await expect(dialog).toContainText(name('deny'));
    await expect(dialog.locator('pre code').filter({ hasText: 'Start-Sleep 3600' }).first()).toBeVisible({ timeout: 30_000 });
    // What the user allows is never cut off at the edge.
    await expect(dialog.locator('pre code').first()).toHaveCSS('white-space-collapse', 'preserve');
    await expect(dialog.locator('pre code').first()).toHaveCSS('text-wrap-mode', 'wrap');
    await expect.poll(() => said('deny'), { message: 'the command does not say that it waits' }).toContain('Waiting for the user to answer');
    await shoot('1-asked-on-another-desktop');
    await dialog.getByTestId('consent-deny').click();
    await expect(dialog).toHaveCount(0, { timeout: 15_000 });
    await expect.poll(() => exitOf('deny'), { timeout: 30_000 }).toBe('1');
    expect(said('deny')).toContain('the user declined in the window');
    expect(await listed('deny')).toBe(false);

    // ---- 2. Later, and then nothing -----------------------------------------------------------------------------
    go('silence');
    await expect(dialog).toContainText(name('silence'), { timeout: 45_000 });
    // It leaves the keyboard where the user types until they turn to it: a click anywhere on it does.
    await dialog.getByTestId('consent-where').click();
    await page.keyboard.press('Escape');
    await expect(dialog).toHaveCount(0);
    await expect(marker).toContainText('1 request waits for your answer');
    await shoot('2-put-off');
    await marker.click();
    await expect(dialog).toContainText(name('silence'));
    await dialog.getByTestId('consent-later').click();
    await expect(dialog).toHaveCount(0);

    // The terminal that asked shows it as well, though it is ignored.
    await tabs(page).nth(0).click();
    const card = page.locator(`${ACTIVE} [data-testid^="surface-beagle-consent-"], ${ACTIVE} [data-testid="post-marker"]`).first();
    await expect(card, 'the asking terminal shows nothing').toBeVisible({ timeout: 15_000 });
    await shoot('3-on-its-own-terminal');
    await tabs(page).nth(1).click();

    await expect.poll(() => exitOf('silence'), { timeout: 90_000 }).toBe('1');
    expect(said('silence')).toContain('the user did not answer in the window');
    expect(said('silence')).not.toContain('declined');
    await expect(marker).toHaveCount(0, { timeout: 15_000 });
    expect(await listed('silence')).toBe(false);

    // ---- 3. Allow, from this desktop ----------------------------------------------------------------------------
    go('allow');
    await expect(dialog).toContainText(name('allow'), { timeout: 45_000 });
    await dialog.getByTestId('consent-allow').click();
    await expect.poll(() => exitOf('allow'), { timeout: 45_000 }).toBe('0');
    expect(await listed('allow')).toBe(true);
    await expect(dialog).toHaveCount(0);
  } catch (error) {
    await shoot('failure').catch(() => {});
    for (const step of steps) console.log(`[consent] ${step}: exit ${exitOf(step)}\n${said(step)}`);
    throw error;
  } finally {
    for (const step of steps) await request(page, 'addon:remove', { name: name(step) }).catch(() => {});
    // The asking terminal is a tile, which the reset leaves running. The desktop is shared with the specs that follow:
    // dock-quick-undo ends its console and is given a new one only on a desktop with nothing else on it.
    await page.evaluate(async (asker) => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
        desktopStore: {
          desktops: Array<{ id: string; processes: Array<{ id: string; daemonProcessId?: string }> }>;
          killProcess(desktopId: string, processId: string): void;
        } };
      for (const d of desktopStore.desktops) {
        const tile = d.processes.find((p) => p.daemonProcessId === asker);
        if (tile) desktopStore.killProcess(d.id, tile.id);
      }
    }, read(join(dir, 'id.txt'))).catch(() => {});
    await resetAppState(page).catch(() => {});
  }
});
