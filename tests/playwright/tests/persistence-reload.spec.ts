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
  checkSshFixture,
  checkWorkspaceServer,
} from '../fixtures';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { tmpdir } from 'node:os';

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
 *   - port forwards: user-started forward re-established after reload (opt-in, SSH fixture —
 *     rides the same not-yet-passing remote listener detection as ports-drawer.spec.ts)
 *
 * NOT covered here: watch-rule toggle persistence. Its surface is backend-only today (no
 * frontend consumes watchRule:list), and the state it protects survives a page reload trivially
 * because the engine lives in the GUI backend process — the restart case is pinned by
 * WatchRulePersistenceTests instead.
 *
 * Follows the desktop-persistence pattern: set up with ?auto-session, wait out the debounced
 * layout save, reload to "/" so restoration runs, assert the DOM. Fresh BrowserContext per test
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

/** The debounced layout save (500ms) plus margin — the desktop-persistence convention. */
async function waitForLayoutSave(page: Page): Promise<void> {
  await page.waitForTimeout(800);
}

test.describe('persistence across reload', () => {
  test('execution transcript is rebuilt: commands, output, and room for new work', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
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

  test.describe('editor overlay', () => {
    let tempDir: string;
    let filePath: string;

    test.beforeEach(() => {
      // node:fs, not session commands: the session is LOCAL, so this is the same filesystem
      // without PowerShell quoting or path-scraping flake (the viewer.spec convention).
      tempDir = mkdtempSync(join(tmpdir(), 'beagle-persist-'));
      filePath = join(tempDir, 'draft-target.txt');
      writeFileSync(filePath, 'saved line one\n');
    });

    test.afterEach(() => {
      rmSync(tempDir, { recursive: true, force: true });
    });

    test('reopens with the unsaved draft as the buffer — a reload is not data loss', async ({ browser }) => {
      const context = await browser.newContext();
      const page = await context.newPage();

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

        // Draft persistence debounces at 1s; the layout save at 500ms. Wait out both.
        await page.waitForTimeout(2_000);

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
        await page.waitForTimeout(1_500);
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

    test('a closed editor stays closed', async ({ browser }) => {
      const context = await browser.newContext();
      const page = await context.newPage();

      try {
        await setupSession(page);

        await textarea(page).fill(`/edit ${filePath}`);
        await textarea(page).press('Enter');
        await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });

        await editorCloseBtn(page).click();
        await expect(fileEditor(page)).not.toBeVisible({ timeout: 5_000 });
        await waitForLayoutSave(page);

        await page.goto('/');
        await waitForRestoredSession(page);

        // Deliberate settle instead of an immediate assertion: the restore path is async, so
        // "not visible right now" could just mean "not restored yet". After the session is
        // ready plus a beat, an editor that was going to resurrect would have.
        await page.waitForTimeout(2_000);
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
      tempDir = mkdtempSync(join(tmpdir(), 'beagle-persist-view-'));
      filePath = join(tempDir, 'view-target.json');
      writeFileSync(filePath, JSON.stringify({ marker: 'viewer-persistence' }, null, 2));
    });

    test.afterEach(() => {
      rmSync(tempDir, { recursive: true, force: true });
    });

    test('reopens on the recorded file after a reload', async ({ browser }) => {
      const context = await browser.newContext();
      const page = await context.newPage();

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

      try {
        await setupSession(page);

        await textarea(page).fill(`/view ${filePath}`);
        await textarea(page).press('Enter');
        await expect(viewerLayer(page)).toBeVisible({ timeout: 15_000 });

        await viewerLayer(page).locator('button[title="Close"], .close-btn').first().click();
        await expect(viewerLayer(page)).not.toBeVisible({ timeout: 5_000 });
        await waitForLayoutSave(page);

        await page.goto('/');
        await waitForRestoredSession(page);
        await page.waitForTimeout(2_000);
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
    // Rides the same remote listener detection that ports-drawer.spec.ts documents as opt-in
    // and not yet observed passing — the persistence half cannot be greener than the
    // detection it depends on. Run with BEAGLE_PORTS_REMOTE_E2E=1 to work on both.
    test.skip(
      process.env.BEAGLE_PORTS_REMOTE_E2E !== '1',
      'remote port detection is opt-in and not yet passing — see ports-drawer.spec.ts'
    );
  });

  test('a forward started by hand is re-established after reload without asking again', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    const port = 18000 + (Date.now() % 900);

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // Open an SSH desktop and start a listener on the host.
      const before = await tabs(page).count();
      await newTabButton(page).click();
      await expect(tabs(page)).toHaveCount(before + 1, { timeout: 10_000 });
      await tabs(page).nth(before).click();
      const picker = page.locator('.autocomplete-input');
      if (await picker.isVisible({ timeout: 3_000 }).catch(() => false)) {
        await picker.fill('workspace://testuser@beagle-test-ssh');
        await picker.press('Enter');
      }
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });

      await runCommand(
        page,
        `Start-Process -FilePath python3 -ArgumentList '-m','http.server','${port}'; Start-Sleep -Seconds 2; 'started'`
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
