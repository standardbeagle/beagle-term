// e2e: linux
import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import { chmodSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';
import { testTempDir } from '../fixtures/temp';

/**
 * A working mark that is scrolled out of view stands still (lib/utils/turn-in-view.ts) and costs no frames. What it
 * says does not wait for that: a terminal that starts to need the user while its card is out of view shows it in the
 * first frame its card is painted in, and one that still works turns again.
 *
 * The program is a fake that says the state written in its own file (OSC 7501).
 */
const CARDS = 8;

async function setMotion(page: Page, value: 'auto' | 'always'): Promise<void> {
  await page.evaluate(async (v) => {
    const mod = (await import('/src/lib/stores/settings.svelte.ts' as string)) as { settingsStore: { setMotionPreference(p: string): void } };
    mod.settingsStore.setMotionPreference(v);
  }, value);
}

/** Every dock card: whether its middle is inside the dock's visible part, and whether a loop on it runs. */
function cards(page: Page): Promise<{ id: string; inView: boolean; moving: boolean; state: string | null }[]> {
  return page.evaluate(() => Array.from(document.querySelectorAll<HTMLElement>('aside.dock-sidebar .dock-card')).map((card) => {
    const ring = card.querySelector<HTMLElement>('.state-ring');
    const r = card.getBoundingClientRect();
    let box = { top: 0, bottom: innerHeight };
    for (let up = card.parentElement; up; up = up.parentElement) {
      if (getComputedStyle(up).overflowY === 'visible') continue;
      const b = up.getBoundingClientRect();
      box = { top: Math.max(box.top, b.top), bottom: Math.min(box.bottom, b.bottom) };
    }
    return {
      id: card.dataset.processId!,
      inView: r.bottom > box.top + 1 && r.top < box.bottom - 1,
      moving: card.getAnimations({ subtree: true }).some((a) => a.playState === 'running' && a.effect?.getTiming().iterations === Infinity),
      state: ring?.dataset.state ?? null
    };
  }));
}

test('a mark out of view stands still, and is right in the first frame it is seen again', async ({ browser }) => {
  test.setTimeout(240_000);
  await closeAllSessions();
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 420 } });
  const page = await ctx.newPage();
  const tmp = testTempDir('marks');
  const base = tmp.file('mark');
  try {
    await waitForSession(page, '/?auto-session');
    await setMotion(page, 'always');
    await expect.poll(() => page.evaluate(() => document.documentElement.dataset.motion), { timeout: 10_000 }).toBe('full');
    const fake = `#!/bin/sh\nprintf '\\033]0;mark %s\\007' "$1"\nfor n in 1 2 3 4 5 6; do echo "line $n of $1"; done\nwhile :; do s=$(cat ${base}.$1 2>/dev/null || echo working); printf '\\033]7501;state=%s\\033\\\\' "$s"; sleep 0.5; done\n`;
    writeFileSync(base, fake);
    chmodSync(base, 0o755);
    const live = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');
    // Which program each card is: its number, by the process the card shows.
    const programs = new Map<string, number>();
    for (let i = 1; i <= CARDS; i++) {
      await textarea(page).fill(`/x ${base} ${i}`);
      await textarea(page).press('Enter');
      await expect(live.last().locator('.inline-pty .xterm')).toBeVisible({ timeout: 30_000 });
      const dock = live.last().getByTestId('pane-dock');
      if (await dock.isVisible()) await dock.click();
      else { await live.last().getByTestId('pane-more').click(); await page.getByTestId('pane-menu-dock').click(); }
      await expect(page.locator('aside.dock-sidebar .dock-card')).toHaveCount(i, { timeout: 15_000 });
      for (const { id } of await cards(page)) if (!programs.has(id)) programs.set(id, i);
    }
    await expect.poll(async () => (await cards(page)).map((c) => c.state), { timeout: 20_000 }).toEqual(Array(CARDS).fill('working'));

    // The dock is taller than the window: some cards are in view and turn, the rest stand still.
    const settled = async () => { const all = await cards(page); return all.every((c) => c.moving === c.inView) && all.some((c) => c.inView) && all.some((c) => !c.inView); };
    await expect.poll(settled, { timeout: 10_000, message: JSON.stringify(await cards(page)) }).toBe(true);

    // The first one starts to need the user while nobody can see its card: the dock is scrolled to its end. Not one further
    // down: what needs the user is drawn first (list-order.ts, needsFirst), so its card would move up into view.
    await page.locator('aside.dock-sidebar .dock-card').last().evaluate((card) => card.scrollIntoView({ block: 'end', behavior: 'instant' }));
    await expect.poll(settled, { timeout: 10_000 }).toBe(true);
    const first = (await cards(page))[0];
    expect(first.inView).toBe(false);
    writeFileSync(`${base}.${programs.get(first.id)}`, 'blocked:kind=permission');
    try {
      await expect.poll(async () => (await cards(page)).find((c) => c.id === first.id)?.state, { timeout: 15_000 }).toBe('needs-input');
    } catch (e) {
      const said = readdirSync(tmp.path).filter((f) => f.startsWith('mark.')).map((f) => `${f}: ${readFileSync(tmp.file(f), 'utf8')}`);
      const names = await page.locator('aside.dock-sidebar .dock-card').evaluateAll((all) => all.map((c) => `${(c as HTMLElement).dataset.processId} ${c.querySelector('.dock-open')?.getAttribute('aria-label')}`));
      throw new Error(`${(e as Error).message}\nfirst ${first.id}\nprograms ${JSON.stringify([...programs])}\n${said.join('\n')}\n${names.join('\n')}`);
    }
    expect((await cards(page)).find((c) => c.id === first.id)!.inView, 'its card stays out of view').toBe(false);

    // Scrolled in: every painted frame from the first on says so, in colour and in words.
    const frames = await page.evaluate(async (id) => {
      const card = Array.from(document.querySelectorAll<HTMLElement>('aside.dock-sidebar .dock-card')).find((c) => c.dataset.processId === id)!;
      const ring = () => card.querySelector<HTMLElement>('.state-ring')!;
      card.scrollIntoView({ block: 'start', behavior: 'instant' });
      const seen: string[] = [];
      for (let i = 0; i < 20; i++) {
        await new Promise((r) => requestAnimationFrame(r));
        seen.push(`${ring().dataset.state} ${getComputedStyle(ring()).getPropertyValue('--ring-color').trim()} ${card.querySelector('.ring-light') ? 'light' : ''}`);
      }
      return [...new Set(seen)];
    }, first.id);
    expect(frames).toHaveLength(1);
    expect(frames[0]).toMatch(/^needs-input \S/);
    expect(frames[0]).not.toContain('light');

    // What came into view with it turns again, what left stands still.
    await expect.poll(async () => (await cards(page)).filter((c) => c.state === 'working').every((c) => c.moving === c.inView), { timeout: 10_000 }).toBe(true);
    expect((await cards(page)).some((c) => c.state === 'working' && !c.inView)).toBe(true);
  } finally {
    await setMotion(page, 'auto').catch(() => {});
    await ctx.close();
    await closeAllSessions();
    tmp.dispose();
  }
});
