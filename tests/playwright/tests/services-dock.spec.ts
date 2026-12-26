// e2e: linux
/**
 * Services in the window (docs/features/services.md, "In the window"), against the real session server: programs meant to
 * stay on are one quiet line at the bottom of the dock, not a ring and a clock each.
 *
 * - Fourteen healthy ones add one line, `Background · N running`, and no item of background work: in the dock, or in the
 *   status bar while no dock is drawn.
 * - One that keeps crashing stands under Needs you in the Inbox, and first in the list the line opens.
 * - Stop and Restart work from that list: a stopped one stays stopped, a restarted one is another process.
 */
import { test, expect, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, desktopSidebar, showDock, waitForSession, workItems } from '../fixtures';
import { unfoldDock } from '../fixtures/dock';

interface Outcome<T> { ok: boolean; value?: T; error?: { message: string } }
async function ask<T = unknown>(page: Page, type: string, payload: object): Promise<Outcome<T>> {
  return page.evaluate(async ({ type, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as { tryRequest(t: string, p: object, o?: object): Promise<unknown> };
    return rpc.tryRequest(type, payload, { timeoutMs: 45_000 });
  }, { type, payload }) as Promise<Outcome<T>>;
}

interface Listed { name: string; state: string; processId: string | null }
const listed = async (page: Page): Promise<Listed[]> => (await ask<{ services: Listed[] }>(page, 'service:list', {})).value?.services ?? [];

test('fourteen healthy services are one line; a crashing one needs you; Stop and Restart work from the list', async ({ page }, testInfo) => {
  test.setTimeout(240_000);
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

  await closeAllSessions();
  await waitForSession(page, '/?auto-session');
  try {
    const add = async (name: string, script: string) => {
      const r = await ask(page, 'service:add', { name, command: 'sh', args: ['-c', script], booking: false });
      expect(r.ok, r.error?.message).toBe(true);
    };
    for (const name of healthy) await add(name, 'echo watching; exec sleep 3600');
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
    await add(crash, 'echo no such account; exit 3');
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
  } finally {
    for (const name of [...healthy, crash]) await ask(page, 'service:remove', { name }).catch(() => {});
    await closeAllSessions().catch(() => {});
  }
});
