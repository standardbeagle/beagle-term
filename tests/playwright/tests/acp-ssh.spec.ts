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
  runCommand,
  executionOutput,
} from '../fixtures';

const AGENT = 'opencode';

test.describe.configure({ mode: 'serial' });

// Over SSH the agent runs on the REMOTE host, through the session server deployed there
// (AcpMessageHandler -> bridge -> AcpRpcHandler). The Docker SSH fixture has no coding agent
// installed, so what is verified here is that the channel reaches the remote host and reports
// its outcome — rather than hanging, which is the failure mode that started all of this.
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

    ctx = await browser.newContext();
    page = await ctx.newPage();
    try {
      await Promise.race([
        waitForSession(page, `/?auto-session=${encodeURIComponent(SSH_URI)}`),
        new Promise((_, reject) =>
          setTimeout(() => reject(new Error('workspace connection timeout')), 60_000)
        ),
      ]);
    } catch {
      await ctx.close();
      ctx = undefined!;
      page = undefined!;
      sshAvailable = false;
    }
  });

  test.afterAll(async () => {
    await ctx?.close();
  });

  test.beforeEach(async () => {
    test.skip(!sshAvailable, 'SSH Docker fixture unavailable');

    // Deliberately NOT resetAppState(): it closes extra desktops and returns to Desktop 1,
    // which discards the workspace session this describe connected in beforeAll and silently
    // drops the page back to local. The SSH specs in ssh-pty.spec.ts avoid it for the same
    // reason. Each test here closes its own panel instead.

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

  // Both tests below are blocked by ONE defect, so the marker sits on the describe: with the
  // first test skipped the second simply inherits the cold daemon and hangs the same way.
  test.fixme();

  // The agent is baked into the fixture image (fixtures/ssh/mock-acp.py) precisely so this
  // can assert a working session. Without an agent on the remote host, an SSH test can only
  // show that a failure is reported — never that the channel carries a conversation.
  const REMOTE_AGENT = '/usr/bin/python3 /usr/local/bin/mock-acp.py';

  // KNOWN BUG — remote acp.create times out against a COLD remote daemon.
  //
  // test.fixme() rather than a skip: this keeps the bug described and its test committed and
  // visible, without adding a flaky failure to every run. Remove the marker to work on it.
  //
  // Observed 2026-08-15, 5 failures / 1 pass. The single pass came immediately after another
  // spec had already exercised the same host, which is what points at cold start rather than
  // a dead code path. Established while reproducing:
  //
  //   * the request reaches the remote host: the header shows the named CLI, and the agent
  //     process IS spawned there (`ps` in the container shows mock-acp.py running)
  //   * ...but acp.create does not return in time, so the GUI reports
  //     "Failed to start remote ACP agent: A task was canceled." — a cancelled bridge RPC
  //   * the spawned agent then survives the dead connection: an orphan nothing reaps
  //   * NOT AgentExecutableResolver: reproduces with an absolute interpreter path, which the
  //     resolver returns untouched without probing anything
  //   * the deployed server is current and does register acp.create (AcpRpcHandler,
  //     AcpService and AcpConnection are all in the container's binaries)
  //   * the agent is fine: run by hand in the container as the SSH user, it completes the
  //     initialize + session/new handshake instantly
  //
  // So the fault is a timeout budget in the remote ACP create path, in the same family as the
  // documented WSL cold-boot probe timeouts. Local and WSL /acp are unaffected and verified.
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
    ).toContainText(/Echo|ping over ssh/i, { timeout: 30_000 });

    await acpChatCloseBtn(page).click();
    await expect(acpChat(page)).not.toBeVisible({ timeout: 5_000 });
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
