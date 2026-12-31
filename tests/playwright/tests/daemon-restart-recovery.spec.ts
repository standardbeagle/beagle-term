// e2e: linux
/**
 * What a session daemon restart preserves for the agent chats, and what Resume does with it.
 *
 * connect-restore-robustness.spec.ts pins the PTY half (tombstone, Restart, recovered console
 * transcript). These are the two chat surfaces, which restore by two different mechanisms:
 *
 *   /claude — a pipes process; its ring is persisted and handed back by process:transcript.
 *             Resume re-spawns the CLI with `--resume <session_id>` from the replayed init.
 *   /acp    — the journal's transcript is persisted; the journal reads it back as a recovered
 *             session and attach replays it. Resume sends session/load with the agent's own id.
 *
 * The contract, for both: the chat comes back READ-ONLY over its conversation and says so
 * (`recovered-transcript`), never as a "lost" toast and never silently missing; Resume yields a
 * chat that answers again.
 *
 * Opt-in like the PTY case (BEAGLE_E2E_DAEMON_RESTART=1): it kills the shared E2E daemon. Each
 * mock is a fixture gate, not a skip-on-failure — with the fixture present, the recovered chat not
 * appearing IS the defect (.claude/rules/e2e-test-requirements.md).
 *
 *   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/daemon-restart-recovery.spec.ts
 */

import { test, expect, type Page } from '@playwright/test';
import {
  addDesktop,
  closeAllSessions,
  resetAppState,
  restartSessionDaemon,
  tabs,
  textarea,
  claudeChat,
  chatMessages,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';

const active = '.desktop-content:not(.hidden) ';

const claudeInput = (page: Page) => page.locator(`${active}.claude-layer .input-area textarea`);

/** The standing notice a recovered chat renders where its input would be, scoped to one layer. */
const recoveredNotice = (page: Page, layer: 'claude-layer' | 'acp-layer') =>
  page.locator(`${active}.${layer}`).getByTestId('recovered-transcript');

/**
 * Waits until the backend has applied every layout command the page has sent and records a chat of
 * `kind` — the record restore reads after the daemon restart. It used to be an 800ms sleep.
 */
async function waitForLayoutSave(page: Page, kind: 'claude' | 'acp'): Promise<void> {
  await waitForLayoutPersisted(page, (desktops) =>
    desktops.some((d) => (d.attachments ?? []).some((a) => a.kind === kind)));
}

async function setupSession(page: Page): Promise<void> {
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await resetAppState(page);
}

/** The session is back. A restored chat comes up in front of it, and the prompt says so instead of "Enter command". */
async function waitForRestoredSession(page: Page): Promise<void> {
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command|A chat is in front/, { timeout: 45_000 });
}

test.describe('agent chats across a session daemon restart', () => {
  test.skip(
    process.env.BEAGLE_E2E_DAEMON_RESTART !== '1',
    'daemon-restart cases are opt-in (set BEAGLE_E2E_DAEMON_RESTART=1) — they kill the shared session daemon'
  );
  test.setTimeout(600_000);

  test('a /claude chat comes back read-only over its transcript, and Resume continues the conversation', async ({ browser }) => {
    test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'BEAGLE_CLAUDE_PATH is not set — start the backend with -ClaudeMock');
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const marker = `claude-restart-${Date.now()}`;

    try {
      await setupSession(page);
      await textarea(page).fill(`/claude ${marker}`);
      await textarea(page).press('Enter');
      await expect(claudeChat(page)).toBeVisible({ timeout: 15_000 });
      await expect(chatMessages(page)).toContainText(`Echo: ${marker}`, { timeout: 20_000 });
      await waitForLayoutSave(page, 'claude');

      const killed = await restartSessionDaemon(undefined, { endTerminals: true });
      expect(killed.length, 'no E2E session daemon was recorded — nothing to restart').toBeGreaterThan(0);

      await page.goto('/');
      await waitForRestoredSession(page);

      // Back, read-only, with the conversation: the daemon persisted the pipes ring and the chat
      // read it back through process:transcript. Not a toast, not an empty panel.
      await expect(claudeChat(page), 'the /claude chat did not reopen after the restart').toBeVisible({ timeout: 60_000 });
      await expect(recoveredNotice(page, 'claude-layer'), 'the recovered chat carries no notice').toBeVisible({ timeout: 30_000 });
      await expect(chatMessages(page), 'the recovered transcript is empty').toContainText(`Echo: ${marker}`);
      await expect(claudeInput(page)).toBeDisabled();

      // The replayed init carried the CLI's session id, so the offer is Resume, not Start new.
      const resume = recoveredNotice(page, 'claude-layer').getByTestId('restart-recovered');
      await expect(resume).toHaveText('Resume');
      await resume.click();

      // A fresh process, continuing the CLI's own conversation: the mock adopts the id it was
      // given and announces it. Then it answers again.
      await expect(recoveredNotice(page, 'claude-layer')).toHaveCount(0, { timeout: 15_000 });
      await expect(chatMessages(page), 'the CLI was not resumed with the recovered session id')
        .toContainText('Resumed session: ', { timeout: 30_000 });
      const followUp = `after-resume-${Date.now()}`;
      await expect(claudeInput(page)).toBeEnabled({ timeout: 15_000 });
      await claudeInput(page).fill(followUp);
      await claudeInput(page).press('Enter');
      await expect(chatMessages(page)).toContainText(`Echo: ${followUp}`, { timeout: 30_000 });
    } finally {
      await context.close();
    }
  });

  test('an /acp chat comes back read-only over its transcript, and Resume replays it through session/load', async ({ browser }) => {
    test.skip(!process.env.BEAGLE_ACP_COMMAND, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const marker = `acp-restart-${Date.now()}`;

    try {
      await setupSession(page);
      await textarea(page).fill('/acp');
      await textarea(page).press('Enter');
      await expect(acpChat(page)).toBeVisible({ timeout: 15_000 });
      await expect(acpChatHeader(page)).not.toContainText('Starting...', { timeout: 30_000 });
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
      await acpChatInput(page).fill(marker);
      await acpChatInput(page).press('Enter');
      await expect(acpChatMessages(page)).toContainText(`Echo: ${marker}`, { timeout: 30_000 });
      await waitForLayoutSave(page, 'acp');

      const killed = await restartSessionDaemon(undefined, { endTerminals: true });
      expect(killed.length).toBeGreaterThan(0);

      await page.goto('/');
      await waitForRestoredSession(page);

      // acp:list marks the session recovered (the journal read its file back); restore reopens it
      // and attach replays the journal's transcript before acp:attached says the agent is gone.
      await expect(acpChat(page), 'the /acp chat did not reopen after the restart').toBeVisible({ timeout: 60_000 });
      await expect(recoveredNotice(page, 'acp-layer')).toBeVisible({ timeout: 30_000 });
      await expect(acpChatMessages(page), 'the recovered transcript is empty').toContainText(`Echo: ${marker}`);
      await expect(acpChatInput(page)).toBeDisabled();

      // The agent's own session id was kept in the transcript header, so the offer is Resume.
      const resume = recoveredNotice(page, 'acp-layer').getByTestId('restart-recovered');
      await expect(resume).toHaveText('Resume');
      await resume.click();

      // A new agent process, asked to session/load the old id: the mock replays the exchange it
      // stored on disk, so the marker reappears in a chat that is live again.
      await expect(recoveredNotice(page, 'acp-layer')).toHaveCount(0, { timeout: 15_000 });
      await expect(acpChatMessages(page), 'session/load replayed nothing — the agent id was not carried over')
        .toContainText(`Echo: ${marker}`, { timeout: 45_000 });
      const followUp = `after-resume-${Date.now()}`;
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 30_000 });
      await acpChatInput(page).fill(followUp);
      await acpChatInput(page).press('Enter');
      await expect(acpChatMessages(page)).toContainText(`Echo: ${followUp}`, { timeout: 30_000 });
    } finally {
      await context.close();
    }
  });

  test('an open window learns what went with the daemon: no reload, no "Ready" over nothing, no eternal "Running..."', async ({ browser }) => {
    test.skip(!process.env.BEAGLE_ACP_COMMAND || !process.env.BEAGLE_CLAUDE_PATH, 'the /acp and /claude mocks are not wired');
    // The page's own link never drops here: only the daemon behind the backend goes. Reloading always told the truth;
    // a window left open kept a chat on "Ready" with its agent gone, and a command on "Running..." for good.
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const marker = `open-window-${Date.now()}`;
    try {
      await setupSession(page);
      await textarea(page).fill(`Write-Output "${marker}"; Start-Sleep -Seconds 600`);
      await textarea(page).press('Enter');
      const block = page.locator(`${active}.execution-block`).filter({ hasText: marker }).last();
      await expect(block).toContainText(marker, { timeout: 20_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Running/, { timeout: 10_000 });

      await addDesktop(page);
      await textarea(page).fill(`/claude ${marker}`);
      await textarea(page).press('Enter');
      await expect(chatMessages(page)).toContainText(`Echo: ${marker}`, { timeout: 30_000 });

      await addDesktop(page);
      await textarea(page).fill('/acp');
      await textarea(page).press('Enter');
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 30_000 });
      await acpChatInput(page).fill(marker);
      await acpChatInput(page).press('Enter');
      await expect(acpChatMessages(page)).toContainText(`Echo: ${marker}`, { timeout: 30_000 });

      const killed = await restartSessionDaemon(undefined, { endTerminals: true });
      expect(killed.length, 'no E2E session daemon was recorded: nothing to restart').toBeGreaterThan(0);

      // The /acp chat is in front, and says so by itself.
      await expect(recoveredNotice(page, 'acp-layer'), 'the open /acp chat still claims a live agent').toBeVisible({ timeout: 60_000 });
      await expect(acpChatInput(page)).toBeDisabled();
      await expect(acpChatMessages(page), 'the conversation went with the agent').toContainText(`Echo: ${marker}`);

      await tabs(page).nth(1).click();
      await expect(recoveredNotice(page, 'claude-layer'), 'the open /claude chat still claims a live process').toBeVisible({ timeout: 30_000 });
      await expect(chatMessages(page)).toContainText(`Echo: ${marker}`);

      await tabs(page).nth(0).click();
      await expect(textarea(page), 'the command that went with the daemon still reads as running')
        .toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      await expect(page.locator(`${active}.execution-block`).filter({ hasText: marker }).last()).toContainText(marker);
    } finally {
      await context.close();
    }
  });
});
