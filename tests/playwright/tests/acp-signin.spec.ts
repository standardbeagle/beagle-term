// e2e: windows: not yet tried on Linux
import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, acpChat, acpChatHeader, acpChatMessages, acpChatInput } from '../fixtures';
import { waitForRestoreSettled } from '../fixtures/layout-signals';

// D9 (P0): an ACP agent that is signed out says what to run. Driven against the mock ACP agent in
// its signed-out mode (`--auth-required`: authMethods at initialize, then ACP's -32000 auth-required
// error from session/new; `--signed-in-file <path>` is the "user ran the login" switch). The mock is
// named explicitly after `/acp`, so its flags reach it (an unregistered agent's arguments are kept).
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/** A fresh marker path the agent checks; forward slashes so the command line needs no escaping. */
function markerPath(): string {
  return path.join(os.tmpdir(), `beagle-acp-signin-${Date.now()}-${Math.random().toString(16).slice(2)}`)
    .replace(/\\/g, '/');
}

async function openSignedOut(p: Page, marker: string) {
  await textarea(p).fill(`/acp ${ACP_MOCK} --auth-required --signed-in-file ${marker}`);
  await textarea(p).press('Enter');
  await expect(acpChat(p), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });
  const card = acpChat(p).getByTestId('acp-signin-card');
  await expect(card, 'a signed-out agent showed no sign-in card').toBeVisible({ timeout: 30_000 });
  return card;
}

test.describe('/acp signed out (D9)', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  test('a signed-out agent shows a card with what to run, and Retry starts it once signed in', async ({ localPage: page }) => {
    const marker = markerPath();
    try {
      const card = await openSignedOut(page, marker);

      // The mock is not in the registry, so the card shows the agent's own authMethods description.
      await expect(card).toContainText('is signed out');
      await expect(card.getByTestId('acp-signin-methods')).toContainText('mock-acp login');
      await expect(acpChatHeader(page)).toContainText('Signed out');
      // Not an error, and not a failed create: the transcript carries no failure text.
      await expect(acpChatMessages(page)).not.toContainText(/failed to start|Internal error/i);

      // The user signs in (the mock's switch), then presses Retry: the chat re-creates its session.
      fs.writeFileSync(marker, 'signed in');
      await card.getByTestId('acp-signin-retry').click();

      await expect(acpChat(page).getByTestId('acp-signin-card'), 'the card outlived a successful retry')
        .not.toBeVisible({ timeout: 30_000 });
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
      await acpChatInput(page).fill('after sign-in');
      await acpChatInput(page).press('Enter');
      await expect(acpChatMessages(page), 'the retried agent did not answer')
        .toContainText(/Echo: after sign-in/, { timeout: 30_000 });
    } finally {
      fs.rmSync(marker, { force: true });
    }
  });

  test('the card is still there after a reload', async ({ localPage: page }) => {
    const marker = markerPath();
    await openSignedOut(page, marker);

    // No wait for the shell's prompt: a chat left in front comes back in front, over it, and the
    // placeholder then says "A chat is in front" (persistence-reload's /claude case does the same).
    await page.goto('/');
    await waitForRestoreSettled(page, 60_000);

    // Restore reattaches the chat; the daemon journaled the signed-out state, so the replay shows it again.
    await expect(acpChat(page), 'restore did not reopen the signed-out chat').toBeVisible({ timeout: 30_000 });
    await expect(acpChat(page).getByTestId('acp-signin-card'), 'the reattach lost the sign-in card')
      .toBeVisible({ timeout: 30_000 });
  });
});
