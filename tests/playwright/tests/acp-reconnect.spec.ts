// e2e: linux
import { test, expect } from '@playwright/test';
import {
  closeAllSessions,
  waitForSession,
  textarea,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
} from '../fixtures';

/**
 * An agent chat survives a page reload — the tmux contract, at the level a user experiences it.
 *
 * <p>
 * Two separate defects had to be fixed for this to hold, and either one alone made it fail:
 * </p>
 * <ul>
 *   <li><b>The daemon killed the agent.</b> <c>AcpRpcHandler.CleanupClient</c> closed every
 *       session the disconnecting client owned, because ownership and lifetime were one field.
 *       Reloading the page destroyed a running agent.</li>
 *   <li><b>A local agent never reached the daemon.</b> <c>ResolveChannel</c> excluded
 *       <c>local</c> from the bridge, so a local <c>/acp</c> ran as a child of the GUI and died
 *       with it — while the identical command over WSL or SSH survived.</li>
 * </ul>
 * <p>
 * So this test runs LOCAL on purpose. It is the case that used to have no chance of passing, and
 * a suite that only covered remote agents would have called the feature done.
 * </p>
 *
 * Needs the mock ACP agent (backend started with -AcpMock / BEAGLE_ACP_COMMAND). That variable
 * being unset is a fixture gap and skips; nothing after it may — every assertion fails loudly,
 * because a skip-on-failure is how a dead channel reports as green.
 */
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.describe.configure({ mode: 'serial' });

test.describe('/acp survives a reload', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  // Well past the default 30s: this walks an ACP handshake, a full turn, a page reload with the
  // desktop restore behind it, a reattach, and a second turn. Each step has its own tight
  // timeout, which is what actually localises a failure; this only stops the SUM from being
  // reported as one anonymous "test timeout" that says nothing about which step broke.
  test.setTimeout(180_000);

  test('a local agent and its conversation come back after a page reload', async ({ browser }) => {
    await closeAllSessions();
    const ctx = await browser.newContext();
    const page = await ctx.newPage();

    try {
      await waitForSession(page, '/?auto-session');

      await textarea(page).fill('/acp');
      await textarea(page).press('Enter');
      await expect(acpChat(page), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });
      await expect(
        acpChatHeader(page),
        'ACP agent never left "Starting..." — the handshake did not complete'
      ).not.toContainText('Starting...', { timeout: 20_000 });
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 10_000 });

      // A distinctive marker, so the assertion after the reload cannot pass on a fresh session
      // that happens to look similar. The mock echoes the prompt back.
      const marker = `reconnect-probe-${Date.now()}`;
      await acpChatInput(page).fill(marker);
      await acpChatInput(page).press('Enter');
      await expect(
        acpChatMessages(page),
        'the agent produced no response before the reload'
      ).toContainText(marker, { timeout: 30_000 });

      // Reload via the base URL (no ?auto-session) so the app RESTORES the persisted desktop
      // rather than creating a fresh one — the same path local-session-reattach.spec.ts uses.
      await page.goto('/');

      // The chat reopens by itself, in front where it was left: restore found the recorded
      // session, confirmed with the host that it is still alive, and reattached. (A chat in front
      // has its own input, so the shell's placeholder is not what to wait for.)
      await expect(
        acpChat(page),
        'the ACP panel did not reopen — the agent was killed by the reload, or the desktop -> '
          + 'session linkage was not recorded'
      ).toBeVisible({ timeout: 30_000 });

      // And it is the SAME conversation, not an empty panel pointed at a live agent: the host
      // replayed the transcript it buffered while nothing was attached.
      await expect(
        acpChatMessages(page),
        'the reattached chat is empty — the transcript was not replayed'
      ).toContainText(marker, { timeout: 30_000 });
      // Both sides of it: the prompt the user typed comes back as the user's turn, once — not only
      // the agent's echo of it. The host records each prompt in the chat's transcript.
      await expect(
        acpChatMessages(page).locator('.message.user', { hasText: marker }),
        'the reattached chat lost the user\'s own turn — only the agent\'s side was replayed'
      ).toHaveCount(1, { timeout: 10_000 });

      // Restored, not just rendered. A chat the user cannot type into is a screenshot.
      const followUp = `after-reload-${Date.now()}`;
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
      await acpChatInput(page).fill(followUp);
      await acpChatInput(page).press('Enter');
      await expect(
        acpChatMessages(page),
        'the reattached agent did not answer — the session is not usable, only visible'
      ).toContainText(followUp, { timeout: 30_000 });
    } finally {
      await ctx.close();
    }
  });

  // The replay is history, and history contains a permission prompt for every request the agent
  // ever made — answered ones included. A restored chat used to show the LAST replayed prompt as
  // live, whether or not the agent was still waiting on it. Now the host says, after the replay,
  // which prompts are genuinely open, and only those come back as a dialog.
  test('a permission prompt that was open at reload comes back, an answered one does not', async ({ browser }) => {
    await closeAllSessions();
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    const allow = () => page.locator('.acp-layer .acp-option-btn', { hasText: /^\s*Allow/ });

    try {
      await waitForSession(page, '/?auto-session');

      await textarea(page).fill('/acp');
      await textarea(page).press('Enter');
      await expect(acpChat(page)).toBeVisible({ timeout: 8_000 });
      await expect(acpChatHeader(page)).not.toContainText('Starting...', { timeout: 20_000 });
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 10_000 });

      // One prompt answered before the reload...
      await acpChatInput(page).fill('/permission');
      await acpChatInput(page).press('Enter');
      await expect(allow()).toBeVisible({ timeout: 30_000 });
      await allow().click();
      await expect(acpChatMessages(page)).toContainText(/PERMISSION: ok/, { timeout: 30_000 });
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });

      // ...and one still open when the page goes away.
      await acpChatInput(page).fill('/permission');
      await acpChatInput(page).press('Enter');
      await expect(allow()).toBeVisible({ timeout: 30_000 });

      await page.goto('/');
      await expect(acpChat(page), 'the chat did not reopen').toBeVisible({ timeout: 30_000 });

      // Exactly one live prompt: the open one. The answered one is in the transcript, not a dialog.
      await expect(allow(), 'the open permission prompt was not restored').toBeVisible({ timeout: 30_000 });
      await expect(page.locator('.acp-layer .acp-option-btn', { hasText: /^\s*Allow/ })).toHaveCount(1);

      // And answering it now reaches the agent that is still waiting.
      await allow().click();
      await expect(
        acpChatMessages(page),
        'the restored prompt answered nothing — the agent stayed blocked'
      ).toContainText(/PERMISSION: ok[\s\S]*PERMISSION: ok/, { timeout: 30_000 });
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
    } finally {
      await ctx.close();
    }
  });
});
