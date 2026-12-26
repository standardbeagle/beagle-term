// e2e: linux and windows: starts a .cmd program there
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
  acpChatCloseBtn,
} from '../fixtures';

/**
 * The agent chats are `/acp <agent>` and `/claude`, nothing else.
 *
 * BeagleTerm used to drive GitHub Copilot through the Copilot SDK behind `/pilot` (and `/copilot`).
 * That surface is gone: the Copilot CLI speaks ACP itself (`copilot --acp --stdio`), so it is one
 * of `/acp`'s built-in agents beside `agy` and `opencode`. This pins both halves:
 *
 *   - `/pilot` is an unknown command like any other — it does not open a chat, and it is not
 *     forwarded to the shell;
 *   - `/acp copilot` opens an ACP chat that launches `copilot` with its ACP flags and talks to it.
 *
 * The second needs a `copilot` on the backend's PATH that is not the real one:
 * fixtures/agent-shims/copilot{,.cmd} answers as the mock ACP agent and ignores `--acp --stdio`.
 * The runner prepends that directory to the backend's PATH and says so in BEAGLE_E2E_AGENT_SHIMS
 * (scripts/start-backend.ps1, playwright.config.ts for a CI-started backend). Unset is a fixture
 * gap and skips; with it set, nothing after may skip — a chat that never answers IS the defect.
 */
const AGENT_SHIMS = process.env.BEAGLE_E2E_AGENT_SHIMS;
/** The stand-in by full path on Linux, where the daemon's PATH is the login shell's and a real agent may come first. */
const shim = (name: string) => (process.platform === 'win32' ? name : `${AGENT_SHIMS}/${name}`);

test.describe.configure({ mode: 'serial' });

test.describe('agent chat commands', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });

  test('/pilot is an unknown command, not a chat', async ({ localPage: page }) => {
    await textarea(page).fill('/pilot');
    await textarea(page).press('Enter');

    const block = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
    await expect(block, 'typing /pilot did not report an unknown command')
      .toContainText('Unknown command: /pilot', { timeout: 10_000 });
    // No chat of any kind opened for it.
    await expect(page.locator('.desktop-content:not(.hidden) .ai-chat')).toHaveCount(0);
  });

  test('/acp copilot opens an ACP chat that launches the Copilot CLI in ACP mode', async ({ localPage: page }) => {
    test.skip(!AGENT_SHIMS, 'agent shims not on the backend PATH (set BEAGLE_E2E_AGENT_SHIMS; see this file)');
    test.setTimeout(120_000);

    await textarea(page).fill(`/acp ${shim('copilot')}`);
    await textarea(page).press('Enter');

    await expect(acpChat(page), 'ACP panel did not open for /acp copilot').toBeVisible({ timeout: 10_000 });
    await expect(acpChatHeader(page)).toContainText(/copilot/i);
    await expect(
      acpChatMessages(page),
      'copilot could not be launched — is the agent-shims directory first on the backend PATH?'
    ).not.toContainText(/failed to start|not found/i, { timeout: 15_000 });
    await expect(
      acpChatHeader(page),
      'the copilot shim never completed the ACP handshake'
    ).not.toContainText('Starting...', { timeout: 30_000 });

    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
    const marker = `acp-copilot-${Date.now()}`;
    await acpChatInput(page).fill(marker);
    await acpChatInput(page).press('Enter');
    await expect(acpChatMessages(page), 'the agent behind /acp copilot did not answer')
      .toContainText(`Echo: ${marker}`, { timeout: 30_000 });

    await acpChatCloseBtn(page).click();
    await expect(acpChat(page)).not.toBeVisible({ timeout: 5_000 });
  });

  /**
   * The hub, 2026-12-13: `/acp agy --dangerously-skip-permissions` launched `agy --dangerously-skip-permissions` —
   * the flag replaced `acp` — and agy on a pipe never answered the handshake: 120s of "Starting...", then a failure.
   * The shim, like the real agy, speaks ACP only as `agy acp [flags]`, so this chat answers only if the daemon kept
   * `acp`. (The flag itself is now the chat's Allow all level, never an argument — acp-permission-level.spec.ts.)
   */
  test('/acp agy with a flag still launches agy in ACP mode', async ({ localPage: page }) => {
    test.skip(!AGENT_SHIMS, 'agent shims not on the backend PATH (set BEAGLE_E2E_AGENT_SHIMS; see this file)');
    test.setTimeout(120_000);

    await textarea(page).fill(`/acp ${shim('agy')} --dangerously-skip-permissions`);
    await textarea(page).press('Enter');

    await expect(acpChat(page), 'ACP panel did not open for /acp agy').toBeVisible({ timeout: 10_000 });
    await expect(
      acpChatHeader(page),
      'agy never completed the ACP handshake — was it launched without `acp`?'
    ).not.toContainText('Starting...', { timeout: 30_000 });

    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
    const marker = `acp-agy-${Date.now()}`;
    await acpChatInput(page).fill(marker);
    await acpChatInput(page).press('Enter');
    await expect(acpChatMessages(page), 'the agent behind /acp agy did not answer')
      .toContainText(`Echo: ${marker}`, { timeout: 30_000 });

    await acpChatCloseBtn(page).click();
    await expect(acpChat(page)).not.toBeVisible({ timeout: 5_000 });
  });
});
