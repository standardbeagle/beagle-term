// e2e: linux and windows: starts a .cmd program there
/**
 * Ctrl+Shift+D and the leader's Send to dock send ONE thing to the dock: the terminal that has the keyboard, or the one in
 * front. Reported as "ctrl shift D highlighted a docked item and ctrl B then d undocked some random terminals", with
 * several terminals docked and an agent's terminal in front: the chords docked the shell around the agent, and handed
 * the front to a process that was itself docked.
 *
 * Every press is checked against the whole desktop: what is docked, what is in front, where the keyboard is, and that
 * no other process's placement was sent to the daemon.
 */

import { test, expect, type Page } from '@playwright/test';
import { chmodSync, mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { closeAllSessions, isWindows, runCommand, statusMenu, textarea, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';
import { runLeader } from '../fixtures/leader';
import { dockOpen } from '../fixtures/dock';

const active = '.desktop-content:not(.hidden)';

/** A program named `name` that prints a line and stays. Named `claude` it is an agent to the daemon. */
function writeProgram(name: string): string {
  const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-dock-chord-'));
  const js = join(dir, `${name}.js`);
  writeFileSync(js, `console.log('${name}-ready'); setInterval(() => {}, 60000);\n`);
  const path = join(dir, isWindows ? `${name}.cmd` : name);
  writeFileSync(path, isWindows ? `@node "${js}"\r\n` : `#!/bin/sh\nexec node "${js}"\n`);
  if (!isWindows) chmodSync(path, 0o755);
  return path.replace(/\\/g, '/');
}

interface State {
  front: string | null;
  docked: string[];
  /** Each process, by id: its type, and the daemon process a terminal tile shows. */
  processes: Record<string, { type: string; terminal: string | null }>;
}

const state = (page: Page): Promise<State> => page.evaluate(async () => {
  const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: {
    activeDesktop: { id: string; foregroundProcessId: string | null;
      processes: { id: string; type: string; daemonProcessId?: string }[] } } };
  const { dockStore } = (await import('/src/lib/stores/dock.svelte.ts' as string)) as {
    dockStore: { dockedFor(desktopId: string): string[] } };
  const d = desktopStore.activeDesktop;
  return {
    front: d.foregroundProcessId,
    docked: [...dockStore.dockedFor(d.id)],
    processes: Object.fromEntries(d.processes.map((p) => [p.id, { type: p.type, terminal: p.daemonProcessId ?? null }]))
  };
});

/** Starts a terminal at the prompt; resolves once it has the keyboard, with its block and daemon process. */
async function start(page: Page, name: string): Promise<{ execution: string; terminal: string }> {
  await runCommand(page, `/x ${writeProgram(name)}`);
  await expect.poll(() => page.evaluate(() => !!document.activeElement?.closest('.xterm')), { timeout: 30_000 }).toBe(true);
  // The keyboard arrives before the daemon has answered the spawn; a terminal is docked once it runs.
  const terminalOf = () => page.evaluate(async () => {
    const id = document.activeElement?.closest('.execution-block')?.getAttribute('data-execution-id');
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { getLiveInlinePtySession(id: string): string | null | undefined } };
    return id ? { execution: id, terminal: desktopStore.getLiveInlinePtySession(id) ?? '' } : { execution: '', terminal: '' };
  });
  await expect.poll(async () => (await terminalOf()).terminal, { timeout: 30_000 }).not.toBe('');
  return terminalOf();
}

/** Starts a terminal and docks it, as its block's own Dock control does. */
async function startDocked(page: Page, name: string): Promise<string> {
  const { execution, terminal } = await start(page, name);
  const outcome = await page.evaluate(async (id) => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { dockTerminal(id: string): { ok: boolean; processId?: string; reason?: string } } };
    return desktopStore.dockTerminal(id);
  }, execution);
  expect(outcome.ok, outcome.reason).toBe(true);
  await expect.poll(async () => (await state(page)).processes[outcome.processId!]?.terminal).toBe(terminal);
  return outcome.processId!;
}

async function addShell(page: Page): Promise<string> {
  const before = Object.keys((await state(page)).processes);
  await statusMenu(page, 'new');
  const auto = page.locator('.autocomplete-input');
  await expect(auto).toBeVisible({ timeout: 5_000 });
  await auto.fill('local');
  await auto.press('Enter');
  await expect.poll(async () => Object.keys((await state(page)).processes).length, { timeout: 30_000 }).toBe(before.length + 1);
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  return Object.keys((await state(page)).processes).find((id) => !before.includes(id))!;
}

/** Every placement the page sends the daemon from here on. */
function watchPlacements(page: Page): { processId: string; placement?: string }[] {
  const sent: { processId: string; placement?: string }[] = [];
  page.on('websocket', (ws) => ws.on('framesent', ({ payload }) => {
    if (typeof payload !== 'string' || !payload.includes('desktop:setPlacement')) return;
    const m = JSON.parse(payload) as { payload?: { processId: string; placement?: string } };
    if (m.payload) sent.push(m.payload);
  }));
  return sent;
}

const toast = (page: Page, text: RegExp) => page.locator('.toast', { hasText: text });

const CHORDS = {
  'Ctrl+Shift+D': async (page: Page) => { await page.keyboard.press('Control+Shift+D'); },
  "the leader's Send to dock": async (page: Page) => { await runLeader(page, 'pane', 'dock:send'); }
};

test.describe('the dock chords', () => {
  test.setTimeout(180_000);
  let sent: { processId: string; placement?: string }[];

  test.beforeEach(async ({ page }) => {
    sent = watchPlacements(page);
    await closeAllSessions();
    await page.setViewportSize({ width: 1600, height: 900 });
    await waitForSession(page, '/?auto-session');
  });
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  for (const [name, press] of Object.entries(CHORDS)) {
    test(`${name} docks the agent's terminal in front, and nothing else moves however often it is pressed`, async ({ page }) => {
      const shell = (await state(page)).front!;
      const docked: string[] = [];
      for (const n of ['one', 'two', 'three']) docked.push(await startDocked(page, n));
      const agent = await start(page, 'claude');
      expect((await state(page)).docked).toEqual(docked);
      sent.length = 0;

      await press(page);
      await expect.poll(async () => (await state(page)).docked.length, { message: 'nothing was docked' }).toBe(4);
      await page.waitForTimeout(500);
      let now = await state(page);
      const added = now.docked.find((id) => !docked.includes(id))!;
      expect.soft(now.docked, 'a docked terminal left the dock').toEqual([...docked, added]);
      expect.soft(now.processes[added].terminal, 'something other than the terminal in front was docked').toBe(agent.terminal);
      expect.soft(now.front, 'the front is not the shell').toBe(shell);
      await expect.soft(textarea(page)).toBeFocused();
      expect.soft(sent).toEqual([expect.objectContaining({ processId: added, placement: 'drawer' })]);

      // Only the shell is left: docked, it stays in front so there is something to type into.
      await press(page);
      await page.waitForTimeout(500);
      now = await state(page);
      expect.soft(now.docked).toEqual([...docked, added, shell]);
      expect.soft(now.front, 'a docked process was put in front').toBe(shell);
      await expect.soft(textarea(page)).toBeFocused();

      // Nothing left to dock: said, and nothing changes.
      await press(page);
      await expect.soft(toast(page, /already docked/i)).toBeVisible({ timeout: 5_000 });
      await page.waitForTimeout(500);
      expect.soft(await state(page)).toEqual(now);
      expect.soft(sent.filter((s) => s.placement !== 'drawer'), 'a chord undocked something').toEqual([]);
      console.log(name, 'placements', JSON.stringify(sent.map((s) => `${now.processes[s.processId]?.type}:${s.placement}`)));
      await runCommand(page, 'echo still-typeable');
    });

    test(`${name} on a docked card says it is docked, and changes nothing`, async ({ page }) => {
      const tile = await startDocked(page, 'one');
      await startDocked(page, 'two');
      await page.keyboard.press('Control+Shift+F');
      const card = dockOpen(page.locator(`aside.dock-sidebar .dock-card[data-process-id="${tile}"]`));
      await card.focus();
      await expect(card).toBeFocused();
      const before = await state(page);
      sent.length = 0;
      await press(page);
      await expect(toast(page, /already docked/i)).toBeVisible({ timeout: 5_000 });
      await page.waitForTimeout(500);
      expect(await state(page)).toEqual(before);
      expect(sent).toEqual([]);
      await expect(card).toBeFocused();
    });

    test(`${name} in split panes docks the terminal with the keyboard, and the panes stay`, async ({ page }) => {
      const left = (await state(page)).front!;
      const docked = [await startDocked(page, 'one')];
      const right = await addShell(page);
      await page.keyboard.press('Control+Alt+s');
      await expect(page.getByTestId('split-panes')).toBeVisible({ timeout: 5_000 });
      const agent = await start(page, 'claude');
      sent.length = 0;
      await press(page);
      await expect.poll(async () => (await state(page)).docked.length).toBe(2);
      await page.waitForTimeout(500);
      const now = await state(page);
      const added = now.docked.find((id) => !docked.includes(id))!;
      expect(now.processes[added].terminal).toBe(agent.terminal);
      expect(now.docked).toContain(docked[0]);
      expect(now.front).toBe(right);
      await expect(page.locator(`${active} [data-testid="layout-pane"]`)).toHaveCount(2);
      await expect(page.locator(`${active} [data-testid="layout-pane"][data-process-id="${left}"]`)).toHaveCount(1);
      expect(sent).toEqual([expect.objectContaining({ processId: added, placement: 'drawer' })]);
    });

    test(`${name} never puts a docked shell in front`, async ({ page }) => {
      const first = (await state(page)).front!;
      const second = await addShell(page);
      await textarea(page).focus();
      await press(page);
      await expect.poll(async () => (await state(page)).docked).toEqual([second]);
      expect((await state(page)).front).toBe(first);
      await press(page);
      await expect.poll(async () => (await state(page)).docked).toEqual([second, first]);
      await page.waitForTimeout(500);
      const now = await state(page);
      expect(now.docked, 'a docked shell left the dock').toEqual([second, first]);
      expect(now.front, 'a docked shell was put in front').toBe(first);
      await expect(textarea(page)).toBeEnabled();
    });
  }
});
