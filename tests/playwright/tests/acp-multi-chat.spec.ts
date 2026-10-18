import type { Page, Locator } from '@playwright/test';
import { test, expect } from '@playwright/test';
import {
  closeAllSessions,
  waitForSession,
  textarea,
  tabs,
  addDesktop,
  sidebar,
} from '../fixtures';
import { installBackendSocketSeam, countAttachments, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

/**
 * Two /acp chats on one desktop — the multi-chat model end to end.
 *
 * A desktop used to hold one chat per kind: a second /acp reset the first (orphaning its running
 * agent), restore brought back only the first survivor, and a backgrounded /acp had no sidebar
 * card at all, so it was a running agent with no way back to it. Now each chat is its own slot
 * with its own session, shown one at a time behind a tab row (`.chat-switcher`), and every chat
 * the overlay cannot reach has a background card.
 *
 * Runs LOCAL: the reload half depends on a local /acp living in the session server, not the GUI
 * (see acp-reconnect.spec.ts for why that is the case that used to fail).
 *
 * Needs the mock ACP agent (backend started with BEAGLE_ACP_COMMAND). That variable being unset
 * is a fixture gap and skips; nothing after it may.
 */
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.describe.configure({ mode: 'serial' });

// The chat of the ACP layer that is on screen right now: the visible desktop, the ACP layer
// when it is not hidden, and the slot that is not an inactive sibling. The fixture's
// `acpChat()` matches every slot, which is a strict-mode violation with two chats open.
const layer = (p: Page): Locator => p.locator('.desktop-content:not(.hidden) .acp-layer');
const shown = (p: Page): Locator => p.locator('.desktop-content:not(.hidden) .acp-layer:not(.hidden) .chat-slot:not(.inactive)');
const shownHeader = (p: Page) => shown(p).locator('.chat-header');
const shownMessages = (p: Page) => shown(p).locator('.messages');
const shownInput = (p: Page) => shown(p).locator('.input-area textarea');
const chatTabs = (p: Page) => layer(p).locator('.chat-switcher .chat-tab');
const acpCards = (p: Page) => sidebar(p).locator('.chat-card.acp-card');

async function openAcp(p: Page): Promise<void> {
  await textarea(p).fill('/acp');
  await textarea(p).press('Enter');
  await expect(shown(p), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });
  await expect(
    shownHeader(p),
    'ACP agent never left "Starting..." — the handshake did not complete'
  ).not.toContainText('Starting...', { timeout: 20_000 });
  await expect(shownInput(p), 'ACP chat input never became enabled').toBeEnabled({ timeout: 10_000 });
}

async function say(p: Page, text: string): Promise<void> {
  await expect(shownInput(p)).toBeEnabled({ timeout: 15_000 });
  await shownInput(p).fill(text);
  await shownInput(p).press('Enter');
  // The mock echoes the prompt back.
  await expect(shownMessages(p), `no response to "${text}"`).toContainText(`Echo: ${text}`, { timeout: 30_000 });
}

/** Click the tab whose chat holds `marker`; returns its index. Restore order is not asserted. */
async function selectTabHolding(p: Page, marker: string): Promise<number> {
  const count = await chatTabs(p).count();
  const seen: string[] = [];
  for (let i = 0; i < count; i++) {
    await chatTabs(p).nth(i).click();
    await expect(chatTabs(p).nth(i)).toHaveAttribute('aria-selected', 'true');
    // A reattached chat replays its transcript asynchronously after the tab appears.
    try {
      await expect(shownMessages(p)).toContainText(marker, { timeout: 5_000 });
      return i;
    } catch {
      seen.push(`tab ${i}: ${(await shownMessages(p).innerText()).slice(0, 200).replace(/\s+/g, ' ')}`);
    }
  }
  throw new Error(`no chat tab holds "${marker}"\n${seen.join('\n')}`);
}

test.describe('two /acp chats on one desktop', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  // Two handshakes, four turns, a second desktop, two reloads with restore and reattach behind
  // each. Every step has its own tight timeout; this only bounds the sum.
  test.setTimeout(300_000);

  test('each chat streams its own conversation, switches, survives reload, and closes alone', async ({ browser }) => {
    await closeAllSessions();
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    await installBackendSocketSeam(page);

    const markerA = `multi-a-${Date.now()}`;
    const markerB = `multi-b-${Date.now()}`;

    try {
      await waitForSession(page, '/?auto-session');

      // ── Chat A ────────────────────────────────────────────────────────────────────────
      await openAcp(page);
      await say(page, markerA);
      // One chat of the kind: no switcher.
      await expect(chatTabs(page)).toHaveCount(0);

      // Background it: it must get a card (ACP had none), and the card must bring it back.
      await shown(page).locator('.background-btn').click();
      await expect(textarea(page)).toBeVisible({ timeout: 5_000 });
      await expect(acpCards(page), 'a backgrounded /acp chat has no sidebar card').toHaveCount(1, { timeout: 5_000 });
      await acpCards(page).locator('.foreground-btn').click();
      await expect(shownMessages(page)).toContainText(markerA, { timeout: 5_000 });
      await expect(shownInput(page), 'Foreground did not hand the chat the keyboard').toBeFocused({ timeout: 5_000 });
      await expect(acpCards(page)).toHaveCount(0);

      // ── Chat B, opened beside A — never replacing it ──────────────────────────────────
      await shown(page).locator('.background-btn').click();
      await expect(textarea(page)).toBeVisible({ timeout: 5_000 });
      await openAcp(page);
      await expect(chatTabs(page), 'a second /acp did not add a second tab').toHaveCount(2, { timeout: 5_000 });
      // A is reachable from its tab now, so it has no card of its own.
      await expect(acpCards(page)).toHaveCount(0);

      await say(page, markerB);
      await expect(shownMessages(page), 'chat B shows chat A\'s conversation').not.toContainText(markerA);

      // ── Switching shows the right transcript and moves the keyboard ───────────────────
      await chatTabs(page).nth(0).click();
      await expect(shownMessages(page)).toContainText(markerA, { timeout: 5_000 });
      await expect(shownMessages(page)).not.toContainText(markerB);
      await expect(shownInput(page), 'switching tabs did not focus the chat input').toBeFocused({ timeout: 5_000 });

      await chatTabs(page).nth(1).click();
      await expect(shownMessages(page)).toContainText(markerB, { timeout: 5_000 });
      await expect(shownMessages(page)).not.toContainText(markerA);
      await expect(shownInput(page)).toBeFocused({ timeout: 5_000 });

      // Both agents are still live: each answers a second turn in its own transcript.
      await say(page, `${markerB}-2`);
      await chatTabs(page).nth(0).click();
      await say(page, `${markerA}-2`);
      await expect(shownMessages(page)).not.toContainText(`${markerB}-2`);

      // ── A second desktop sees neither chat ────────────────────────────────────────────
      await addDesktop(page, 'local');
      await expect(tabs(page)).toHaveCount(2);
      await expect(shown(page), 'the chats followed the user to another desktop').toHaveCount(0);
      await expect(acpCards(page)).toHaveCount(0);
      await tabs(page).nth(0).click();
      await expect(chatTabs(page)).toHaveCount(2, { timeout: 5_000 });

      // ── Reload: BOTH chats come back, each with its own transcript ────────────────────
      await page.goto('/');
      await expect(textarea(page).or(shown(page)).first()).toBeVisible({ timeout: 30_000 });
      await expect(tabs(page)).toHaveCount(2, { timeout: 30_000 });
      await expect(
        chatTabs(page),
        'restore brought back fewer than two chats — only the first survivor of a kind was reopened'
      ).toHaveCount(2, { timeout: 30_000 });

      const tabA = await selectTabHolding(page, markerA);
      await expect(shownMessages(page)).not.toContainText(markerB);
      const tabB = await selectTabHolding(page, markerB);
      await expect(shownMessages(page)).not.toContainText(markerA);
      expect(tabA).not.toBe(tabB);

      // Reattached, not just rendered: each answers after the reload.
      await say(page, `${markerB}-after`);
      await chatTabs(page).nth(tabA).click();
      await say(page, `${markerA}-after`);

      // Still only on its own desktop after restore.
      await tabs(page).nth(1).click();
      await expect(shown(page)).toHaveCount(0);
      await expect(layer(page).locator('.chat-slot')).toHaveCount(0);
      await tabs(page).nth(0).click();
      await expect(chatTabs(page)).toHaveCount(2, { timeout: 5_000 });

      // ── Closing one leaves the other ──────────────────────────────────────────────────
      await chatTabs(page).nth(tabB).click();
      await expect(shownMessages(page)).toContainText(markerB);
      const recorded = countAttachments(await waitForLayoutPersisted(page), 'acp');
      await shown(page).locator('.ai-chat .close-btn').click();

      await expect(chatTabs(page), 'the switcher should go once one chat is left').toHaveCount(0, { timeout: 5_000 });
      await expect(shownMessages(page), 'closing B took A with it').toContainText(markerA, { timeout: 5_000 });
      await say(page, `${markerA}-survivor`);
      // B's close was confirmed: only that forgets its record (agent-close.ts).
      await waitForLayoutPersisted(page, (desktops) => countAttachments(desktops, 'acp') < recorded);

      // ...and the closed one stays closed across another reload, while A comes back.
      await page.goto('/');
      await expect(shown(page), 'the surviving chat did not come back').toBeVisible({ timeout: 30_000 });
      await expect(shownMessages(page)).toContainText(`${markerA}-survivor`, { timeout: 30_000 });
      // Restore's chat verification is done before the flag settles (was a 5s sleep).
      await waitForRestoreSettled(page);
      await expect(layer(page).locator('.chat-slot'), 'the closed chat was restored').toHaveCount(1);
      await expect(page.locator('.acp-layer')).not.toContainText(markerB);
    } finally {
      await ctx.close();
    }
  });
});
