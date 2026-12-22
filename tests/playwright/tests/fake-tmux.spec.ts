// e2e: windows: needs bctl or the tmux shim beside the dev daemon, which only a Windows Debug build makes
/**
 * The fake tmux, end to end: a terminal is a tmux pane to the programs in it, and what an agent
 * does to panes (Claude Code's agent teams: split-window, send-keys, capture-pane, kill-pane) is
 * done to tiles in the window.
 *
 * The daemon ships bctl a second time as `tmux-shim/tmux[.exe]` and every terminal it spawns
 * gets TMUX / TMUX_PANE and that directory first on PATH (FakeTmuxEnvironment). Under the name
 * `tmux` bctl answers from the daemon's `pane.*` RPCs, and the daemon tells the window holding
 * the source terminal, which shows the new pane as a tile (stores/tmux-panes.ts). The unit layers
 * each pin one seam — the shim's argv handling (tools/bctl/tmux_test.go), the registry and the
 * RPCs (PaneRpcTests), the tile placement (tmux-panes.test.ts); only this proves the shim is on a
 * real terminal's PATH and that the tile lands on the right desktop and is live.
 *
 * The leader is a `/tile pwsh` on desktop 1; a second desktop exists throughout and must gain
 * nothing (`.claude/rules/test-multi-desktop.md`). The teammate runs `pwsh` named explicitly, so the
 * test does not depend on which shell the host would default to.
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, tabs, addDesktop } from '../fixtures';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);

/**
 * Every terminal on the active desktop, as text (the leader and its teammate are side by side).
 * A small or unfocused pane is drawn as a glance (live panes, 4f9d61ef) and its real terminal,
 * mounted but hidden, need not be drawn. A `strip` glance shows only the screen's LAST line (the
 * prompt), so for a glanced pane the entry is the daemon's whole screen as the glance holds it
 * (process-preview store, keyed by the glance's data-screen-id), else whatever the glance shows.
 */
async function readTerminals(page: Page): Promise<string[]> {
  return page.evaluate(async (selector) => {
    type Preview = { lines: string[]; screen?: { lines: string[] } };
    // The full `.svelte.ts` path: the bare module id resolves to a second instance of the store.
    const { processPreview } = (await import('/src/lib/stores/process-preview.svelte.ts' as string)) as {
      processPreview: { get(id: string | undefined): Preview | undefined };
    };
    return [...document.querySelectorAll(selector)].map((el) => {
      const term = (el as HTMLElement & {
        __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } };
      }).__beagleXterm;
      const rows: string[] = [];
      if (term) {
        const buffer = term.buffer.active;
        for (let i = 0; i < buffer.length; i++) rows.push(buffer.getLine(i)?.translateToString(true) ?? '');
      }
      const glance = el.closest('[data-testid="layout-pane"]')?.querySelector<HTMLElement>('[data-testid="pane-glance"]');
      if (glance) {
        const preview = processPreview.get(glance.dataset.screenId);
        const screen = preview?.screen?.lines ?? preview?.lines;
        rows.push(screen?.length ? screen.join('\n') : (glance.textContent ?? ''));
      }
      return rows.join('\n');
    });
  }, `${active} .inline-pty .xterm`);
}

/** The terminal on the active desktop whose screen shows `marker`. */
async function terminalShowing(page: Page, marker: string): Promise<Locator> {
  try {
    await expect.poll(async () => (await readTerminals(page)).findIndex((t) => t.includes(marker)), {
      timeout: 30_000, message: `no terminal shows ${marker}`,
    }).toBeGreaterThanOrEqual(0);
  } catch (error) {
    // Say what WAS on screen: an empty list (no terminal mounted), '' (not exposed) and a shell
    // that printed something else are three different failures.
    const seen = (await readTerminals(page)).map((t, i) => `--- terminal ${i} ---\n${t.trimEnd().slice(-1500)}`);
    console.log(`[fake-tmux] looking for ${marker}; ${seen.length} terminal(s) on the active desktop\n${seen.join('\n')}`);
    throw error;
  }
  return terminals(page).nth((await readTerminals(page)).findIndex((t) => t.includes(marker)));
}

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

const allText = async (page: Page) => (await readTerminals(page)).join('\n');

test.describe('fake tmux: a terminal is a tmux pane', () => {
  test.setTimeout(180_000);

  test('split-window opens a tile on the leader\'s desktop only; send-keys, capture-pane and kill-pane drive it', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // A second desktop, present for the whole test: the split must not reach it.
      const leaderTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(leaderTab).click();
      await addDesktop(page);
      const otherTab = (await tabs(page).count()) - 1;
      const otherProcesses = await processTabs(page).count();
      await tabs(page).nth(leaderTab).click();
      await expect(tabs(page).nth(leaderTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // ---- the leader: a terminal tile ----------------------------------------------------
      // The taskbar shows no tabs for a desktop with one process, so the count is read once the
      // tile is up rather than before it.
      const initial = await processTabs(page).count();
      // -EncodedCommand, as desktop-pty-tile.spec.ts does: the /tile line is split into argv by the
      // frontend, and a quoted -Command does not reach pwsh as one argument.
      const leaderScript = Buffer.from(`Write-Output 'leader-${token}'`, 'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${leaderScript}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the leader tile did not open' })
        .toBeGreaterThan(Math.max(initial, 1));
      const withLeader = await processTabs(page).count();
      const leaderIndex = withLeader - 1;
      const leader = await terminalShowing(page, `leader-${token}`);

      // It is a pane: TMUX_PANE is set, the shim is first on PATH, and the daemon knows the pane.
      await typeIn(page, leader, `tmux display-message -p 'pane=#{pane_id} window=#{window_id}'`);
      await expect.poll(() => allText(page), {
        timeout: 30_000,
        message: 'the terminal is not a tmux pane — no tmux shim beside the daemon (src/BeagleTerm.SessionServer/bin/Debug/net10.0/tmux-shim), or the daemon predates it',
      }).toMatch(/pane=%\d+ window=@\d+/);
      await typeIn(page, leader, `Write-Output "env=$env:TMUX_PANE"`);
      await expect.poll(() => allText(page), { timeout: 15_000 }).toMatch(/env=%\d+/);

      // ---- split-window: a tile beside the leader, on THIS desktop ----------------------------
      await typeIn(page, leader, `$p = tmux split-window -d -h -l 50% -P -F '#{pane_id}' pwsh -NoLogo -NoProfile; "split=$p"`);
      await expect.poll(() => allText(page), { timeout: 30_000, message: 'split-window printed no pane id' }).toMatch(/split=%\d+/);
      await expect(processTabs(page), 'the new pane did not become a tile on the leader\'s desktop')
        .toHaveCount(withLeader + 1, { timeout: 30_000 });
      // The leader keeps the focus (the teammate opens beside it, not over it)...
      // (A rail row says it is in front with data-foreground; it has never carried an `active` class.)
      await expect(processTabs(page).nth(leaderIndex)).toHaveAttribute('data-foreground', 'true', { timeout: 10_000 });
      // ...and the teammate is visible beside it, live: its own prompt.
      await expect(terminals(page)).toHaveCount(2, { timeout: 30_000 });
      await expect.poll(async () => (await readTerminals(page)).filter((t) => /PS [^\n]*>/.test(t)).length, {
        timeout: 30_000, message: 'the teammate tile never showed its shell\'s prompt',
      }).toBe(2);

      // Multi-desktop isolation: the other desktop gained nothing.
      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(processTabs(page)).toHaveCount(otherProcesses, { timeout: 10_000 });
      await tabs(page).nth(leaderTab).click();
      await expect(tabs(page).nth(leaderTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(processTabs(page)).toHaveCount(withLeader + 1, { timeout: 10_000 });

      // ---- send-keys + capture-pane: a round trip through the teammate ----------------------
      // The expression is echoed as typed; only running it prints the joined marker.
      const lead = await terminalShowing(page, `leader-${token}`);
      await typeIn(page, lead, `tmux send-keys -t $p "Write-Output ('sent' + '-${token}')" Enter`);
      // The teammate's own tile shows it ran...
      await expect.poll(async () => (await readTerminals(page)).some((t) => !t.includes(`leader-${token}`)
        && new RegExp(`^sent-${token}\\s*$`, 'm').test(t)), {
        timeout: 30_000, message: 'send-keys did not run in the teammate\'s terminal',
      }).toBe(true);
      // ...and capture-pane reads the teammate's screen back into the leader.
      await typeIn(page, lead,
        `tmux capture-pane -p -t $p | Select-String -SimpleMatch 'sent-${token}' | Select-Object -Last 1 | ForEach-Object { 'captured=' + $_.Line.Trim() }`);
      await expect.poll(() => allText(page), { timeout: 30_000, message: 'capture-pane did not return the teammate\'s screen' })
        .toContain(`captured=sent-${token}`);

      // ---- kill-pane: the tile goes ---------------------------------------------------------
      await typeIn(page, lead, `tmux kill-pane -t $p; "killed=$LASTEXITCODE"`);
      await expect.poll(() => allText(page), { timeout: 30_000 }).toMatch(/killed=0/);
      await expect(processTabs(page), 'kill-pane left the tile behind').toHaveCount(withLeader, { timeout: 30_000 });
      await expect(terminals(page)).toHaveCount(1, { timeout: 15_000 });

      // The other desktop is still untouched.
      await tabs(page).nth(otherTab).click();
      await expect(processTabs(page)).toHaveCount(otherProcesses, { timeout: 10_000 });
    } catch (error) {
      // Whatever step failed, the screens say why (a tmux error in the leader, a teammate that
      // never got the keys, a prompt that never came).
      const seen = await readTerminals(page).catch(() => [] as string[]);
      console.log(`[fake-tmux] ${seen.length} terminal(s) on the active desktop at failure\n`
        + seen.map((t, i) => `--- terminal ${i} ---\n${t.trimEnd().slice(-2000)}`).join('\n'));
      throw error;
    } finally {
      await context.close();
      await closeAllSessions().catch(() => {});
    }
  });
});

test.describe('fake tmux: windows are desktops, and panes tile', () => {
  test.setTimeout(240_000);

  test('new-window opens a desktop; six panes split into it are titled and tiled, all visible', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const window = `fleet-${token}`;
    const hosts = ['web', 'db', 'cache', 'q1', 'q2'];
    const context = await browser.newContext();
    const page = await context.newPage();
    const layoutPanes = () => page.locator(`${active} [data-testid="layout-pane"]`);

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const desktopsBefore = await tabs(page).count();

      const leaderScript = Buffer.from(`Write-Output 'leader-${token}'`, 'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${leaderScript}`);
      await textarea(page).press('Enter');
      const leader = await terminalShowing(page, `leader-${token}`);

      // The user's script, as one line: a window, five split into it each titled, then tiled.
      // Each pane runs a pwsh that prints its host, standing in for `ssh -tt $h htop`.
      const splits = hosts.map((h) =>
        `tmux split-window -t ${window} "pwsh -NoLogo -NoProfile -NoExit -Command Write-Output pane-${h}-${token}"; tmux select-pane -T ${h}`)
        .join('; ');
      await typeIn(page, leader,
        `tmux new-window -n ${window} "pwsh -NoLogo -NoProfile -NoExit -Command Write-Output pane-lead-${token}"; ${splits}; `
        + `tmux select-layout -t ${window} tiled; "layout=$LASTEXITCODE"`);
      // A desktop appeared for the window (active if the window had focus, lit otherwise).
      await expect(tabs(page)).toHaveCount(desktopsBefore + 1, { timeout: 30_000 });

      // tmux new-window without -d selects the new window, and a window is a desktop, so the
      // window's desktop can come to the front while the script is still running in the leader:
      // the script's last line is read on the leader's own desktop (the first, as at the end).
      await tabs(page).first().click();
      await expect(tabs(page).first()).toHaveClass(/active/, { timeout: 10_000 });
      await expect.poll(() => allText(page), { timeout: 60_000, message: 'the script did not finish' }).toMatch(/layout=0/);
      const fleetTab = tabs(page).filter({ hasText: window });
      await expect(fleetTab).toHaveCount(1, { timeout: 15_000 });
      await fleetTab.click();
      await expect(fleetTab).toHaveClass(/active/, { timeout: 10_000 });

      // Six panes, every one on screen — not two and four taskbar tabs.
      await expect(layoutPanes(), 'the window does not show six panes').toHaveCount(6, { timeout: 45_000 });
      await expect(page.locator(`${active} [data-testid="split-panes"]`)).toHaveAttribute('data-pane-count', '6');
      for (const pane of await layoutPanes().all()) await expect(pane).toBeVisible();
      await expect(terminals(page)).toHaveCount(6, { timeout: 30_000 });
      for (const h of ['lead', ...hosts]) {
        await expect.poll(() => allText(page), { timeout: 30_000, message: `pane ${h} never drew` }).toContain(`pane-${h}-${token}`);
      }

      // Each split pane carries its title in its header: its accessible name reads the pane's name (the title shows
      // the template's pieces; a name it leaves out is read after them).
      const labels = await page.locator(`${active} [data-testid="pane-title"]`).evaluateAll(
        (els) => els.map((e) => e.getAttribute('aria-label') ?? ''));
      for (const h of hosts) expect(labels.some((l) => l.includes(h)), `no pane header names ${h}`).toBe(true);

      // Tiled: a 3x2 grid — the boxes cover the area without overlapping.
      const boxes = (await Promise.all((await layoutPanes().all()).map((p) => p.boundingBox()))).filter((b) => b !== null);
      expect(boxes).toHaveLength(6);
      // A grid of six: tmux's tiled gives three rows of two (either orientation is accepted). Live panes (4f9d61ef) size each
      // split by focus and activity, so the splits inside one column need not line up with the
      // next column's: the panes of a column share an x, and its rows are its own.
      const groups = (key: (b: NonNullable<typeof boxes[number]>) => number) => {
        const m = new Map<number, number>();
        for (const b of boxes) m.set(Math.round(key(b!)), (m.get(Math.round(key(b!))) ?? 0) + 1);
        return [...m.values()].sort();
      };
      const byColumn = groups((b) => b.x);
      const byRow = groups((b) => b.y);
      expect(
        ['[2,2,2]', '[3,3]'].includes(JSON.stringify(byColumn)) || ['[2,2,2]', '[3,3]'].includes(JSON.stringify(byRow)),
        `not a 3x2 grid: panes per column ${JSON.stringify(byColumn)}, per row ${JSON.stringify(byRow)}`
      ).toBe(true);
      for (let i = 0; i < boxes.length; i++) {
        for (let j = i + 1; j < boxes.length; j++) {
          const a = boxes[i]!, b = boxes[j]!;
          const overlap = Math.min(a.x + a.width, b.x + b.width) - Math.max(a.x, b.x) > 2
            && Math.min(a.y + a.height, b.y + b.height) - Math.max(a.y, b.y) > 2;
          expect(overlap, `panes ${i} and ${j} overlap`).toBe(false);
        }
      }

      // list-windows reflects the desktop; the leader's desktop kept only the leader.
      await tabs(page).first().click();
      const lead = await terminalShowing(page, `leader-${token}`);
      await typeIn(page, lead, `tmux list-windows -F '#{window_name}=#{window_panes}' | Select-String ${window}`);
      await expect.poll(() => allText(page), { timeout: 30_000 }).toContain(`${window}=6`);
    } catch (error) {
      const seen = await readTerminals(page).catch(() => [] as string[]);
      console.log(`[fake-tmux layout] ${seen.length} terminal(s) on the active desktop at failure\n`
        + seen.map((t, i) => `--- terminal ${i} ---\n${t.trimEnd().slice(-1500)}`).join('\n'));
      throw error;
    } finally {
      await context.close();
      await closeAllSessions().catch(() => {});
    }
  });
});
