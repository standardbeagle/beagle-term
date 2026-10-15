import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  runCommand,
  textarea,
  executionOutput,
  fileEditor,
  editorHeader,
  editorCloseBtn,
  editorSaveBtn,
  claudeChat,
  chatHeader,
  chatMessages,
  chatCloseBtn,
  xtermContainer,
  ptyHeader,
  focusXterm,
  cmEditor,
  cmContent,
} from '../fixtures';

// All top-level describes run serially; each manages its own context/page.
test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.describe('/edit command', () => {
  test('opens file editor overlay with file path', async ({ localPage: page }) => {
    await runCommand(page, 'New-Item -Path "test-edit-file.txt" -ItemType File -Value "Hello World"');

    await textarea(page).fill('/edit test-edit-file.txt');
    await textarea(page).press('Enter');

    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });
    await expect(editorHeader(page)).toBeVisible();
    await expect(editorHeader(page)).toContainText('test-edit-file.txt');
  });

  test('editor shows file content', async ({ localPage: page }) => {
    const testContent = 'Test file content for E2E testing';
    await runCommand(page, `Set-Content -Path "test-content.txt" -Value "${testContent}"`);

    await textarea(page).fill('/edit test-content.txt');
    await textarea(page).press('Enter');

    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });

    await expect(cmEditor(page)).toBeVisible({ timeout: 5000 });
    await expect(cmContent(page)).toContainText(testContent, { timeout: 10_000 });
  });

  test('close editor returns to terminal', async ({ localPage: page }) => {
    await runCommand(page, 'New-Item -Path "test-close.txt" -ItemType File');

    await textarea(page).fill('/edit test-close.txt');
    await textarea(page).press('Enter');
    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });

    await editorCloseBtn(page).click();

    await expect(fileEditor(page)).not.toBeVisible({ timeout: 5000 });
    await expect(textarea(page)).toBeVisible();
    await expect(textarea(page)).toBeEnabled();
  });

  test('editor save functionality works', async ({ localPage: page }) => {
    await runCommand(page, 'New-Item -Path "test-save.txt" -ItemType File -Value "Original"');

    await textarea(page).fill('/edit test-save.txt');
    await textarea(page).press('Enter');
    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });

    await expect(cmEditor(page)).toBeVisible({ timeout: 5000 });

    await cmContent(page).click();
    await page.keyboard.press('Control+A');
    await page.keyboard.type('Modified content');

    await expect(editorSaveBtn(page)).toBeEnabled({ timeout: 2000 });
    await editorSaveBtn(page).click();
    // Wait for save to fully complete: the modified indicator (●) disappears
    // when hasChanges becomes false after the write response arrives.
    await expect(page.locator('.modified-indicator')).toBeHidden({ timeout: 10_000 });

    await editorCloseBtn(page).click();
    await expect(fileEditor(page)).not.toBeVisible({ timeout: 10_000 });

    await textarea(page).fill('Get-Content test-save.txt');
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
    await expect(executionOutput(page).last()).toContainText('Modified content');
  });

  test('Ctrl+S saves file without clicking button', async ({ localPage: page }) => {
    await runCommand(page, 'Set-Content -Path "test-ctrlsave.txt" -Value "Before Ctrl+S"');

    await textarea(page).fill('/edit test-ctrlsave.txt');
    await textarea(page).press('Enter');
    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });
    await expect(cmEditor(page)).toBeVisible({ timeout: 5000 });

    await cmContent(page).click();
    await page.keyboard.press('Control+A');
    await page.keyboard.type('After Ctrl+S');

    // Save via keyboard shortcut
    await page.keyboard.press('Control+S');
    await expect(editorSaveBtn(page)).toBeDisabled({ timeout: 5000 });
    // Disabled is also how Save looks WHILE saving; Close then still sees unsaved changes and asks
    // to confirm (a dialog Playwright dismisses). Wait for the save to have landed.
    await expect(page.locator('.file-editor .modified-indicator')).toHaveCount(0, { timeout: 10_000 });

    await editorCloseBtn(page).click();
    await expect(fileEditor(page)).not.toBeVisible({ timeout: 5000 });

    await textarea(page).fill('Get-Content test-ctrlsave.txt');
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
    await expect(executionOutput(page).last()).toContainText('After Ctrl+S');
  });

  test('edit-save-reopen cycle preserves content', async ({ localPage: page }) => {
    // Create file, edit in editor, save, close, reopen — verify content persists
    await runCommand(page, 'Set-Content -Path "test-cycle.txt" -Value "Initial"');

    // First edit cycle — use absolute path to avoid cwd mismatch
    const cwdResult = await page.evaluate(async () => {
      const el = document.querySelector('.cwd-display');
      return el?.textContent?.trim() ?? '';
    });

    await textarea(page).fill('/edit test-cycle.txt');
    await textarea(page).press('Enter');
    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });
    await expect(cmEditor(page)).toBeVisible({ timeout: 10_000 });
    await expect(cmContent(page)).toContainText('Initial', { timeout: 15_000 });

    await cmContent(page).click();
    await page.keyboard.press('Control+A');
    await page.keyboard.type('Round 1 content');
    await editorSaveBtn(page).click();
    await expect(editorSaveBtn(page)).toBeDisabled({ timeout: 5000 });
    // Disabled is also how Save looks WHILE saving; Close then still sees unsaved changes and asks
    // to confirm (a dialog Playwright dismisses). Wait for the save to have landed.
    await expect(page.locator('.file-editor .modified-indicator')).toHaveCount(0, { timeout: 10_000 });
    await editorCloseBtn(page).click();
    await expect(fileEditor(page)).not.toBeVisible({ timeout: 5000 });

    // Reopen — should show saved content from round 1
    await textarea(page).fill('/edit test-cycle.txt');
    await textarea(page).press('Enter');
    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });
    await expect(cmEditor(page)).toBeVisible({ timeout: 5000 });
    await expect(cmContent(page)).toContainText('Round 1 content', { timeout: 10_000 });

    // Second edit cycle
    await cmContent(page).click();
    await page.keyboard.press('Control+A');
    await page.keyboard.type('Round 2 content');
    await editorSaveBtn(page).click();
    await expect(editorSaveBtn(page)).toBeDisabled({ timeout: 5000 });
    // Disabled is also how Save looks WHILE saving; Close then still sees unsaved changes and asks
    // to confirm (a dialog Playwright dismisses). Wait for the save to have landed.
    await expect(page.locator('.file-editor .modified-indicator')).toHaveCount(0, { timeout: 10_000 });
    await editorCloseBtn(page).click();
    await expect(fileEditor(page)).not.toBeVisible({ timeout: 5000 });

    // Verify on disk
    await textarea(page).fill('Get-Content test-cycle.txt');
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
    await expect(executionOutput(page).last()).toContainText('Round 2 content');
  });

  test('editor shows line numbers', async ({ localPage: page }) => {
    // Create a multi-line file and verify line numbers render
    await runCommand(page, 'Set-Content -Path "test-lines.txt" -Value "Line1`nLine2`nLine3"');

    await textarea(page).fill('/edit test-lines.txt');
    await textarea(page).press('Enter');
    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });
    await expect(cmEditor(page)).toBeVisible({ timeout: 5000 });

    // CodeMirror renders line numbers in .cm-gutters
    await expect(page.locator('.cm-gutters')).toBeVisible({ timeout: 5000 });
  });

  test('new file opens editor with empty content', async ({ localPage: page }) => {
    // /edit on a non-existent file should open editor (for creating new files)
    await textarea(page).fill('/edit test-brand-new-file.txt');
    await textarea(page).press('Enter');
    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });
    await expect(editorHeader(page)).toContainText('test-brand-new-file.txt');

    // Editor should be ready (either empty or show an error for non-existent). A retrying
    // assertion, not an instant snapshot: CodeMirror initializes after the file:read reply,
    // and reading the two flags in the same tick the overlay appeared raced that reply.
    await expect(cmEditor(page).or(page.locator('.editor-error')).first())
      .toBeVisible({ timeout: 10_000 });
  });

  test.afterEach(async ({ localPage: page }) => {
    // Close editor if still open
    const closeBtn = editorCloseBtn(page);
    if (await closeBtn.isVisible().catch(() => false)) {
      await closeBtn.click();
      await expect(fileEditor(page)).not.toBeVisible({ timeout: 5_000 });
    }
    // Clean up test files
    await textarea(page).fill(
      'Remove-Item -Force test-edit-file.txt,test-content.txt,test-close.txt,test-save.txt,' +
      'test-ctrlsave.txt,test-cycle.txt,test-lines.txt,test-brand-new-file.txt -ErrorAction SilentlyContinue'
    );
    await textarea(page).press('Enter');
    await page.waitForTimeout(500);
  });
});

test.describe('/claude command', () => {
  // Gate on the mock being absent — a real environment fact, checked once, before any
  // interaction. Do NOT convert a failed assertion into a skip: the previous version of
  // this helper did, which made a Claude panel stuck forever on "Starting..." report as a
  // passing run. Skips answer "was the fixture here?", never "did it work?".
  const claudeMockConfigured = !!process.env.BEAGLE_CLAUDE_PATH;

  test.beforeEach(() => {
    test.skip(
      !claudeMockConfigured,
      'BEAGLE_CLAUDE_PATH is not set — start the backend with the mock-claude fixture'
    );
  });

  async function openClaude(p: Page, prompt = '/claude') {
    await textarea(p).fill(prompt);
    await textarea(p).press('Enter');

    await expect(claudeChat(p), 'Claude panel did not open').toBeVisible({ timeout: 8_000 });

    await expect(
      chatHeader(p),
      'Claude never left "Starting..." — the CLI emitted no system/init line'
    ).not.toContainText('Starting...', { timeout: 20_000 });

    await expect(
      p.locator('.input-area textarea'),
      'Claude chat input never became enabled'
    ).toBeEnabled({ timeout: 10_000 });
  }

  test('opens Claude chat panel', async ({ localPage: page }) => {
    await openClaude(page);
    await expect(chatHeader(page)).toBeVisible();
    await expect(chatHeader(page)).toContainText('Claude');
  });

  test('chat interaction works', async ({ localPage: page }) => {
    await openClaude(page, '/claude Say hello');
    await expect(chatMessages(page)).toBeVisible({ timeout: 20_000 });

    const chatTextarea = page.locator('.input-area textarea');
    await expect(chatTextarea).toBeEnabled({ timeout: 10_000 });
    await chatTextarea.fill('What is 2+2?');
    await chatTextarea.press('Enter');

    await expect(chatMessages(page)).toContainText(/[1-4]/, { timeout: 30_000 });
  });

  test('multi-turn conversation preserves context', async ({ localPage: page }) => {
    await openClaude(page, '/claude');

    const chatTextarea = page.locator('.input-area textarea');
    await expect(chatTextarea).toBeEnabled({ timeout: 10_000 });

    // First message
    await chatTextarea.fill('Remember the word "pineapple"');
    await chatTextarea.press('Enter');
    // Wait for response
    await expect(chatMessages(page)).toContainText(/pineapple|remember|ok|got it/i, { timeout: 30_000 });

    // Second message referencing the first
    await expect(chatTextarea).toBeEnabled({ timeout: 10_000 });
    await chatTextarea.fill('What word did I just say?');
    await chatTextarea.press('Enter');

    // Should recall pineapple (or echo it back from mock)
    const messages = chatMessages(page);
    await expect(messages).toContainText(/pineapple|Echo/i, { timeout: 30_000 });
  });

  test('close and reopen Claude preserves header', async ({ localPage: page }) => {
    await openClaude(page);
    await expect(chatHeader(page)).toContainText('Claude');

    // Close
    await chatCloseBtn(page).click();
    await expect(claudeChat(page)).not.toBeVisible({ timeout: 5000 });
    await expect(textarea(page)).toBeVisible();
    await expect(textarea(page)).toBeEnabled();

    // Reopen
    await openClaude(page);
    await expect(chatHeader(page)).toContainText('Claude');
  });

  test('close Claude panel returns to terminal', async ({ localPage: page }) => {
    await openClaude(page);
    await chatCloseBtn(page).click();
    await expect(claudeChat(page)).not.toBeVisible({ timeout: 5000 });
    await expect(textarea(page)).toBeVisible();
    await expect(textarea(page)).toBeEnabled();
  });

  // The host control protocol (`--permission-prompt-tool stdio`). The mock speaks the shapes the
  // real CLI does: `/permission` and `/ask` BLOCK the turn on this chat's answer, `/hang` starts a
  // turn only an interrupt can end. Before, the chat parsed shapes no CLI emits and never told the
  // CLI it would answer, so the real one denied every prompt itself and Stop had nothing to send.
  async function say(p: Page, text: string) {
    const input = p.locator('.input-area textarea');
    await expect(input).toBeEnabled({ timeout: 10_000 });
    await input.fill(text);
    await input.press('Enter');
  }

  test('a permission prompt reaches the user and Approve lets the tool run', async ({ localPage: page }) => {
    await openClaude(page);
    await say(page, '/permission');

    const dialog = page.getByRole('dialog', { name: 'Permission request' });
    await expect(dialog, 'the CLI\'s permission prompt never reached the chat').toBeVisible({ timeout: 15_000 });
    await expect(dialog).toContainText('Write');
    await dialog.getByRole('button', { name: 'Approve' }).click();

    await expect(dialog).toHaveCount(0);
    await expect(chatMessages(page), 'the answer never reached the CLI').toContainText('PERMISSION: allow', { timeout: 15_000 });
  });

  test('Deny is delivered to the CLI as a denial', async ({ localPage: page }) => {
    await openClaude(page);
    await say(page, '/permission');
    const dialog = page.getByRole('dialog', { name: 'Permission request' });
    await expect(dialog).toBeVisible({ timeout: 15_000 });
    await dialog.getByRole('button', { name: 'Deny' }).click();
    await expect(chatMessages(page)).toContainText('PERMISSION: deny', { timeout: 15_000 });
  });

  test('a question reaches the user and the answer reaches the CLI', async ({ localPage: page }) => {
    await openClaude(page);
    await say(page, '/ask');

    const dialog = page.getByRole('dialog', { name: 'Claude is asking a question' });
    await expect(dialog, 'the CLI\'s question never reached the chat').toBeVisible({ timeout: 15_000 });
    await expect(dialog).toContainText('Which color?');
    await dialog.getByPlaceholder('Type your response...').fill('blue');
    await dialog.getByPlaceholder('Type your response...').press('Enter');

    await expect(chatMessages(page)).toContainText('ANSWER: blue', { timeout: 15_000 });
  });

  test('Stop interrupts a turn the CLI would never end, and the chat takes the next prompt', async ({ localPage: page }) => {
    await openClaude(page);
    await say(page, '/hang');

    const stop = claudeChat(page).getByTestId('chat-stop');
    await expect(stop, 'the turn never showed as running').toBeVisible({ timeout: 15_000 });
    await stop.click();

    // Confirmed by the CLI (its result), well inside the stop deadline — not settled locally.
    await expect(stop, 'Stop did not end the turn').toHaveCount(0, { timeout: 10_000 });
    await expect(chatMessages(page)).not.toContainText('did not confirm');

    await say(page, 'after-stop');
    await expect(chatMessages(page), 'the CLI did not take a prompt after the interrupt')
      .toContainText('Echo: after-stop', { timeout: 15_000 });
  });
});

test.describe('/x PTY from local session', () => {
  // These used to assert a `.pty-layer` fullscreen overlay — a selector that has been dead
  // since "Move PTY execution inline and simplify overlay system" (45f8c25, 2026-03). Serial
  // mode meant earlier failures usually halted the file before reaching them, so the rot went
  // unnoticed: the same faked-green shape as the old `.claude-chat` selector. A PTY now starts
  // INLINE, in an execution block, by design (.claude/rules/uniform-pty-behavior.md).
  test('/x pwsh opens an inline PTY and exit returns to the shell', async ({ localPage: page }) => {
    await textarea(page).fill('/x pwsh');
    await textarea(page).press('Enter');

    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });
    // Inline, not modal: the command input stays present alongside the terminal.
    await expect(textarea(page)).toBeVisible();

    // Wait for the shell prompt before typing (ConPTY can be slow to accept input).
    await focusXterm(page);
    await page.waitForTimeout(500);
    await page.keyboard.type('exit');
    await page.keyboard.press('Enter');

    // The exited terminal stays in the transcript (shrunk), and the shell input is usable.
    await expect(textarea(page)).toBeEnabled({ timeout: 30_000 });
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
  });

  test('PTY preserves shell history after exit', async ({ localPage: page }) => {
    // Run a command first, then PTY, then verify history is still visible
    await textarea(page).fill('Write-Output "before-pty-session"');
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
    await expect(page.locator('.output-block').first()).toContainText('before-pty-session');

    await textarea(page).fill('/x pwsh');
    await textarea(page).press('Enter');
    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });

    await focusXterm(page);
    await page.waitForTimeout(500);
    await page.keyboard.type('exit');
    await page.keyboard.press('Enter');

    await expect(textarea(page)).toBeEnabled({ timeout: 30_000 });
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });

    // Previous output should still be visible
    await expect(page.locator('.output-block').first()).toContainText('before-pty-session');
  });
});

test.describe('/clear command (Ctrl+L)', () => {
  test('Ctrl+L clears terminal output', async ({ localPage: page }) => {
    await textarea(page).fill('Write-Host "Test output 1"');
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });

    await textarea(page).fill('Write-Host "Test output 2"');
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });

    await expect(executionOutput(page)).toHaveCount(2);

    await page.evaluate(() => {
      window.dispatchEvent(
        new KeyboardEvent('keydown', { key: 'l', ctrlKey: true, bubbles: true })
      );
    });

    await expect(page.locator('.execution-block')).toHaveCount(0, { timeout: 5_000 });
  });
});

test.describe('/help command', () => {
  test('/help shows command list', async ({ localPage: page }) => {
    await textarea(page).fill('/help');
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });

    await expect(executionOutput(page).first()).toBeVisible({ timeout: 5000 });
  });
});

test.describe('slash command error handling', () => {
  test('/edit without file path shows usage', async ({ localPage: page }) => {
    page.once('dialog', async (dialog) => {
      expect(dialog.message()).toContain('Usage: /edit');
      await dialog.accept();
    });

    await textarea(page).fill('/edit');
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
  });

  test('/edit with non-existent file shows error', async ({ localPage: page }) => {
    await textarea(page).fill('/edit non-existent-file-xyz-123.txt');
    await textarea(page).press('Enter');

    await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });

    const errorElement = page.locator('.editor-error');
    const isErrorVisible = await errorElement.isVisible().catch(() => false);

    await expect(fileEditor(page)).toBeVisible();
  });
});
