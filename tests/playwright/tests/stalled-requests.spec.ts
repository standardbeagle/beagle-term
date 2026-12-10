import type { Page } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand, tabs, gotoAppWithConnection, checkSshFixture, closeAllSessions, showDock, statusMenu } from '../fixtures';
import { installGitSocketCapture } from '../fixtures/git-capability';
import { e2eTmpdir } from '../fixtures/temp';

const SSH_URI = 'workspace://testuser@beagle-test-ssh';

// A panel waiting on a reply that never comes must end in a stated error with a way to try again
// — never "Loading..." for as long as it stays open. The backend not answering is produced the
// most direct way: the page's outbound request is dropped before it reaches the socket (the same
// seam cancel.spec uses), so nothing on the backend can answer it.

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/** Drops the page's outbound frames of the given message types until called again with []. */
async function dropOutbound(page: Page, types: string[]): Promise<void> {
  await page.evaluate((dropped) => {
    const w = window as unknown as { __beagleBackendSocket?: WebSocket; __beagleOrigSend?: WebSocket['send'] };
    const socket = w.__beagleBackendSocket;
    if (!socket) throw new Error('backend socket seam missing');
    w.__beagleOrigSend ??= socket.send.bind(socket);
    const orig = w.__beagleOrigSend;
    if (dropped.length === 0) {
      socket.send = orig;
      delete w.__beagleOrigSend;
      return;
    }
    const kept = ((window as unknown as { __droppedFrames?: unknown[] }).__droppedFrames ??= []);
    socket.send = (data: string | ArrayBufferLike | Blob | ArrayBufferView) => {
      if (typeof data === 'string' && dropped.some((t) => data.includes(`"type":"${t}"`))) {
        kept.push(JSON.parse(data));
        return;
      }
      orig(data);
    };
  }, types);
}

/**
 * The scale these tests put on the page's silence deadlines (rpc.ts `scaledSilenceMs`, honoured in
 * dev builds only): a 20s budget becomes 2.5s (the floor, above the heartbeat's widest gap), a 30s
 * one 3s. What each test proves is that an unanswered request ENDS, in a stated error with a way
 * to try again — not how long the production budget is; that is pinned by rpc.test.ts and by the
 * git commit test below, which keeps the real 10s default end to end.
 */
const SILENCE_SCALE = 0.1;

/**
 * Shortens every silence deadline the page arms until `clearSilenceScale`. Set it before the
 * action that arms the deadline and clear it in `finally`: the worker page is shared with every
 * other spec, and a deadline armed while it is set keeps its shortened budget.
 */
async function scaleSilence(page: Page): Promise<void> {
  await page.evaluate((scale) => {
    (window as unknown as { __beagleTestSilenceScale?: number }).__beagleTestSilenceScale = scale;
  }, SILENCE_SCALE);
}

async function clearSilenceScale(page: Page): Promise<void> {
  await page.evaluate(() => {
    delete (window as unknown as { __beagleTestSilenceScale?: number }).__beagleTestSilenceScale;
  });
}

/** Delivers a frame to the page as if the backend had sent it. */
async function deliverInbound(page: Page, frame: { type: string; payload: unknown }): Promise<void> {
  await page.evaluate((f) => {
    const socket = (window as unknown as { __beagleBackendSocket: WebSocket }).__beagleBackendSocket;
    socket.dispatchEvent(new MessageEvent('message', { data: JSON.stringify(f) }));
  }, frame);
}

/** The correlation id of the most recent dropped frame of `type`. */
async function droppedCorrelation(page: Page, type: string): Promise<string> {
  const handle = await page.waitForFunction((t) => {
    const frames = (window as unknown as { __droppedFrames?: Array<{ type: string; payload: { correlationId?: string } }> }).__droppedFrames ?? [];
    const hit = [...frames].reverse().find((f) => f.type === t);
    return hit?.payload.correlationId ?? false;
  }, type, { timeout: 10_000 });
  return (await handle.jsonValue()) as string;
}

test('the plugins panel ends an unanswered load in an error, and Retry recovers it', async ({ localPage: page }) => {
  test.setTimeout(90_000);
  await dropOutbound(page, ['plugins:list', 'plugins:refresh']);
  await scaleSilence(page);
  try {
    // The status bar's ⋯ menu opens the plugins panel (the bare PLG button went with the slim bar).
    await statusMenu(page, 'plugins');
    const panel = page.locator('.plugins-panel');
    await expect(panel).toBeVisible({ timeout: 5_000 });
    await expect(panel).toContainText('Loading plugins');

    // The panel's own silence budget (20s, scaled): no reply can come, so it must end on its own.
    const failed = panel.getByTestId('plugins-load-error');
    await expect(failed, 'the panel stayed on "Loading plugins..." with no answer coming')
      .toBeVisible({ timeout: 30_000 });
    await expect(panel).not.toContainText('Loading plugins');
  } finally {
    await clearSilenceScale(page);
    await dropOutbound(page, []);
  }

  // Requests flow again: Retry brings the list.
  const panel = page.locator('.plugins-panel');
  await panel.getByTestId('plugins-load-error').getByRole('button', { name: 'Retry' }).click();
  await expect(panel.getByTestId('plugins-load-error')).toHaveCount(0, { timeout: 15_000 });
  await expect(panel).not.toContainText('Loading plugins', { timeout: 15_000 });
  await page.keyboard.press('Escape');
});

test('the connection doctor ends a silent run in an error, and Run Again runs it', async ({ localPage: page }) => {
  test.setTimeout(180_000);
  const doctor = page.locator('.doctor-panel');
  await dropOutbound(page, ['workspace:doctor']);
  await scaleSilence(page);
  try {
    // RFC 5737 TEST-NET-2: no network routes it, so the real run below ends on the backend's own
    // diagnosis; the dropped one can only end on the panel's deadline (30s of silence, scaled).
    await textarea(page).fill('/doctor beagle@198.51.100.42');
    await textarea(page).press('Enter');
    await expect(doctor).toContainText('Running diagnostics', { timeout: 10_000 });
    await expect(doctor, 'the doctor stayed on "Running diagnostics..." with no answer coming')
      .toContainText('stopped reporting', { timeout: 45_000 });
    await expect(doctor.getByRole('button', { name: 'Run Again' })).toBeVisible();
  } finally {
    await clearSilenceScale(page);
    await dropOutbound(page, []);
  }

  await doctor.getByRole('button', { name: 'Run Again' }).click();
  await expect(doctor).not.toContainText('stopped reporting', { timeout: 5_000 });
  // The real run reaches its own end (done, or the backend's error) — not a hang.
  await expect(doctor.getByRole('button', { name: 'Run Again' })).toBeVisible({ timeout: 120_000 });
  await doctor.locator('.close-btn').click();
});

test('background output ends an unanswered load in an error, and Refresh recovers it', async ({ localPage: page }) => {
  test.setTimeout(90_000);
  const command = `e2e-background-${Date.now()}`;
  // A background record, made the way backgrounding a running command makes one — in this page's
  // own session. This page is the worker's, and outlives earlier specs: their closeAllSessions
  // (a test-only message) clears the GUI's session registry while the daemon keeps this page's
  // manager, so its id is registered nowhere and the request is refused. A command first (which
  // rebinds the page if its manager is gone), then the registration restore always sends
  // (createSession). A reload instead raced the restore: a command typed as the prompt appeared
  // was refused as "not run" before the session was bound.
  await runCommand(page, 'Write-Output ready');
  const refused = await page.evaluate(async (cmd) => {
    const ds = await import('/src/lib/stores/desktop.svelte.ts' as string);
    const fg = (ds as { desktopStore: { activeForegroundProcess?: { id: string; sessionManagerId?: string } } })
      .desktopStore.activeForegroundProcess;
    const sessionId = fg?.sessionManagerId;
    const socket = (window as unknown as { __beagleBackendSocket: WebSocket }).__beagleBackendSocket;
    // The backend dispatches messages concurrently: let the registration land before the request.
    await new Promise<void>((done) => {
      const onCreated = (e: MessageEvent) => {
        const msg = JSON.parse(String(e.data)) as { type: string; payload?: { processId?: string } };
        if (msg.type === 'session:created' && msg.payload?.processId === fg?.id) { socket.removeEventListener('message', onCreated); done(); }
      };
      socket.addEventListener('message', onCreated);
      socket.send(JSON.stringify({ type: 'createSession', payload: { name: 'PowerShell', processId: fg?.id, sessionManagerId: sessionId } }));
      setTimeout(() => { socket.removeEventListener('message', onCreated); done(); }, 5_000);
    });
    return new Promise<string | null>((resolve) => {
      const onMessage = (e: MessageEvent) => {
        const msg = JSON.parse(String(e.data)) as { type: string; payload?: { error?: string } };
        if (msg.type === 'background:created') { socket.removeEventListener('message', onMessage); resolve(null); }
        if (msg.type === 'backgroundExecution:error') { socket.removeEventListener('message', onMessage); resolve(msg.payload?.error ?? 'refused'); }
      };
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({ type: 'backgroundExecution', payload: { executionId: `bg-${Date.now()}`, command: cmd, sessionId } }));
      setTimeout(() => resolve('no answer to backgroundExecution'), 10_000);
    });
  }, command);
  expect(refused, 'the backend did not create the background record').toBeNull();
  const card = page.locator('.process-card', { hasText: command });
  // Opened the way a user does: the status bar's ⋯ > Show the dock (it may already be open).
  await showDock(page);
  await expect(card, 'the background process never appeared in the sidebar').toBeVisible({ timeout: 15_000 });

  await dropOutbound(page, ['getBackgroundOutput']);
  await scaleSilence(page);
  try {
    await card.locator('.card-header').click();
    await expect(card).toContainText('Loading output', { timeout: 5_000 });
    await expect(card.getByTestId('background-output-error'), 'the card stayed on "Loading output..."')
      .toBeVisible({ timeout: 30_000 });
  } finally {
    await clearSilenceScale(page);
    await dropOutbound(page, []);
  }

  await card.locator('.toolbar-btn').first().click(); // ↻ refresh
  await expect(card.getByTestId('background-output-error')).toHaveCount(0, { timeout: 15_000 });
  await expect(card).not.toContainText('Loading output', { timeout: 15_000 });
});

test('a file tree whose listing gets no answer says so, and Retry lists it', async ({ localPage: page }) => {
  test.setTimeout(90_000);
  // A fresh page: the tree caches what it has listed, and this must be its first listing.
  await page.reload();
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  const tree = page.locator('.filetree');
  // The status bar's ⋯ menu shows and hides the file tree.
  const toggle = { click: () => statusMenu(page, 'filetree') };
  await dropOutbound(page, ['filetree:list']);
  await scaleSilence(page);
  try {
    await toggle.click();
    // The list's own silence budget (15s, scaled) ends it. The tree used to go from "Loading…" to a blank
    // panel — no error, no "empty", nothing to press — and never ask again.
    await expect(tree.getByTestId('filetree-root-retry'), 'an unanswered listing left the tree blank with no way to retry')
      .toBeVisible({ timeout: 30_000 });
  } finally {
    await clearSilenceScale(page);
    await dropOutbound(page, []);
  }
  await tree.getByTestId('filetree-root-retry').click();
  await expect(tree.locator('.node').first(), 'Retry did not list the directory').toBeVisible({ timeout: 15_000 });
  await expect(tree.getByTestId('filetree-root-retry')).toHaveCount(0);
  await toggle.click();
});

test('a git commit that gets no answer gives the commit form back', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const dir = `beagle-git-e2e-${Date.now()}`;
  await runCommand(page,
    `$d = Join-Path ([IO.Path]::GetTempPath()) '${dir}'; New-Item -ItemType Directory -Force $d | Out-Null; ` +
    `Set-Location $d; git init -q; git config user.email e2e@example.invalid; git config user.name e2e; ` +
    `'x' | Set-Content a.txt; git add a.txt`);
  // The app's own git function (GitFunctions.ps1) emits the rich status object the panel binds
  // to; the native `git status` prints text.
  await runCommand(page, 'Get-GitStatus');
  const input = page.locator('.commit-input').first();
  const button = page.locator('.commit-btn').first();
  await expect(input, 'the git status panel with its commit form never appeared').toBeVisible({ timeout: 30_000 });

  await dropOutbound(page, ['git:commit']);
  try {
    await input.fill('e2e commit');
    await input.press('Enter');
    // The call's own deadline ends it; the button must come back, not stay on "...". Deliberately
    // NOT scaled: this is the one test that runs rpc.ts's real DEFAULT_RPC_TIMEOUT_MS (10s) end to end.
    await expect(button, 'the Commit button stayed on "..." after an unanswered commit')
      .toHaveText('Commit', { timeout: 25_000 });
    await expect(input).toBeEnabled();
  } finally {
    await dropOutbound(page, []);
  }
  // The panel is part of the restored layout; leave none behind for the specs that follow.
  await page.getByRole('button', { name: 'Close panel' }).first().click();
});


/**
 * Makes sure this worker page's session is registered with the GUI backend, as restore registers
 * it (createSession). The page outlives earlier specs, whose closeAllSessions (a test-only message)
 * clears the GUI's registry while the daemon keeps the page's manager — so anything resolved by
 * that id (background records, `/ai`'s bridge to the daemon, `copilot:list`) is refused or falls
 * back to the GUI. A command first rebinds the page if its manager is gone.
 */
async function registerPageSession(page: Page): Promise<void> {
  await runCommand(page, 'Write-Output ready');
  await page.evaluate(async () => {
    const ds = await import('/src/lib/stores/desktop.svelte.ts' as string);
    const fg = (ds as { desktopStore: { activeForegroundProcess?: { id: string; sessionManagerId?: string } } })
      .desktopStore.activeForegroundProcess;
    const socket = (window as unknown as { __beagleBackendSocket: WebSocket }).__beagleBackendSocket;
    // The backend dispatches messages concurrently: wait for the registration to land.
    await new Promise<void>((done) => {
      const onCreated = (e: MessageEvent) => {
        const msg = JSON.parse(String(e.data)) as { type: string; payload?: { processId?: string } };
        if (msg.type === 'session:created' && msg.payload?.processId === fg?.id) { socket.removeEventListener('message', onCreated); done(); }
      };
      socket.addEventListener('message', onCreated);
      socket.send(JSON.stringify({ type: 'createSession', payload: { name: 'PowerShell', processId: fg?.id, sessionManagerId: fg?.sessionManagerId } }));
      setTimeout(() => { socket.removeEventListener('message', onCreated); done(); }, 5_000);
    });
  });
}

/** Copilot sessions the daemon holds live (not exited), by id — through the app's own socket. */async function liveCopilotSessions(page: Page): Promise<string[]> {
  return page.evaluate(async () => {
    const ds = await import('/src/lib/stores/desktop.svelte.ts' as string);
    const smId = (ds as { desktopStore: { activeForegroundProcess?: { sessionManagerId?: string } } })
      .desktopStore.activeForegroundProcess?.sessionManagerId;
    const socket = (window as unknown as { __beagleBackendSocket: WebSocket }).__beagleBackendSocket;
    const correlationId = crypto.randomUUID();
    return new Promise<string[]>((resolve, reject) => {
      const onMessage = (e: MessageEvent) => {
        const msg = JSON.parse(String(e.data)) as { type: string; payload?: { correlationId?: string; error?: string; sessions?: Array<{ sessionId: string; exited?: boolean }> } };
        if (msg.payload?.correlationId !== correlationId) return;
        if (msg.type === 'copilot:error') { socket.removeEventListener('message', onMessage); reject(new Error(`copilot:list refused: ${msg.payload.error}`)); return; }
        if (msg.type !== 'copilot:sessions') return;
        socket.removeEventListener('message', onMessage);
        resolve((msg.payload.sessions ?? []).filter((s) => !s.exited).map((s) => s.sessionId).sort());
      };
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({ type: 'copilot:list', payload: { correlationId, sessionManagerId: smId } }));
      setTimeout(() => reject(new Error('copilot:list got no answer')), 10_000);
    });
  });
}

test('a terminal whose start gets no answer ends in an error instead of running for good', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const blocks = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');
  const before = await blocks.count();
  // The spawn never reaches the backend, so nothing will ever answer it or heartbeat for it.
  await dropOutbound(page, ['process:spawn']);
  await scaleSilence(page);
  try {
    await textarea(page).fill('/x cmd');
    await textarea(page).press('Enter');
    await expect(blocks).toHaveCount(before + 1, { timeout: 10_000 });
    const block = blocks.last();
    // Its 30s silence budget (scaled) ends it — it used to sit "running" with an empty terminal for good.
    await expect(block.locator('.error-message'), 'an unanswered terminal start never ended')
      .toBeVisible({ timeout: 60_000 });
    await expect(block.getByTestId('execution-stop')).toHaveCount(0);
  } finally {
    await clearSilenceScale(page);
    await dropOutbound(page, []);
  }
});

test('stopping a terminal ends what was running in it, not just its shell (Windows)', async ({ localPage: page }) => {
  test.skip(process.platform !== 'win32', 'Windows terminal process trees');
  test.setTimeout(120_000);
  const { execSync } = await import('node:child_process');
  // A target no other ping on this machine is using, so the count is this test's alone.
  const target = '127.0.0.42';
  const pings = () => Number(execSync(
    `powershell -NoProfile -Command "(Get-CimInstance Win32_Process -Filter \\"Name='PING.EXE'\\" | Where-Object CommandLine -like '*${target}*' | Measure-Object).Count"`,
    { encoding: 'utf8' }).trim());
  expect(pings(), 'a ping from an earlier run is still alive').toBe(0);
  // An earlier spec's closeAllSessions may have ended this worker page's session manager; a
  // command rebinds it (a `/x` spawn would be refused with "Session manager not found").
  await registerPageSession(page);

  const blocks = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');
  const before = await blocks.count();
  await textarea(page).fill('/x cmd');
  await textarea(page).press('Enter');
  await expect(blocks).toHaveCount(before + 1, { timeout: 10_000 });
  const block = blocks.last();
  await expect(block.locator('.xterm')).toBeVisible({ timeout: 20_000 });
  // Near the top-left, where the rows are: a running block shows only the rows with output while
  // `.xterm` keeps its full height, so its centre can be clipped and the click lands on the
  // transcript instead (focusXterm does the same).
  await block.locator('.xterm').click({ position: { x: 20, y: 6 } });
  // This block's own terminal: the worker page holds earlier tests' terminals too.
  await expect.poll(() => block.locator('.xterm-rows').innerText(), { timeout: 15_000 }).toMatch(/>\s*$/m);
  // Typed into THIS terminal's own input, and echoed before Enter: in the batch, page-level keys
  // went to whatever else held focus and the ping never started.
  const input = block.locator('.xterm-helper-textarea');
  await input.focus();
  await input.pressSequentially(`ping -t ${target}`);
  await expect.poll(() => block.locator('.xterm-rows').innerText(), { timeout: 10_000 }).toContain(`ping -t ${target}`);
  await input.press('Enter');
  await expect.poll(pings, { timeout: 15_000, message: 'the ping never started' }).toBe(1);

  try {
    // Measured before the fix: the shell went and the ping it started kept running, owned by nothing.
    await block.getByTestId('execution-stop').click();
    await expect.poll(pings, { timeout: 15_000, message: 'the ping outlived its terminal' }).toBe(0);
  } finally {
    if (pings() > 0) execSync(`powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \\"Name='PING.EXE'\\" | Where-Object CommandLine -like '*${target}*' | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }"`);
  }
});

// The replace-server question is asked by the backend only when a remote daemon runs another
// build AND nothing auto-approves — and the E2E backend must auto-approve (BEAGLE_AUTO_REPLACE_SERVER),
// or every run would quietly test the previous build's server. So the question is delivered here as
// the backend sends it; the backend's own timeout is unit-tested (CredentialPromptServiceTests).
const REPLACE_QUESTION = (requestId: string, timeoutMs: number) => ({
  type: 'auth:confirm-required',
  payload: {
    requestId, connectionKey: 'testuser@e2e-replace:22', localVersion: 'a'.repeat(16), remoteVersion: 'b'.repeat(16),
    prompt: 'Replace the session server?', question: 'VersionMismatch', timeoutMs,
  },
});

test('a replace-server question nobody answers goes away on its own and answers "keep"', async ({ localPage: page }) => {
  test.setTimeout(60_000);
  const dialog = page.getByRole('dialog', { name: 'Replace session server' });
  const requestId = `e2e-replace-${Date.now()}`;
  // The answer is recorded rather than sent: no backend is waiting on this request id.
  await dropOutbound(page, ['auth:cancel', 'auth:response']);
  try {
    await deliverInbound(page, REPLACE_QUESTION(requestId, 6_000));
    await expect(dialog, 'the question was never shown').toBeVisible({ timeout: 5_000 });
    await expect(dialog.locator('.countdown')).toContainText(/\d+s/);
    // Untouched, it must not stay up: it goes when its budget runs out, and says "no" for the user.
    await expect(dialog, 'an unanswered replace question stayed on screen').toHaveCount(0, { timeout: 12_000 });
    const answers = await page.evaluate((id) =>
      ((window as unknown as { __droppedFrames?: Array<{ type: string; payload: { requestId?: string; credential?: string } }> }).__droppedFrames ?? [])
        .filter((f) => f.payload?.requestId === id)
        .map((f) => `${f.type}:${f.payload.credential ?? ''}`), requestId);
    expect(answers.length, 'the timed-out dialog answered nothing').toBeGreaterThan(0);
    expect(answers.join(' ')).not.toContain(':yes');
  } finally {
    await dropOutbound(page, []);
  }
});

test('the backend expiring a replace-server question takes the dialog down and says why', async ({ localPage: page }) => {
  test.setTimeout(60_000);
  const dialog = page.getByRole('dialog', { name: 'Replace session server' });
  const requestId = `e2e-replace-exp-${Date.now()}`;
  await dropOutbound(page, ['auth:cancel', 'auth:response']);
  try {
    await deliverInbound(page, REPLACE_QUESTION(requestId, 60_000));
    await expect(dialog).toBeVisible({ timeout: 5_000 });
    // The connect gave up (its timeout, or the user cancelled it): a dialog left up would answer
    // into a request nobody is waiting for.
    await deliverInbound(page, { type: 'auth:confirm-expired', payload: { requestId, connectionKey: 'testuser@e2e-replace:22' } });
    await expect(dialog, 'an expired question stayed on screen').toHaveCount(0, { timeout: 5_000 });
    // The Inbox's History says it — only the history: the header line already offers Replace for a
    // host left on an older server, so there is no toast (auth-prompts.svelte.ts).
    await page.getByTestId('rail-lenses').getByRole('tab', { name: /Inbox/ }).click();
    const history = page.getByTestId('inbox-history');
    await expect(history).toBeVisible({ timeout: 5_000 });
    const fold = history.locator('#inbox-sec-history');
    if ((await fold.getAttribute('aria-expanded')) !== 'true') await fold.click();
    await expect(history.getByTestId('inbox-history-entry').filter({ hasText: 'Session server left running' }).first())
      .toBeVisible({ timeout: 5_000 });
    await page.getByTestId('rail-lenses').getByRole('tab', { name: /Sessions/ }).click();
  } finally {
    await dropOutbound(page, []);
  }
});

test('/ai Stop ends an answer whose agent never finishes, and its session is gone', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  await registerPageSession(page);
  const baseline = await liveCopilotSessions(page);
  // "[hang]": the mock agent answers and never finishes its turn.
  await textarea(page).fill('/explain [hang] e2e-ai-stop');
  await textarea(page).press('Enter');
  const block = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
  await expect(block, 'the /ai answer never streamed').toContainText('Echo:', { timeout: 60_000 });
  await expect.poll(() => liveCopilotSessions(page), { timeout: 10_000 }).not.toEqual(baseline);

  await block.getByTestId('execution-stop').click();
  await expect(block).toContainText('[Stopped]', { timeout: 10_000 });
  // Stop closes the agent's session on the daemon, not just the block.
  await expect.poll(() => liveCopilotSessions(page), { timeout: 20_000, message: 'Stop left the agent session running' })
    .toEqual(baseline);
});

test('a page reloaded mid-answer leaves no /ai session behind', async ({ localPage: page }) => {
  test.setTimeout(150_000);
  await registerPageSession(page);
  const baseline = await liveCopilotSessions(page);
  // "[slow]": the turn ends 8s after it starts — after this page has gone.
  await textarea(page).fill('/explain [slow] e2e-ai-reload');
  await textarea(page).press('Enter');
  const block = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
  await expect(block).toContainText('Echo:', { timeout: 60_000 });

  // The reload drops the only reader. The GUI's bridge to the daemon survives it, so the daemon
  // never sees a disconnect; the one-shot used to run on, unseen, until the daemon restarted.
  await page.reload();
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await expect.poll(() => liveCopilotSessions(page), { timeout: 45_000, message: 'the interrupted one-shot was left running' })
    .toEqual(baseline);
});

test('an abandoned /ai answer whose agent never finishes is ended by its lifetime cap', async ({ localPage: page }) => {
  test.setTimeout(150_000);
  await registerPageSession(page);
  const baseline = await liveCopilotSessions(page);
  // "[hang]": the agent never finishes its turn, so no idle ever ends the one-shot — and the
  // reload takes away the page that would have pressed Stop. Only the cap is left (20s in the
  // E2E backend, BEAGLE_COPILOT_ONESHOT_MAX_SECONDS; 15 min otherwise).
  await textarea(page).fill('/explain [hang] e2e-ai-cap');
  await textarea(page).press('Enter');
  const block = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
  await expect(block).toContainText('Echo:', { timeout: 60_000 });
  await expect.poll(() => liveCopilotSessions(page), { timeout: 10_000 }).not.toEqual(baseline);

  await page.reload();
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await expect.poll(() => liveCopilotSessions(page), { timeout: 60_000, message: 'a hung, abandoned one-shot was never ended' })
    .toEqual(baseline);
});


/** Clears the active desktop's execution blocks (Ctrl+L), so earlier steps' rows cannot be matched. */
async function clearBlocks(page: Page): Promise<void> {
  await page.evaluate(() => {
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'l', ctrlKey: true, bubbles: true }));
  });
  await expect(page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block')).toHaveCount(0, { timeout: 5_000 });
}

// One SSH session for everything that needs a live remote. Each of these used to be its own test
// with its own browser context, closeAllSessions and cold connect; the scenarios are independent
// (each leaves the page as it found it), so they share the connection and run as steps. The one
// that closes the page's socket runs LAST.
test('on an SSH host: the attach dialog, a named pipe, real downloads and silent-host downloads all end cleanly', async ({ browser }) => {
  test.setTimeout(420_000);
  test.skip(!(await checkSshFixture()), 'SSH fixture (beagle-test-ssh) unavailable');
  // From an empty layout: the E2E instance keeps its desktops, and an earlier test's panel would
  // sit over the terminal this test types into.
  await closeAllSessions();
  // Everything downloaded lands in these, never in the user's Downloads folder.
  const rowDir = fs.mkdtempSync(path.join(e2eTmpdir(), 'beagle-e2e-dl-'));
  const trayDir = fs.mkdtempSync(path.join(e2eTmpdir(), 'beagle-e2e-dl-'));
  const context = await browser.newContext();
  const page = await context.newPage();
  await installGitSocketCapture(page);
  try {
    await gotoAppWithConnection(page, SSH_URI);

    await test.step('the attach dialog ends an unanswered session list in an error, and Retry recovers it', async () => {
      await tabs(page).first().click({ button: 'right' });
      await page.locator('.context-menu .context-menu-item', { hasText: 'Attach Session' }).click();
      const dialog = page.getByRole('dialog', { name: 'Attach remote session' });
      await expect(dialog).toBeVisible({ timeout: 5_000 });

      await dropOutbound(page, ['connection:listSessions']);
      await scaleSilence(page);
      try {
        await dialog.locator('.item-btn').first().click();
        await expect.soft(dialog, 'fetching state shown').toContainText('Fetching sessions', { timeout: 5_000 });
        await expect.soft(dialog.getByTestId('attach-list-retry'), 'the dialog stayed on "Fetching sessions..."')
          .toBeVisible({ timeout: 45_000 });
      } finally {
        await clearSilenceScale(page);
        await dropOutbound(page, []);
      }

      await dialog.getByTestId('attach-list-retry').click();
      await expect.soft(dialog, 'Retry recovered the list').not.toContainText('Fetching sessions', { timeout: 30_000 });
      await expect.soft(dialog.getByTestId('attach-list-retry'),
        `Retry did not recover the list; dialog says: ${(await dialog.innerText().catch(() => '?')).replace(/\s+/g, ' ').slice(0, 200)}`)
        .toHaveCount(0);
      // Escape is handled by the dialog's own keydown, so it needs focus inside; Cancel is the
      // user's other way out.
      await dialog.getByRole('button', { name: 'Cancel' }).click();
      await expect(dialog).toHaveCount(0, { timeout: 5_000 });
    });

    await test.step('viewing a named pipe is refused, and file viewing still works after', async () => {
      const viewer = page.locator('.desktop-content:not(.hidden) .overlay-layer.viewer-layer');
      const openViewer = async (p: string) => {
        await textarea(page).fill(`/view ${p}`);
        await textarea(page).press('Enter');
        await expect(viewer).toBeVisible({ timeout: 10_000 });
      };
      try {
        await runCommand(page, 'mkfifo /tmp/beagle-e2e-fifo.json');
        await runCommand(page, `Set-Content -NoNewline -Path /tmp/beagle-e2e-ok.json -Value '{"e2e":"after-fifo-ok"}'`);
        // Both must exist, the pipe AS a pipe — or the refusal below proves nothing.
        await runCommand(page, "Get-Item /tmp/beagle-e2e-fifo.json, /tmp/beagle-e2e-ok.json | ForEach-Object { 'e2e-kind ' + $_.Name + ' ' + $_.UnixMode }");
        const listing = await page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last().innerText();
        expect.soft(listing, 'the named pipe was not created on the host').toMatch(/beagle-e2e-fifo\.json p/);
        expect.soft(listing).toContain('beagle-e2e-ok.json');

        // Opening a FIFO blocked the daemon in open() forever while it held the file-serving budget:
        // every later file view on the host then answered "busy". It is refused up front now.
        // Named .json so the viewer reads it in-app (an extensionless file goes to an external app).
        await openViewer('/tmp/beagle-e2e-fifo.json');
        await expect.soft(viewer.getByText('Not a regular file'), 'viewing a named pipe did not end in its refusal')
          .toBeVisible({ timeout: 30_000 });
        await page.keyboard.press('Escape');
        await expect(viewer).toHaveCount(0, { timeout: 5_000 });

        await openViewer('/tmp/beagle-e2e-ok.json');
        await expect.soft(viewer.locator('.tree-viewer'), 'file viewing was wedged after the named pipe')
          .toBeVisible({ timeout: 30_000 });
        await page.keyboard.press('Escape');
        await expect(viewer).toHaveCount(0, { timeout: 5_000 });
      } finally {
        await page.keyboard.press('Escape').catch(() => {});
        await runCommand(page, 'Remove-Item /tmp/beagle-e2e-fifo.json, /tmp/beagle-e2e-ok.json -ErrorAction SilentlyContinue')
          .catch(() => {});
      }
    });

    await test.step('a real download completes; ones cancelled mid-flight (row and tray) leave no file behind', async () => {
      await clearBlocks(page);
      try {
        // A small file, and one large enough (48 MB of the 50 MB cap) that its read over the bridge
        // is still running when Cancel is pressed.
        await runCommand(page,
          "[IO.File]::WriteAllText('/tmp/beagle-e2e-small.txt', 'e2e-download-ok'); " +
          "[IO.File]::WriteAllBytes('/tmp/beagle-e2e-big.bin', [byte[]]::new(48000000))");
        await runCommand(page, 'Get-ChildItem /tmp/beagle-e2e-* -File | Sort-Object Name');
        const rowFor = (name: string) => page.locator('.desktop-content:not(.hidden) [role="treeitem"]', { hasText: name });
        await expect(rowFor('beagle-e2e-small.txt').locator('button[title="Download from remote"]')).toBeVisible({ timeout: 30_000 });

        // The row's request is real; `localPath` (which the backend honours) is added on its way out.
        await page.evaluate((dir) => {
          const w = window as unknown as { __beagleBackendSocket: WebSocket; __beagleOrigSend?: WebSocket['send'] };
          const socket = w.__beagleBackendSocket;
          w.__beagleOrigSend ??= socket.send.bind(socket);
          const orig = w.__beagleOrigSend;
          socket.send = (data: string | ArrayBufferLike | Blob | ArrayBufferView) => {
            if (typeof data === 'string' && data.includes('"type":"transfer:download"')) {
              const msg = JSON.parse(data) as { payload: Record<string, unknown> };
              msg.payload.localPath = dir;
              return orig(JSON.stringify(msg));
            }
            orig(data);
          };
        }, rowDir);

        // 1. Completes for real: the row binds to the backend's own transfer and says so.
        await rowFor('beagle-e2e-small.txt').locator('button[title="Download from remote"]').click();
        await expect.soft(page.locator('.transfer-row-progress', { hasText: 'Downloaded' }),
          'a real download never showed as finished').toBeVisible({ timeout: 30_000 });
        const small = path.join(rowDir, 'beagle-e2e-small.txt');
        expect.soft(fs.existsSync(small) ? fs.readFileSync(small, 'utf8') : '(missing)', 'downloaded content').toBe('e2e-download-ok');

        // 2. Cancelled while the backend is still reading it: the row ends at once.
        await rowFor('beagle-e2e-big.bin').locator('button[title="Download from remote"]').click();
        const cancel = page.getByTestId('transfer-row-cancel');
        await expect(cancel, 'the running download showed no Cancel').toBeVisible({ timeout: 10_000 });
        await cancel.click();
        await expect.soft(page.locator('.transfer-row-progress', { hasText: /cancelled/i }),
          'Cancel did not end the running download').toBeVisible({ timeout: 5_000 });
        await expect.soft(cancel).toHaveCount(0);

        // 3. A transfer started from the terminal has no row to cancel it from — only
        //    "Downloading..." under the command. The transfers tray gives it one.
        const tray = page.getByTestId('transfers-tray');
        // Earlier steps' transfers are in the tray. Re-query each time: dismissing shifts the list,
        // so a snapshot of `.all()` goes stale after the first click.
        const dismiss = tray.getByTestId('transfers-tray-dismiss');
        for (let i = 0; i < 20 && (await dismiss.count()) > 0; i++) await dismiss.first().click({ timeout: 5_000 });
        await textarea(page).fill(`/download /tmp/beagle-e2e-big.bin "${trayDir.replace(/\\/g, '/')}"`);
        await textarea(page).press('Enter');
        const running = tray.locator('[data-testid="transfers-tray-item"][data-status="active"]');
        await expect(running, 'a terminal /download did not appear in the transfers tray').toHaveCount(1, { timeout: 10_000 });
        await running.locator('.transfer-cancel').click();
        await expect.soft(tray.locator('[data-testid="transfers-tray-item"][data-status="active"]')).toHaveCount(0, { timeout: 5_000 });
        await expect.soft(page.locator('.desktop-content:not(.hidden)').getByText('Download cancelled'),
          'the command that started the download never said it was cancelled').toBeVisible({ timeout: 5_000 });

        // ONE deliberate window for both cancels, not a stand-in for a signal: what is asserted is
        // that NO file appears. Long enough for the bridge read to have finished had either cancel
        // not reached the backend.
        await page.waitForTimeout(15_000);
        expect.soft(fs.readdirSync(rowDir).filter((f) => f.startsWith('beagle-e2e-big')),
          'a cancelled row download still wrote its file').toEqual([]);
        expect.soft(fs.readdirSync(trayDir).filter((f) => f.startsWith('beagle-e2e-big')),
          'a download cancelled from the tray still wrote its file').toEqual([]);
      } finally {
        await page.evaluate(() => {
          const w = window as unknown as { __beagleBackendSocket: WebSocket; __beagleOrigSend?: WebSocket['send'] };
          if (w.__beagleOrigSend) { w.__beagleBackendSocket.send = w.__beagleOrigSend; delete w.__beagleOrigSend; }
        }).catch(() => {});
        await runCommand(page, 'Remove-Item /tmp/beagle-e2e-small.txt, /tmp/beagle-e2e-big.bin -ErrorAction SilentlyContinue')
          .catch(() => {});
      }
    });

    // Last: it closes the page's socket.
    await test.step('a download whose host goes silent can be cancelled, and a dropped link ends one', async () => {
      await clearBlocks(page);
      await runCommand(page, 'Get-ChildItem /etc -File | Select-Object -First 2');
      const download = page.locator('.desktop-content:not(.hidden) button[title="Download from remote"]');
      // A live listing's rows name their kind as the frontend spells it (`fileInfo`); the daemon's
      // wire used to send the ordinal, and no remote row was ever offered for download.
      await expect(download.first(), 'the remote listing offered no download').toBeVisible({ timeout: 30_000 });

      // The request never reaches the backend; the test stands in for a host that started the
      // transfer and then stopped answering (nothing else will ever report on it).
      await dropOutbound(page, ['transfer:download']);
      try {
        await download.nth(0).click();
        const first = await droppedCorrelation(page, 'transfer:download');
        await deliverInbound(page, { type: 'transfer:started', payload: {
          transferId: 'e2e-silent-1', fileName: 'one', operation: 'download', totalBytes: 1_000_000, correlationId: first } });
        const cancel = page.getByTestId('transfer-row-cancel');
        // The transfer store records `transfer:started`; nothing initialized it, so no started
        // download ever showed its progress, or anything to cancel it with.
        await expect(cancel, 'the started download showed no Cancel').toBeVisible({ timeout: 10_000 });
        await cancel.click();
        await expect.soft(page.locator('.transfer-row-progress', { hasText: 'Download cancelled' })).toBeVisible({ timeout: 5_000 });

        // A second one, and then the link to the backend drops under it.
        await download.nth(1).click();
        await expect.poll(async () => droppedCorrelation(page, 'transfer:download')).not.toBe(first);
        const second = await droppedCorrelation(page, 'transfer:download');
        await deliverInbound(page, { type: 'transfer:started', payload: {
          transferId: 'e2e-silent-2', fileName: 'two', operation: 'download', totalBytes: 1_000_000, correlationId: second } });
        await expect(page.getByTestId('transfer-row-cancel')).toBeVisible({ timeout: 10_000 });
        await page.evaluate(() => (window as unknown as { __beagleBackendSocket: WebSocket }).__beagleBackendSocket.close());
        await expect.soft(page.locator('.transfer-row-progress', { hasText: 'connection to the backend dropped' }),
          'a transfer in flight when the link dropped stayed "active"').toBeVisible({ timeout: 15_000 });
        await expect.soft(page.getByTestId('transfer-row-cancel')).toHaveCount(0);
      } finally {
        await dropOutbound(page, []).catch(() => { /* the socket was replaced by the reconnect */ });
      }
    });
  } finally {
    await context.close();
    fs.rmSync(rowDir, { recursive: true, force: true });
    fs.rmSync(trayDir, { recursive: true, force: true });
    // Leave no SSH desktop in the E2E instance: a later page would restore and reconnect it.
    await closeAllSessions();
  }
});
