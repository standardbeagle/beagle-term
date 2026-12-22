// e2e: windows: an SSH session never binds its foreground process on a Linux backend (see ssh-output-routing)
import { test, expect, type Page } from '@playwright/test';
import { addDesktop, checkSshFixture, closeAllSessions, tabs, textarea, waitForSession } from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';
import { DockBench } from '../fixtures/dock-acts';

/**
 * The dock over an SSH host, beside a desktop on this computer: two terminals typed at a remote prompt are docked,
 * one is brought back, and neither the other one, the remote shell nor the local desktop moves, through a reload too.
 * Each act is checked whole by fixtures/dock-acts.ts. The local situations are dock-situations.spec.ts.
 */
const active = '.desktop-content:not(.hidden)';

let page: Page | undefined;
test.afterEach(async () => {
  await page?.context().close();
  page = undefined;
  await closeAllSessions();
});

test('two remote terminals docked: one comes back into its shell, the rest stay, after a reload too', async ({ browser }) => {
  test.skip(!(await checkSshFixture()), 'SSH fixture (port 2232) is not up');
  test.setTimeout(300_000);
  await closeAllSessions();
  page = await (await browser.newContext()).newPage();
  page.setDefaultTimeout(20_000); // a step that cannot be done says which, instead of using up the test
  await installBackendSocketSeam(page);
  await waitForSession(page, `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh')}`);
  const bench = new DockBench(page);
  const block = page.locator(`${active} .exec-slot:not(.parked) .execution-block`).last();

  const docked = [];
  for (let i = 0; i < 2; i++) {
    await textarea(page).fill('/x bash --norc --noprofile');
    await textarea(page).press('Enter');
    const term = await bench.watchFocusedTerminal();
    const id = (await bench.act(`remote terminal ${i + 1} docked from its block`, () => block.getByTestId('pane-dock').click(),
      { added: 'drawer', keyboard: { prompt: true } }))!;
    docked.push({ id, term });
  }
  const [a, b] = docked;

  // A desktop on this computer has a dock of its own.
  await addDesktop(page);
  await expect(bench.card(a.id)).toHaveCount(0);
  await tabs(page).nth(0).click();
  await expect(bench.card(a.id)).toBeVisible();

  await bench.act('a\'s card: back into the remote shell', () => bench.card(a.id).locator('.dock-name').click(),
    { moved: { [a.id]: 'gone' }, keyboard: { term: a.term } });

  await waitForLayoutPersisted(page);
  await page.goto('/');
  await waitForRestoreSettled(page, 120_000);
  await tabs(page).nth(0).click();
  await bench.act('b\'s card, after a reload', () => bench.card(b.id).locator('.dock-name').click(),
    { moved: { [b.id]: 'gone' }, keyboard: { term: b.term } });
});
