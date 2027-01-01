// e2e: windows: not yet tried on Linux
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, acpChat, acpChatHeader, acpChatMessages, acpChatInput } from '../fixtures';
import { openFromMarker, pressesCount, putAllAway } from '../fixtures/questions';

// An /acp agent is given BeagleTerm's own MCP server (docs/features/acp-mcp-servers.md): `bctl mcp`, acting
// as the chat. The mock agent (Fixtures/mock-acp.js, BEAGLE_ACP_COMMAND) starts the stdio server it was offered and
// calls a tool through it, the way a real agent does — so this proves the whole path: the offer on session/new,
// the chat's minted identity, and the window attributing what the tool did to the chat.
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function openAcp(p: Page) {
  await textarea(p).fill('/acp');
  await textarea(p).press('Enter');
  await expect(acpChat(p), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });
  await expect(acpChatHeader(p), 'the ACP handshake did not complete').not.toContainText('Starting...', { timeout: 30_000 });
  await expect(acpChatInput(p)).toBeEnabled({ timeout: 10_000 });
}

async function ask(p: Page, prompt: string) {
  await acpChatInput(p).fill(prompt);
  await acpChatInput(p).press('Enter');
}

test.describe('/acp agents get BeagleTerm tools', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  // The notice outlives the chat: left unread, it would open in place of the next spec's "All caught up".
  test.afterEach(async ({ localPage }) => { await putAllAway(localPage); });

  test('the agent is offered the beagleterm server over stdio', async ({ localPage: page }) => {
    await openAcp(page);
    await ask(page, '/mcp');
    await expect(acpChatMessages(page), 'the agent was not given the beagleterm stdio server')
      .toContainText('MCP: beagleterm(stdio)', { timeout: 30_000 });
  });

  test('a notice the agent posts through the server is attributed to the chat', async ({ localPage: page }) => {
    test.setTimeout(120_000);
    await openAcp(page);
    const title = `MCP tool from chat ${Date.now()}`;

    await ask(page, `/mcp-notice ${title}`);
    await expect(acpChatMessages(page), 'notice_post through bctl mcp failed')
      .toContainText(/MCP-NOTICE: OK/, { timeout: 60_000 });

    // The window holds the notice, from the chat: its sender is the chat's identity, never a terminal or nobody.
    await expect.poll(async () => page.evaluate(async (wanted) => {
      const m = (await import('/src/lib/stores/posts.svelte.ts' as string)) as {
        notices: { all: Array<{ title: string | null; from: { processId: string | null; name: string | null } }> };
      };
      const n = m.notices.all.find((x) => x.title === wanted);
      return n ? `${n.from.processId?.startsWith('acp-') ? 'chat' : n.from.processId} | ${n.from.name}` : null;
    }, title), { timeout: 30_000, message: 'the notice never reached the window, or not from the chat' })
      .toMatch(/^chat \| .+ chat$/);
  });

  /** What the chat asks is in the panel, opened from the mark in the chat's own title bar. */
  const asked = (page: Page, text: string) => openFromMarker(page, acpChat(page).getByTestId('post-marker'), text);

  test('the agent has a plan approved', async ({ localPage: page }) => {
    test.setTimeout(150_000);
    await openAcp(page);
    const title = `Approve the plan ${Date.now()}?`;
    await ask(page, `/mcp-call surface_ask ${JSON.stringify({ id: 'plan', title, markdown: '1. Move the table\n2. Drop the old one', wait_seconds: 120 })}`);

    const panel = await asked(page, title);
    await expect(panel).toContainText('Move the table');
    await pressesCount(page);
    await panel.getByRole('button', { name: /^Approve/ }).click();

    await expect(acpChatMessages(page), 'the answer never reached the agent').toContainText('MCP-CALL: OK', { timeout: 60_000 });
    await expect(acpChatMessages(page)).toContainText(/"answer":\s*"approve"/);
    await expect(acpChat(page).getByTestId('post-marker'), 'an answered plan still asks').toHaveCount(0);
  });

  test('the agent asks an interview of two questions', async ({ localPage: page }) => {
    test.setTimeout(150_000);
    await openAcp(page);
    const token = `${Date.now()}`;
    const options = (best: string, other: string) => [best, other].map((label) => ({ id: label.toLowerCase(), label, recommended: label === best }));
    const questions = [
      { id: 'store', title: `Which database ${token}?`, kind: 'choice', options: options('Postgres', 'SQLite') },
      { id: 'when', title: `When to move ${token}?`, kind: 'choice', options: options('Monday', 'Tonight') },
    ];
    await ask(page, `/mcp-call interview_ask ${JSON.stringify({ id: `iv-${token}`, title: `Move ${token}`, questions, wait_seconds: 120 })}`);

    const panel = await asked(page, token);
    await expect(panel.getByText(`Which database ${token}?`)).toBeVisible({ timeout: 15_000 });
    await pressesCount(page);
    await panel.getByRole('button', { name: 'Accept all recommendations' }).click();
    await panel.getByRole('button', { name: 'Send answers' }).click();

    await expect(acpChatMessages(page), 'the answers never reached the agent').toContainText('MCP-CALL: OK', { timeout: 60_000 });
    await expect(acpChatMessages(page)).toContainText(/"choice":\s*"postgres"/);
    await expect(acpChatMessages(page)).toContainText(/"choice":\s*"monday"/);
  });

  test('switched off in Settings, the agent gets no beagleterm server', async ({ localPage: page }) => {
    await page.evaluate(async () => {
      const m = (await import('/src/lib/stores/acp-mcp-preferences.svelte.ts' as string)) as {
        acpBeagletermTools: { set(v: boolean): boolean };
      };
      m.acpBeagletermTools.set(false);
    });
    try {
      await openAcp(page);
      await ask(page, '/mcp');
      await expect(acpChatMessages(page)).toContainText('MCP: none', { timeout: 30_000 });
    } finally {
      await page.evaluate(async () => {
        const m = (await import('/src/lib/stores/acp-mcp-preferences.svelte.ts' as string)) as { acpBeagletermTools: { reset(): void } };
        m.acpBeagletermTools.reset();
      });
    }
  });
});
