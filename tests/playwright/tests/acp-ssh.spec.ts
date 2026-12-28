// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  textarea,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
  acpChatCloseBtn,
  checkSshFixture,
  closeAllSessions,
  runCommand,
  executionOutput,
} from '../fixtures';
import { shutDownChat } from '../fixtures/dock';
import { installBackendSocketSeam } from '../fixtures/layout-signals';

const AGENT = 'opencode';

test.describe.configure({ mode: 'serial' });

// Over SSH the agent runs on the REMOTE host, through the session server deployed there
// (AcpMessageHandler -> bridge -> AcpRpcHandler). The fixture image carries a mock agent, so a
// full conversation is verified, and a missing one (opencode) must be reported, not hung on.
test.describe('/acp over SSH', () => {
  // `workspace://user@host`, not `ssh://host`. Both schemes PARSE — this is not valid vs
  // invalid. They select different transports: `ssh://` yields SshTransportConfig, which has
  // no bridge manager, so SmHandler's `_ => new LocalTransportConfig()` fallback silently
  // hands back a LOCAL session. A test written against `ssh://` then passes while exercising
  // localhost. Only `workspace://` (and `wsl://`) carry a remote session server, which is what
  // /acp needs. Hence the explicit remote-session assertion in beforeEach below.
  // ed25519 host (:2226) rather than the plain fixture (:2232): both carry the mock agent,
  // and this is the one that connects reliably here. The auth method is irrelevant to what
  // this file tests — it covers the ACP channel over SSH, not the SSH handshake itself,
  // which ssh-pty.spec.ts already covers across the whole auth matrix.
  const SSH_URI = 'workspace://testuser@beagle-test-ssh-ed25519';

  let ctx: BrowserContext;
  let page: Page;
  let sshAvailable = false;

  test.beforeAll(async ({ browser }) => {
    sshAvailable = await checkSshFixture();
    if (!sshAvailable) return;

    // A fresh page restores every desktop earlier specs left in the E2E database and reconnects
    // them beside this one; start from none. A connect that then fails is a failure, not a
    // missing fixture — the fixture is up — so it is not caught into a skip.
    await closeAllSessions();
    ctx = await browser.newContext();
    page = await ctx.newPage();
    await installBackendSocketSeam(page);
    await waitForSession(page, `/?auto-session=${encodeURIComponent(SSH_URI)}`);
  });

  test.afterAll(async () => {
    await ctx?.close();
    // The SSH desktop this describe made lives on the host's daemon, with its chats, and closing
    // the page does not end it. The next page that restores, the worker's shared one in acp.spec,
    // got it back as its only tab and ran its "local" /acp on the SSH host (opencode not found).
    if (sshAvailable) await closeAllSessions();
  });

  test.beforeEach(async () => {
    test.skip(!sshAvailable, 'SSH Docker fixture unavailable');

    // Deliberately NOT resetAppState(): it closes extra desktops and returns to Desktop 1,
    // which discards the workspace session this describe connected in beforeAll and silently
    // drops the page back to local. The SSH specs in ssh-pty.spec.ts avoid it for the same
    // reason. Each test here ends its own chat instead.

    // Guard against a silent fallback to a local session, which would run every assertion
    // below against this Windows machine under an "over SSH" heading. Proven behaviourally
    // by where the command executes — the status bar is not usable for this, it carries a
    // "local" button regardless of what the session is connected to.
    await runCommand(page, 'if ($IsLinux) { "REMOTE_IS_LINUX" } else { "NOT_REMOTE" }');
    await expect(
      executionOutput(page).last(),
      'commands are not executing on the SSH host — the suite would be testing localhost'
    ).toContainText('REMOTE_IS_LINUX', { timeout: 15_000 });
  });

  // The agent is baked into the fixture image (fixtures/ssh/mock-acp.py) precisely so this
  // can assert a working session. Without an agent on the remote host, an SSH test can only
  // show that a failure is reported — never that the channel carries a conversation.
  const REMOTE_AGENT = '/usr/bin/python3 /usr/local/bin/mock-acp.py';

  // This sat behind test.fixme() from 2026-08-15 as "a timeout budget against a cold remote
  // daemon". It was neither: it failed warm, every time. AcpConnection wrote the agent's stdin
  // as Encoding.UTF8, which on Linux puts a byte-order mark ahead of the first message, so the
  // agent's first line was `\uFEFF{"jsonrpc":…"initialize"…}`; a strict JSON parser drops it
  // and the agent waits for a request that, as far as it can tell, never came ("started but
  // sent nothing for 120 seconds"). By hand in a terminal there is no BOM, which is why the
  // agent "completed the handshake instantly" there. Windows writes no BOM, so local /acp never
  // showed it — and every ACP agent on a WSL or SSH host did.
  test('runs a full ACP session on the remote host', async () => {
    test.setTimeout(120_000);

    await textarea(page).fill(`/acp ${REMOTE_AGENT}`);
    await textarea(page).press('Enter');

    await expect(acpChat(page), 'ACP panel did not open').toBeVisible({ timeout: 10_000 });

    await expect(
      acpChatMessages(page),
      'the remote agent could not be launched over SSH'
    ).not.toContainText(/failed to start|not found/i, { timeout: 15_000 });

    await expect(
      acpChatHeader(page),
      'the remote ACP handshake never completed — the SSH channel did not answer'
    ).not.toContainText('Starting...', { timeout: 60_000 });

    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });

    // A round trip proves the pipe carries both directions across the bridge, not just that
    // the process started.
    await acpChatInput(page).fill('ping over ssh');
    await acpChatInput(page).press('Enter');
    await expect(
      acpChatMessages(page),
      'the remote agent did not answer — the return path over SSH is broken'
    ).toContainText('Echo: ping over ssh', { timeout: 30_000 });

    await shutDownChat(page, acpChat(page), acpChatCloseBtn(page), [SSH_URI]);
  });

  test('a missing remote agent reports an error instead of hanging', async () => {
    test.setTimeout(120_000);

    await textarea(page).fill(`/acp ${AGENT}`);
    await textarea(page).press('Enter');

    await expect(acpChat(page), 'ACP panel did not open').toBeVisible({ timeout: 10_000 });
    await expect(acpChatHeader(page)).toContainText(AGENT);

    // opencode is not installed in the fixture image. The failure has to come back across the
    // bridge; sitting on "Starting..." would mean the remote path never answered at all.
    await expect(
      acpChatHeader(page),
      'the remote ACP failure never surfaced — the SSH channel did not answer'
    ).not.toContainText('Starting...', { timeout: 60_000 });
  });
});
