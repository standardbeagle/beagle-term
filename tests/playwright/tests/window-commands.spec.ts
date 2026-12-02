/**
 * The window verbs of `beaglectl`, driven for real: the CLI finds the running backend's control
 * socket, sends `window:command`, and the page reacts. The CLI is built from source here
 * (`go build`) whenever a .go file is newer than the binary — the binary is not checked in, and a
 * stale one would test last month's CLI. Needs Go on PATH (skipped, with the reason, otherwise)
 * and a backend that published its control socket (the backend-e2e alias does).
 */
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand } from '../fixtures';
import { E2E_INSTANCE } from '../fixtures/remote-layout';

test.describe.configure({ mode: 'serial' });

const CLI_DIR = path.resolve(__dirname, '../../../tools/beaglectl');
const CLI = path.join(CLI_DIR, 'beaglectl' + (process.platform === 'win32' ? '.exe' : ''));
// The CLI finds the window through the INSTANCE's control.json (state/instances/<name>/), and the
// E2E backend runs as the run's instance; without the variable it looked in the default instance's
// state directory and answered "no running BeagleTerm found". Same env as beaglectl-operations.spec.
// The instance is E2E_INSTANCE, never BEAGLETERM_INSTANCE: CI names its own (`ci`), and reading the
// unset BEAGLETERM_INSTANCE sent the CLI to an `e2e` control.json an earlier run had left behind,
// whose socket no longer existed ("A socket operation encountered a dead network").
const ctlEnv = {
  ...process.env,
  BEAGLETERM_INSTANCE: E2E_INSTANCE,
  UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e',
};
const ctl = (...args: string[]) => execFileSync(CLI, args, { encoding: 'utf8', timeout: 20_000, env: ctlEnv }).trim();

/** Builds the CLI when it is missing or older than its newest source; returns why it could not. */
function ensureCli(): string | undefined {
  const built = fs.existsSync(CLI) ? fs.statSync(CLI).mtimeMs : 0;
  const newest = Math.max(
    ...fs.readdirSync(CLI_DIR)
      .filter((f) => f.endsWith('.go') || f === 'go.mod' || f === 'go.sum')
      .map((f) => fs.statSync(path.join(CLI_DIR, f)).mtimeMs)
  );
  if (built >= newest) return undefined;
  try {
    execFileSync('go', ['build', '-o', CLI, '.'], { cwd: CLI_DIR, stdio: 'pipe', timeout: 180_000 });
    return undefined;
  } catch (err) {
    const e = err as NodeJS.ErrnoException & { stderr?: Buffer };
    if (e.code === 'ENOENT') return 'Go is not on PATH, so tools/beaglectl cannot be built';
    throw new Error(`go build failed for tools/beaglectl: ${e.stderr?.toString() ?? e.message}`);
  }
}

let cliUnavailable: string | undefined;
test.beforeAll(() => {
  test.setTimeout(240_000);
  cliUnavailable = ensureCli();
});

test.beforeEach(async ({ localPage }) => {
  test.skip(!!cliUnavailable, cliUnavailable);
  await resetAppState(localPage);
});

async function addSecondProcess(page: import('@playwright/test').Page) {
  const before = Math.max(1, await page.locator('.children[data-active] [data-testid="process-row"]').count());
  await page.keyboard.press('Shift+Alt+N');
  const auto = page.locator('.autocomplete-input');
  await expect(auto).toBeVisible({ timeout: 5_000 });
  await auto.fill('local');
  await auto.press('Enter');
  await expect(page.locator('.children[data-active] [data-testid="process-row"]')).toHaveCount(before + 1, { timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

async function processIds(page: import('@playwright/test').Page): Promise<string[]> {
  return page.evaluate(async () => {
    // The full `.svelte.ts` path: the bare module id resolves to a second instance of the store.
    const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop?: { processes: { id: string }[] } };
    };
    return (m.desktopStore.activeDesktop?.processes ?? []).map((p) => p.id);
  });
}

test('beaglectl report opens the problem-report form in the window', async ({ localPage: page }) => {
  expect(ctl('report')).toBe('ok');
  const dialog = page.getByRole('dialog', { name: 'Report a problem' });
  await expect(dialog).toBeVisible({ timeout: 10_000 });
  await dialog.getByRole('button', { name: 'Close' }).click();
  await expect(dialog).toHaveCount(0);
});

test('beaglectl term rename relabels a tab, and split/--off drive the split view', async ({ localPage: page }) => {
  await runCommand(page, 'echo FIRST_MARK');
  await addSecondProcess(page);
  await runCommand(page, 'echo SECOND_MARK');
  const [first] = await processIds(page);
  expect(first).toBeTruthy();

  expect(ctl('term', 'rename', first, 'renamed-by-cli')).toBe('ok');
  await expect(page.locator('.children[data-active] [data-testid="process-row"]', { hasText: 'renamed-by-cli' })).toHaveCount(1, { timeout: 10_000 });

  expect(ctl('term', 'split', first)).toBe('ok');
  await expect(page.getByTestId('split-panes')).toBeVisible({ timeout: 10_000 });
  expect(ctl('term', 'split', '--off')).toBe('ok');
  await expect(page.getByTestId('split-panes')).toHaveCount(0, { timeout: 10_000 });
});
