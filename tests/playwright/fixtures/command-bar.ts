/** The command bar with everything long at once: the machine's name, the folder and the branch. */
import { mkdtempSync, rmSync } from 'node:fs';
import { basename, join } from 'node:path';
import { expect, type Page } from '@playwright/test';
import { runCommand, textarea } from './index';
import { e2eTmpdir } from './temp';

const active = '.desktop-content:not(.hidden)';
const branch = 'feature/keep-the-command-bar-readable-in-narrow-panes';
const machine = 'integration-build-server-frankfurt';
const other = 'second-machine-with-a-long-name';

interface Stores {
  consoleStore: { settingsOf(id: string): unknown; applyRow(id: string, row: unknown): void };
  cliOf(desktop: unknown): { id: string } | undefined;
}

/** Shows this computer's console under a long machine name, with a second machine to name in the line; `row` undoes it. */
async function nameMachines(page: Page, row?: unknown): Promise<unknown> {
  return page.evaluate(async (next) => {
    const { consoleStore, cliOf } = (await import('/src/lib/stores/console.svelte.ts' as string)) as Stores;
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktop: unknown } };
    const cli = cliOf(desktopStore.activeDesktop)!;
    const was = consoleStore.settingsOf(cli.id) ?? { hosts: [{ hostKey: 'local', number: 1 }] };
    consoleStore.applyRow(cli.id, next);
    return JSON.parse(JSON.stringify(was));
  }, row ?? {
    hosts: [
      { hostKey: `dev@${machine}:22`, number: 1 },
      { hostKey: `dev@${other}:22`, number: 2, processId: 'command-bar-other' }
    ],
    target: null, shell: 'ps-bash'
  });
}

export async function crowdCommandBar(page: Page) {
  const path = mkdtempSync(join(e2eTmpdir(), 'a-folder-with-quite-a-long-name-for-a-narrow-pane-'));
  const folder = basename(path);
  // The repository is named by its full path: a folder change that failed must not make one somewhere else.
  await runCommand(page, `git init -q -b ${branch} '${path}'`);
  await runCommand(page, `Set-Location -LiteralPath '${path}'`);
  await expect(page.locator(`${active} .prompt-git`)).toContainText(branch, { timeout: 20_000 });
  const was = await nameMachines(page);
  await textarea(page).focus();

  const style = await page.addStyleTag({ content: '/* the pane width, set below */' });
  const bar = page.locator(`${active} .command-input`);
  const setPaneWidth = async (width: number) => {
    await style.evaluate((el, css) => { el.textContent = css; }, `${active} { max-width: ${width}px !important; }`);
    // Laid out, and the bar's own measure of it applied.
    await page.evaluate(() => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))));
    expect((await bar.boundingBox())!.width).toBeLessThanOrEqual(width);
  };
  /** Where the bar's parts are, from their boxes: how many lines stand above the entry. */
  const linesAboveEntry = () => bar.evaluate((el) => {
    const box = (selector: string) => el.querySelector(selector)!.getBoundingClientRect();
    const [button, cwd, entry] = [box('[data-testid="console-target"]'), box('.prompt-cwd'), box('textarea')];
    if (button.bottom > entry.top + 1) return 0;
    return cwd.top >= button.bottom - 1 ? 2 : 1;
  });
  return {
    linesAboveEntry,
    machine, other, folder, branch, bar, setPaneWidth,
    /** The narrowest pane whose bar is one line. */
    async firstSingleLineWidth(): Promise<number> {
      for (let width = 400; width <= 1000; width += 4) {
        await setPaneWidth(width);
        if (await linesAboveEntry() === 0) return width;
      }
      throw new Error('the command bar never became one line');
    },
    async leave(): Promise<void> {
      await style.evaluate((el) => (el as HTMLElement).remove());
      await textarea(page).fill('');
      await nameMachines(page, was);
      await runCommand(page, 'Set-Location ~');
      rmSync(path, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
    }
  };
}
