import { test, expect, type Page } from '@playwright/test';
import {
  closeAllSessions,
  textarea,
  tabs,
  newTabButton,
  runCommand,
  fileEditor,
  editorCloseBtn,
  editorSaveBtn,
  cmEditor,
  cmContent,
  claudeChat,
  copilotChat,
  chatHeader,
  assertRichObjectOutput,
  checkSshFixture,
  checkWorkspaceServer,
  clickNewDesktop,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled, type PersistedDesktop } from '../fixtures/layout-signals';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * Reload-survival of the persistence features, end to end.
 *
 * Each of these has unit tests at every seam, but the claim that matters is the round trip a
 * user actually experiences: do the thing, reload the page, find it still there. A reload is
 * the cheap stand-in for "the GUI died" — the WebSocket drops, every store restarts empty, and
 * restore has to rebuild the desktop from what the backend persisted. Only this layer proves
 * the recorded state, the restore partition, and the rendered DOM agree (see
 * `.claude/rules/e2e-test-requirements.md`: C# green + UI broken means this layer was missing).
 *
 * Covered here:
 *   - execution transcript: commands + output rebuilt from the daemon's console history,
 *     and NOT clobbering what the user runs after the reload
 *   - editor overlay: reopens on the recorded file; an UNSAVED draft comes back as the buffer
 *   - closed editor stays closed (forget actually forgets)
 *   - viewer overlay: reopens on the recorded file; closed viewer stays closed
 *   - /claude and /pilot chats: recorded, verified, reattached with their conversations
 *     replayed, and usable after — each against its deterministic mock (mock-claude.js on
 *     pipes, mock-copilot.js behind the real Copilot SDK)
 *   - port forwards: user-started forward re-established after reload (opt-in, SSH fixture —
 *     rides the same not-yet-passing remote listener detection as ports-drawer.spec.ts)
 *
 * NOT covered here: watch-rule toggle persistence. Its surface is backend-only today (no
 * frontend consumes watchRule:list), and the state it protects survives a page reload trivially
 * because the engine lives in the GUI backend process — the restart case is pinned by
 * WatchRulePersistenceTests instead.
 *
 * Follows the desktop-persistence pattern: set up with ?auto-session, wait until the backend
 * holds the layout (waitForLayoutPersisted), reload to "/" so restoration runs, assert the DOM. Fresh BrowserContext per test
 * because a worker-scoped page cannot be reloaded independently.
 */

const active = '.desktop-content:not(.hidden) ';

const executionBlocks = (page: Page) => page.locator(`${active}.execution-block`);
const viewerLayer = (page: Page) => page.locator(`${active}.overlay-layer.viewer-layer`);

/** Waits for the restored session to be ready for input after a reload to "/". */
async function waitForRestoredSession(page: Page): Promise<void> {
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 30_000,
  });
}

async function setupSession(page: Page): Promise<void> {
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 30_000,
  });
}

/**
 * Waits until the backend has applied every layout command the page has sent (and, with `check`,
 * until the persisted layout satisfies it). It used to be an 800ms sleep sized for a debounce that
 * no longer exists.
 */
async function waitForLayoutSave(page: Page, check?: (desktops: PersistedDesktop[]) => boolean): Promise<void> {
  await waitForLayoutPersisted(page, check);
}

/** The recorded editor attachment's draft, if any desktop has one. */
function editorDraft(desktops: PersistedDesktop[]): string | undefined {
  for (const d of desktops) {
    for (const a of d.attachments ?? []) {
      if (a.kind === 'editor') {
        const draft = a.payload?.draft;
        return typeof draft === 'string' ? draft : undefined;
      }
    }
  }
  return undefined;
}

/** Whether any desktop still records an attachment of `kind`. */
function hasAttachment(desktops: PersistedDesktop[], kind: string): boolean {
  return desktops.some((d) => (d.attachments ?? []).some((a) => a.kind === kind));
}

test.describe('persistence across reload', () => {
  test('execution transcript is rebuilt: commands, output, and room for new work', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const marker = `transcript-${Date.now()}`;

    try {
      await setupSession(page);

      await runCommand(page, `Write-Output "${marker}-one"`);
      await runCommand(page, `Write-Output "${marker}-two"`);
      await waitForLayoutSave(page);

      await page.goto('/');
      await waitForRestoredSession(page);

      // Both executions come back: the command line the user typed AND what it printed,
      // in order — not a blank scrollback above a live prompt.
      const blocks = executionBlocks(page);
      await expect(
        blocks.filter({ has: page.locator(`.command:text-is('Write-Output "${marker}-one"')`) }),
        'the first command and its block must be rebuilt from the daemon history'
      ).toHaveCount(1, { timeout: 20_000 });
      await expect(
        blocks.filter({ has: page.locator(`.command:text-is('Write-Output "${marker}-two"')`) })
      ).toHaveCount(1, { timeout: 10_000 });
      await expect(page.locator(`${active}.execution-block`).last())
        .toContainText(`${marker}-two`, { timeout: 10_000 });

      // The restored transcript is history, not a cage: new work appends after it, and the
      // rebuilt blocks stay (restore must never clobber, and new output must never be eaten).
      await runCommand(page, `Write-Output "${marker}-after-reload"`);
      await expect(executionBlocks(page).last()).toContainText(`${marker}-after-reload`);
      await expect(
        blocks.filter({ has: page.locator(`.command:text-is('Write-Output "${marker}-one"')`) })
      ).toHaveCount(1);
    } finally {
      await context.close();
    }
  });

  test('a second reload still shows the transcript exactly once', async ({ browser }) => {
    // The rebuild fills only an EMPTY transcript. A bug that appended instead of filling
    // would show each command twice after the second reload — and pass the single-reload test.
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const marker = `twice-${Date.now()}`;

    try {
      await setupSession(page);
      await runCommand(page, `Write-Output "${marker}"`);
      await waitForLayoutSave(page);

      await page.goto('/');
      await waitForRestoredSession(page);
      await expect(
        executionBlocks(page).filter({
          has: page.locator(`.command:text-is('Write-Output "${marker}"')`),
        })
      ).toHaveCount(1, { timeout: 20_000 });

      await page.goto('/');
      await waitForRestoredSession(page);
      await expect(
        executionBlocks(page).filter({
          has: page.locator(`.command:text-is('Write-Output "${marker}"')`),
        }),
        'the transcript must come back once, not accumulate per reload'
      ).toHaveCount(1, { timeout: 20_000 });
    } finally {
      await context.close();
    }
  });

  test('rich object output is rebuilt, not flattened to text', async ({ browser }) => {
    // The transcript's outputs carry their kind: an sm:object entry must come back as an
    // object table, because "the commands came back but every table turned into prose" would
    // pass a text-only assertion while losing what rich output exists for.
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);

    try {
      await setupSession(page);
      await runCommand(page, 'Get-Item .');
      await assertRichObjectOutput(page);
      await waitForLayoutSave(page);

      await page.goto('/');
      await waitForRestoredSession(page);

      await expect(
        executionBlocks(page).filter({ has: page.locator(`.command:text-is('Get-Item .')`) })
      ).toHaveCount(1, { timeout: 20_000 });
      await assertRichObjectOutput(page);
    } finally {
      await context.close();
    }
  });

  test('a failed command restores with its error, not as silent success', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    // A failing CMDLET, deliberately: a bare unknown word is classified as a native command
    // and goes down process.spawn, which never touches the console history this test is about.
    // No quotes or backslashes in the command — both fight Playwright's :text-is() escaping.
    const command = `Get-Item missing-${Date.now()}.nowhere`;

    try {
      await setupSession(page);
      await runCommand(page, command);
      await expect(page.locator(`${active}.error-message`).last())
        .toContainText('.nowhere', { timeout: 10_000 });
      await waitForLayoutSave(page);

      await page.goto('/');
      await waitForRestoredSession(page);

      const block = executionBlocks(page).filter({
        has: page.locator(`.command:text-is('${command}')`),
      });
      await expect(block).toHaveCount(1, { timeout: 20_000 });
      await expect(block.locator('.error-message')).toContainText('.nowhere', { timeout: 10_000 });
    } finally {
      await context.close();
    }
  });

  test('each desktop restores its OWN transcript — no cross-desktop leakage', async ({ browser }) => {
    // The session-feature multi-desktop requirement (.claude/rules/test-multi-desktop.md):
    // transcript restore resolves per session manager, and on restore each desktop claims its
    // own console history. A claim bug would render one desktop's history on another, which no
    // single-desktop test can see.
    test.setTimeout(120_000);
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const stamp = Date.now();

    try {
      await setupSession(page);
      await runCommand(page, `Write-Output "desktop-one-${stamp}"`);

      // Second local desktop with its own session and transcript.
      await clickNewDesktop(page);
      await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
      await tabs(page).nth(1).click();
      const picker = page.locator('.autocomplete-input');
      if (await picker.isVisible({ timeout: 3_000 }).catch(() => false)) {
        await picker.fill('local');
        await picker.press('Enter');
      }
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
      await runCommand(page, `Write-Output "desktop-two-${stamp}"`);
      await waitForLayoutSave(page);

      await page.goto('/');
      await expect(tabs(page)).toHaveCount(2, { timeout: 30_000 });

      // Active desktop (the second) shows its own history and none of desktop one's.
      await tabs(page).nth(1).click();
      await waitForRestoredSession(page);
      await expect(executionBlocks(page).last()).toContainText(`desktop-two-${stamp}`, { timeout: 20_000 });
      await expect(page.locator(`${active}`)).not.toContainText(`desktop-one-${stamp}`);

      // And desktop one restored its own, untouched by desktop two's claim.
      await tabs(page).nth(0).click();
      await expect(executionBlocks(page).last()).toContainText(`desktop-one-${stamp}`, { timeout: 20_000 });
      await expect(page.locator(`${active}`)).not.toContainText(`desktop-two-${stamp}`);
    } finally {
      await context.close();
    }
  });

  test('a /claude chat and its conversation come back after a page reload', async ({ browser }) => {
    // The pipes-transcript feature end to end: the desktop records the chat (kind 'claude'),
    // restore verifies it against sm:list-processes, process:attach replays the output ring —
    // which for a pipes process IS the JSONL stream — and the ordinary parser rebuilds the
    // conversation. Mirrors acp-reconnect.spec.ts for the journal-less agent surface.
    test.setTimeout(120_000);
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const claudeInput = page.locator(`${active}.claude-layer .input-area textarea`);
    const claudeMessages = page.locator(`${active}.claude-layer .messages`);

    try {
      await setupSession(page);

      await textarea(page).fill('/claude');
      await textarea(page).press('Enter');
      await expect(claudeChat(page), 'Claude panel did not open').toBeVisible({ timeout: 8_000 });
      await expect(
        chatHeader(page),
        'Claude never left "Starting..." — the CLI emitted no init (is BEAGLE_CLAUDE_PATH set?)'
      ).not.toContainText('Starting...', { timeout: 20_000 });
      await expect(claudeInput).toBeEnabled({ timeout: 10_000 });

      // A distinctive marker the mock echoes back, so the post-reload assertion cannot pass on
      // a fresh session that merely looks similar.
      const marker = `claude-reload-probe-${Date.now()}`;
      await claudeInput.fill(marker);
      await claudeInput.press('Enter');
      await expect(
        claudeMessages,
        'the CLI produced no response before the reload'
      ).toContainText(`Echo: ${marker}`, { timeout: 30_000 });
      await waitForLayoutSave(page);

      // No wait for the shell's prompt: a chat left in front comes back in front, over it.
      await page.goto('/');

      // The chat reopens by itself: restore found the recorded process, confirmed with the
      // daemon that it is still running, and reattached.
      await expect(
        claudeChat(page),
        'the Claude panel did not reopen — the CLI was killed by the reload, or the desktop '
          + 'linkage was not recorded'
      ).toBeVisible({ timeout: 30_000 });

      // The SAME conversation: the ring replayed the JSONL from the top and the parser
      // rebuilt it — not an empty panel pointed at a live process.
      await expect(
        claudeMessages,
        'the reattached chat is empty — the pipes transcript was not replayed'
      ).toContainText(`Echo: ${marker}`, { timeout: 30_000 });

      // Restored, not just rendered: a follow-up round-trips through the same stdin the
      // reattach rebound.
      const followUp = `after-reload-${Date.now()}`;
      await expect(claudeInput).toBeEnabled({ timeout: 15_000 });
      await claudeInput.fill(followUp);
      await claudeInput.press('Enter');
      await expect(
        claudeMessages,
        'the reattached CLI did not answer — the chat is visible but not usable'
      ).toContainText(`Echo: ${followUp}`, { timeout: 30_000 });
    } finally {
      await context.close();
    }
  });

  test('a /pilot chat and its conversation come back after a page reload', async ({ browser }) => {
    // The Copilot restore path end to end, against mock-copilot.js (a real TCP JSON-RPC server
    // the Copilot SDK spawns via BEAGLE_COPILOT_PATH — no GitHub auth, no network). This is the
    // first E2E to drive /pilot at all: the desktop records the chat (kind 'copilot'), restore
    // verifies it via copilot:list against the daemon's journal, copilot:attach replays the
    // buffered transcript behind a synthesized copilot.created, and a follow-up round-trips.
    test.setTimeout(120_000);
    test.skip(!process.env.BEAGLE_COPILOT_PATH, 'Copilot mock not wired (set BEAGLE_COPILOT_PATH on the backend)');
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const pilotInput = page.locator(`${active}.copilot-layer .input-area textarea`);
    const pilotMessages = page.locator(`${active}.copilot-layer .messages`);

    try {
      await setupSession(page);

      await textarea(page).fill('/pilot');
      await textarea(page).press('Enter');
      await expect(copilotChat(page), 'Copilot panel did not open').toBeVisible({ timeout: 8_000 });
      await expect(
        pilotInput,
        'Copilot never connected — is the mock CLI reachable (BEAGLE_COPILOT_PATH on the backend)?'
      ).toBeEnabled({ timeout: 30_000 });

      const marker = `pilot-reload-probe-${Date.now()}`;
      await pilotInput.fill(marker);
      await pilotInput.press('Enter');
      await expect(
        pilotMessages,
        'Copilot produced no response before the reload'
      ).toContainText(`Echo: ${marker}`, { timeout: 30_000 });
      await waitForLayoutSave(page);

      // No wait for the shell's prompt: a chat left in front comes back in front, over it.
      await page.goto('/');

      await expect(
        copilotChat(page),
        'the Copilot panel did not reopen — the session was killed by the reload, or the '
          + 'desktop linkage was not recorded'
      ).toBeVisible({ timeout: 30_000 });

      // The SAME conversation: the journal replayed what it buffered while detached.
      await expect(
        pilotMessages,
        'the reattached chat is empty — the journal transcript was not replayed'
      ).toContainText(`Echo: ${marker}`, { timeout: 30_000 });

      const followUp = `after-reload-${Date.now()}`;
      await expect(pilotInput).toBeEnabled({ timeout: 15_000 });
      await pilotInput.fill(followUp);
      await pilotInput.press('Enter');
      await expect(
        pilotMessages,
        'the reattached Copilot session did not answer — visible but not usable'
      ).toContainText(`Echo: ${followUp}`, { timeout: 30_000 });
    } finally {
      await context.close();
    }
  });

  test.describe('editor overlay', () => {
    let tempDir: string;
    let filePath: string;

    test.beforeEach(() => {
      // node:fs, not session commands: the session is LOCAL, so this is the same filesystem
      // without PowerShell quoting or path-scraping flake (the viewer.spec convention).
      tempDir = mkdtempSync(join(e2eTmpdir(), 'beagle-persist-'));
      filePath = join(tempDir, 'draft-target.txt');
      writeFileSync(filePath, 'saved line one\n');
    });

    test.afterEach(() => {
      rmSync(tempDir, { recursive: true, force: true });
    });

    test('reopens with the unsaved draft as the buffer — a reload is not data loss', async ({ browser }) => {
      const context = await browser.newContext();
      const page = await context.newPage();
      await installBackendSocketSeam(page);

      try {
        await setupSession(page);

        await textarea(page).fill(`/edit ${filePath}`);
        await textarea(page).press('Enter');
        await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });
        await expect(cmEditor(page)).toBeVisible({ timeout: 5_000 });

        // Type WITHOUT saving. The modified indicator is the editor's own claim that this
        // buffer is unsaved — the exact state a reload used to discard silently.
        await cmContent(page).click();
        await page.keyboard.press('Control+End');
        await page.keyboard.type('unsaved draft line');
        await expect(page.locator(`${active}.modified-indicator`)).toBeVisible({ timeout: 5_000 });

        // Draft persistence debounces (1s, overlay-manager): wait until the backend holds the draft.
        await waitForLayoutSave(page, (ds) => editorDraft(ds)?.includes('unsaved draft line') === true);

        await page.goto('/');
        await waitForRestoredSession(page);

        // The editor reopens on its file with the DRAFT as the buffer, still marked unsaved —
        // restored from the recorded payload, not from the file on disk.
        await expect(fileEditor(page)).toBeVisible({ timeout: 15_000 });
        await expect(cmContent(page)).toContainText('unsaved draft line', { timeout: 10_000 });
        await expect(cmContent(page)).toContainText('saved line one');
        await expect(page.locator(`${active}.modified-indicator`)).toBeVisible();

        // And the draft is still real work: saving it lands on disk.
        await editorSaveBtn(page).click();
        await expect(page.locator(`${active}.modified-indicator`)).toBeHidden({ timeout: 10_000 });
      } finally {
        await context.close();
      }
    });

    test('reopens clean after a save — the stale draft does not resurrect', async ({ browser }) => {
      const context = await browser.newContext();
      const page = await context.newPage();
      await installBackendSocketSeam(page);

      try {
        await setupSession(page);

        await textarea(page).fill(`/edit ${filePath}`);
        await textarea(page).press('Enter');
        await expect(cmEditor(page)).toBeVisible({ timeout: 10_000 });

        await cmContent(page).click();
        await page.keyboard.press('Control+End');
        await page.keyboard.type('now saved');
        // Let the draft persist first, THEN save: the save's re-record must drop the draft,
        // or the reload would mark freshly-saved work as unsaved.
        await waitForLayoutSave(page, (ds) => editorDraft(ds)?.includes('now saved') === true);
        await editorSaveBtn(page).click();
        await expect(page.locator(`${active}.modified-indicator`)).toBeHidden({ timeout: 10_000 });
        await waitForLayoutSave(page);

        await page.goto('/');
        await waitForRestoredSession(page);

        await expect(fileEditor(page)).toBeVisible({ timeout: 15_000 });
        await expect(cmContent(page)).toContainText('now saved', { timeout: 10_000 });
        await expect(page.locator(`${active}.modified-indicator`)).toBeHidden();
      } finally {
        await context.close();
      }
    });

    test('the editor restores to ITS desktop, not whichever is active', async ({ browser }) => {
      // The attachment row carries the desktop id; a restore that reopened the editor on the
      // active desktop instead would look right in every single-desktop test and be wrong the
      // moment a second desktop exists (.claude/rules/test-multi-desktop.md).
      test.setTimeout(120_000);
      const context = await browser.newContext();
      const page = await context.newPage();
      await installBackendSocketSeam(page);

      try {
        await setupSession(page);

        // Open the editor on desktop TWO only.
        await clickNewDesktop(page);
        await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
        await tabs(page).nth(1).click();
        const picker = page.locator('.autocomplete-input');
        if (await picker.isVisible({ timeout: 3_000 }).catch(() => false)) {
          await picker.fill('local');
          await picker.press('Enter');
        }
        await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
        await textarea(page).fill(`/edit ${filePath}`);
        await textarea(page).press('Enter');
        await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });
        await waitForLayoutSave(page);

        await page.goto('/');
        await expect(tabs(page)).toHaveCount(2, { timeout: 30_000 });

        // fileEditor() is scoped to the ACTIVE desktop, so this pair of assertions is the
        // isolation claim itself: visible on desktop two, absent from desktop one.
        await tabs(page).nth(1).click();
        await expect(fileEditor(page)).toBeVisible({ timeout: 15_000 });

        await tabs(page).nth(0).click();
        await waitForRestoredSession(page);
        // No settle sleep: there is ONE recorded editor and it has already reopened on desktop two
        // (above). Restore queues every desktop's overlays in one pass, so a restore that placed it
        // on the active desktop instead would have failed that assertion, not this one.
        await expect(fileEditor(page)).not.toBeVisible();
      } finally {
        await context.close();
      }
    });

    test('a closed editor stays closed', async ({ browser }) => {
      const context = await browser.newContext();
      const page = await context.newPage();
      await installBackendSocketSeam(page);

      try {
        await setupSession(page);

        await textarea(page).fill(`/edit ${filePath}`);
        await textarea(page).press('Enter');
        await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });

        await editorCloseBtn(page).click();
        await expect(fileEditor(page)).not.toBeVisible({ timeout: 5_000 });
        // The cause, asserted directly: the backend no longer records the editor, so nothing
        // exists that a restore could reopen.
        await waitForLayoutSave(page, (ds) => !hasAttachment(ds, 'editor'));

        await page.goto('/');
        await waitForRestoredSession(page);
        await waitForRestoreSettled(page);
        await expect(fileEditor(page)).not.toBeVisible();
      } finally {
        await context.close();
      }
    });
  });

  test.describe('viewer overlay', () => {
    let tempDir: string;
    let filePath: string;

    test.beforeEach(() => {
      tempDir = mkdtempSync(join(e2eTmpdir(), 'beagle-persist-view-'));
      filePath = join(tempDir, 'view-target.json');
      writeFileSync(filePath, JSON.stringify({ marker: 'viewer-persistence' }, null, 2));
    });

    test.afterEach(() => {
      rmSync(tempDir, { recursive: true, force: true });
    });

    test('reopens on the recorded file after a reload', async ({ browser }) => {
      const context = await browser.newContext();
      const page = await context.newPage();
      await installBackendSocketSeam(page);

      try {
        await setupSession(page);

        await textarea(page).fill(`/view ${filePath}`);
        await textarea(page).press('Enter');
        await expect(viewerLayer(page)).toBeVisible({ timeout: 15_000 });
        await waitForLayoutSave(page);

        await page.goto('/');
        await waitForRestoredSession(page);

        // The binding is what persists; the content is re-read from disk on open. The JSON tree
        // renders COLLAPSED, so assert on what a freshly-loaded viewer actually shows: the file
        // it reopened on, and a parsed (non-empty, non-error) tree.
        await expect(viewerLayer(page)).toBeVisible({ timeout: 15_000 });
        await expect(viewerLayer(page)).toContainText('view-target.json', { timeout: 15_000 });
        await expect(viewerLayer(page)).toContainText('{1 key}', { timeout: 15_000 });
        await expect(viewerLayer(page).locator('.error-state')).toHaveCount(0);
      } finally {
        await context.close();
      }
    });

    test('a closed viewer stays closed', async ({ browser }) => {
      const context = await browser.newContext();
      const page = await context.newPage();
      await installBackendSocketSeam(page);

      try {
        await setupSession(page);

        await textarea(page).fill(`/view ${filePath}`);
        await textarea(page).press('Enter');
        await expect(viewerLayer(page)).toBeVisible({ timeout: 15_000 });

        await viewerLayer(page).locator('button[title="Close"], .close-btn').first().click();
        await expect(viewerLayer(page)).not.toBeVisible({ timeout: 5_000 });
        // The cause, asserted directly: the backend no longer records the viewer.
        await waitForLayoutSave(page, (ds) => !hasAttachment(ds, 'viewer'));

        await page.goto('/');
        await waitForRestoredSession(page);
        await waitForRestoreSettled(page);
        await expect(viewerLayer(page)).not.toBeVisible();
      } finally {
        await context.close();
      }
    });
  });
});

test.describe('user-started port forward survives a reload', () => {
  let sshReady = false;

  test.beforeAll(async () => {
    sshReady = (await checkSshFixture()) && (await checkWorkspaceServer());
  });

  test.beforeEach(() => {
    // Visible skip, never a silent pass (e2e rule).
    test.skip(!sshReady, 'SSH fixture / workspace server unavailable');
  });

  test('a forward started by hand is re-established after reload without asking again', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    const port = 18000 + (Date.now() % 900);

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // Open an SSH desktop and start a listener on the host.
      const before = await tabs(page).count();
      await clickNewDesktop(page);
      await expect(tabs(page)).toHaveCount(before + 1, { timeout: 10_000 });
      await tabs(page).nth(before).click();
      const picker = page.locator('.autocomplete-input');
      if (await picker.isVisible({ timeout: 3_000 }).catch(() => false)) {
        await picker.fill('workspace://testuser@beagle-test-ssh');
        await picker.press('Enter');
      }
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });

      // [Diagnostics.Process]::Start, not Start-Process: under a host terminal ps-bash's lookup hook
      // (HostTerminalLookup) swaps every program for an Invoke-BashNative stand-in, and Start-Process
      // resolves its -FilePath through that same lookup and tries to exec the stand-in's script text
      // ("An error occurred trying to start process 'begin { $__psbash_argv = ..."). That is a ps-bash
      // bug of its own; this spec is about the drawer.
      await runCommand(
        page,
        `$null = [System.Diagnostics.Process]::Start('python3', '-m http.server ${port}'); Start-Sleep -Seconds 2; 'started'`
      );

      // Forward it by hand — an Ask-policy one-off, the case that used to die with the GUI.
      await page.locator('.status-btn.ports-btn').click();
      const drawer = page.locator(`${active}[data-testid="ports-panel"]`);
      await expect(drawer).toBeVisible({ timeout: 5_000 });
      const prompt = drawer.locator(`[data-testid="forward-prompt"][data-remote-port="${port}"]`);
      await expect(prompt).toBeVisible({ timeout: 30_000 });
      await prompt.locator('[data-testid="forward-accept"]').click();
      await expect(
        drawer.locator(`[data-testid="port-row"].active[data-remote-port="${port}"]`)
      ).toBeVisible({ timeout: 15_000 });
      await page.waitForTimeout(800);

      await page.goto('/');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });

      // Back without asking: re-detection finds the listener, the started record re-forwards.
      await page.locator('.status-btn.ports-btn').click();
      await expect(
        page
          .locator(`${active}[data-testid="ports-panel"]`)
          .locator(`[data-testid="port-row"].active[data-remote-port="${port}"]`),
        'the user-started forward must come back active, not as a fresh prompt'
      ).toBeVisible({ timeout: 60_000 });

      await runCommand(page, `pkill -f "http.server ${port}" || true`);
    } finally {
      await context.close();
    }
  });
});
