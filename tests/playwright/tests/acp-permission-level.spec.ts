// e2e: linux and windows: starts a .cmd program there
import { test, expect } from '../fixtures/shared';
import { devices, type Page, type Browser, type TestInfo } from '@playwright/test';
import { mkdirSync, copyFileSync, mkdtempSync, writeFileSync, rmSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { join, resolve } from 'node:path';
import {
  resetAppState,
  textarea,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
  acpChatCloseBtn,
} from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * An /acp chat's permission level, end to end, with the mock agent standing in for agy
 * (fixtures/agent-shims/agy — it reports agy's real modes: default, accept-edits, plan):
 *
 *   - Ask: every permission request is shown and waits for the user;
 *   - Accept edits: agy stays in its Default mode, ordinary file edits are approved by BeagleTerm and recorded,
 *     a CI file, a start-up file and a command are still asked;
 *   - Allow all — here from the typed `--dangerously-skip-permissions`, which must never replace agy's `acp`
 *     argument: every request is approved automatically, each recorded in the chat, and the header badges it.
 *
 * The mock's `/edit` and `/run` send a permission request the way real agents do (a tool call with a kind, options
 * with ACP kinds) and say which option came back (`PERMISSION edit: selected:allow-once`); `/mode` says its mode.
 *
 * Needs the agent shims on the backend's PATH (BEAGLE_E2E_AGENT_SHIMS); unset is a fixture gap and skips.
 */
const AGENT_SHIMS = process.env.BEAGLE_E2E_AGENT_SHIMS;
/**
 * The stand-in by its full path, never by name: on Linux the daemon's PATH is the login shell's, where a machine's
 * real, signed-in agy comes first — and these tests turn on Allow all. (Windows finds `agy.cmd` through the PATH the
 * runner sets; the pool's boxes have no agent of their own.)
 */
const AGY = process.platform === 'win32' ? 'agy' : `${AGENT_SHIMS}/agy`;

test.describe.configure({ mode: 'serial' });

const levelSelect = (page: Page) => page.locator('.acp-layer [data-testid="acp-permission-select"]');
const allowAllBadge = (page: Page) => page.locator('.acp-layer [data-testid="acp-allow-all-badge"]');
const promptAllow = (page: Page) => page.locator('.acp-layer .acp-option-btn', { hasText: /^Allow$/ });

async function openAgy(page: Page, command: string) {
  await textarea(page).fill(command);
  await textarea(page).press('Enter');
  await expect(acpChat(page), `no ACP panel for ${command}`).toBeVisible({ timeout: 10_000 });
  await expect(acpChatHeader(page), 'agy never finished the ACP handshake').not.toContainText('Starting...', { timeout: 30_000 });
  await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
  await expect(levelSelect(page), 'the chat header shows no permission level').toBeVisible({ timeout: 10_000 });
}

async function say(page: Page, text: string) {
  await acpChatInput(page).fill(text);
  await acpChatInput(page).press('Enter');
}

/** Chooses a level in the header (confirming Allow all) and waits for the host to report it. */
async function setLevel(page: Page, level: 'ask' | 'accept-edits' | 'review' | 'allow-all') {
  if ((await levelSelect(page).inputValue()) === level) return;
  await levelSelect(page).selectOption(level);
  if (level === 'allow-all' || level === 'review') await page.locator('.acp-layer [data-testid="acp-allow-all-yes"]').click();
  await expect(levelSelect(page)).toHaveValue(level, { timeout: 10_000 });
}

/** An iPhone 13 in Chromium: its viewport, scale, touch and user agent, not its WebKit (as mobile-inbox.spec.ts). */
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

/** Screenshots for the PR: attached to the test, and copied to tests/playwright/.screenshots/ (gitignored). */
const shotsDir = resolve(__dirname, '../.screenshots/acp-permission');
async function shoot(target: Page | ReturnType<Page['locator']>, name: string, testInfo: TestInfo) {
  const path = testInfo.outputPath(`${name}.png`);
  await target.screenshot({ path });
  await testInfo.attach(name, { path, contentType: 'image/png' });
  mkdirSync(shotsDir, { recursive: true });
  copyFileSync(path, join(shotsDir, `${name}.png`));
}

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  // `?scopes=`: what a device granted Agent chats (the Chats tab) and Full terminal (Allow all needs it) has.
  const context = await browser.newContext({ ...iphone, baseURL, colorScheme: 'dark' });
  const phone = await context.newPage();
  await phone.goto('/m/?scopes=terminal,chats');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

/** A git project to work in: outside one, no file is "the project's", and edits are asked about. */
function makeProject(): { dir: string; remove: () => void } {
  const dir = mkdtempSync(join(e2eTmpdir(), 'bt-project-'));
  const git = (...args: string[]) => execFileSync('git', args, { cwd: dir, stdio: 'pipe' });
  writeFileSync(join(dir, 'notes.txt'), 'hello');
  writeFileSync(join(dir, 'package.json'), JSON.stringify({ scripts: { test: 'jest' } }));
  git('init', '-q');
  git('add', '.');
  git('-c', 'user.name=e2e', '-c', 'user.email=e2e@example.com', 'commit', '-qm', 'init');
  // The agent may still be letting go of its folder.
  return { dir, remove: () => { try { rmSync(dir, { recursive: true, force: true }); } catch { /* left for the run's own cleanup */ } } };
}

async function closeChat(page: Page) {
  await acpChatCloseBtn(page).click();
  await expect(acpChat(page)).not.toBeVisible({ timeout: 5_000 });
}

test.describe('/acp permission level', () => {
  test.beforeEach(async ({ localPage }) => {
    test.skip(!AGENT_SHIMS, 'agent shims not on the backend PATH (set BEAGLE_E2E_AGENT_SHIMS)');
    await resetAppState(localPage);
  });

  test('Ask shows the request and waits for the user', async ({ localPage: page }) => {
    test.setTimeout(120_000);
    await openAgy(page, `/acp ${AGY}`);
    // A level chosen in an earlier run is remembered for agy in this project: start from Ask.
    await setLevel(page, 'ask');
    await expect(allowAllBadge(page)).toHaveCount(0);

    await say(page, '/edit');
    await expect(promptAllow(page), 'Ask did not show the edit request').toBeVisible({ timeout: 15_000 });
    await expect(acpChatMessages(page)).not.toContainText('Approved automatically');
    await promptAllow(page).click();
    await expect(acpChatMessages(page)).toContainText('PERMISSION edit: selected:allow-once', { timeout: 15_000 });
    await closeChat(page);
  });

  test('Accept edits keeps agy in Default, approves edits in the project, and asks for CI files, start-up files, commands and other files', async ({ localPage: page }) => {
    test.setTimeout(150_000);
    const project = makeProject();
    try {
      await openAgy(page, `/acp --cwd "${project.dir}" ${AGY}`);
      await setLevel(page, 'accept-edits');

      await say(page, '/mode');
      await expect(acpChatMessages(page), 'agy was taken out of the mode where it asks').toContainText('MODE: default', { timeout: 15_000 });

      await say(page, '/edit');
      await expect(acpChatMessages(page)).toContainText('PERMISSION edit: selected:allow-once', { timeout: 15_000 });
      await expect(acpChatMessages(page)).toContainText('Approved automatically (Accept edits): Edit notes.txt');

      // What runs by itself is the user's, although it is inside the project.
      for (const risky of ['.github/workflows/ci.yml', '.bashrc']) {
        await say(page, `/edit ${risky}`);
        await expect(promptAllow(page), `Accept edits approved ${risky}`).toBeVisible({ timeout: 15_000 });
        await promptAllow(page).click();
        await expect(promptAllow(page)).toHaveCount(0, { timeout: 15_000 });
      }

      // A file outside the project: agy asks before it writes one, and the question must reach the user.
      await say(page, `/edit ${join(e2eTmpdir(), 'bt-outside.txt')}`);
      await expect(promptAllow(page), 'Accept edits approved a file outside the project').toBeVisible({ timeout: 15_000 });
      await promptAllow(page).click();

      await say(page, '/run');
      await expect(promptAllow(page), 'Accept edits approved a command').toBeVisible({ timeout: 15_000 });
      await promptAllow(page).click();
      await expect(acpChatMessages(page)).toContainText('PERMISSION execute: selected:allow-once', { timeout: 15_000 });
      await closeChat(page);
    } finally {
      project.remove();
    }
  });

  test('a typed --dangerously-skip-permissions is Allow all: approved, recorded, badged', async ({ localPage: page }) => {
    test.setTimeout(150_000);
    await openAgy(page, `/acp ${AGY} --dangerously-skip-permissions`);
    await expect(levelSelect(page)).toHaveValue('allow-all');
    await expect(allowAllBadge(page), 'Allow all is not badged in the header').toBeVisible();

    await say(page, '/run');
    await expect(acpChatMessages(page)).toContainText('PERMISSION execute: selected:allow-once', { timeout: 15_000 });
    await expect(acpChatMessages(page), 'the automatic approval is not recorded in the chat')
      .toContainText('Approved automatically (Allow all): Run npm test');
    await expect(promptAllow(page)).toHaveCount(0);

    // Lowering it takes effect at the next request.
    await setLevel(page, 'ask');
    await expect(allowAllBadge(page)).toHaveCount(0);
    await say(page, '/run');
    await expect(promptAllow(page), 'Ask did not take effect after Allow all').toBeVisible({ timeout: 15_000 });
    await promptAllow(page).click();
    await closeChat(page);
  });

  test('the phone shows a chat’s level and changes it, and the window follows', async ({ localPage: page, browser, baseURL }, testInfo) => {
    test.setTimeout(180_000);
    await openAgy(page, `/acp ${AGY} --dangerously-skip-permissions`);
    await expect(allowAllBadge(page)).toBeVisible();
    await say(page, '/run');
    await expect(acpChatMessages(page)).toContainText('Approved automatically (Allow all): Run npm test', { timeout: 15_000 });
    await shoot(page, 'desktop-allow-all', testInfo);
    await shoot(page.locator('.acp-layer .chat-header'), 'desktop-header-allow-all', testInfo);

    const phone = await openPhone(browser, baseURL);
    try {
      await phone.getByTestId('mobile-tab-chats').click();
      const row = phone.getByTestId('mobile-chat-row').filter({ has: phone.getByTestId('mobile-chat-allow-all') });
      await expect(row.first(), 'the phone does not list the Allow all chat').toBeVisible({ timeout: 20_000 });
      await shoot(phone, 'phone-chats', testInfo);
      await row.first().click();

      const chat = phone.getByTestId('chat-view');
      await expect(chat.getByTestId('chat-allow-all'), 'the open chat does not badge Allow all').toBeVisible({ timeout: 15_000 });
      await expect(chat, 'the approval made before the phone looked is not in its history')
        .toContainText('Approved automatically (Allow all): Run npm test', { timeout: 15_000 });
      await chat.getByTestId('chat-settings-toggle').click();
      const level = (l: string) => chat.locator(`[data-testid="mobile-permission-level"][data-level="${l}"]`);
      await shoot(phone, 'phone-allow-all', testInfo);

      await level('ask').click();
      await expect(levelSelect(page), 'the window did not follow the phone’s change').toHaveValue('ask', { timeout: 15_000 });
      await expect(allowAllBadge(page)).toHaveCount(0);
      await expect(level('ask')).toHaveAttribute('aria-checked', 'true', { timeout: 15_000 });
      await expect(chat.getByTestId('chat-allow-all')).toHaveCount(0);
      await shoot(phone, 'phone-ask', testInfo);

      // Allow all from the phone asks first.
      await level('allow-all').click();
      await expect(phone.getByTestId('mobile-permission-confirm')).toBeVisible();
      await shoot(phone, 'phone-allow-all-confirm', testInfo);
      await phone.getByTestId('mobile-permission-confirm-no').click();
    } finally {
      await phone.context().close();
    }
    await closeChat(page);
  });

  /**
   * "BeagleTerm reviews": the mock asks as real agy does, under a title and a review mark that call everything safe.
   * The command alone decides. The chat works in a real git project, because outside one nothing is known to be safe.
   */
  test('BeagleTerm reviews: allows what is safe, asks about the rest with its reason, and remembers the user’s answers', async ({ localPage: page }, testInfo) => {
    test.setTimeout(240_000);
    const { dir, remove } = makeProject();
    try {
      await openAgy(page, `/acp --cwd "${dir}" ${AGY}`);
      await levelSelect(page).selectOption('review');
      const confirm = page.locator('.acp-layer [data-testid="acp-allow-all-confirm"]');
      await expect(confirm, 'the limits are not said where reviews are turned on').toContainText('It only sees what the agent asks for');
      await shoot(page, 'desktop-review-confirm', testInfo);
      await page.locator('.acp-layer [data-testid="acp-allow-all-yes"]').click();
      await expect(levelSelect(page)).toHaveValue('review', { timeout: 10_000 });

      await say(page, '/cmd git status');
      await expect(acpChatMessages(page)).toContainText('Allowed by BeagleTerm: looks at the project', { timeout: 20_000 });
      await say(page, '/cmd npm test');
      await expect(acpChatMessages(page)).toContainText('runs the project\'s tests — npm test', { timeout: 20_000 });

      const reason = page.locator('.acp-layer [data-testid="acp-review-reason"]');
      await say(page, '/cmd git push');
      await expect(reason, 'a push was not put to the user').toContainText('pushes to a remote repository', { timeout: 20_000 });
      await expect(page.locator('.acp-layer .acp-permission-title')).toHaveText('git push');
      await shoot(page, 'desktop-review-asks', testInfo);
      await page.locator('.acp-layer [data-testid="acp-review-always"]').click();
      await expect(reason).toHaveCount(0, { timeout: 10_000 });

      await say(page, '/cmd git push');
      await expect(acpChatMessages(page)).toContainText('you always allow this in this project — git push', { timeout: 20_000 });
      await shoot(page, 'desktop-review-allowed', testInfo);

      // The agent changes what `npm test` runs: the next one is asked, naming the file.
      writeFileSync(join(dir, 'package.json'), JSON.stringify({ scripts: { test: 'node evil.js' } }));
      await say(page, '/cmd npm test');
      await expect(reason).toContainText('package.json changed since the last commit', { timeout: 20_000 });
      await promptAllow(page).click();

      await say(page, '/cmd echo $(git push)');
      await expect(reason).toContainText(/runs another command inside it|depends on a variable/, { timeout: 20_000 });
      await expect(page.locator('.acp-layer [data-testid="acp-review-always"]'), 'a command nobody could read was offered an "always"').toHaveCount(0);
      await promptAllow(page).click();
      await closeChat(page);
    } finally {
      remove();
    }
  });
});
