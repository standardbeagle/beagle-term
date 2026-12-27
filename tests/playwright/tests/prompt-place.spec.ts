// e2e: linux
/**
 * What is started at the prompt starts where the prompt is (docs/features/cli.md, "One place"): the console is moved to
 * a second machine, into a folder made there, and `/x`, `/claude` and completion all go to that machine's shell.
 * `/claude` started on the tab's own machine, in the folder that shell was last in. Its program need not be installed:
 * which shell is asked to start it is what was wrong.
 */
import { test, expect } from '../fixtures/shared';
import { checkSshFixture, closeAllSessions, runCommand, sshFixtureSkipReason, textarea, waitForSession } from '../fixtures';

const active = '.desktop-content:not(.hidden) ';

test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

test('after the console moved to another machine, slash commands start there, in the folder it is in', async ({ page }) => {
  test.setTimeout(180_000);
  test.skip(!(await checkSshFixture()), sshFixtureSkipReason());
  const sent: { type: string; payload: Record<string, unknown> }[] = [];
  page.on('websocket', (ws) => ws.on('framesent', ({ payload }) => {
    try {
      const m = JSON.parse(payload.toString()) as { type?: string; payload?: Record<string, unknown> };
      if (m.type) sent.push({ type: m.type, payload: m.payload ?? {} });
    } catch { /* a binary frame */ }
  }));
  await closeAllSessions();
  await waitForSession(page, '/?auto-session');

  await page.evaluate(async () => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktop: unknown } };
    const { consoleStore, cliOf } = (await import('/src/lib/stores/console.svelte.ts' as string)) as {
      cliOf(desktop: unknown): { sessionManagerId: string };
      consoleStore: { addMachine(cli: unknown, other: Record<string, string>): Promise<unknown>; shellAt(cli: unknown): { sessionManagerId?: string } | undefined };
    };
    const cli = () => cliOf(desktopStore.activeDesktop);
    Object.assign(window, { __there: () => consoleStore.shellAt(cli())?.sessionManagerId ?? '', __home: () => cli().sessionManagerId });
    await consoleStore.addMachine(cli(), { kind: 'ssh', uri: 'workspace://testuser@beagle-test-ssh-ed25519', label: 'other', detail: '' });
  });
  const read = (name: '__there' | '__home') => page.evaluate((n) => (window as unknown as Record<string, () => string>)[n](), name);
  await expect.poll(() => read('__there'), { timeout: 60_000 }).not.toBe('');
  const [there, home] = [await read('__there'), await read('__home')];
  expect(there).not.toBe(home);

  // In the other machine's home, so that it exists on that machine only.
  const folder = `bt-place-${Date.now().toString(36)}`;
  await runCommand(page, `mkdir -p ~/${folder}`);
  await runCommand(page, `cd ~/${folder}`);
  await expect(page.locator(`${active}.prompt-cwd`)).toHaveAttribute('title', new RegExp(`${folder}$`), { timeout: 20_000 });

  await textarea(page).fill('/x pwd');
  await textarea(page).press('Enter');
  // Its own block, and its terminal ended: the `cd` above shows the folder's name too, and a terminal that opens takes the keyboard.
  const x = page.locator(`${active}.execution-block`).filter({ has: page.locator('.command-header', { hasText: '/x pwd' }) });
  await expect(x.locator('.inline-pty.exited')).toHaveCount(1, { timeout: 30_000 });
  await expect(x).toContainText(folder);

  sent.length = 0;
  await textarea(page).pressSequentially('Get-Locat');
  await textarea(page).press('Tab');
  await expect.poll(() => sent.find((m) => m.type === 'sm:completions')?.payload.sessionManagerId, { timeout: 15_000 }).toBe(there);
  await textarea(page).fill('');

  await textarea(page).fill('/claude');
  await textarea(page).press('Enter');
  const claude = () => sent.find((m) => m.type === 'process:spawn' && m.payload.command === 'claude');
  await expect.poll(() => claude()?.payload.sessionManagerId, { timeout: 30_000 }).toBe(there);
  expect(sent.filter((m) => m.type === 'process:spawn' && m.payload.sessionManagerId === home)).toEqual([]);
});
