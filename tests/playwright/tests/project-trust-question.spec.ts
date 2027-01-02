// e2e: linux
/**
 * The question "Trust this project's BeagleTerm config?" shows every command it asks for, whole, in the window and at a phone's
 * width: with one command and with 64, each argument told apart, and what is invisible written as its code.
 *
 * With BEAGLE_E2E_CLIP=<folder> it also makes the film.
 */
import { execFileSync } from 'node:child_process';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { devices, type Locator, type Page, type TestInfo } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeDockedProcesses, desktopSidebar, resetAppState } from '../fixtures/index';
import { filmed, say, shot } from '../fixtures/film';

const TITLE = "Trust this project's BeagleTerm config?";
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

test.afterEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

const exec = (name: string, ...argv: string[]) =>
  `recognizer "${name}" {\n  match "${name}" "check"\n  kind "test"\n  parser "exec" ${argv.map((a) => `"${a}"`).join(' ')}\n}\n`;
const LONG = Array.from({ length: 20 }, (_, i) => String.fromCharCode(97 + i).repeat(249));
const ONE = { config: exec('demo', './tools/report', 'two  words', 'a\u202Eb'), commands: ["./tools/report 'two  words' 'a⟨U+202E⟩b'"] };
const MANY = {
  config: Array.from({ length: 63 }, (_, i) => exec(`check${i + 1}`, './tools/report', `--part=${i + 1}`)).join('') + exec('last', './tools/report', ...LONG, '--end'),
  commands: [...Array.from({ length: 63 }, (_, i) => `./tools/report --part=${i + 1}`), ['./tools/report', ...LONG, '--end'].join(' ')]
};

/** A checkout that ships a config, with a terminal in it: the session server asks about it. */
async function checkout(page: Page, dir: string, config: string): Promise<void> {
  mkdirSync(join(dir, '.beagleterm'), { recursive: true });
  execFileSync('git', ['init', '-q', dir]);
  writeFileSync(join(dir, '.beagleterm', 'demo.kdl'), config);
  await page.evaluate(async (cwd) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null };
    };
    const rpc = (await import('/src/lib/stores/messages.ts' as string)) as { send: (t: string, p: unknown) => void };
    const sessionManagerId = ds.desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
    if (!sessionManagerId) throw new Error('no session manager on the active desktop');
    rpc.send('process:spawn', { sessionManagerId, command: 'pwsh', args: ['-NoLogo', '-NoProfile'], cwd, cols: 100, rows: 30, correlationId: crypto.randomUUID(), usePty: true });
  }, dir);
}

/** Every command is there as it is drawn (innerText keeps what the page keeps of its spaces), and none runs off the side. */
async function showsAll(body: Locator, commands: string[]): Promise<void> {
  await expect(body).toContainText(`Commands it would run (${commands.length})`);
  const items = body.locator('li').filter({ hasText: '(recognizer ' });
  await expect(items).toHaveCount(commands.length);
  const drawn = await items.evaluateAll((lis) => lis.map((li) => (li.querySelector('code') as HTMLElement).innerText));
  expect(drawn).toEqual(commands);
  const beyond = await body.evaluate((el) => {
    const right = el.getBoundingClientRect().right + 1;
    return [...el.querySelectorAll('code')].filter((c) => [...c.getClientRects()].some((r) => r.right > right)).map((c) => c.textContent);
  });
  expect(beyond).toEqual([]);
}

async function shoot(page: Page, info: TestInfo, name: string): Promise<void> {
  const path = info.outputPath(`${name}.png`);
  await page.screenshot({ path });
  await info.attach(name, { path, contentType: 'image/png' });
  await shot(page, name);
}

test('the question shows every command whole, in the window and on the phone', async ({ localPage, tempDir, browser, baseURL }, info) => {
  test.setTimeout(300_000);
  const film = await filmed(browser, baseURL);
  const page = film ?? localPage;
  const context = await browser.newContext({ ...iphone, baseURL });
  try {
    if (!film) await resetAppState(page);
    const phone = await context.newPage();
    for (const [name, { config, commands }] of Object.entries({ 'one-command': ONE, 'many-commands': MANY })) {
      await test.step(name, async () => {
        await checkout(page, tempDir.file(name), config);
        const sidebar = desktopSidebar(page);
        await sidebar.locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
        const card = sidebar.getByTestId('inbox-needs').locator('.card').filter({ hasText: TITLE }).filter({ hasText: name });
        await expect(card).toHaveCount(1, { timeout: 60_000 });
        await card.locator('.body').click();
        const column = page.getByTestId('notice-column').filter({ hasText: TITLE });
        const body = column.getByTestId('notice-column-body').filter({ hasText: name });
        await showsAll(body, commands);
        await shoot(page, info, `${name}-window`);
        await say(page, commands.length === 1 ? 'Each argument is told apart, and a hidden character is written as its code' : 'This repository asks for 64 commands: the question says so, and lists every one');
        await body.locator('li').filter({ hasText: '(recognizer ' }).last().scrollIntoViewIfNeeded();
        await shoot(page, info, `${name}-window-end`);
        if (commands.length > 1) await say(page, 'The last command has 5,000 characters, and is shown to its end');

        await phone.goto('/m/');
        const row = phone.getByTestId('mobile-section-needs').getByTestId('mobile-row').filter({ hasText: TITLE }).filter({ hasText: name });
        await expect(row).toHaveCount(1, { timeout: 60_000 });
        await showsAll(row.locator('.rich-body'), commands);
        await row.scrollIntoViewIfNeeded();
        await shoot(phone, info, `${name}-phone`);

        await column.getByRole('button', { name: 'Trust', exact: true }).click();
        await expect(column.getByTestId('post-accepted')).toContainText(`Trusted: ${name}`);
        await say(page, 'Trust is for exactly what was shown', 4);
        await expect(card).toHaveCount(0, { timeout: 15_000 });
      });
    }
  } finally {
    await context.close();
    await film?.context().close();
  }
});
