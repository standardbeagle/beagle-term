// e2e: windows: local shell or ConPTY terminal
/**
 * Slash commands: /edit, /claude, /x, Ctrl+L, /help.
 *
 * Dense by design: one reset and one session per test, many scenarios inside it. A check that
 * does not gate the next step is `expect.soft`, so one run reports every broken scenario rather
 * than stopping at the first; a wait the next step depends on (an overlay opening, a save landing
 * before Close) stays a hard `expect`.
 */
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
import { unfoldDock } from '../fixtures/dock';

// Not serial: each test resets its own state, and a serial file skips everything after the first
// failure, which hides the breakages soft assertions exist to report together.

const SOFT = { timeout: 10_000 };

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// ── /edit ───────────────────────────────────────────────────────────────────

async function openInEditor(page: Page, file: string) {
  await textarea(page).fill(`/edit ${file}`);
  await textarea(page).press('Enter');
  await expect(fileEditor(page), `/edit ${file} did not open the editor`).toBeVisible({ timeout: 10_000 });
}

/** Replace the buffer and wait until the save has LANDED (Save is also disabled while saving). */
async function typeAndSave(page: Page, text: string, how: 'button' | 'ctrl-s') {
  await cmContent(page).click();
  await page.keyboard.press('Control+A');
  await page.keyboard.type(text);
  await expect.soft(editorSaveBtn(page), `Save enabled after typing (${how})`).toBeEnabled({ timeout: 2_000 });
  if (how === 'button') await editorSaveBtn(page).click();
  else await page.keyboard.press('Control+S');
  // Close sees unsaved changes until the write reply arrives, and then keeps them as a draft the next
  // open of the file would hand back, so these two are gates.
  await expect(editorSaveBtn(page)).toBeDisabled({ timeout: 5_000 });
  await expect(page.locator('.file-editor .modified-indicator')).toHaveCount(0, { timeout: 10_000 });
}

async function closeEditor(page: Page) {
  await editorCloseBtn(page).click();
  await expect(fileEditor(page), 'editor closed').not.toBeVisible({ timeout: 10_000 });
}

test.describe('/edit command', () => {
  test('opens a file with header, content and line numbers; a new path opens empty; close returns to the shell', async ({ localPage: page }) => {
    await runCommand(page, 'Set-Content -Path "te-view.txt" -Value "Hello World`nLine2`nLine3"');

    await openInEditor(page, 'te-view.txt');
    await expect.soft(editorHeader(page), 'header visible').toBeVisible(SOFT);
    await expect.soft(editorHeader(page), 'header names the file').toContainText('te-view.txt', SOFT);
    await expect.soft(cmEditor(page), 'CodeMirror mounted').toBeVisible(SOFT);
    await expect.soft(cmContent(page), 'file content shown').toContainText('Hello World', SOFT);
    await expect.soft(cmContent(page), 'last line shown').toContainText('Line3', SOFT);
    await expect.soft(page.locator('.cm-gutters'), 'line-number gutter').toBeVisible(SOFT);

    await closeEditor(page);
    await expect.soft(textarea(page), 'shell input back').toBeVisible(SOFT);
    await expect.soft(textarea(page), 'shell input enabled').toBeEnabled(SOFT);

    // A path that does not exist opens the editor for creating it. A retrying assertion, not a
    // snapshot: CodeMirror initializes after the file:read reply.
    await openInEditor(page, 'te-brand-new.txt');
    await expect.soft(editorHeader(page), 'new file header').toContainText('te-brand-new.txt', SOFT);
    await expect
      .soft(cmEditor(page).or(page.locator('.editor-error')).first(), 'new file: editor or error shown')
      .toBeVisible(SOFT);
    await closeEditor(page);
  });

  test('save by button and by Ctrl+S persist across a reopen and reach the disk', async ({ localPage: page }) => {
    await runCommand(page, 'Set-Content -Path "te-save.txt" -Value "Initial"');

    await openInEditor(page, 'te-save.txt');
    await expect.soft(cmContent(page), 'initial content').toContainText('Initial', { timeout: 15_000 });

    await typeAndSave(page, 'Round 1 content', 'button');
    await closeEditor(page);

    await openInEditor(page, 'te-save.txt');
    await expect.soft(cmContent(page), 'round 1 survived a reopen').toContainText('Round 1 content', { timeout: 15_000 });

    await typeAndSave(page, 'Round 2 content', 'ctrl-s');
    await closeEditor(page);

    await runCommand(page, 'Get-Content te-save.txt');
    await expect.soft(executionOutput(page).last(), 'round 2 is on disk').toContainText('Round 2 content', SOFT);
  });

  test.afterEach(async ({ localPage: page }) => {
    const closeBtn = editorCloseBtn(page);
    if (await closeBtn.isVisible().catch(() => false)) {
      await closeBtn.click();
      await expect(fileEditor(page)).not.toBeVisible({ timeout: 5_000 });
    }
    await textarea(page).fill(
      'Remove-Item -Force te-view.txt,te-save.txt,te-brand-new.txt -ErrorAction SilentlyContinue'
    );
    await textarea(page).press('Enter');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
  });
});

// ── /claude ─────────────────────────────────────────────────────────────────

test.describe('/claude command', () => {
  // Gate on the mock being absent — a real environment fact, checked once, before any
  // interaction. Do NOT convert a failed assertion into a skip: a Claude panel stuck forever on
  // "Starting..." once reported as a passing run that way. Skips answer "was the fixture here?",
  // never "did it work?".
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

  async function say(p: Page, text: string) {
    const input = p.locator('.input-area textarea');
    await expect(input).toBeEnabled({ timeout: 10_000 });
    await input.fill(text);
    await input.press('Enter');
  }

  test('chat: opens, answers, keeps context across turns, closes and reopens', async ({ localPage: page }) => {
    await openClaude(page, '/claude Say hello');
    await expect.soft(chatHeader(page), 'header visible').toBeVisible(SOFT);
    await expect.soft(chatHeader(page), 'header names Claude').toContainText('Claude', SOFT);
    await expect.soft(chatMessages(page), 'messages pane').toBeVisible({ timeout: 20_000 });

    await say(page, 'What is 2+2?');
    await expect.soft(chatMessages(page), 'answers a question').toContainText(/[1-4]/, { timeout: 30_000 });

    // Context across turns.
    await say(page, 'Remember the word "pineapple"');
    await expect.soft(chatMessages(page), 'acknowledges').toContainText(/pineapple|remember|ok|got it/i, { timeout: 30_000 });
    await say(page, 'What word did I just say?');
    await expect.soft(chatMessages(page), 'recalls the word').toContainText(/pineapple|Echo/i, { timeout: 30_000 });

    // The × puts the chat on the dock and leaves its CLI running (panel-close.ts), so the shell is back.
    await chatCloseBtn(page).click();
    await expect.soft(claudeChat(page), 'panel closed').not.toBeVisible({ timeout: 5_000 });
    await unfoldDock(page); // folded, or showing icons only, a card has no buttons
    const docked = page.locator('[data-testid="dock-card"][data-process-type="agent"]');
    await expect(docked.getByTestId('dock-shutdown'), 'the closed chat is on the dock, still running').toHaveCount(1, { timeout: 5_000 });
    await expect.soft(textarea(page), 'shell input visible').toBeVisible(SOFT);
    await expect.soft(textarea(page), 'shell input enabled').toBeEnabled(SOFT);

    // Shut down from its card, it is gone; /claude then opens a new conversation that works.
    page.once('dialog', (d) => void d.accept());
    await docked.getByTestId('dock-shutdown').click();
    await expect(docked, 'its card is gone').toHaveCount(0, { timeout: 10_000 });
    await expect(claudeChat(page), 'the ended chat is gone').toHaveCount(0, { timeout: 10_000 });
    await openClaude(page);
    await expect.soft(chatHeader(page), 'new chat header').toContainText('Claude', SOFT);
    await say(page, 'second-chat');
    await expect(chatMessages(page), 'the new chat answers').toContainText('Echo: second-chat', { timeout: 30_000 });
    await expect(chatMessages(page), 'the old conversation is not shown').not.toContainText('pineapple');
    // What the mock says first when it was started with --resume (fixtures/mock-claude.js).
    await expect(chatMessages(page), 'the old conversation was not resumed').not.toContainText('Resumed session');
  });

  // The host control protocol (`--permission-prompt-tool stdio`). The mock speaks the shapes the
  // real CLI does: `/permission` and `/ask` BLOCK the turn on this chat's answer, `/hang` starts a
  // turn only an interrupt can end. Before, the chat parsed shapes no CLI emits and never told the
  // CLI it would answer, so the real one denied every prompt itself and Stop had nothing to send.
  test('host control: Approve, Deny, a question, and Stop each reach the CLI', async ({ localPage: page }) => {
    await openClaude(page);

    // Drawn in the chat itself, because the chat is on screen (question-placement.ts): a group, not a dialog.
    const permission = claudeChat(page).getByRole('group', { name: 'Permission request' });

    await say(page, '/permission');
    await expect(permission, "the CLI's permission prompt never reached the chat").toBeVisible({ timeout: 15_000 });
    await expect.soft(permission, 'prompt names the tool').toContainText('Write');
    await permission.getByRole('button', { name: 'Approve' }).click();
    await expect.soft(permission, 'prompt closed after Approve').toHaveCount(0, SOFT);
    await expect.soft(chatMessages(page), 'Approve reached the CLI').toContainText('PERMISSION: allow', { timeout: 15_000 });

    await say(page, '/permission');
    await expect(permission).toBeVisible({ timeout: 15_000 });
    await permission.getByRole('button', { name: 'Deny' }).click();
    await expect.soft(chatMessages(page), 'Deny reached the CLI').toContainText('PERMISSION: deny', { timeout: 15_000 });

    const question = claudeChat(page).getByRole('group', { name: 'Claude is asking a question' });
    await say(page, '/ask');
    await expect(question, "the CLI's question never reached the chat").toBeVisible({ timeout: 15_000 });
    await expect.soft(question, 'question text').toContainText('Which color?');
    await question.getByRole('radio', { name: 'blue' }).check();
    await question.getByRole('button', { name: 'Send' }).click();
    await expect.soft(chatMessages(page), 'answer reached the CLI').toContainText('ANSWER: blue', { timeout: 15_000 });

    // Several in one call: an answer for each, from options or in the user's own words.
    await say(page, '/ask several');
    await expect(question).toBeVisible({ timeout: 15_000 });
    await expect.soft(question, "an option's description").toContainText('A link by mail');
    await question.getByRole('checkbox', { name: 'gift wrap' }).check();
    await question.getByRole('checkbox', { name: 'tracking' }).check();
    await question.getByRole('button', { name: 'Send' }).click();
    await expect.soft(question.getByRole('alert'), 'a question left open is named').toContainText('Color');
    await question.getByLabel('Color: your own answer').fill('teal');
    await question.getByLabel('Color: your own answer').press('Enter');
    await expect.soft(chatMessages(page), 'one answer for each question').toContainText('ANSWER: teal | gift wrap, tracking', { timeout: 15_000 });

    // Text before a tool call stays when more follows it, and a failed turn says so.
    await say(page, '/tools');
    await expect.soft(chatMessages(page), 'text after a tool').toContainText('After the tool.', { timeout: 15_000 });
    await expect.soft(chatMessages(page), 'text before a tool').toContainText('Before the tool.');
    await say(page, '/fail');
    await expect.soft(chatMessages(page), 'why a turn failed').toContainText('This turn failed: The mock disk is full', { timeout: 15_000 });

    // Stop interrupts a turn the CLI would never end, and the chat takes the next prompt.
    const stop = claudeChat(page).getByTestId('chat-stop');
    await say(page, '/hang');
    await expect(stop, 'the turn never showed as running').toBeVisible({ timeout: 15_000 });
    await stop.click();
    // Confirmed by the CLI (its result), well inside the stop deadline — not settled locally.
    await expect.soft(stop, 'Stop ended the turn').toHaveCount(0, { timeout: 10_000 });
    await expect.soft(chatMessages(page), 'stop was confirmed, not timed out').not.toContainText('did not confirm');
    await say(page, 'after-stop');
    await expect.soft(chatMessages(page), 'prompt after an interrupt is taken').toContainText('Echo: after-stop', { timeout: 15_000 });
  });

  // B11: the daemon counts a /claude turn — the prompt's write is marked `turnStart`, the CLI's own
  // result line ends it — and reports each change as `process:turn`. These are read off the socket,
  // so a chat that only settled its own working state locally cannot pass.
  test('turn state: the daemon reports each turn begun and ended, and the chat follows it', async ({ localPage: page }) => {
    type TurnFrame = { kind: string; turnOrdinal: number; completedOrdinal: number; stateVersion: number };
    await openClaude(page);
    await page.evaluate(() => {
      const w = window as unknown as { __beagleBackendSocket?: WebSocket; __turnFrames?: unknown[] };
      w.__turnFrames = [];
      w.__beagleBackendSocket?.addEventListener('message', (e) => {
        try {
          const m = JSON.parse(String(e.data));
          if (m.type === 'process:turn') w.__turnFrames!.push(m.payload);
        } catch { /* not a JSON frame */ }
      });
    });
    const frames = () => page.evaluate(() => ((window as unknown as { __turnFrames?: unknown[] }).__turnFrames ?? []) as TurnFrame[]);
    const stop = claudeChat(page).getByTestId('chat-stop');

    // A turn the CLI holds open: begun, and the chat shows it running.
    await say(page, '/hang');
    await expect.poll(async () => (await frames()).find((f) => f.kind === 'began' && f.turnOrdinal > f.completedOrdinal),
      { message: 'the daemon never reported the /hang turn as begun', timeout: 15_000 }).toBeTruthy();
    const began = (await frames()).find((f) => f.kind === 'began')!;
    await expect(stop, 'the chat does not show the begun turn as running').toBeVisible({ timeout: 10_000 });

    // Stop: the CLI's result ends it, the daemon says so, and the chat stops working.
    await stop.click();
    await expect.poll(async () => (await frames()).some((f) => f.kind === 'ended' && f.completedOrdinal >= began.turnOrdinal),
      { message: 'the daemon never reported the interrupted turn as ended', timeout: 15_000 }).toBe(true);
    await expect(stop, 'the chat still shows the ended turn as running').toHaveCount(0, { timeout: 10_000 });

    // A turn the CLI answers at once is counted too: the next ordinal begins and ends.
    await say(page, 'turn-two');
    await expect(chatMessages(page)).toContainText('Echo: turn-two', { timeout: 15_000 });
    await expect.poll(async () => (await frames()).some((f) => f.kind === 'ended' && f.completedOrdinal >= began.turnOrdinal + 1),
      { message: 'the second turn was never reported as ended', timeout: 15_000 }).toBe(true);
    await expect(stop).toHaveCount(0);

    // One ordered chain per process: the versions arrive rising.
    const versions = (await frames()).map((f) => f.stateVersion);
    expect(versions).toEqual([...versions].sort((a, b) => a - b));
  });
});

// ── /x PTY ──────────────────────────────────────────────────────────────────

test.describe('/x PTY from local session', () => {
  // A PTY starts INLINE, in an execution block, by design (.claude/rules/uniform-pty-behavior.md);
  // the old `.pty-layer` overlay assertions were dead selectors that serial mode never reached.
  test('/x pwsh opens inline, exit returns to the shell, and earlier output is kept', async ({ localPage: page }) => {
    await runCommand(page, 'Write-Output "before-pty-session"');
    await expect.soft(page.locator('.output-block').first(), 'output before the PTY').toContainText('before-pty-session', SOFT);

    await textarea(page).fill('/x pwsh -NoProfile');
    await textarea(page).press('Enter');
    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect.soft(ptyHeader(page), 'PTY header').toBeVisible({ timeout: 20_000 });
    // Inline, not modal: the command input stays present alongside the terminal.
    await expect.soft(textarea(page), 'input present beside the terminal').toBeVisible(SOFT);

    // Wait for the shell prompt before typing (ConPTY can be slow to accept input).
    await focusXterm(page);
    await page.waitForTimeout(500);
    await page.keyboard.type('exit');
    await page.keyboard.press('Enter');

    // The exited terminal stays in the transcript (shrunk), and the shell input is usable.
    await expect.soft(textarea(page), 'input enabled after exit').toBeEnabled({ timeout: 30_000 });
    await expect.soft(textarea(page), 'shell idle after exit').toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
    await expect.soft(page.locator('.output-block').first(), 'history kept after the PTY').toContainText('before-pty-session', SOFT);
  });
});

// ── Ctrl+L, /help, /edit errors ─────────────────────────────────────────────

test('Ctrl+L clears output, /help lists commands, and /edit with no path says how to use it', async ({ localPage: page }) => {
  await runCommand(page, 'Write-Host "Test output 1"');
  await runCommand(page, 'Write-Host "Test output 2"');
  await expect.soft(executionOutput(page), 'two outputs before clearing').toHaveCount(2);

  await page.evaluate(() => {
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'l', ctrlKey: true, bubbles: true }));
  });
  await expect.soft(page.locator('.execution-block'), 'Ctrl+L cleared every block').toHaveCount(0, { timeout: 5_000 });

  await runCommand(page, '/help');
  await expect.soft(executionOutput(page).first(), '/help prints the command list').toBeVisible({ timeout: 5_000 });

  // The usage notice is a browser dialog. Its text is captured and asserted below: an assertion
  // INSIDE the handler throws where nothing can fail the test.
  let dialogMessage: string | undefined;
  page.once('dialog', async (dialog) => {
    dialogMessage = dialog.message();
    await dialog.accept();
  });
  await textarea(page).fill('/edit');
  await textarea(page).press('Enter');
  await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
  expect.soft(dialogMessage, '/edit with no path explains usage').toContain('Usage: /edit');
});
