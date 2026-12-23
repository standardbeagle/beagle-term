// e2e: windows: needs bctl or the tmux shim beside the dev daemon, which only a Windows Debug build makes
/**
 * Process messaging, end to end (docs/features/process-messaging.md): the processes of one daemon
 * list each other and leave each other messages — through the fake tmux (`list-panes -a` with the
 * beagle_* variables) and through `bctl msg`.
 *
 * The unit layers pin each seam — the mailboxes and the RPCs (MessageRpcTests, ProcessMailboxesTests),
 * the CLI, the tmux commands and the MCP tools against fake daemons (tools/bctl/msg*_test.go,
 * tmux_msg_test.go). Only this proves that a real terminal's identity (BEAGLE_PROCESS_ID / TMUX_PANE)
 * reaches the daemon as the sender, that a mailbox survives between two real processes, and that a
 * typed message lands on the target's screen.
 *
 * Shape follows fake-tmux.spec.ts: a `/tile pwsh` leader on desktop 1 splits a teammate beside it;
 * a second desktop exists throughout and must gain nothing (`.claude/rules/test-multi-desktop.md`).
 * `bctl` is the shim binary under its own name: the daemon ships bctl as tmux-shim/tmux,
 * and a copy named anything else is the full CLI, so the test needs no installed bctl (an
 * installed one would be another build talking to another instance).
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, tabs, addDesktop } from '../fixtures';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);

/**
 * Every terminal on the active desktop, as text, with soft-wrapped rows joined back into their line.
 * An unfocused pane is drawn as a glance (live panes, 4f9d61ef): its real terminal stays mounted but
 * hidden and need not be drawn, so for a glanced pane the entry also carries the daemon's screen as
 * the glance holds it (process-preview store, keyed by the glance's data-screen-id), else whatever
 * the glance shows. The same reading fake-tmux.spec.ts does.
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
        __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { isWrapped: boolean; translateToString(trim?: boolean): string } | undefined } } };
      }).__beagleXterm;
      const lines: string[] = [];
      if (term) {
        const buffer = term.buffer.active;
        for (let i = 0; i < buffer.length; i++) {
          const row = buffer.getLine(i);
          // A row that continues on the next keeps its trailing blanks: they are part of the line.
          const text = row?.translateToString(!buffer.getLine(i + 1)?.isWrapped) ?? '';
          if (row?.isWrapped && lines.length > 0) lines[lines.length - 1] += text;
          else lines.push(text);
        }
      }
      const glance = el.closest('[data-testid="layout-pane"]')?.querySelector<HTMLElement>('[data-testid="pane-glance"]');
      if (glance) {
        const preview = processPreview.get(glance.dataset.screenId);
        const screen = preview?.screen?.lines ?? preview?.lines;
        lines.push(screen?.length ? screen.join('\n') : (glance.textContent ?? ''));
      }
      return lines.join('\n');
    });
  }, `${active} .inline-pty .xterm`);
}

const allText = async (page: Page) => (await readTerminals(page)).join('\n');

/** The index of the terminal whose screen shows `marker`, waiting for one to. */
async function indexShowing(page: Page, marker: string, exclude?: string): Promise<number> {
  const find = async () => (await readTerminals(page)).findIndex((t) => t.includes(marker) && !(exclude && t.includes(exclude)));
  await expect.poll(find, { timeout: 30_000, message: `no terminal shows ${marker}` }).toBeGreaterThanOrEqual(0);
  return find();
}

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  // A glanced pane's terminal is hidden: a click on its column makes it the live, focused pane.
  if (!(await term.isVisible())) {
    await term.locator('xpath=ancestor::*[@data-testid="layout-pane"][1]').click({ position: { x: 10, y: 10 } });
    await expect(term).toBeVisible({ timeout: 10_000 });
  }
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

/** The first capture of `re` on any terminal of the active desktop. */
async function captured(page: Page, re: RegExp, message: string): Promise<string> {
  await expect.poll(() => allText(page), { timeout: 30_000, message }).toMatch(re);
  return (await allText(page)).match(re)![1];
}

test.describe('process messaging', () => {
  test.setTimeout(240_000);

  test('panes list each other, and a mailbox message and a typed message reach the teammate', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      const leaderTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(leaderTab).click();
      await addDesktop(page);
      const otherTab = (await tabs(page).count()) - 1;
      const otherProcesses = await processTabs(page).count();
      await tabs(page).nth(leaderTab).click();
      await expect(tabs(page).nth(leaderTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // ---- the leader, and bctl beside it ------------------------------------------------
      const initial = await processTabs(page).count();
      const leaderScript = Buffer.from(
        `Write-Output 'leader-${token}'; $bc = Join-Path ([IO.Path]::GetTempPath()) 'bctl-${token}.exe'; `
        + `Copy-Item (Get-Command tmux -CommandType Application | Select-Object -First 1).Source $bc -Force`,
        'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${leaderScript}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the leader tile did not open' })
        .toBeGreaterThan(Math.max(initial, 1));
      const withLeader = await processTabs(page).count();
      const leader = terminals(page).nth(await indexShowing(page, `leader-${token}`));

      await typeIn(page, leader, `"me=$(tmux display-message -p '#{pane_id}')"`);
      const me = await captured(page, /me=(%\d+)/, 'the leader is not a tmux pane — is the tmux shim beside the daemon?');

      // ---- the teammate -------------------------------------------------------------------------
      await typeIn(page, leader, `$p = tmux split-window -d -h -P -F '#{pane_id}' pwsh -NoLogo -NoProfile; "split=$p"`);
      const mate = await captured(page, /split=(%\d+)/, 'split-window printed no pane id');
      await expect(processTabs(page)).toHaveCount(withLeader + 1, { timeout: 30_000 });
      await expect(terminals(page)).toHaveCount(2, { timeout: 30_000 });
      await expect.poll(async () => (await readTerminals(page)).filter((t) => /PS [^\n]*>/.test(t)).length, {
        timeout: 30_000, message: 'the teammate never showed its prompt',
      }).toBe(2);

      // ---- list: the daemon's directory names both panes, with BeagleTerm's variables ----------
      // One short row per pane (the tile is narrow: a long line wraps), in a shape the echoed command
      // line cannot match. beagle_kind and beagle_state come only from the daemon's directory.
      await typeIn(page, leader, `tmux list-panes -a -F 'row:#{pane_id}/#{beagle_kind}/#{beagle_state}'`);
      for (const pane of [me, mate]) {
        await expect.poll(() => allText(page), { timeout: 30_000, message: `list-panes -a did not list ${pane}` })
          .toMatch(new RegExp(`^row:${pane}/pty/[a-z-]+\\s*$`, 'm'));
      }

      // ---- mailbox: the leader sends, the teammate reads it with bctl msg recv ------------
      // The text is built at run time so the typed command line itself never shows the marker.
      await typeIn(page, leader, `& $bc msg send $p ('mail-' + '${token}'); "sent=$LASTEXITCODE"`);
      await expect.poll(() => allText(page), { timeout: 30_000, message: 'msg send failed' }).toMatch(/sent=0/);

      const mateTerm = terminals(page).nth(await indexShowing(page, 'PS ', `leader-${token}`));
      await typeIn(page, mateTerm,
        `& (Join-Path ([IO.Path]::GetTempPath()) 'bctl-${token}.exe') msg recv --wait 30; "recv=$LASTEXITCODE"`);
      await expect.poll(async () => (await readTerminals(page)).some((t) => !t.includes(`leader-${token}`)
        && t.includes(`mail-${token}`) && t.includes(`from ${me}`) && /recv=0/.test(t)), {
        timeout: 45_000, message: 'the teammate did not receive the mailbox message from the leader',
      }).toBe(true);

      // ---- typed: the leader types into the teammate's terminal ------------------------------
      // --interrupt: a shell at its prompt need not be classified idle, and --no-enter leaves the
      // line on the prompt rather than running it as a command.
      await typeIn(page, leader, `& $bc msg send $p ('typed-' + '${token}') --typed --interrupt --no-enter; "typed=$LASTEXITCODE"`);
      await expect.poll(() => allText(page), { timeout: 30_000, message: 'typed send failed' }).toMatch(/typed=0/);
      await expect.poll(async () => (await readTerminals(page)).some((t) => !t.includes(`leader-${token}`)
        // The header names the sender's pane, then its title, which can be several words: [from %3 pwsh -NoLogo | m2].
        && new RegExp(`\\[from ${me}( [^|\\]]+)? \\| m\\d+(-\\w+)?\\]\\s+typed-${token}`).test(t)), {
        timeout: 30_000, message: 'the typed message did not appear in the teammate\'s terminal',
      }).toBe(true);

      // The other desktop gained nothing.
      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(processTabs(page)).toHaveCount(otherProcesses, { timeout: 10_000 });
      await tabs(page).nth(leaderTab).click();

      // Tidy: the teammate goes, and the bctl copy with it.
      const lead = terminals(page).nth(await indexShowing(page, `leader-${token}`));
      await typeIn(page, lead, `tmux kill-pane -t $p; Remove-Item $bc -ErrorAction SilentlyContinue`);
    } catch (error) {
      const seen = await readTerminals(page).catch(() => [] as string[]);
      console.log(`[process-messaging] ${seen.length} terminal(s) on the active desktop at failure\n`
        + seen.map((t, i) => `--- terminal ${i} ---\n${t.trimEnd().slice(-2000)}`).join('\n'));
      throw error;
    } finally {
      await context.close();
      await closeAllSessions().catch(() => {});
    }
  });
});
