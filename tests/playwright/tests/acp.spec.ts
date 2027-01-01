// e2e: linux
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  runCommand,
  textarea,
  acpChat,
  acpChatCloseBtn,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
} from '../fixtures';
import { countAttachments, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

// The /acp channel attaches a two-way ACP pipe to whichever CLI is named after the command.
// These tests need a deterministic agent on the other end, so they run against the mock ACP
// agent named by BEAGLE_ACP_COMMAND — exactly as the /claude specs need BEAGLE_CLAUDE_PATH.
// Launch the dev backend with e.g.:
//   BEAGLE_ACP_COMMAND="node tests/BeagleTerm.Tests/Fixtures/mock-acp.js" dotnet run ...
//
// That variable being unset is a fixture gap and may skip. Nothing after it may: every
// assertion below fails loudly. The previous version of this file fed each failed assertion
// to test.skip(), so a broken /acp reported as "agent not configured" and the channel went
// unverified — the same defect that hid the /claude regression for months.
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.describe('/acp command', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  /** Opens an ACP session and waits until the agent has completed the ACP handshake. */
  async function openAcp(p: Page, command = '/acp') {
    await textarea(p).fill(command);
    await textarea(p).press('Enter');

    await expect(acpChat(p), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });

    // The panel starts at "Starting..." and only leaves it once acp:created arrives, i.e.
    // after initialize + session/new have both succeeded. Assert on the status directly so a
    // failed handshake reports as a failed handshake.
    await expect(
      acpChatHeader(p),
      'ACP agent never left "Starting..." — the handshake did not complete'
    ).not.toContainText('Starting...', { timeout: 20_000 });

    await expect(
      acpChatInput(p),
      'ACP chat input never became enabled'
    ).toBeEnabled({ timeout: 10_000 });
  }

  test('opens ACP chat panel with the ACP header', async ({ localPage: page }) => {
    await openAcp(page);
    await expect(acpChatHeader(page)).toBeVisible();
    await expect(acpChatHeader(page)).toContainText(/ACP/i);
  });

  test('chat interaction streams a response', async ({ localPage: page }) => {
    await openAcp(page);

    await acpChatInput(page).fill('hello there');
    await acpChatInput(page).press('Enter');

    // The mock echoes the prompt back as "Echo: <text>".
    await expect(
      acpChatMessages(page),
      'the agent produced no response to the first message'
    ).toContainText(/Echo|hello there/i, { timeout: 30_000 });
  });

  test('follow-up message is answered', async ({ localPage: page }) => {
    await openAcp(page);

    await acpChatInput(page).fill('pineapple');
    await acpChatInput(page).press('Enter');
    await expect(acpChatMessages(page)).toContainText(/Echo|pineapple/i, { timeout: 30_000 });

    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
    await acpChatInput(page).fill('second question');
    await acpChatInput(page).press('Enter');
    await expect(
      acpChatMessages(page),
      'the session did not survive to a second turn'
    ).toContainText(/second question/i, { timeout: 30_000 });
  });

  // The markdown renderer (marked + KaTeX) is not in the startup bundle: AiChat loads it on first
  // use and shows plain text until it lands. A reply must still end up formatted — bold as
  // <strong>, inline math through KaTeX — or the lazy load has silently become "never".
  test('a reply renders markdown and math once the lazy renderer loads', async ({ localPage: page }) => {
    await openAcp(page);

    await acpChatInput(page).fill('**boldword** and $x^2$');
    await acpChatInput(page).press('Enter');

    const reply = acpChatMessages(page).locator('.message.assistant .message-content').last();
    await expect(reply.locator('strong'), 'bold in the reply did not render as markdown')
      .toHaveText('boldword', { timeout: 30_000 });
    await expect(reply.locator('.katex').first(), 'inline math in the reply did not render through KaTeX')
      .toBeVisible({ timeout: 10_000 });
  });

  // The point of `/acp <cli>`: the text after the command names the CLI the pipe attaches to.
  // It used to be parsed as an initial *prompt* and dropped at three separate frontend layers,
  // so `/acp opencode` silently ran the default agent and sent it the word "opencode".
  test('names the agent from the text after /acp', async ({ localPage: page }) => {
    // Name the mock explicitly rather than relying on the BEAGLE_ACP_COMMAND fallback: that is
    // what proves `command` survived the trip to the backend.
    await openAcp(page, `/acp ${ACP_MOCK}`);

    // The header carries the CLI name, so a session started against the wrong agent is visible.
    const agentName = ACP_MOCK!.trim().split(/\s+/)[0].split(/[\\/]/).pop()!.replace(/\.\w+$/, '');
    await expect(
      acpChatHeader(page),
      `header should name the agent that was launched (${agentName})`
    ).toContainText(new RegExp(agentName, 'i'));

    await acpChatInput(page).fill('ping');
    await acpChatInput(page).press('Enter');
    await expect(
      acpChatMessages(page),
      'the explicitly named agent did not respond'
    ).toContainText(/Echo|ping/i, { timeout: 30_000 });
  });

  test('an unknown agent reports an error instead of hanging', async ({ localPage: page }) => {
    await textarea(page).fill('/acp beagle-no-such-acp-agent');
    await textarea(page).press('Enter');

    await expect(acpChat(page), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });

    // A CLI that cannot be launched must surface as an error. Sitting on "Starting..." forever
    // is the failure mode this whole exercise exists to prevent.
    await expect(
      acpChatHeader(page),
      'a launch failure left the panel hanging with no error in the status'
    ).toContainText(/error|failed|exited/i, { timeout: 30_000 });

    // ...and the reason reaches the transcript, not just a one-word status.
    await expect(
      acpChatMessages(page),
      'the launch failure gave no explanation'
    ).toContainText(/failed to start|not found|exited/i, { timeout: 10_000 });

    // The header still names the agent that failed, so the user can see which one it was.
    await expect(acpChatHeader(page)).toContainText('beagle-no-such-acp-agent');
  });

  // An agent must start where the user is. `/acp` sent no cwd at all, so the backend fell back
  // to a default PowerShell session that no `cd` had ever touched — the agent always started in
  // the GUI's home directory and loaded that directory's project config, while running the same
  // CLI directly as a PTY (which inherits the session's cwd) worked fine. Cosmetically invisible
  // and only observable from the agent's own answer, which is why it needs an E2E.
  test('the agent starts in the session cwd, not the home directory', async ({ localPage: page }) => {
    // A directory that is definitely not $HOME, created and entered through the session itself.
    const marker = `beagle-acp-cwd-${Date.now()}`;
    await runCommand(page, `New-Item -ItemType Directory -Force -Path (Join-Path ([IO.Path]::GetTempPath()) '${marker}') | Out-Null`);
    await runCommand(page, `Set-Location (Join-Path ([IO.Path]::GetTempPath()) '${marker}')`);

    try {
      await openAcp(page);

      // `/cwd` is the mock's probe: it reports the cwd the client declared in session/new plus the
      // agent process's real working directory. Both must land in the directory just entered.
      await acpChatInput(page).fill('/cwd');
      await acpChatInput(page).press('Enter');

      await expect(
        acpChatMessages(page),
        'the agent did not answer the cwd probe'
      ).toContainText(/CWD:/, { timeout: 30_000 });

      await expect(
        acpChatMessages(page),
        'the agent was started somewhere other than the session cwd (regression: it used $HOME)'
      ).toContainText(new RegExp(marker));
    } finally {
      // The worker-shared session outlives this spec: left in this EMPTY directory, the next
      // spec's `ls` (connections.spec "ls returns rich object directory listing") printed
      // nothing and failed whenever the two shared a playwright process.
      await resetAppState(page);
      await runCommand(page, 'Set-Location $HOME');
    }
  });

  test('close ACP panel returns to terminal', async ({ localPage: page }) => {
    await openAcp(page);
    await acpChatCloseBtn(page).click();
    await expect(acpChat(page)).not.toBeVisible({ timeout: 5000 });
    await expect(textarea(page)).toBeVisible();
    await expect(textarea(page)).toBeEnabled();
  });

  // A permission asked on the SECOND turn. Every acp.* request for a session runs on one serial
  // chain in the daemon, and acp.input used to hold that chain until the turn ended — a turn
  // that was blocked waiting for this very answer. The first turn (acp.create's initial prompt)
  // ran outside the chain, which is why a single-turn test never saw it: the Allow click was
  // queued behind the turn it was meant to unblock, forever.
  test('a permission asked on a second turn can be answered', async ({ localPage: page }) => {
    await openAcp(page);

    await acpChatInput(page).fill('first turn');
    await acpChatInput(page).press('Enter');
    await expect(acpChatMessages(page)).toContainText(/Echo: first turn/, { timeout: 30_000 });
    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });

    // `/permission` is the mock's probe: it asks for permission and BLOCKS the turn on the answer.
    await acpChatInput(page).fill('/permission');
    await acpChatInput(page).press('Enter');

    const allow = page.locator('.acp-layer .acp-option-btn', { hasText: /^\s*Allow/ });
    await expect(allow, 'the permission prompt never reached the chat').toBeVisible({ timeout: 30_000 });
    await allow.click();

    await expect(
      acpChatMessages(page),
      'the answer never reached the agent — it stayed blocked behind its own turn'
    ).toContainText(/PERMISSION: ok/, { timeout: 30_000 });
    await expect(acpChatInput(page), 'the turn did not end after the answer').toBeEnabled({ timeout: 15_000 });
  });

  // A turn blocked on the user (a permission prompt) is the one an agent will never end on its
  // own. Stop must end it — the chat must not sit on "working" with Stop as a no-op — and the
  // session must take the next prompt afterwards.
  test('Stop ends a turn blocked on a permission prompt and the chat takes the next prompt', async ({ localPage: page }) => {
    await openAcp(page);

    await acpChatInput(page).fill('/permission');
    await acpChatInput(page).press('Enter');
    const allow = page.locator('.acp-layer .acp-option-btn', { hasText: /^\s*Allow/ });
    await expect(allow, 'the permission prompt never reached the chat').toBeVisible({ timeout: 30_000 });

    const stop = acpChat(page).getByTestId('chat-stop');
    await expect(stop).toBeVisible();
    await stop.click();

    // Settled within the stop's own bound (5s of silence) either way; the agent confirms by
    // ending the turn, so no "did not confirm" note is expected from the mock.
    await expect(stop, 'Stop did not end the turn').toHaveCount(0, { timeout: 15_000 });
    await expect(acpChatInput(page)).toBeEnabled({ timeout: 10_000 });
    await expect(acpChatMessages(page)).not.toContainText('did not confirm');

    await acpChatInput(page).fill('after-stop');
    await acpChatInput(page).press('Enter');
    await expect(
      acpChatMessages(page),
      'the session did not answer after a stopped turn'
    ).toContainText(/Echo: after-stop/, { timeout: 30_000 });
  });

  // The ✕ closes the VIEW, never the agent (panel-close.ts): mid-turn, with nothing asked, the chat goes to
  // the dock and keeps running — its desktop record stays, and its dock card is how it is shut down.
  test('× during a blocked turn closes the view and keeps the agent running, on the dock', async ({ localPage: page }) => {
    await openAcp(page);
    await acpChatInput(page).fill('/permission');
    await acpChatInput(page).press('Enter');
    await expect(page.locator('.acp-layer .acp-option-btn', { hasText: /^\s*Allow/ })).toBeVisible({ timeout: 30_000 });
    const recorded = countAttachments(await waitForLayoutPersisted(page), 'acp');

    // Taken off again below: this page is shared, and a handler the × never fired would answer the
    // next spec's question.
    let asked = '';
    const refuse = (d: { message: () => string; dismiss: () => Promise<void> }) => { asked = d.message(); void d.dismiss(); };
    page.on('dialog', refuse);
    await acpChat(page).getByTestId('chat-close').click();
    await expect(acpChat(page)).not.toBeVisible({ timeout: 5_000 });
    await expect(textarea(page)).toBeEnabled();
    await expect(page.getByTestId('dock-card').filter({ has: page.getByTestId('dock-shutdown') }).first()).toBeVisible({ timeout: 5_000 });
    page.off('dialog', refuse);
    expect(asked, 'the × asked a question').toBe('');
    expect(countAttachments(await waitForLayoutPersisted(page), 'acp'), 'closing the view forgot the agent').toBe(recorded);
    await expect(page.getByText('Could not close the agent')).toHaveCount(0);
  });

  // Shutting the agent down must end the AGENT, and an ended chat must stay ended. The component's
  // cleanup read the session id from a store that `close()` had already cleared, so acp:close was
  // never sent: the agent ran on, its layout record survived, and the next reload reopened the
  // chat the user had just dismissed.
  test('a chat shut down from its dock card does not come back after a reload', async ({ localPage: page }) => {
    await openAcp(page);
    const marker = `closed-for-good-${Date.now()}`;
    await acpChatInput(page).fill(marker);
    await acpChatInput(page).press('Enter');
    await expect(acpChatMessages(page)).toContainText(marker, { timeout: 30_000 });
    const recorded = countAttachments(await waitForLayoutPersisted(page), 'acp');

    // The ✕ docks it; the dock card's Shut down is the one act that ends it, after one question.
    await acpChatCloseBtn(page).click();
    await expect(acpChat(page)).not.toBeVisible({ timeout: 5_000 });
    let asked = '';
    page.once('dialog', (d) => { asked = d.message(); void d.accept(); });
    await page.getByTestId('dock-card').getByTestId('dock-shutdown').first().click();
    await expect.poll(() => asked, { timeout: 5_000 }).toMatch(/This ends the agent\.$/);
    // The shutdown reached the agent: only a confirmed acp:close forgets the record (agent-close.ts).
    await waitForLayoutPersisted(page, (desktops) => countAttachments(desktops, 'acp') < recorded);

    // Restore path (no ?auto-session), the same one acp-reconnect.spec.ts proves DOES bring a
    // still-open chat back.
    await page.goto('/');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    // Restore's chat verification is done before the flag settles (was a 5s sleep).
    await waitForRestoreSettled(page);
    await expect(
      acpChat(page),
      'the chat the user closed was reopened by restore — acp:close was never sent'
    ).not.toBeVisible();
  });
});
