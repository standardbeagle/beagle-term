// e2e: windows: not yet tried on Linux
import { expect } from '@playwright/test';
import type { Page, WebSocketRoute } from '@playwright/test';
import { test } from '../fixtures/shared';
import {
  acpChat,
  acpChatCloseBtn,
  acpChatHeader,
  acpChatInput,
  acpChatMessages,
  resetAppState,
  textarea,
  waitForSession,
} from '../fixtures';
import { shutDownChat } from '../fixtures/dock';
import { installBackendSocketSeam } from '../fixtures/layout-signals';

/**
 * D10: bare `/acp` opens a picker with the agent this project last started preselected, so one Enter starts it
 * again (docs/design/agent-chat-improvements.md §4.1, §8).
 *
 * The daemon remembers the last agent: a chat that starts records the registry agent it resolved to under the
 * project of its cwd. This spec starts `/acp copilot` (the agent shim, which answers as the mock ACP agent), shuts
 * it down, then types bare `/acp`: the picker must open with Copilot preselected, and Enter alone must start it.
 *
 * The E2E backend sets BEAGLE_ACP_COMMAND (every other /acp spec relies on bare `/acp` reaching the mock), and with
 * it set the host's answer is "start that, no picker". So this page's socket rewrites exactly one field of the
 * host's `acp:agents:result` — `useEnvCommand` to false — and nothing else: the agent list, the recorded last agent
 * and the preselect are the daemon's own. Needs the agent shims (BEAGLE_E2E_AGENT_SHIMS), as acp-builtin-agents does.
 */
const AGENT_SHIMS = process.env.BEAGLE_E2E_AGENT_SHIMS;

const picker = (page: Page) => page.locator('[data-testid="acp-agent-picker"]');

/** Proves the agent of the chat in front answers, and shuts the chat down. */
async function chatAnswers(page: Page, marker: string): Promise<void> {
  await expect(acpChat(page), 'the ACP panel did not open').toBeVisible({ timeout: 15_000 });
  await expect(acpChatHeader(page), 'the agent never completed the ACP handshake')
    .not.toContainText('Starting...', { timeout: 30_000 });
  await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
  await acpChatInput(page).fill(marker);
  await acpChatInput(page).press('Enter');
  await expect(acpChatMessages(page), 'the agent did not answer').toContainText(`Echo: ${marker}`, { timeout: 30_000 });
  await shutDownChat(page, acpChat(page), acpChatCloseBtn(page));
}

test('bare /acp opens the picker on the project\'s last agent, and Enter starts it', async ({ browser }) => {
  test.skip(!AGENT_SHIMS, 'agent shims not on the backend PATH (set BEAGLE_E2E_AGENT_SHIMS; see acp-builtin-agents.spec.ts)');
  test.setTimeout(180_000);

  const context = await browser.newContext();
  try {
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const replies: unknown[] = [];
    await page.routeWebSocket(/\/ws$/, (ws: WebSocketRoute) => {
      const server = ws.connectToServer();
      ws.onMessage((message) => server.send(message));
      server.onMessage((message) => {
        if (typeof message === 'string' && message.includes('"acp:agents:result"')) {
          const frame = JSON.parse(message) as { type?: string; payload?: Record<string, unknown> };
          if (frame.type === 'acp:agents:result' && frame.payload) {
            replies.push(structuredClone(frame.payload));
            frame.payload.useEnvCommand = false;
            ws.send(JSON.stringify(frame));
            return;
          }
        }
        ws.send(message);
      });
    });
    // Main no longer opens a session on a bare '/' with nothing to restore; every fresh spec asks for one.
    await waitForSession(page, '/?auto-session');
    await resetAppState(page);

    // 1. Start Copilot by name: the daemon records it as this project's last agent.
    await textarea(page).fill('/acp copilot');
    await textarea(page).press('Enter');
    await expect(picker(page), '/acp <name> must skip the picker').toHaveCount(0);
    await chatAnswers(page, `acp-named-${Date.now()}`);

    // 2. Bare /acp: the picker opens on Copilot.
    await textarea(page).fill('/acp');
    await textarea(page).press('Enter');
    await expect(picker(page), 'bare /acp did not open the agent picker').toBeVisible({ timeout: 15_000 });
    expect(replies.length, 'the route never saw the host\'s acp:agents reply').toBeGreaterThan(0);
    const reply = replies.at(-1) as { lastAgentId?: string; preselect?: string };
    expect(reply.lastAgentId, 'the daemon did not record the agent this project started').toBe('copilot');
    expect(reply.preselect).toBe('copilot');
    await expect(picker(page).locator('.picker-item.selected')).toHaveAttribute('data-agent-id', 'copilot');
    await expect(picker(page).locator('[data-agent-id="copilot"]')).toContainText('GitHub Copilot CLI');
    await expect(picker(page).locator('[data-agent-id="copilot"] .picker-hint')).toContainText('npm install -g @github/copilot');

    // Typing filters; clearing the filter brings the preselect back.
    const filter = picker(page).locator('[data-testid="acp-agent-filter"]');
    await expect(filter).toBeFocused();
    await filter.fill('cur');
    await expect(picker(page).locator('.picker-item')).toHaveCount(1);
    await filter.fill('');
    await expect(picker(page).locator('.picker-item.selected')).toHaveAttribute('data-agent-id', 'copilot');

    // Esc cancels: nothing starts.
    await filter.press('Escape');
    await expect(picker(page)).toHaveCount(0);
    await expect(acpChat(page)).not.toBeVisible();

    // 3. Bare /acp again, and Enter alone starts the preselected agent.
    await textarea(page).fill('/acp');
    await textarea(page).press('Enter');
    await expect(picker(page)).toBeVisible({ timeout: 15_000 });
    await picker(page).locator('[data-testid="acp-agent-filter"]').press('Enter');
    await expect(picker(page)).toHaveCount(0);
    await expect(acpChatHeader(page), 'Enter did not start the preselected agent').toContainText(/copilot/i, { timeout: 15_000 });
    await chatAnswers(page, `acp-picked-${Date.now()}`);
  } finally {
    await context.close();
  }
});
