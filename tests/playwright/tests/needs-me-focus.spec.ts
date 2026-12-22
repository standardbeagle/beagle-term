/**
 * "What needs me" (the leader's `goto:blocked`, which also works inside a focused terminal) puts the
 * keyboard in the terminal that asks (docs/features/focus.md, rule i). One console holds two live
 * terminals; the OLDER one asks. The program in each records the first key it reads, so the check is
 * what each program received, not only where focus says it is.
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { chmodSync, existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { addDesktop, closeAllSessions, textarea } from '../fixtures';
import { waitForRestoreSettled } from '../fixtures/layout-signals';
import { leaderKeys, typeLeader } from '../fixtures/leader';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
let work = '';
let bctl = '';

test.beforeAll(() => {
  test.setTimeout(240_000);
  work = mkdtempSync(join(e2eTmpdir(), 'beagle-needs-me-'));
  bctl = join(work, 'bctl');
  execFileSync('go', ['build', '-o', bctl, '.'], { cwd: cliDir, timeout: 200_000, stdio: 'pipe' });
});
test.afterAll(async () => {
  await closeAllSessions().catch(() => {});
  if (work) rmSync(work, { recursive: true, force: true });
});

const keyFile = (name: string) => join(work, `${name}.key`);
const received = (name: string) => (existsSync(keyFile(name)) ? readFileSync(keyFile(name), 'utf8') : '');

/** A program that says `name-ready`, then keeps the first key it is given in `<name>.key`. */
function program(name: string, asks: boolean): string {
  const path = join(work, `${name}.sh`);
  const ask = asks ? `"${bctl}" activity report --state needs-input --evidence 'Delete the old branch?' >/dev/null\n` : '';
  writeFileSync(path, `#!/bin/bash\n${ask}echo '${name}-ready'\nIFS= read -rsn1 k\nprintf '%s' "$k" > '${keyFile(name)}'\nexec sleep 600\n`);
  chmodSync(path, 0o755);
  return path;
}

async function start(page: Page, name: string, asks: boolean): Promise<void> {
  await textarea(page).fill(`/x ${program(name, asks)}`);
  await textarea(page).press('Enter');
  await expect(page.locator(`${ACTIVE} .execution-block`).filter({ hasText: `${name}-ready` })).toBeVisible({ timeout: 60_000 });
}

for (const from of ['the same desktop', 'another desktop'] as const) {
  test(`from ${from}: the answer reaches the terminal that asked, not the newest one`, async ({ page }) => {
    test.setTimeout(180_000);
    const id = from === 'another desktop' ? 'far' : 'near';
    const [asker, other] = [`asker-${id}`, `other-${id}`];
    await closeAllSessions();
    await page.goto('/?auto-session');
    await waitForRestoreSettled(page);
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });

    const whatNeedsMe = await leaderKeys(page, 'agents', 'goto:blocked');
    await start(page, asker, true);
    await start(page, other, false);
    await expect(page.getByTestId('questions-pill')).toBeVisible({ timeout: 30_000 });
    if (from === 'another desktop') await addDesktop(page);
    // The one started last has the keyboard already.
    else await expect(page.locator(`${ACTIVE} .execution-block`).filter({ hasText: `${other}-ready` }).locator('.xterm-helper-textarea')).toBeFocused({ timeout: 15_000 });

    await typeLeader(page, whatNeedsMe);
    await page.keyboard.press('y');

    await expect.poll(() => received(asker), { timeout: 15_000 }).toBe('y');
    expect(received(other)).toBe('');
    expect(await page.evaluate(() => document.activeElement?.closest('.execution-block')?.textContent ?? '')).toContain(`${asker}-ready`);
  });
}
