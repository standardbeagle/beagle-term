/**
 * Auto-continue across a session daemon restart, for a /claude chat.
 *
 * When a restart cuts an agent's turn, the resume the window starts asks the daemon to send one short
 * prompt ("continue", the default setting). The daemon decides: it reads Claude Code's own
 * conversation file before the `--resume` spawn, and sends only when the last entry shows the turn
 * open (a prompt or a tool call nobody answered), at most once per cut. So:
 *
 *   - a turn the restart cut is continued, exactly once;
 *   - a turn that ended (`stop_reason: end_turn`) is never continued;
 *   - a conversation the user typed into after it was continued has an ended turn on the next
 *     restart, and is not continued again.
 *
 * The typed-first disarm of a TERMINAL agent (the user's keys reach the agent before the daemon's
 * write) needs a TUI the mock does not draw; it is pinned in xUnit (`AutoContinueTests`).
 *
 * Opt-in, like every daemon-restart spec: it kills the shared E2E daemon. It also needs the mock to
 * record a conversation file somewhere other than the user's ~/.claude, so the backend-e2e (whose
 * daemon spawns the mock and reads the file) and this run both carry:
 *
 *   CLAUDE_CONFIG_DIR=<an empty temp dir> BEAGLE_E2E_MOCK_CLAUDE_JSONL=1 (backend-e2e started with -ClaudeMock)
 *   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/auto-continue.spec.ts
 */

import { test, expect, type Page } from '@playwright/test';
import {
  closeAllSessions,
  resetAppState,
  restartSessionDaemon,
  textarea,
  claudeChat,
  chatMessages,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';

const active = '.desktop-content:not(.hidden) ';
const claudeInput = (page: Page) => page.locator(`${active}.claude-layer .input-area textarea`);
const recoveredNotice = (page: Page) => page.locator(`${active}.claude-layer`).getByTestId('recovered-transcript');

/** How long a resumed chat is watched for a continue that must NOT come (the daemon writes it right after the spawn). */
const QUIET_MS = 8_000;

async function setupSession(page: Page): Promise<void> {
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await resetAppState(page);
}

async function startClaude(page: Page, prompt: string): Promise<void> {
  await textarea(page).fill(`/claude ${prompt}`);
  await textarea(page).press('Enter');
  await expect(claudeChat(page)).toBeVisible({ timeout: 15_000 });
  await waitForLayoutPersisted(page, (desktops) =>
    desktops.some((d) => (d.attachments ?? []).some((a) => a.kind === 'claude')));
}

/**
 * Kills the daemon, reloads, and presses Resume on the recovered /claude chat. Returns how many
 * continues the chat already showed once the CLI announced the resume — the baseline the daemon's
 * write is counted against, whatever of the old transcript the reopened chat still shows.
 */
async function restartAndResume(page: Page): Promise<number> {
  const killed = await restartSessionDaemon();
  expect(killed.length, 'no E2E session daemon was recorded — nothing to restart').toBeGreaterThan(0);
  await page.goto('/');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
  await expect(claudeChat(page), 'the /claude chat did not reopen after the restart').toBeVisible({ timeout: 60_000 });
  const resume = recoveredNotice(page).getByTestId('restart-recovered');
  await expect(resume, 'the recovered chat offers no Resume (its session id was not replayed)').toHaveText('Resume', { timeout: 30_000 });
  await resume.click();
  await expect(recoveredNotice(page)).toHaveCount(0, { timeout: 15_000 });
  await expect(chatMessages(page), 'the CLI was not resumed').toContainText('Resumed session: ', { timeout: 30_000 });
  return continues(page);
}

/** How many times the mock answered the continue: it echoes every prompt it is sent. */
async function continues(page: Page): Promise<number> {
  const text = await chatMessages(page).innerText();
  return text.split('Echo: continue').length - 1;
}

test.describe('auto-continue after a session daemon restart', () => {
  test.skip(
    process.env.BEAGLE_E2E_DAEMON_RESTART !== '1',
    'daemon-restart cases are opt-in (set BEAGLE_E2E_DAEMON_RESTART=1) — they kill the shared session daemon'
  );
  test.skip(
    process.env.BEAGLE_E2E_MOCK_CLAUDE_JSONL !== '1' || !process.env.CLAUDE_CONFIG_DIR,
    'the mock records its conversation file only with BEAGLE_E2E_MOCK_CLAUDE_JSONL=1 and an isolated CLAUDE_CONFIG_DIR (on the backend too)'
  );
  test.setTimeout(600_000);

  test('a turn the restart cut is continued once, and not again after the user typed', async ({ browser }) => {
    test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'BEAGLE_CLAUDE_PATH is not set — start the backend with -ClaudeMock');
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    try {
      await setupSession(page);
      // `/hang` opens a turn that never ends: the conversation file's last entry is an unanswered tool call.
      await startClaude(page, '/hang');
      await expect(chatMessages(page)).toContainText('Working on it...', { timeout: 20_000 });

      const before = await restartAndResume(page);
      // The daemon sent "continue" into the resumed CLI, which echoed it — once.
      await expect.poll(() => continues(page), { message: 'the cut turn was not continued', timeout: 30_000 }).toBe(before + 1);
      await page.waitForTimeout(QUIET_MS);
      expect(await continues(page), 'the cut turn was continued more than once').toBe(before + 1);

      // The user types; that turn ends. The next restart finds an ended turn and sends nothing.
      const typed = `typed-${Date.now()}`;
      await expect(claudeInput(page)).toBeEnabled({ timeout: 15_000 });
      await claudeInput(page).fill(typed);
      await claudeInput(page).press('Enter');
      await expect(chatMessages(page)).toContainText(`Echo: ${typed}`, { timeout: 30_000 });

      const again = await restartAndResume(page);
      await page.waitForTimeout(QUIET_MS);
      expect(await continues(page), 'a conversation whose last turn ended was continued').toBe(again);
    } finally {
      await context.close();
    }
  });

  test('a turn that ended before the restart is never continued', async ({ browser }) => {
    test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'BEAGLE_CLAUDE_PATH is not set — start the backend with -ClaudeMock');
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const marker = `ended-${Date.now()}`;
    try {
      await setupSession(page);
      await startClaude(page, marker);
      await expect(chatMessages(page)).toContainText(`Echo: ${marker}`, { timeout: 20_000 });

      const before = await restartAndResume(page);
      await page.waitForTimeout(QUIET_MS);
      expect(await continues(page), 'an ended turn was continued').toBe(before);
      // Still a working chat: the probe is answered, and nothing else was sent before it.
      const probe = `probe-${Date.now()}`;
      await expect(claudeInput(page)).toBeEnabled({ timeout: 15_000 });
      await claudeInput(page).fill(probe);
      await claudeInput(page).press('Enter');
      await expect(chatMessages(page)).toContainText(`Echo: ${probe}`, { timeout: 30_000 });
      expect(await continues(page)).toBe(before);
    } finally {
      await context.close();
    }
  });
});
