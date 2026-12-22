// e2e: windows: the status file is where a Windows install keeps it (%USERPROFILE%), as on the tablet this was built for
/**
 * The status bar's build chip (docs/features/build-status.md): which build is running and what is coming. A deploy
 * pipeline writes a status file on the machine; the local daemon reads it (`build.status`), bounds it and says
 * whether it is fresh and whether it describes the running build; the window only renders. With no file the chip is
 * the plain short commit. Silent by rule: the chip changes, nothing else is raised.
 *
 * The spec writes the file into ITS instance's data directory, which a named instance's daemon prefers over the
 * shared ~/.config/beagleterm one — so it never touches the installed app's file — and removes it afterwards.
 */
import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { test, expect } from '../fixtures/shared';
import { appMenu, resetAppState } from '../fixtures';

test.describe.configure({ mode: 'serial' });

const instance = (process.env.BEAGLE_E2E_INSTANCE?.trim() || 'e2e').toLowerCase();
// The daemon's data root: BEAGLE_DATA_DIR when the run moved it (bt-e2e gives each run its own), else the default.
const dataRoot = process.env.BEAGLE_DATA_DIR?.trim() || path.join(os.homedir(), '.config', 'beagleterm');
const dataDir = path.join(dataRoot, 'instances', instance);
const statusFile = path.join(dataDir, 'deploy-status.json');

function writeStatus(body: unknown) {
  fs.writeFileSync(statusFile + '.tmp', JSON.stringify(body));
  fs.renameSync(statusFile + '.tmp', statusFile);
}

test.beforeAll(() => {
  // The backend under test has already opened its database here; if not, the daemon reads somewhere else and every
  // assertion below would fail for a reason that has nothing to do with the chip.
  expect(fs.existsSync(dataDir), `no data directory for instance '${instance}' at ${dataDir}`).toBe(true);
});

test.afterAll(() => {
  fs.rmSync(statusFile, { force: true });
  fs.rmSync(statusFile + '.tmp', { force: true });
});

test.beforeEach(async ({ localPage }) => {
  fs.rmSync(statusFile, { force: true });
  await resetAppState(localPage);
});

test('with no pipeline the chip is the plain running build, and its panel says what runs', async ({ localPage: page }) => {
  const chip = page.getByTestId('build-chip');
  await expect(chip).toBeVisible();
  await chip.click();
  const panel = page.getByTestId('build-panel');
  await expect(panel).toBeVisible();
  await expect(panel.getByTestId('build-running')).toContainText(/\S/);
  await expect(panel.getByTestId('build-pending')).toHaveCount(0);
  await expect(panel.getByTestId('build-deploy-error')).toHaveCount(0);
  await expect(chip).not.toHaveClass(/accent/);
  await expect(chip).not.toContainText('waiting');
  await page.keyboard.press('Escape');
  await expect(panel).toBeHidden();
  await expect(chip).toBeFocused();
});

test('what a pipeline says is waiting, and why, shows on the chip and in its panel', async ({ localPage: page }) => {
  writeStatus({
    version: 1,
    source: 'e2e pipeline',
    updatedAt: new Date().toISOString(),
    summary: '2 change(s) merged since the deployed build; 1 waiting for Windows CI (24 queued)',
    deployed: { changes: [{ number: 290, title: 'perf(e2e): build only what the suite runs', url: 'https://github.com/standardbeagle/beagle-term/pull/290' }] },
    pending: [
      { number: 305, title: 'test(e2e): the WSL-hang spec finds SSH hosts by alias', url: 'https://github.com/standardbeagle/beagle-term/pull/305',
        state: 'waiting-ci', reason: 'Waiting for Windows CI (24 queued)' },
      { number: 300, title: 'fix(fleet): the daemon reads the inventory again', url: 'javascript:alert(1)', state: 'ci-failed' }
    ]
  });

  // Opening the panel asks again, so the test does not wait for the two-minute refresh.
  const chip = page.getByTestId('build-chip');
  await chip.click();
  const panel = page.getByTestId('build-panel');
  const pending = panel.getByTestId('build-pending');
  await expect(pending).toContainText('Changes waiting (2)', { timeout: 10_000 });
  await expect(pending).toContainText('#305 test(e2e): the WSL-hang spec finds SSH hosts by alias');
  await expect(pending.getByTestId('build-pending-reason').first()).toHaveText('Waiting for Windows CI (24 queued)');
  await expect(pending.getByTestId('build-pending-reason').nth(1)).toContainText('CI failed');
  // A link that is not http(s) is never offered.
  await expect(pending.locator('li').nth(1).locator('.link')).toHaveCount(0);
  await expect(panel.getByTestId('build-new')).toContainText('#290');
  await expect(panel.getByTestId('build-source')).toContainText('e2e pipeline');
  await expect(chip).toContainText('2 waiting');
  await expect(chip).toHaveClass(/accent/);
  // Silent: nothing but the chip changed.
  await expect(page.locator('.toast', { hasText: /waiting|deploy|build/i })).toHaveCount(0);
  await page.screenshot({ path: test.info().outputPath('build-panel.png') });
  await page.keyboard.press('Escape');

  // A file the daemon cannot use is named in the window's words, and the build still shows.
  fs.writeFileSync(statusFile, '{ not json');
  await appMenu(page, 'build');
  await expect(panel.getByTestId('build-deploy-error')).toContainText('not valid', { timeout: 10_000 });
  await expect(panel.getByTestId('build-running')).toContainText(/\S/);
  await expect(chip).not.toContainText('waiting');
});
