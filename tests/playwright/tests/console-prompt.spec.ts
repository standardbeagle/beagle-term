// e2e: windows: local shell or ConPTY terminal
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, closeAllSessions } from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';

/**
 * A command in a console block that asks the user something (Read-Host, Get-Credential, -Confirm) is answered inline
 * in its block (ConsolePromptBroker / ConsolePrompt.svelte). These used to fail with "A command that prompts the user
 * failed because the host program or the command type does not support user interaction".
 *
 * The first test is the user's own script, pointed at a local mock of the GitHub API instead of github.com: a masked
 * token prompt, then curl.exe with the token as a Bearer header, printing the status code. The mock answers 200 only
 * for the right token, so the printed 200 proves the masked value reached curl intact.
 */

test.describe.configure({ mode: 'serial' });

const TOKEN = 'ghp_e2e-FAKE-token-4b1d';

let server: Server;
let base = '';
const seenAuth: string[] = [];

test.beforeAll(async () => {
  server = createServer((req, res) => {
    seenAuth.push(req.headers.authorization ?? '');
    const ok = req.url === '/repos/standardbeagle/beagle-term-releases' && req.headers.authorization === `Bearer ${TOKEN}`;
    res.writeHead(ok ? 200 : 401, { 'content-type': 'application/json' });
    res.end(ok ? '{"full_name":"standardbeagle/beagle-term-releases"}' : '{"message":"Bad credentials"}');
  });
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  base = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
});

test.afterAll(async () => {
  await new Promise<void>((resolve) => server.close(() => resolve()));
});

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

const activeBlocks = (page: import('@playwright/test').Page) =>
  page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');

/** Submits a (multi-line) script as one command, as pasting it into the console does. */
async function submit(page: import('@playwright/test').Page, script: string) {
  const before = await activeBlocks(page).count();
  await textarea(page).fill(script);
  await textarea(page).press('Enter');
  await expect(activeBlocks(page)).toHaveCount(before + 1, { timeout: 15_000 });
  return activeBlocks(page).nth(before);
}

test("the user's script: a masked Read-Host token reaches curl.exe, and the status code prints", async ({ localPage: page }) => {
  // On Linux/macOS hosts curl.exe is the NativeExeAliases path (unit-tested there); `-o NUL` likewise.
  const script =
    `$t = Read-Host -AsSecureString "token"; $p = [Net.NetworkCredential]::new('', $t).Password\n` +
    `curl.exe -s -o NUL -w "%{http_code}\`n" -H "Authorization: Bearer $p" ${base}/repos/standardbeagle/beagle-term-releases`;
  const block = await submit(page, script);

  const prompt = block.getByTestId('console-prompt');
  await expect(prompt).toBeVisible({ timeout: 30_000 });
  await expect(prompt).toContainText('token');
  const secure = prompt.getByTestId('console-prompt-secure');
  await expect(secure).toHaveAttribute('type', 'password');
  // The prompt took the keyboard: typing goes into it, not the console input.
  await expect(secure).toBeFocused();
  await page.keyboard.type(TOKEN);
  await page.keyboard.press('Enter');

  await expect(block).toContainText('200', { timeout: 30_000 });
  await expect(block.getByTestId('console-prompt-display')).toHaveText('token: [hidden input]');
  expect(seenAuth).toContain(`Bearer ${TOKEN}`);
  // Never echoed anywhere on the page.
  expect(await page.content()).not.toContain(TOKEN);
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
});

test('a wrong token prints the mock\'s 401: the answer is what was typed', async ({ localPage: page }) => {
  const block = await submit(page,
    `$t = Read-Host -AsSecureString "token"; $p = [Net.NetworkCredential]::new('', $t).Password\n` +
    `curl.exe -s -o NUL -w "%{http_code}\`n" -H "Authorization: Bearer $p" ${base}/repos/standardbeagle/beagle-term-releases`);
  const secure = block.getByTestId('console-prompt-secure');
  await expect(secure).toBeFocused({ timeout: 30_000 });
  await page.keyboard.type('not-the-token');
  await page.keyboard.press('Enter');
  await expect(block).toContainText('401', { timeout: 30_000 });
});

test('Esc at the prompt stops the command as cancelled by the user', async ({ localPage: page }) => {
  const block = await submit(page, `$n = Read-Host 'name'; 'af' + "ter:$n"`);
  const input = block.getByTestId('console-prompt-input');
  await expect(input).toBeFocused({ timeout: 30_000 });
  await page.keyboard.press('Escape');

  await expect(block).toContainText('Cancelled by user at the prompt.', { timeout: 15_000 });
  // Built at run time, so only the command's own output could contain it (its text does not).
  await expect(block).not.toContainText('after:');
  await expect(block.getByTestId('console-prompt-display')).toContainText('(cancelled)');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
});

test('a plain Read-Host shows what was typed; a -Confirm choice is a button', async ({ localPage: page }) => {
  const asked = await submit(page, `$n = Read-Host 'name'; "hello $n"`);
  await expect(asked.getByTestId('console-prompt-input')).toBeFocused({ timeout: 30_000 });
  await page.keyboard.type('Ada');
  await page.keyboard.press('Enter');
  await expect(asked).toContainText('hello Ada', { timeout: 15_000 });

  // A real cmdlet's ShouldProcess (a function definition would read as bash in the console's bash mode).
  const confirm = await submit(page,
    `$d = Join-Path ([IO.Path]::GetTempPath()) ('bt-confirm-' + [guid]::NewGuid()); ` +
    `New-Item -ItemType Directory -Path $d -Confirm | Out-Null; 'exists=' + (Test-Path $d)`);
  // These answers carry their explanations, so a button's whole text is more than its label.
  const no = confirm.getByTestId('console-prompt-choice').filter({ has: page.getByText('No', { exact: true }) });
  await expect(no).toBeVisible({ timeout: 30_000 });
  await no.click();
  await expect(confirm).toContainText('exists=False', { timeout: 15_000 });
});

test('Get-Credential asks for the password; typed alone it still runs in the console, not a terminal', async ({ localPage: page }) => {
  // submit, not runCommand: runCommand waits for the command to finish, and this one waits for the answer.
  const block = await submit(page, `$c = Get-Credential -UserName e2e-user -Message 'sign in'; 'user=' + $c.UserName + ' pwlen=' + $c.Password.Length`);
  const prompt = block.getByTestId('console-prompt');
  await expect(prompt).toHaveAttribute('data-prompt-kind', 'credential', { timeout: 30_000 });
  await expect(prompt.getByTestId('console-prompt-input')).toHaveValue('e2e-user');
  await prompt.getByTestId('console-prompt-secure').fill('pw');
  await prompt.getByTestId('console-prompt-submit').click();
  await expect(block).toContainText('user=e2e-user pwlen=2', { timeout: 15_000 });

  // One simple invocation goes through PTY routing (a compound line never does): a cmdlet stays in the console.
  const alone = await submit(page, `Get-Credential -UserName e2e-user -Message 'sign in'`);
  const asked = alone.getByTestId('console-prompt');
  await expect(asked).toHaveAttribute('data-prompt-kind', 'credential', { timeout: 30_000 });
  await asked.getByTestId('console-prompt-secure').fill('pw');
  await asked.getByTestId('console-prompt-submit').click();
  await expect(alone.getByTestId('console-prompt-display')).toContainText('[hidden input]', { timeout: 15_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
});

// A reload is the cheap stand-in for "the GUI died" (see persistence-reload.spec.ts): a fresh context, set up with
// ?auto-session, then "/" so restore rebuilds the desktop from what the daemon kept.
test.describe('across a reload', () => {
  const restoredBlocks = (page: import('@playwright/test').Page) =>
    page.locator('.desktop-content:not(.hidden) .execution-block');

  async function freshSession(browser: import('@playwright/test').Browser) {
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    return { context, page };
  }

  test('the rebuilt transcript says what was asked, never the answer', async ({ browser }) => {
    const { context, page } = await freshSession(browser);
    try {
      const marker = `asked-${Date.now()}`;
      const block = await submit(page, `$t = Read-Host -AsSecureString "token"; "${marker} len=$($t.Length)"`);
      await expect(block.getByTestId('console-prompt-secure')).toBeFocused({ timeout: 30_000 });
      await page.keyboard.type(TOKEN);
      await page.keyboard.press('Enter');
      await expect(block).toContainText(`${marker} len=${TOKEN.length}`, { timeout: 30_000 });
      await waitForLayoutPersisted(page);

      await page.goto('/');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
      const restored = restoredBlocks(page).filter({ hasText: `${marker} len=` });
      await expect(restored).toHaveCount(1, { timeout: 30_000 });
      await expect(restored).toContainText('token: [hidden input]');
      expect(await page.content()).not.toContain(TOKEN);
    } finally {
      await context.close();
    }
  });

  test('a prompt still open when the page reloads is asked again, and its answer finishes the command', async ({ browser }) => {
    const { context, page } = await freshSession(browser);
    try {
      const marker = `reasked-${Date.now()}`;
      const block = await submit(page, `$n = Read-Host 'name'; "${marker}:$n"`);
      await expect(block.getByTestId('console-prompt-input')).toBeFocused({ timeout: 30_000 });
      await waitForLayoutPersisted(page);

      await page.goto('/');
      const prompt = page.locator('.desktop-content:not(.hidden)').getByTestId('console-prompt-input');
      await expect(prompt).toBeVisible({ timeout: 60_000 });
      await prompt.fill('Ada');
      await prompt.press('Enter');
      await expect(page.locator('.desktop-content:not(.hidden)')).toContainText(`${marker}:Ada`, { timeout: 30_000 });
    } finally {
      await context.close();
    }
  });
});
