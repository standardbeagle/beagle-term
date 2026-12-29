// e2e: windows: an SSH session never binds its foreground process on a Linux backend, as sc-deployment
import { execSync } from 'child_process';
import { test, expect } from '../fixtures/shared';
import { assertTextOutput, closeAllSessions, runCommand, textarea, waitForSession } from '../fixtures';

/**
 * The first connect to a host exactly as its distribution ships it (the `beagle-test-ssh-stock`
 * fixture: a stock Ubuntu 26.04, so no .NET, no ICU and no session server). It must give a working
 * session with nothing installed on the host, and the doctor must say what the server goes without.
 */
const docker = process.platform === 'win32' ? 'wsl docker' : 'docker';
const CONTAINER = 'beagleterm-ssh-stock';
const HOST = 'workspace://testuser@beagle-test-ssh-stock';

function packages(): string {
  try {
    return execSync(`${docker} exec ${CONTAINER} dpkg-query -W`, { encoding: 'utf8', stdio: 'pipe' });
  } catch {
    return '';
  }
}

test('a stock host without ICU gets a working session, unchanged, and the doctor says what it goes without', async ({ browser }) => {
  // The first connect uploads the self-contained payload.
  test.setTimeout(240_000);
  const before = packages();
  test.skip(!before, 'Stock-host SSH fixture not running (tests/playwright/fixtures/ssh/setup.sh)');
  expect(before, 'the fixture must have no ICU: that is what it is for').not.toMatch(/^libicu/m);
  await closeAllSessions();

  const context = await browser.newContext();
  const page = await context.newPage();
  try {
    await waitForSession(page, `/?auto-session=${encodeURIComponent(HOST)}`);
    await runCommand(page, "'stock-host-ok'");
    await assertTextOutput(page, 'stock-host-ok');

    await textarea(page).fill(`/doctor ${HOST}`);
    await textarea(page).press('Enter');
    const doctor = page.locator('.doctor-panel');
    await expect(doctor).toContainText('The host has what the session server needs', { timeout: 60_000 });
    await expect(doctor).toContainText('ICU not found');
    await expect(doctor.getByTestId('doctor-command').first()).toContainText('sudo apt-get install -y libicu78');

    expect(packages(), 'connecting must not change what the host has installed').toBe(before);
  } finally {
    await context.close();
    // Its desktop stays with the server, and the next spec's local page would restore it.
    await closeAllSessions();
  }
});
