// e2e: linux
import type { Page, Locator } from '@playwright/test';
import { test, expect } from '@playwright/test';
import {
  closeAllSessions,
  waitForSession,
  textarea,
  tabs,
  addDesktop,
  sidebar,
  unfoldActiveDesktop,
} from '../fixtures';
import { installBackendSocketSeam, countAttachments, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

/**
 * Two /acp chats on one desktop — agent chats as first-class desktop processes, end to end.
 *
 * A desktop used to hold one chat per kind: a second /acp reset the first (orphaning its running
 * agent), and restore brought back only the first survivor. Later each chat got its own slot but
 * lived in a separate chat pane with its own tabs, cards and dock preference. Now every chat IS a
 * desktop process (`type: 'agent'`), like an xterm tile: it has a tab in the process taskbar, it
 * is the foreground or a split partner through the same paths a shell is, it docks as an ordinary
 * dock card, and Escape hands the keyboard back to the shell.
 *
 * Runs LOCAL: the reload half depends on a local /acp living in the session server, not the GUI
 * (see acp-reconnect.spec.ts for why that is the case that used to fail).
 *
 * Needs the mock ACP agent (backend started with BEAGLE_ACP_COMMAND). That variable being unset
 * is a fixture gap and skips; nothing after it may.
 */
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

/** Escape in a chat at rest only says so at the first press; the second one leaves. */
async function leaveChat(page: Page): Promise<void> {
  await shownInput(page).press('Escape');
  await expect(page.getByTestId('chat-escape-hint')).toBeVisible();
  await shownInput(page).press('Escape');
}

test.describe.configure({ mode: 'serial' });

// The taskbar and the dock show the ACTIVE desktop, so neither needs desktop scoping.
const agentTabs = (p: Page): Locator =>
  p.locator('.children[data-active] [data-testid="process-row"][data-process-type="agent"]');
const agentCards = (p: Page): Locator =>
  sidebar(p).locator('[data-testid="dock-card"][data-process-type="agent"]');
// Every chat on screen sits in an agent host (the main pane, or one side of a split).
const shownChats = (p: Page): Locator =>
  p.locator('.desktop-content:not(.hidden) [data-testid="agent-host"] .chat-slot.acp-layer');
// The one chat on screen; strict, so a test that meant one and has two fails loudly.
const shown = (p: Page): Locator => shownChats(p);
const shownHeader = (p: Page) => shown(p).locator('.chat-header');
const shownMessages = (p: Page) => shown(p).locator('.messages');
const shownInput = (p: Page) => shown(p).locator('.input-area textarea');

async function openAcp(p: Page): Promise<void> {
  await unfoldActiveDesktop(p);
  const before = await agentTabs(p).count();
  await textarea(p).fill('/acp');
  await textarea(p).press('Enter');
  try {
    await expect(agentTabs(p), '/acp did not add an agent process').toHaveCount(before + 1, { timeout: 8_000 });
  } catch (error) {
    // Say which half is missing: the desktop never got an agent process, or the rail does not show it.
    const seen = await p.evaluate(async () => {
      const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
        desktopStore: { activeDesktop?: { processes: { id: string; type: string; name?: string }[] } };
      };
      return {
        processes: (m.desktopStore.activeDesktop?.processes ?? []).map((x) => `${x.type}:${x.name ?? ''}:${x.id}`),
        rows: [...document.querySelectorAll('[role="treeitem"]')].map((r) =>
          `${r.getAttribute('aria-level')}|${r.getAttribute('aria-selected')}|${r.getAttribute('aria-expanded')}|`
          + `${r.getAttribute('data-testid')}|${r.getAttribute('data-process-type')}|${(r.textContent ?? '').trim().slice(0, 60)}`),
        activeGroups: document.querySelectorAll('.children[data-active]').length,
        chatSlots: document.querySelectorAll('.chat-slot').length,
        placeholder: document.querySelector('textarea')?.getAttribute('placeholder'),
        toasts: [...document.querySelectorAll('[role="alert"], [role="status"], .toast')].map((t) => (t.textContent ?? '').trim().slice(0, 160)),
      };
    }).catch((e) => ({ error: String(e) }));
    console.log(`[acp-multi-chat] /acp: ${JSON.stringify(seen, null, 1)}`);
    throw error;
  }
  await expect(shown(p), 'the new chat did not take the front').toBeVisible({ timeout: 8_000 });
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

/** Bring the agent tab whose chat holds `marker` to the front; returns its process id. */
async function frontChatHolding(p: Page, marker: string): Promise<string> {
  const count = await agentTabs(p).count();
  const seen: string[] = [];
  for (let i = 0; i < count; i++) {
    const tab = agentTabs(p).nth(i);
    await tab.click();
    await expect(shown(p)).toBeVisible({ timeout: 5_000 });
    // A reattached chat replays its transcript asynchronously after the tab appears.
    try {
      await expect(shownMessages(p)).toContainText(marker, { timeout: 5_000 });
      return (await tab.getAttribute('data-process-id'))!;
    } catch {
      seen.push(`tab ${i}: ${(await shownMessages(p).innerText()).slice(0, 200).replace(/\s+/g, ' ')}`);
    }
  }
  throw new Error(`no agent tab holds "${marker}"\n${seen.join('\n')}`);
}

const tabOf = (p: Page, pid: string) => agentTabs(p).and(p.locator(`[data-process-id="${pid}"]`));

test.describe('two /acp chats on one desktop', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  // Two handshakes, several turns, a second desktop, two reloads with restore and reattach behind
  // each. Every step has its own tight timeout; this only bounds the sum.
  test.setTimeout(300_000);

  test('each chat is its own process: front, split, dock, survives reload, ends alone', async ({ browser }) => {
    await closeAllSessions();
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    await installBackendSocketSeam(page);

    const markerA = `multi-a-${Date.now()}`;
    const markerB = `multi-b-${Date.now()}`;

    try {
      await waitForSession(page, '/?auto-session');
      const shellTab = page.locator('.children[data-active] [data-testid="process-row"][data-process-type="powershell"]');

      // ── Chat A: a process in front, covering the shell like a tile would ──────────────
      await openAcp(page);
      await say(page, markerA);
      await expect(textarea(page), 'a chat in front left the command input showing').not.toBeVisible();
      await expect(shellTab).toHaveCount(1);

      // Escape hands the keyboard (and the front) back to the shell; the chat's tab stays.
      await leaveChat(page);
      await expect(textarea(page)).toBeFocused({ timeout: 5_000 });
      await expect(shownChats(page)).toHaveCount(0);
      await expect(agentTabs(page)).toHaveCount(1);

      // Its tab brings it back, with the keyboard.
      await agentTabs(page).click();
      await expect(shownMessages(page)).toContainText(markerA, { timeout: 5_000 });
      await expect(shownInput(page), 'foregrounding a chat did not hand it the keyboard').toBeFocused({ timeout: 5_000 });

      // ── Split: the chat beside the shell, through the desktop's own split ─────────────
      // The command bar follows the focused pane, as it does for a tile in a split: the chat has
      // the keyboard, so the bar is away until the shell's pane takes it.
      const split = page.locator('.desktop-content:not(.hidden) .output-container.split');
      await shown(page).getByTestId('chat-pane-mode').click();
      await expect(split, 'split did not put the shell beside the chat').toBeVisible({ timeout: 5_000 });
      await expect(shown(page)).toBeVisible();
      // Escape in a split moves to the other pane and leaves the chat on screen.
      await leaveChat(page);
      await expect(textarea(page)).toBeFocused({ timeout: 5_000 });
      // Live panes (4f9d61ef): the unfocused, idle chat beside the shell is drawn as a glance, its
      // chat slot hidden under it; it is its PANE that stays on screen. Clicking the pane hands
      // it the focus back, and the chat is drawn again.
      const chatPane = page.locator('.desktop-content:not(.hidden) [data-testid="layout-pane"]')
        .filter({ has: page.locator('[data-testid="agent-host"]') });
      await expect(chatPane, 'Escape in a split took the chat off screen').toBeVisible();
      await chatPane.click();
      await expect(shown(page)).toBeVisible({ timeout: 5_000 });
      await shown(page).getByTestId('chat-pane-mode').click();
      await expect(split, 'unsplit left the shell showing beside the chat').toHaveCount(0, { timeout: 5_000 });
      await expect(shownInput(page), 'unsplit did not leave the chat in front').toBeFocused({ timeout: 5_000 });

      // ── Dock: an ordinary dock card, and the card brings it back ──────────────────────
      await shown(page).getByTestId('chat-background').click();
      await expect(shownChats(page)).toHaveCount(0, { timeout: 5_000 });
      await expect(agentCards(page), 'a docked chat has no dock card').toHaveCount(1, { timeout: 5_000 });
      await expect(agentTabs(page), 'docking removed the taskbar tab').toHaveCount(1);
      // A click on the card undocks it: in front, with the keyboard, and off the dock — so only B
      // is docked for the reload. (There is no "look without undocking"; double-click is gone.)
      await agentCards(page).click();
      await expect(shownMessages(page)).toContainText(markerA, { timeout: 5_000 });
      await expect(shownInput(page)).toBeFocused({ timeout: 5_000 });
      await expect(agentCards(page)).toHaveCount(0, { timeout: 5_000 });
      await expect(agentTabs(page), 'undocking removed the taskbar tab').toHaveCount(1);

      // ── Chat B, opened beside A — never replacing it ──────────────────────────────────
      await leaveChat(page);
      await expect(textarea(page)).toBeFocused({ timeout: 5_000 });
      await openAcp(page);
      await expect(agentTabs(page), 'a second /acp did not add a second agent tab').toHaveCount(2);
      await say(page, markerB);
      await expect(shownMessages(page), 'chat B shows chat A\'s conversation').not.toContainText(markerA);

      // ── Switching tabs shows the right transcript; both agents stay live ──────────────
      const pidA = await frontChatHolding(page, markerA);
      await expect(shownMessages(page)).not.toContainText(markerB);
      await say(page, `${markerA}-2`);
      const pidB = await frontChatHolding(page, markerB);
      await expect(shownMessages(page)).not.toContainText(markerA);
      await say(page, `${markerB}-2`);
      expect(pidA).not.toBe(pidB);

      // ── A second desktop sees neither chat ────────────────────────────────────────────
      await addDesktop(page, 'local');
      await expect(tabs(page)).toHaveCount(2);
      await expect(shownChats(page), 'the chats followed the user to another desktop').toHaveCount(0);
      await expect(agentTabs(page), 'the first desktop\'s chats are on this desktop\'s taskbar').toHaveCount(0);
      await expect(agentCards(page)).toHaveCount(0);
      await tabs(page).nth(0).click();
      await expect(agentTabs(page), 'the chats did not come back with their desktop').toHaveCount(2, { timeout: 5_000 });

      // Dock B before the reload: it must come back docked.
      await tabOf(page, pidB).click();
      await expect(shownMessages(page)).toContainText(markerB, { timeout: 5_000 });
      await shown(page).getByTestId('chat-background').click();
      await expect(agentCards(page)).toHaveCount(1, { timeout: 5_000 });
      await waitForLayoutPersisted(page);

      // ── Reload: BOTH chats come back as the same processes, each with its own transcript
      await page.goto('/');
      await expect(tabs(page)).toHaveCount(2, { timeout: 30_000 });
      await unfoldActiveDesktop(page);
      await expect(
        agentTabs(page),
        'restore brought back fewer than two chats — only the first survivor of a kind was reopened'
      ).toHaveCount(2, { timeout: 30_000 });
      await waitForRestoreSettled(page);
      await expect(tabOf(page, pidA), 'chat A came back as a different process').toHaveCount(1);
      await expect(tabOf(page, pidB), 'chat B came back as a different process').toHaveCount(1);
      await expect(agentCards(page), 'the docked chat did not come back docked').toHaveCount(1, { timeout: 10_000 });
      await expect(page.locator('[data-testid="agent-missing"]'), 'a restored chat did not reattach').toHaveCount(0);

      // Reattached, not just rendered: each answers after the reload.
      await tabOf(page, pidA).click();
      await expect(shownMessages(page)).toContainText(markerA, { timeout: 10_000 });
      await expect(shownMessages(page)).not.toContainText(markerB);
      await say(page, `${markerA}-after`);
      await tabOf(page, pidB).click();
      await expect(shownMessages(page)).toContainText(markerB, { timeout: 10_000 });
      await expect(shownMessages(page)).not.toContainText(markerA);
      await say(page, `${markerB}-after`);

      // Still only on its own desktop after restore.
      await tabs(page).nth(1).click();
      await expect(agentTabs(page)).toHaveCount(0);
      await expect(shownChats(page)).toHaveCount(0);
      await tabs(page).nth(0).click();
      await expect(agentTabs(page)).toHaveCount(2, { timeout: 5_000 });

      // ── Ending one leaves the other ───────────────────────────────────────────────────
      await tabOf(page, pidB).click();
      await expect(shownMessages(page)).toContainText(markerB);
      const recorded = countAttachments(await waitForLayoutPersisted(page), 'acp');
      // The x closes the view and leaves the agent running, on the dock (panel-close.ts)...
      await shown(page).locator('.ai-chat .close-btn').click();
      const cardB = sidebar(page).locator(`[data-testid="dock-card"][data-process-id="${pidB}"]`);
      await expect(cardB, 'the closed chat did not go to the dock').toHaveCount(1, { timeout: 5_000 });
      await expect(agentTabs(page), 'closing the view ended the agent').toHaveCount(2);

      // ...and its dock card's Shut down, after one question, is what ends it.
      page.once('dialog', (d) => void d.accept());
      await cardB.getByTestId('dock-shutdown').click();
      await expect(agentTabs(page), 'shutting the chat down left its process behind').toHaveCount(1, { timeout: 5_000 });
      await expect(tabOf(page, pidA), 'ending B took A with it').toHaveCount(1);
      await expect(cardB, 'the ended chat left its dock card behind').toHaveCount(0);
      await tabOf(page, pidA).click();
      await say(page, `${markerA}-survivor`);
      // B's end was confirmed: only that forgets its record (agent-close.ts).
      await waitForLayoutPersisted(page, (desktops) => countAttachments(desktops, 'acp') < recorded);

      // ...and the ended one stays ended across another reload, while A comes back.
      await page.goto('/');
      await tabs(page).nth(0).waitFor({ timeout: 30_000 });
      await unfoldActiveDesktop(page);
      await expect(agentTabs(page), 'the surviving chat did not come back').toHaveCount(1, { timeout: 30_000 });
      await waitForRestoreSettled(page);
      await agentTabs(page).click();
      await expect(shownMessages(page)).toContainText(`${markerA}-survivor`, { timeout: 30_000 });
      await expect(page.locator('.chat-slot.acp-layer'), 'the ended chat was restored').toHaveCount(1);
      await expect(page.locator('.chat-slot.acp-layer')).not.toContainText(markerB);
    } finally {
      await ctx.close();
    }
  });
});
