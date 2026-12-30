// e2e: linux
/**
 * Services in the window (docs/features/services.md, "In the window"), against the real session server: programs meant to
 * stay on are one quiet line at the bottom of the dock, not a ring and a clock each.
 *
 * - Fourteen healthy ones add one line, `Background · N running`, and no item of background work: in the dock, or in the
 *   status bar while no dock is drawn.
 * - One that keeps crashing stands under Needs you in the Inbox, and first in the list the line opens.
 * - Stop and Restart work from that list: a stopped one stays stopped, a restarted one is another process.
 *
 * They are added and removed as a user's agent does it, with `bctl service` in a terminal: each time the window asks, and
 * the test presses Allow.
 */
import { test, expect, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { closeAllSessions, desktopSidebar, showDock, textarea, waitForSession, workItems } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { unfoldDock } from '../fixtures/dock';
import { testTempDir } from '../fixtures/temp';

interface Outcome<T> { ok: boolean; value?: T; error?: { message: string } }
async function ask<T = unknown>(page: Page, type: string, payload: object): Promise<Outcome<T>> {
  return page.evaluate(async ({ type, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as { tryRequest(t: string, p: object, o?: object): Promise<unknown> };
    return rpc.tryRequest(type, payload, { timeoutMs: 45_000 });
  }, { type, payload }) as Promise<Outcome<T>>;
}

interface Listed { name: string; state: string; processId: string | null }
const listed = async (page: Page): Promise<Listed[]> => (await ask<{ services: Listed[] }>(page, 'service:list', {})).value?.services ?? [];

const psQuote = (text: string): string => `'${text.replaceAll("'", "''")}'`;
const read = (path: string): string => { try { return readFileSync(path, 'utf8').trim(); } catch { return ''; } };

/** A terminal that runs `bctl service` once per name, one step after another, each step when the test says so. */
async function serviceTerminal(page: Page, dir: string, steps: Record<string, { names: string[]; line: (name: string) => string }>) {
  const script = [
    `$bctl = ${psQuote(buildBctl())}; Set-Location -LiteralPath ${psQuote(dir)}`,
    ...Object.entries(steps).flatMap(([step, { names, line }]) => [
      `while (-not (Test-Path '${step}.go')) { Start-Sleep -Milliseconds 200 }`,
      ...names.map((name) => `& $bctl service ${line(name)} *> '${step}-${name}.said'; Set-Content '${step}-${name}.exit' $LASTEXITCODE`),
    ]),
  ].join('\n');
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
  await textarea(page).press('Enter');
  return async (step: string): Promise<void> => {
    writeFileSync(join(dir, `${step}.go`), '');
    for (const name of steps[step].names) {
      const question = page.getByTestId('consent-dialog').filter({ hasText: name });
      await expect(question, `the window did not ask about ${name}`).toBeVisible({ timeout: 60_000 });
      await question.getByTestId('consent-allow').click();
      await expect.poll(() => read(join(dir, `${step}-${name}.exit`)), { timeout: 45_000 }).not.toBe('');
      expect(read(join(dir, `${step}-${name}.exit`)), read(join(dir, `${step}-${name}.said`))).toBe('0');
    }
  };
}

test('fourteen healthy services are one line; a crashing one needs you; Stop and Restart work from the list', async ({ page }, testInfo) => {
  test.setTimeout(360_000);
  const t = randomUUID().slice(0, 6);
  const healthy = Array.from({ length: 14 }, (_, i) => `steady-${String(i + 1).padStart(2, '0')}-${t}`);
  const crash = `crashing-${t}`;
  const mine = async () => (await listed(page)).filter((s) => s.name.endsWith(t));
  const one = async (name: string) => (await mine()).find((s) => s.name === name);
  const row = (name: string) => page.locator(`[data-testid="service-row"][data-name="${name}"]`);
  const shot = async (name: string) => {
    const path = testInfo.outputPath(`${name}.png`);
    await page.screenshot({ path });
    await testInfo.attach(name, { path, contentType: 'image/png' });
  };

  const add = (script: string) => (name: string) => `add ${name} --direct -- sh -c ${psQuote(script)}`;
  const dir = testTempDir('services-dock');
  let run: ((step: string) => Promise<void>) | undefined;

  await closeAllSessions();
  await waitForSession(page, '/?auto-session');
  try {
    run = await serviceTerminal(page, dir.path, {
      healthy: { names: healthy, line: add('echo watching; exec sleep 3600') },
      crash: { names: [crash], line: add('echo no such account; exit 3') },
      remove: { names: [...healthy, crash], line: (name) => `remove ${name}` },
    });
    await run('healthy');
    await expect.poll(async () => (await mine()).filter((s) => s.state === 'running').length, { timeout: 60_000 }).toBe(14);

    // ---- one line, and nothing else ----------------------------------------------------------------------
    // Nothing is docked, so there is no dock: the status bar has the line.
    const line = page.getByTestId('services-line');
    await expect(line).toHaveCount(1, { timeout: 30_000 });
    await expect(line).toBeVisible();
    await expect(line).toContainText('14 running', { timeout: 30_000 });
    await shot('0-no-dock');
    await showDock(page);
    await unfoldDock(page);
    await expect(line).toHaveCount(1);
    await expect(line).toBeVisible();
    await expect(line).toContainText(/14( running)?$/, { timeout: 30_000 });
    // Past the grace a new terminal is given to be placed (10 s) and the time an item takes to be drawn.
    const ids = (await mine()).map((s) => s.processId);
    await expect.poll(() => page.evaluate(async (ids) => {
      const m = (await import('/src/lib/stores/unplaced.svelte.ts' as string)) as { unplacedStore: { refresh(): Promise<void>; hosts: { processes: { processId: string; service?: boolean }[] }[] } };
      await m.unplacedStore.refresh();
      return m.unplacedStore.hosts.flatMap((h) => h.processes).filter((p) => p.service && ids.includes(p.processId)).length;
    }, ids), { timeout: 45_000, message: 'the session server never listed them as services' }).toBe(14);
    for (const id of ids) await expect(workItems(page).and(page.locator(`[data-process-id="terminal:${id}"]`))).toHaveCount(0);
    await expect(line.locator('svg, [class*="ring"]')).toHaveCount(0);
    await shot('1-one-line');

    // ---- keeps crashing ----------------------------------------------------------------------------------
    await run('crash');
    await expect.poll(async () => (await one(crash))?.state, { timeout: 120_000, message: 'it was never stopped as a crash loop' }).toBe('crash-loop');
    await desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
    const entry = desktopSidebar(page).locator('[data-testid="inbox-needs"] li').filter({ hasText: crash });
    await expect(entry, 'a crash loop is one entry under Needs you').toHaveCount(1, { timeout: 30_000 });

    await line.click();
    const panel = page.getByTestId('services-panel');
    await expect(panel).toBeVisible();
    await expect(row(crash)).toHaveAttribute('data-state', 'crash-loop', { timeout: 30_000 });
    await expect(panel.getByTestId('service-row').first()).toHaveAttribute('data-name', crash);
    await shot('2-list');

    // ---- Stop, Start, Restart ----------------------------------------------------------------------------
    const target = healthy[0];
    await row(target).getByTestId('service-stop').click();
    await expect(row(target)).toHaveAttribute('data-state', 'stopped', { timeout: 30_000 });
    expect((await one(target))?.processId ?? null).toBeNull();
    await row(target).getByTestId('service-start').click();
    await expect(row(target)).toHaveAttribute('data-state', 'running', { timeout: 30_000 });
    const before = (await one(healthy[1]))!.processId;
    await row(healthy[1]).getByTestId('service-restart').click();
    await expect.poll(async () => {
      const s = await one(healthy[1]);
      return s?.state === 'running' && !!s.processId && s.processId !== before;
    }, { timeout: 30_000, message: 'Restart did not bring up another process' }).toBe(true);

    await page.keyboard.press('Escape');
    await expect(panel).toHaveCount(0);
    await run('remove');
    expect(await mine(), 'a removed service is still listed').toEqual([]);
  } finally {
    // After a failure the declarations stay with the test's daemon: nothing of them may run on.
    for (const s of await mine().catch(() => [])) await ask(page, 'service:stop', { name: s.name }).catch(() => {});
    await closeAllSessions().catch(() => {});
    dir.dispose();
  }
});
