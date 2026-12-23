// e2e: windows: local shell or ConPTY terminal
/**
 * Connect/restore robustness — the failure modes that only appear when restore is INTERRUPTED.
 *
 * persistence-reload.spec.ts covers the happy round trip: do a thing, reload, find it there.
 * These are the ones underneath it, where the interesting question is not "did it come back"
 * but "did it come back exactly once, and does a failure to come back SAY so":
 *
 *   1. a second reload landing on top of an unfinished restore (duplicate panes)
 *   2. two surfaces (a /claude chat and an inline PTY) restoring together
 *   3. a backend restart under a live PTY — live again, or a tombstone naming the loss, never
 *      silently missing and never doubled
 *   4. a second window on the same instance not stealing the first window's terminal (C1/C5)
 *   5. a restore that FAILS surfacing a Retry (backend started with BEAGLE_E2E_FAIL_RESTORE=3)
 *   6. detach/reattach with a running /acp chat (the /claude case is already pinned by
 *      inline-pty-and-detach-survival.spec.ts; this is its ACP twin)
 *
 * Every test drives its own BrowserContext: the worker-scoped `localPage` cannot be reloaded
 * (let alone survive a backend restart) without breaking every spec that shares it.
 *
 * The only legitimate skip here is a missing FIXTURE — an unset BEAGLE_CLAUDE_PATH /
 * BEAGLE_ACP_COMMAND, or the opt-in flag for the backend-restart case. Nothing else may skip:
 * turning a failed assertion into a skip is how the /claude restore path reported green for
 * months while broken (see .claude/rules/e2e-test-requirements.md).
 */

import { test, expect, type Page, type ConsoleMessage } from '@playwright/test';
import {
  closeAllSessions,
  resetAppState,
  restartSessionDaemon, backendHealthy,
  textarea,
  tabs,
  newTabButton,
  desktopSidebar,
  xtermContainer,
  claudeChat,
  chatMessages,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
  focusXterm,
  readXtermContent,
  clickNewDesktop,
  unfoldActiveDesktop,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

const active = '.desktop-content:not(.hidden) ';

/** Execution blocks on the active desktop that hold an inline terminal. */
const ptyBlocks = (page: Page) => page.locator(`${active}.execution-block:has(.inline-pty)`);

/**
 * The tombstone restore renders in place of a session it could not reattach
 * (`createLostSessionExecution` → an execution whose only output is an error message).
 */
const tombstones = (page: Page) =>
  page.locator(`${active}.execution-block`).filter({ hasText: /session lost|session held elsewhere/i });

/**
 * Waits until the backend has applied every layout command the page has sent, and holds an
 * attachment of each of `kinds` (an inline PTY is `pty`, recorded when its spawn is answered). It
 * used to be an 800ms sleep sized for a debounce that no longer exists.
 */
async function waitForLayoutSave(page: Page, ...kinds: string[]): Promise<void> {
  await waitForLayoutPersisted(page, (desktops) =>
    kinds.every((kind) => desktops.some((d) => (d.attachments ?? []).some((a) => a.kind === kind))));
}

async function setupSession(page: Page): Promise<void> {
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 30_000,
  });
  // Same hygiene the shared-page specs get from their beforeEach: extra tabs closed, desktops
  // an earlier spec detached shut down, executions cleared. The E2E instance's sessions.db is
  // shared across every spec file, so without this a run's leftovers are indistinguishable from
  // what this test created.
  await resetAppState(page);
}

/** Waits for the restored session to be ready for input after a reload to "/". */
async function waitForRestoredSession(page: Page): Promise<void> {
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 45_000,
  });
}

/** Opens an inline PTY and writes a unique marker into its scrollback. */
async function openPtyWithMarker(page: Page, marker: string): Promise<void> {
  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');
  await expect(xtermContainer(page), 'the inline PTY never appeared').toBeVisible({
    timeout: 20_000,
  });
  await expect(xtermContainer(page)).toContainText('PS', { timeout: 15_000 });

  await focusXterm(page);
  await page.keyboard.type(`Write-Output "${marker}"`);
  await page.keyboard.press('Enter');
  await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain(marker);
}

/** Collects console errors, minus the noise every spec in this repo filters. */
function collectConsoleErrors(page: Page): string[] {
  const errors: string[] = [];
  page.on('console', (msg: ConsoleMessage) => {
    if (msg.type() !== 'error') return;
    const text = msg.text();
    if (text.includes('WebSocket')) return; // a reload drops the socket by definition
    if (text.includes('ResizeObserver')) return; // browser noise
    if (text.includes('Failed to load resource')) return; // in-flight fetch cut by the reload
    errors.push(text);
  });
  return errors;
}

test.describe('restore robustness', () => {
  // Each of these walks a session build, a PTY, one or two full reloads and a restore. Their
  // individual steps carry tight timeouts — this only stops the SUM being reported as one
  // anonymous "test timeout" that names no step.
  test.setTimeout(180_000);

  // ── 1. A reload landing on top of an unfinished restore ──────────────────────────────────

  test('a second reload during restore brings back exactly one terminal, not two', async ({ browser }) => {
    // Restore is a multi-step conversation (sm:connect → sm:list-processes → process:attach). A
    // reload part-way through starts a second one against the same records, and anything that
    // renders a pane before its reply lands will render it twice. Count, not presence, is the
    // assertion: a duplicate terminal passes every "did it come back" test there is.
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const marker = `restore-race-${Date.now()}`;

    try {
      await setupSession(page);
      const errors = collectConsoleErrors(page);
      await openPtyWithMarker(page, marker);
      await waitForLayoutSave(page, 'pty');

      // First reload — deliberately NOT awaited to completion.
      await page.goto('/');
      // Long enough for restore to be under way (sm:connect is seconds even warm), far short of
      // it having finished painting the terminal. A chosen moment, not a stand-in for a signal:
      // the second reload has to land INSIDE the first restore.
      await page.waitForTimeout(500);
      // Second reload, on top of the first restore.
      await page.goto('/');
      await waitForRestoredSession(page);

      // Exactly one terminal block, and it is OUR session: the marker is on the screen the
      // daemon repainted, so a fresh pwsh would come back blank.
      await expect(
        ptyBlocks(page),
        'the interrupted restore produced the wrong number of terminals (0 = lost, 2+ = the '
          + 'second restore rendered a duplicate pane for the same session)'
      ).toHaveCount(1, { timeout: 45_000 });
      await expect(xtermContainer(page)).toHaveCount(1);
      await expect.poll(() => readXtermContent(page), { timeout: 30_000 }).toContain(marker);

      // Settle, then re-assert: a duplicate that arrives late is still a duplicate. Every pane
      // restore renders comes from work the settled flag counts, so after it there is no restore
      // work left that could add one.
      await waitForRestoreSettled(page);
      await expect(ptyBlocks(page)).toHaveCount(1);

      expect(errors, `console errors during the interrupted restore: ${errors.join(' | ')}`)
        .toHaveLength(0);
    } finally {
      await context.close();
    }
  });

  // ── 2. Two surfaces restoring together ───────────────────────────────────────────────────

  test('a /claude chat and an inline PTY both come back, exactly one of each', async ({ browser }) => {
    // The chat and the terminal restore down different paths (a pipes process verified against
    // sm:list-processes vs. an inline PTY attachment), and they run concurrently. One of them
    // eating the other's reply, or both binding the same pane, only shows up when both exist.
    test.skip(
      !process.env.BEAGLE_CLAUDE_PATH,
      'BEAGLE_CLAUDE_PATH is not set — start the backend with the mock-claude fixture'
    );

    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const ptyMarker = `both-pty-${Date.now()}`;
    const chatMarker = `both-chat-${Date.now()}`;
    const claudeInput = page.locator(`${active}.claude-layer .input-area textarea`);

    try {
      await setupSession(page);
      await openPtyWithMarker(page, ptyMarker);

      // Back to the command input — the PTY has focus after the marker was typed.
      await textarea(page).click();
      await textarea(page).fill('/claude');
      await textarea(page).press('Enter');
      await expect(claudeChat(page), 'the Claude panel did not open').toBeVisible({ timeout: 15_000 });
      await expect(claudeInput).toBeEnabled({ timeout: 30_000 });
      await claudeInput.fill(chatMarker);
      await claudeInput.press('Enter');
      await expect(chatMessages(page), 'the mock CLI never answered before the reload')
        .toContainText(`Echo: ${chatMarker}`, { timeout: 30_000 });
      await waitForLayoutSave(page, 'pty', 'claude');

      await page.goto('/');
      // The chat was in front at the reload, and a chat is a desktop process (90a4a139): it comes
      // back in front, so the hidden command input reads "A chat is in front", never "Enter
      // command". Waiting for the latter waited for something restore must not do.
      await expect(textarea(page)).toHaveAttribute('placeholder', /A chat is in front|Enter command/, {
        timeout: 45_000,
      });

      // Both surfaces, once each.
      await expect(claudeChat(page), 'the Claude panel did not reopen').toHaveCount(1, {
        timeout: 45_000,
      });
      await expect(claudeChat(page)).toBeVisible();
      await expect(
        ptyBlocks(page),
        'the inline PTY did not come back alongside the chat, or came back twice'
      ).toHaveCount(1, { timeout: 45_000 });

      // And both carry their history, not a fresh surface that merely looks right.
      await expect(
        chatMessages(page),
        'the reattached chat is empty — the pipes transcript was not replayed'
      ).toContainText(`Echo: ${chatMarker}`, { timeout: 30_000 });
      // The shell's tab brings the terminal back in front, still live under the chat. Its row is
      // under the desktop in the rail, which starts folded after the reload.
      await unfoldActiveDesktop(page);
      await page.locator('.children[data-active] [data-testid="process-row"][data-process-type="powershell"]').click();
      await waitForRestoredSession(page);
      await expect.poll(() => readXtermContent(page), { timeout: 30_000 }).toContain(ptyMarker);
    } finally {
      await context.close();
    }
  });

  // ── 3. Backend restart under a live PTY ──────────────────────────────────────────────────

  test.describe('a session daemon restart under a live PTY', () => {
    // Opt-in: this kills the E2E instance's local session daemon, which ends every sibling
    // spec's sessions too. Run it deliberately:
    //   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/connect-restore-robustness.spec.ts
    test.skip(
      process.env.BEAGLE_E2E_DAEMON_RESTART !== '1',
      'daemon-restart case is opt-in (set BEAGLE_E2E_DAEMON_RESTART=1) — it kills the shared session daemon'
    );
    test.setTimeout(600_000);

    test('the terminal comes back as a dismissible tombstone — never silently missing', async ({ browser }) => {
      // The daemon that owned the PTY is gone, so the recorded session is a casualty. The right
      // answer is a tombstone that says so (restore proves the restart via daemonInstanceId). The
      // two wrong answers this pins: the pane silently missing (deleting the linkage row on a
      // failed reattach, which is how desktops used to erode) and a pane painted as live for a
      // session no daemon holds.
      const context = await browser.newContext();
      const page = await context.newPage();
      await installBackendSocketSeam(page);
      const marker = `restart-probe-${Date.now()}`;
      const transcriptMarker = `restart-transcript-${Date.now()}`;

      try {
        await setupSession(page);
        // A plain PowerShell command BEFORE the PTY: its execution lives in the daemon's console
        // timeline, which the daemon persists. After the restart it must come back, marked as
        // recovered — the record survives the runspace that produced it.
        await textarea(page).fill(`Write-Output "${transcriptMarker}"`);
        await textarea(page).press('Enter');
        await expect(page.locator(`${active}.execution-block`).filter({ hasText: transcriptMarker }))
          .toHaveCount(1, { timeout: 30_000 });
        await openPtyWithMarker(page, marker);
        await waitForLayoutSave(page, 'pty');

        const killed = await restartSessionDaemon(undefined, { endTerminals: true });
        expect(killed.length, 'no E2E session daemon was recorded — nothing to restart').toBeGreaterThan(0);

        await page.goto('/');
        await waitForRestoredSession(page);

        // The transcript came back from the previous daemon's store, and says so: the block
        // carries the recovered badge, so a command from before the restart is never read as
        // one this daemon ran.
        const recoveredBlock = page
          .locator(`${active}.execution-block`)
          .filter({ hasText: transcriptMarker });
        await expect(recoveredBlock, 'the pre-restart execution did not come back').toHaveCount(1, {
          timeout: 60_000,
        });
        await expect(recoveredBlock.getByTestId('recovered-execution')).toHaveText('before restart');

        // Let restore finish before counting: "not there yet" and "gone" look identical for the
        // first few seconds, and the whole point is to tell them apart.
        await expect
          .poll(async () => (await ptyBlocks(page).count()) + (await tombstones(page).count()), {
            timeout: 60_000,
            message: 'the pane is neither live nor a tombstone — it is silently missing',
          })
          .toBeGreaterThan(0);
        await waitForRestoreSettled(page);
        await expect(ptyBlocks(page), 'a session no daemon holds was painted as live').toHaveCount(0);
        await expect(tombstones(page)).toHaveCount(1);
        await expect(tombstones(page).first()).toContainText(/session lost/i);

        // A tombstone is a one-time notice, not a permanent scar: Dismiss sends
        // desktop:forgetAttachment for the dead record, so the next reload has nothing to
        // resurrect. Without the forget the row keeps naming a daemon that no longer exists and
        // the tombstone would be re-created on EVERY reload.
        await tombstones(page).first().getByTestId('dismiss-interruption').click();
        await expect(tombstones(page)).toHaveCount(0, { timeout: 5_000 });
        await page.goto('/');
        await waitForRestoredSession(page);
        // Restore's verdicts (what makes a tombstone) are all in before the flag settles.
        await waitForRestoreSettled(page);
        await expect(tombstones(page)).toHaveCount(0);
      } finally {
        await context.close();
      }
    });

    test('Restart on the tombstone spawns the lost command again in the same pane', async ({ browser }) => {
      // The other answer to a loss: run it again. The record holds the command as typed, the
      // pane knows its host, so the marker's Restart is a fresh inline PTY where the dead one
      // was — and the tombstone goes with it, because a marker beside a live terminal would
      // describe a session that is back.
      const context = await browser.newContext();
      const page = await context.newPage();
      await installBackendSocketSeam(page);
      const marker = `restart-again-${Date.now()}`;

      try {
        await setupSession(page);
        await openPtyWithMarker(page, marker);
        await waitForLayoutSave(page, 'pty');

        const killed = await restartSessionDaemon(undefined, { endTerminals: true });
        expect(killed.length, 'no E2E session daemon was recorded — nothing to restart').toBeGreaterThan(0);

        await page.goto('/');
        await waitForRestoredSession(page);
        await expect(tombstones(page)).toHaveCount(1, { timeout: 60_000 });

        await tombstones(page).first().getByTestId('restart-interruption').click();

        await expect(tombstones(page), 'the tombstone outlived its own Restart').toHaveCount(0, { timeout: 10_000 });
        await expect(ptyBlocks(page), 'Restart spawned no terminal').toHaveCount(1, { timeout: 30_000 });
        await expect(xtermContainer(page)).toContainText('PS', { timeout: 20_000 });

        // The new terminal is a real, recorded session: it survives a reload as a live pane.
        await waitForLayoutSave(page, 'pty');
        await page.goto('/');
        await waitForRestoredSession(page);
        await expect(ptyBlocks(page)).toHaveCount(1, { timeout: 60_000 });
        await expect(tombstones(page)).toHaveCount(0);
      } finally {
        await context.close();
      }
    });

    test('tabs rebind in place after the daemon respawns — no reload, no typing', async ({ browser }) => {
      // The local bridge's drop now emits connection:stateChanged `reconnecting` before its
      // `connected`, so the frontend's reconnect tracker marks `local` lost and
      // rebindAfterReconnect('local') re-verifies every recorded session. Before that the
      // tracker saw the respawn's connected as local's first connect and nothing rebound until a
      // typed command hit the session-manager-gone retry. This case never reloads and never types
      // after the restart, so neither path can mask a missing rebind.
      const context = await browser.newContext();
      const page = await context.newPage();
      await installBackendSocketSeam(page);
      const marker = `restart-inplace-${Date.now()}`;

      try {
        await setupSession(page);
        await openPtyWithMarker(page, marker);
        await waitForLayoutSave(page, 'pty');
        await expect(ptyBlocks(page)).toHaveCount(1);

        const killed = await restartSessionDaemon(undefined, { endTerminals: true });
        expect(killed.length, 'no E2E session daemon was recorded — nothing to restart').toBeGreaterThan(0);

        // No page.goto, no keyboard: the daemon the PTY was recorded against is gone, and the
        // rebind must reach that verdict on its own (report it as a restart casualty) and render
        // the tombstone.
        await expect(tombstones(page), 'the daemon restart was not re-verified without a reload')
          .toHaveCount(1, { timeout: 90_000 });

        // The tab is usable again under the new daemon: a command typed now runs, with no reload.
        // (The session-manager-gone retry would also recover this, so the tombstone above is the
        // discriminating assertion; this pins that rebind left a working tab behind.)
        const followUp = `rebound-${marker}`;
        await textarea(page).fill(`Write-Output "${followUp}"`);
        await textarea(page).press('Enter');
        await expect(page.locator(`${active}.execution-block`).filter({ hasText: followUp }))
          .toHaveCount(1, { timeout: 30_000 });
      } finally {
        await context.close();
      }
    });

  });

  // ── 4. A second window on the same instance ──────────────────────────────────────────────

  test('a second window does not steal the first window\'s terminal', async ({ browser }) => {
    // Two GUI windows share one instance — one sessions.db, one daemon (AGENTS.md § Instance
    // isolation: the default instance shares by design; that is the tmux model). So the second
    // window WILL find the first's desktop in the layout and try to restore it. Contract C1/C5:
    // it may render the desktop, and it may be refused the live pipe with 'held-elsewhere' — what
    // it may not do is silently take the pipe and leave window one typing into nothing.
    const ctx1 = await browser.newContext();
    const page1 = await ctx1.newPage();
    await installBackendSocketSeam(page1);
    const ctx2 = await browser.newContext();
    const page2 = await ctx2.newPage();
    await installBackendSocketSeam(page2);
    const before = `two-windows-before-${Date.now()}`;
    const after = `two-windows-after-${Date.now()}`;

    try {
      await setupSession(page1);
      await openPtyWithMarker(page1, before);
      await waitForLayoutSave(page1, 'pty');

      // Window two restores the persisted layout (no ?auto-session — it must not invent a
      // desktop of its own, and this is the path a real second window takes).
      await page2.goto('/');
      await expect(
        tabs(page2),
        'the second window rendered no desktop at all — it neither restored the layout nor '
          + 'bootstrapped one'
      ).not.toHaveCount(0, { timeout: 45_000 });
      // A deliberate window, not a stand-in for a signal: what is asserted below is that window
      // one does NOT lose its pipe once window two has had its chance at it, and window two's
      // terminal asks for the pipe from the component on mount, which no restore signal covers.
      await page2.waitForTimeout(3_000);

      // Window one is still LIVE: a marker typed after window two loaded reaches the same
      // terminal and lands in the same buffer as the first one.
      await expect(xtermContainer(page1)).toHaveCount(1);
      await focusXterm(page1);
      await page1.keyboard.type(`Write-Output "${after}"`);
      await page1.keyboard.press('Enter');
      await expect
        .poll(() => readXtermContent(page1), {
          timeout: 30_000,
          message:
            'the first window stopped receiving output after a second window opened — the '
            + 'second window took over the pipe instead of being refused it',
        })
        .toContain(after);

      const content = await readXtermContent(page1);
      expect(content, 'window one lost its scrollback').toContain(before);
      expect(content).toContain(after);

      // And window one is still usable, not a frozen screenshot.
      await expect(ptyBlocks(page1)).toHaveCount(1);
    } finally {
      await ctx2.close();
      await ctx1.close();
    }
  });

  // ── 5. A restore that fails ──────────────────────────────────────────────────────────────

  // There is no way to make `desktop:restore` fail on demand today: `LayoutHandler` registers it
  // as a fire-and-forget broadcast (`desktop:restore` → `desktop:restored`), with no error reply
  // and no injection point. Contract C1 gives it one — a correlated request that answers
  // `desktop:restore:error` — and the test below becomes writable the moment the backend can be
  // told to take that branch.
  //
  // The hook to add (name it here so it is visible rather than silently absent):
  //   BEAGLE_E2E_FAIL_RESTORE=1 on the backend → LayoutHandler replies `desktop:restore:error`
  //   with an allowlisted message instead of `desktop:restored`.
  // Then: reload, assert the desktop shows an actionable error with a Retry control, click it
  // with the flag cleared, and assert the desktop restores.
  test('a failed desktop:restore surfaces an actionable error with Retry', async ({ browser }) => {
    // Needs the backend started with BEAGLE_E2E_FAIL_RESTORE=3: the seam fails the first three
    // restore requests — exactly the frontend's automatic retry budget — so the error panel is
    // reached, and the user's Retry (the fourth request) succeeds. A fixture gate, not a
    // skip-on-failure: with the seam present, anything but panel → retry → desktop is a failure.
    test.skip(!process.env.BEAGLE_E2E_FAIL_RESTORE, 'BEAGLE_E2E_FAIL_RESTORE is not set on the backend');
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    try {
      await page.goto('/');
      await expect(page.getByTestId('restore-failed')).toBeVisible({ timeout: 60_000 });
      await expect(page.locator('.tab-bar .tab')).toHaveCount(0);
      await page.getByTestId('restore-retry').click();
      await waitForRestoredSession(page);
      await expect(page.getByTestId('restore-failed')).toHaveCount(0);
      await expect(page.locator('.tab-bar .tab').first()).toBeVisible();
    } finally {
      await context.close();
    }
  });

  // ── 6. Detach / reattach with a running /acp chat ────────────────────────────────────────

  test('detaching a desktop keeps its /acp chat, and reattach shows it', async ({ browser }) => {
    // The ACP twin of inline-pty-and-detach-survival.spec.ts's /claude case. Detach is a DISPLAY
    // change, not a lifetime change: the agent keeps running in the daemon and the transcript
    // buffers in its journal while nothing is attached. The two surfaces reach their journals by
    // different code (acp:list/acp:attach vs. sm:list-processes/process:attach), so pinning one
    // says nothing about the other.
    test.skip(
      !process.env.BEAGLE_ACP_COMMAND,
      'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)'
    );

    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const marker = `acp-detach-${Date.now()}`;

    try {
      await setupSession(page);

      await textarea(page).fill('/acp');
      await textarea(page).press('Enter');
      await expect(acpChat(page), 'the ACP panel did not open').toBeVisible({ timeout: 15_000 });
      await expect(
        acpChatHeader(page),
        'the ACP agent never left "Starting..." — the handshake did not complete'
      ).not.toContainText('Starting...', { timeout: 30_000 });
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });

      await acpChatInput(page).fill(marker);
      await acpChatInput(page).press('Enter');
      await expect(acpChatMessages(page), 'the agent produced no response before the detach')
        .toContainText(marker, { timeout: 30_000 });
      await waitForLayoutSave(page, 'acp');

      // The tab close is only offered when another desktop exists, so make one. Creating it also
      // activates it, which leaves the /acp desktop at index 0.
      const chatTab = tabs(page).nth(0);
      const chatDesktopName = (await chatTab.locator('.tab-name').textContent())?.trim() ?? '';
      expect(chatDesktopName).not.toBe('');
      await clickNewDesktop(page);
      await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });

      const detachedItems = desktopSidebar(page).locator('.detached-list .detached-item');
      const detachedBefore = await detachedItems.count();

      // Close = detach. The card's close control is a mouse-only span (onmousedown), which is
      // why every spec that closes a tab hovers and force-clicks it.
      await chatTab.hover();
      await chatTab.locator('.tab-close').click({ force: true });
      await expect(tabs(page)).toHaveCount(1, { timeout: 10_000 });
      await expect(
        detachedItems,
        'the detached desktop did not appear in the sidebar — closing a tab deleted it instead '
          + 'of detaching it'
      ).toHaveCount(detachedBefore + 1, { timeout: 15_000 });

      const ours = detachedItems.filter({ hasText: chatDesktopName }).first();
      await expect(ours).toBeVisible();
      await ours.getByRole('button', { name: /^Reattach / }).click();
      await expect(tabs(page)).toHaveCount(2, { timeout: 15_000 });
      await expect(detachedItems).toHaveCount(detachedBefore, { timeout: 15_000 });

      const reattachedTab = tabs(page).filter({ hasText: chatDesktopName }).first();
      await reattachedTab.click();
      await expect(reattachedTab).toHaveClass(/active/, { timeout: 10_000 });

      // Not an empty or closed chat: exactly one panel, carrying the earlier exchange.
      await expect(acpChat(page), 'the ACP panel did not come back with the desktop').toHaveCount(1, {
        timeout: 30_000,
      });
      await expect(acpChat(page)).toBeVisible();
      await expect(
        acpChatMessages(page),
        'the reattached chat is empty — the journal transcript was not replayed'
      ).toContainText(marker, { timeout: 30_000 });

      // Reattached, not merely re-rendered: it still answers.
      const followUp = `after-reattach-${Date.now()}`;
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
      await acpChatInput(page).fill(followUp);
      await acpChatInput(page).press('Enter');
      await expect(
        acpChatMessages(page),
        'the reattached agent did not answer — the session is visible but not usable'
      ).toContainText(followUp, { timeout: 30_000 });
    } finally {
      await context.close();
    }
  });
});
